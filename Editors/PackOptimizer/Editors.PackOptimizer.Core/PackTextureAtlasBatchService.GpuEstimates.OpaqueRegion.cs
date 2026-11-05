using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Shared.GameFormats.RigidModel;

namespace Editors.PackOptimizer.Core
{
    public sealed partial class PackTextureAtlasBatchService
    {
        // REPORT-ONLY GPU estimate B: how many more character_alpha materials could move to the non-alpha
        // twin (SwitchOpaqueAlphaShaders) if only the texels the meshes actually sample had to be opaque
        // (alpha >= 250) instead of every texel of every mip. It runs right after the real switch pass,
        // reads its rejections (alpha below 250 somewhere), and changes nothing: no file, shader or
        // texture is touched, and the switch pass' own decisions are not altered. Only with
        // ReportDiagnostics on.
        //
        // Coverage of a material = the union over EVERY rigid part (all LODs) that the WSModels bind it to
        // of the UV0 triangles, rasterised conservatively at mip-0 texel resolution (a texel counts when the
        // triangle touches its square; UVs wrap, which is a superset of clamping), dilated by one texel for
        // the bilinear footprint; each lower mip covers a texel when any of its four children is covered,
        // plus one texel of dilation. Strict: alpha >= 250 on every covered texel of every mip. Loose
        // (labelled as such): the same, mip 0 to mip 2 only. Any user that cannot be resolved (a WSModel the
        // LOD audit did not reach, a rigid that does not load, a non-finite UV) disqualifies the material.
        private const int GpuOpaqueRegionLooseLevels = 3;
        private const int GpuOpaqueRegionTopUnits = 10;
        private const long GpuOpaqueRegionBatchMaskBytes = 512L * 1024 * 1024;

        private static readonly Regex GpuOpaqueRegionMaterialReference = new(
            @"[A-Za-z0-9_\-\.\\/ ]+\.xml\.material",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // A bit per texel, row-major.
        internal sealed class TexelBits
        {
            public TexelBits(int width, int height)
            {
                Width = width;
                Height = height;
                Words = new ulong[((long)width * height + 63) / 64];
            }

            public int Width { get; }
            public int Height { get; }
            public ulong[] Words { get; }

            public bool Get(int x, int y)
            {
                var index = (long)y * Width + x;
                return (Words[index >> 6] & (1UL << (int)(index & 63))) != 0;
            }

            public void Set(int x, int y)
            {
                var index = (long)y * Width + x;
                Words[index >> 6] |= 1UL << (int)(index & 63);
            }

            // Inclusive range in one row.
            public void SetRange(int y, int x0, int x1)
            {
                var start = (long)y * Width + x0;
                var end = (long)y * Width + x1;
                var firstWord = start >> 6;
                var lastWord = end >> 6;
                var firstMask = ulong.MaxValue << (int)(start & 63);
                var lastMask = ulong.MaxValue >> (int)(63 - (end & 63));
                if (firstWord == lastWord)
                {
                    Words[firstWord] |= firstMask & lastMask;
                    return;
                }

                Words[firstWord] |= firstMask;
                for (var word = firstWord + 1; word < lastWord; word++)
                    Words[word] = ulong.MaxValue;
                Words[lastWord] |= lastMask;
            }

            public byte[] ToBytes()
            {
                var bytes = new byte[(long)Width * Height];
                for (var y = 0; y < Height; y++)
                {
                    for (var x = 0; x < Width; x++)
                        bytes[(long)y * Width + x] = Get(x, y) ? (byte)1 : (byte)0;
                }

                return bytes;
            }

            public long Count()
            {
                long count = 0;
                foreach (var word in Words)
                    count += System.Numerics.BitOperations.PopCount(word);
                return count;
            }
        }

        private static int GpuFloorMod(int value, int modulus)
        {
            var result = value % modulus;
            return result < 0 ? result + modulus : result;
        }

        // Conservative exact rasterisation of one UV triangle (u, v in texture space 0..1, wrapping) into the
        // mip-0 texel grid. Returns false when a coordinate is not finite (nothing is marked).
        internal static bool RasterizeUvTriangle(
            TexelBits mask,
            double u0, double v0, double u1, double v1, double u2, double v2)
        {
            if (!double.IsFinite(u0) || !double.IsFinite(v0) || !double.IsFinite(u1) ||
                !double.IsFinite(v1) || !double.IsFinite(u2) || !double.IsFinite(v2))
            {
                return false;
            }

            var width = mask.Width;
            var height = mask.Height;
            double[] xs = [u0 * width, u1 * width, u2 * width];
            double[] ys = [v0 * height, v1 * height, v2 * height];
            var minY = Math.Min(ys[0], Math.Min(ys[1], ys[2]));
            var maxY = Math.Max(ys[0], Math.Max(ys[1], ys[2]));
            if (Math.Abs(minY) > 1e9 || Math.Abs(maxY) > 1e9 || Math.Abs(xs.Max()) > 1e9 || Math.Abs(xs.Min()) > 1e9)
                return false;

            var firstRow = (int)Math.Floor(minY);
            var lastRow = Math.Max(firstRow, (int)Math.Ceiling(maxY) - 1);
            if (lastRow - firstRow + 1 > height)
            {
                // Tiled more than once vertically: every row, full width (a superset).
                for (var row = 0; row < height; row++)
                    mask.SetRange(row, 0, width - 1);
                return true;
            }

            for (var row = firstRow; row <= lastRow; row++)
            {
                double low = row;
                double high = row + 1.0;
                var minX = double.PositiveInfinity;
                var maxX = double.NegativeInfinity;
                for (var edge = 0; edge < 3; edge++)
                {
                    var next = (edge + 1) % 3;
                    double ax = xs[edge], ay = ys[edge], bx = xs[next], by = ys[next];
                    var segmentLow = Math.Max(Math.Min(ay, by), low);
                    var segmentHigh = Math.Min(Math.Max(ay, by), high);
                    if (segmentLow > segmentHigh)
                        continue;

                    if (ay == by)
                    {
                        minX = Math.Min(minX, Math.Min(ax, bx));
                        maxX = Math.Max(maxX, Math.Max(ax, bx));
                        continue;
                    }

                    var slope = (bx - ax) / (by - ay);
                    var xLow = ax + slope * (segmentLow - ay);
                    var xHigh = ax + slope * (segmentHigh - ay);
                    minX = Math.Min(minX, Math.Min(xLow, xHigh));
                    maxX = Math.Max(maxX, Math.Max(xLow, xHigh));
                }

                if (double.IsInfinity(minX))
                    continue;

                var firstColumn = (int)Math.Floor(minX);
                var lastColumn = Math.Max(firstColumn, (int)Math.Ceiling(maxX) - 1);
                var y = GpuFloorMod(row, height);
                var count = lastColumn - firstColumn + 1;
                if (count >= width)
                {
                    mask.SetRange(y, 0, width - 1);
                    continue;
                }

                var x0 = GpuFloorMod(firstColumn, width);
                if (x0 + count <= width)
                {
                    mask.SetRange(y, x0, x0 + count - 1);
                }
                else
                {
                    mask.SetRange(y, x0, width - 1);
                    mask.SetRange(y, 0, x0 + count - width - 1);
                }
            }

            return true;
        }

        // One texel of wrapping 3x3 dilation (the bilinear footprint).
        internal static byte[] DilateTexels(byte[] cover, int width, int height)
        {
            var horizontal = new byte[cover.Length];
            for (var y = 0; y < height; y++)
            {
                var row = (long)y * width;
                for (var x = 0; x < width; x++)
                {
                    var left = cover[row + (x == 0 ? width - 1 : x - 1)];
                    var right = cover[row + (x == width - 1 ? 0 : x + 1)];
                    horizontal[row + x] = (byte)(left | cover[row + x] | right);
                }
            }

            var result = new byte[cover.Length];
            for (var y = 0; y < height; y++)
            {
                var above = (long)(y == 0 ? height - 1 : y - 1) * width;
                var below = (long)(y == height - 1 ? 0 : y + 1) * width;
                var row = (long)y * width;
                for (var x = 0; x < width; x++)
                    result[row + x] = (byte)(horizontal[above + x] | horizontal[row + x] | horizontal[below + x]);
            }

            return result;
        }

        // Next mip: a texel is covered when any of its (up to four) children is.
        internal static byte[] ReduceCoverage(byte[] cover, int width, int height, out int newWidth, out int newHeight)
        {
            newWidth = Math.Max(1, width >> 1);
            newHeight = Math.Max(1, height >> 1);
            var result = new byte[(long)newWidth * newHeight];
            for (var y = 0; y < newHeight; y++)
            {
                for (var x = 0; x < newWidth; x++)
                {
                    byte any = 0;
                    for (var dy = 0; dy < 2; dy++)
                    {
                        var sy = Math.Min(height - 1, y * 2 + dy);
                        for (var dx = 0; dx < 2; dx++)
                        {
                            var sx = Math.Min(width - 1, x * 2 + dx);
                            any |= cover[(long)sy * width + sx];
                        }
                    }

                    result[(long)y * newWidth + x] = any;
                }
            }

            return result;
        }

        // First mip level whose covered texels include one below the opacity threshold (the "bad" mask of
        // the level), -1 when none does. Levels are the mip chain of the texture, mip 0 first.
        internal static int FindFirstCoveredBadLevel(TexelBits mip0Raster, IReadOnlyList<TexelBits> badLevels)
        {
            var width = mip0Raster.Width;
            var height = mip0Raster.Height;
            var cover = DilateTexels(mip0Raster.ToBytes(), width, height);
            for (var level = 0; level < badLevels.Count; level++)
            {
                if (level > 0)
                {
                    cover = DilateTexels(ReduceCoverage(cover, width, height, out var nextWidth, out var nextHeight), nextWidth, nextHeight);
                    width = nextWidth;
                    height = nextHeight;
                }

                var bad = badLevels[level];
                if (bad.Width != width || bad.Height != height)
                    return level;

                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        if (cover[(long)y * width + x] != 0 && bad.Get(x, y))
                            return level;
                    }
                }
            }

            return -1;
        }

        // Per level, the texels with alpha below `threshold` (BC1 punch-through counts as 0), decoded with
        // the exact BC1/BC2/BC3 decoder of texture compaction. Null with a problem when not decodable.
        private static List<TexelBits>? DecodeAlphaBadMasks(byte[] dds, DdsLayout layout, int threshold, out string? problem)
        {
            problem = null;
            if (layout.Format is not ("BC1" or "BC2" or "BC3"))
            {
                problem = $"{layout.Format} is not decoded exactly (BC1, BC2 and BC3 only)";
                return null;
            }

            if (dds.LongLength < layout.HeaderSize + layout.ChainBytes)
            {
                problem = "truncated DDS";
                return null;
            }

            var levels = new List<TexelBits>();
            Span<uint> texels = stackalloc uint[16];
            var bytesPerBlock = layout.BytesPerBlock;
            var lastOpaque = new byte[bytesPerBlock];
            var haveLast = false;
            foreach (var (width, height, offset) in EnumerateCompactionLevels(layout))
            {
                var bad = new TexelBits(width, height);
                var blocksWide = (width + 3) / 4;
                var blocksHigh = (height + 3) / 4;
                for (var by = 0; by < blocksHigh; by++)
                {
                    for (var bx = 0; bx < blocksWide; bx++)
                    {
                        var block = dds.AsSpan(
                            checked((int)(offset + ((long)by * blocksWide + bx) * bytesPerBlock)), bytesPerBlock);
                        var columns = Math.Min(4, width - bx * 4);
                        var rows = Math.Min(4, height - by * 4);
                        var full = columns == 4 && rows == 4;
                        if (full && haveLast && block.SequenceEqual(lastOpaque))
                            continue;

                        DecodeCompactionBlock(layout.Format, block, texels);
                        var blockOpaque = true;
                        for (var y = 0; y < rows; y++)
                        {
                            for (var x = 0; x < columns; x++)
                            {
                                if ((int)(texels[y * 4 + x] >> 24) < threshold)
                                {
                                    bad.Set(bx * 4 + x, by * 4 + y);
                                    blockOpaque = false;
                                }
                            }
                        }

                        if (full && blockOpaque)
                        {
                            block.CopyTo(lastOpaque);
                            haveLast = true;
                        }
                    }
                }

                levels.Add(bad);
            }

            return levels;
        }

        // Test hook: the per-level bad masks of a DDS (null when it is not decodable).
        internal static List<TexelBits>? DecodeAlphaBadMasksForTest(byte[] dds, int threshold)
        {
            var layout = ReadCompactionLayout(dds);
            return layout == null ? null : DecodeAlphaBadMasks(dds, layout, threshold, out _);
        }

        private sealed record GpuRegionMaterial(
            string Path,
            string Shader,
            string Texture,
            int MinAlpha,
            string TextureFormat);

        private sealed class GpuRegionMaterialResult
        {
            public GpuRegionMaterialResult(GpuRegionMaterial material) => Material = material;
            public GpuRegionMaterial Material { get; }
            public string? Unresolved { get; set; }
            public int FirstBadLevel { get; set; } = -1;
            public bool Strict { get; set; }
            public bool Loose { get; set; }
            public long CoveredTexels { get; set; }
            // Mip-0 texels the triangles touch (no dilation) whose alpha is below the threshold.
            public long RawBadTexels { get; set; }
            public long TextureTexels { get; set; }
            public HashSet<(string Rigid, int Lod, int Part)> Parts { get; } = [];
        }

        private sealed class GpuRegionCategoryStats
        {
            public int Materials { get; set; }
            public int Parts { get; set; }
            public HashSet<string> Rigids { get; } = new(StringComparer.OrdinalIgnoreCase);
            public double Lod0Draws { get; set; }
            public double Lod0Triangles { get; set; }
            public Dictionary<string, double> UnitDraws { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class GpuRegionResult
        {
            public bool Ran { get; set; }
            public string? Note { get; set; }
            public string? Failure { get; set; }
            public TimeSpan Elapsed { get; set; }
            public int Candidates { get; set; }
            public Dictionary<string, int> Unresolved { get; } = new(StringComparer.Ordinal);
            public Dictionary<string, List<string>> UnresolvedExamples { get; } = new(StringComparer.Ordinal);
            public List<GpuRegionMaterialResult> Evaluated { get; } = [];
            public Dictionary<int, int> FirstBadLevelHistogram { get; } = [];
            public double Lod0DrawsAll { get; set; }
            public double Lod0DrawsAlphaShader { get; set; }
            public GpuRegionCategoryStats Switched { get; } = new();
            public GpuRegionCategoryStats Strict { get; } = new();
            public GpuRegionCategoryStats LooseOnly { get; } = new();
            public bool Weighted { get; set; }
            public int TexturesAnalysed { get; set; }
            // Alpha drop: textures whose every alpha reader would be gone.
            public List<(string Texture, string Format, long Bytes, bool Strict, bool Downscaled)> AlphaDrop { get; } = [];
            public Dictionary<string, int> AlphaDropBlocked { get; } = new(StringComparer.Ordinal);
        }

        private static void RunGpuOpaqueRegionEstimate(
            BatchState state,
            CancellationToken cancellationToken,
            IProgress<TextureAtlasPackProgress>? progress)
        {
            var result = new GpuRegionResult();
            state.GpuOpaqueRegionEstimate = result;
            var timer = Stopwatch.StartNew();
            try
            {
                ReportProgress(progress, "Estimating opaque sampled regions");
                ComputeGpuOpaqueRegion(state, result, cancellationToken, progress);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Failure = $"{ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                result.Elapsed = timer.Elapsed;
                state.PhaseDurations["GPU estimate B (opaque sampled region)"] = result.Elapsed;
            }
        }

        private static void GpuRegionUnresolved(GpuRegionResult result, string reason, string material)
        {
            result.Unresolved[reason] = result.Unresolved.GetValueOrDefault(reason) + 1;
            if (!result.UnresolvedExamples.TryGetValue(reason, out var examples))
            {
                examples = [];
                result.UnresolvedExamples[reason] = examples;
            }

            if (examples.Count < 3)
                examples.Add(material);
        }

        private static void ComputeGpuOpaqueRegion(
            BatchState state,
            GpuRegionResult result,
            CancellationToken cancellationToken,
            IProgress<TextureAtlasPackProgress>? progress)
        {
            var checks = state.AssetChecks;
            var opaque = state.OpaqueAlpha;
            if (checks == null || opaque == null)
            {
                result.Note = "the asset checks or the opaque alpha switch pass did not run (switch opaque alpha shaders is off)";
                return;
            }

            result.Ran = true;
            var (table, _) = Wh3ShaderChannels.Value;
            var threshold = AssetChecksOpaqueMinimumAlpha;
            var candidates = opaque.NotOpaque;
            result.Candidates = candidates.Count;

            // WSModels naming each candidate material (the pack as it stands: the output).
            var candidatePaths = new HashSet<string>(candidates.Select(entry => Normalize(entry.Path)), StringComparer.OrdinalIgnoreCase);
            var wsModelsByMaterial = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (rawPath, file) in state.Output.GetAllFiles())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!rawPath.EndsWith(".wsmodel", StringComparison.OrdinalIgnoreCase))
                    continue;

                string text;
                try
                {
                    text = Encoding.UTF8.GetString(file.DataSource.ReadData());
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    continue;
                }

                var wsModel = Normalize(rawPath);
                foreach (Match match in GpuOpaqueRegionMaterialReference.Matches(text))
                {
                    var material = Normalize(match.Value.Trim());
                    if (!candidatePaths.Contains(material))
                        continue;

                    if (!wsModelsByMaterial.TryGetValue(material, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        wsModelsByMaterial[material] = set;
                    }

                    set.Add(wsModel);
                }
            }

            // (rigid, LOD, part) users of a material, from the components the LOD audit resolved.
            var partsByMaterial = new Dictionary<string, HashSet<(string Rigid, int Lod, int Part)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var component in checks.Components.Values)
            {
                for (var lod = 0; lod < component.MaterialAssignments.Length; lod++)
                {
                    for (var part = 0; part < component.MaterialAssignments[lod].Length; part++)
                    {
                        var material = Normalize(component.MaterialAssignments[lod][part]);
                        if (!candidatePaths.Contains(material))
                            continue;

                        if (!partsByMaterial.TryGetValue(material, out var set))
                        {
                            set = [];
                            partsByMaterial[material] = set;
                        }

                        set.Add((component.RigidPath, lod, part));
                    }
                }
            }

            // Textures of the candidates: decode each once.
            var evaluations = new List<GpuRegionMaterialResult>();
            var textureLayouts = new Dictionary<string, DdsLayout>(StringComparer.OrdinalIgnoreCase);
            var textureBad = new Dictionary<string, List<TexelBits>>(StringComparer.OrdinalIgnoreCase);
            var textureProblem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in candidates.OrderBy(item => item.Path, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = Normalize(entry.Path);
                if (entry.Generated)
                {
                    GpuRegionUnresolved(result, "generated material (atlas output), users not tracked", path);
                    continue;
                }

                var texture = Normalize(entry.AlphaTexture);
                if (!textureLayouts.ContainsKey(texture) && !textureProblem.ContainsKey(texture))
                {
                    var file = state.Output.FindFile(texture) ?? FindForReadStatic(state, texture);
                    if (file == null)
                    {
                        textureProblem[texture] = "alpha texture not found";
                    }
                    else
                    {
                        var data = file.DataSource.ReadData();
                        var layout = ReadCompactionLayout(data);
                        if (layout == null)
                        {
                            textureProblem[texture] = "unreadable DDS header";
                        }
                        else
                        {
                            var masks = DecodeAlphaBadMasks(data, layout, threshold, out var problem);
                            if (masks == null)
                            {
                                textureProblem[texture] = problem ?? "not decodable";
                            }
                            else
                            {
                                textureLayouts[texture] = layout;
                                textureBad[texture] = masks;
                                result.TexturesAnalysed++;
                            }
                        }
                    }
                }

                if (textureProblem.TryGetValue(texture, out var textureIssue))
                {
                    GpuRegionUnresolved(result, textureIssue, path);
                    continue;
                }

                var layoutOfTexture = textureLayouts[texture];
                var evaluated = new GpuRegionMaterialResult(new GpuRegionMaterial(
                    path, entry.OldShader, texture, entry.MinAlpha, layoutOfTexture.Format))
                {
                    TextureTexels = (long)layoutOfTexture.Width * layoutOfTexture.Height,
                };

                if (!wsModelsByMaterial.TryGetValue(path, out var wsModels) || wsModels.Count == 0)
                {
                    GpuRegionUnresolved(result, "no WSModel names the material (users unknown)", path);
                    continue;
                }

                if (wsModels.Any(wsModel => !checks.Components.ContainsKey(wsModel)))
                {
                    GpuRegionUnresolved(result, "a WSModel naming the material was not reached by the LOD audit", path);
                    continue;
                }

                if (!partsByMaterial.TryGetValue(path, out var parts) || parts.Count == 0)
                {
                    GpuRegionUnresolved(result, "no mesh part resolved for the material", path);
                    continue;
                }

                foreach (var part in parts)
                    evaluated.Parts.Add(part);
                evaluations.Add(evaluated);
            }

            // Rasterise in batches of materials (mask memory bounded); each batch reads its rigids once.
            var loadRigid = new Func<string, RmvFile?>(path =>
            {
                var file = ResolveGameplayTraversalContainer(
                        state.Source, GetGameplayTraversalContainers(state), path, state.ResolutionProviders)?
                    .FindFile(path);
                return file == null ? null : ModelFactory.Create().Load(file.DataSource.ReadData());
            });
            var triangles = new Dictionary<(string Rigid, int Lod, int Part), int>();
            var batch = new List<GpuRegionMaterialResult>();
            long batchBytes = 0;
            var processed = 0;
            void FlushBatch()
            {
                if (batch.Count == 0)
                    return;

                EvaluateGpuRegionBatch(state, batch, textureLayouts, textureBad, loadRigid, triangles, cancellationToken);
                processed += batch.Count;
                ReportProgress(progress, "Estimating opaque sampled regions", processed, evaluations.Count);
                result.Evaluated.AddRange(batch);
                batch.Clear();
                batchBytes = 0;
            }

            foreach (var evaluation in evaluations)
            {
                var layout = textureLayouts[evaluation.Material.Texture];
                var bytes = ((long)layout.Width * layout.Height + 7) / 8;
                if (batch.Count > 0 && batchBytes + bytes > GpuOpaqueRegionBatchMaskBytes)
                    FlushBatch();
                batch.Add(evaluation);
                batchBytes += bytes;
            }

            FlushBatch();
            foreach (var evaluation in result.Evaluated.Where(item => item.Unresolved != null))
                GpuRegionUnresolved(result, evaluation.Unresolved!, evaluation.Material.Path);

            var decided = result.Evaluated.Where(item => item.Unresolved == null).ToList();
            foreach (var item in decided)
            {
                result.FirstBadLevelHistogram[item.FirstBadLevel] =
                    result.FirstBadLevelHistogram.GetValueOrDefault(item.FirstBadLevel) + 1;
            }

            ComputeGpuRegionInstances(state, checks, result, decided, triangles, cancellationToken);
            ComputeGpuRegionAlphaDrop(state, table, result, decided, textureLayouts, cancellationToken);
        }

        private static void EvaluateGpuRegionBatch(
            BatchState state,
            List<GpuRegionMaterialResult> batch,
            Dictionary<string, DdsLayout> layouts,
            Dictionary<string, List<TexelBits>> bad,
            Func<string, RmvFile?> loadRigid,
            Dictionary<(string Rigid, int Lod, int Part), int> triangles,
            CancellationToken cancellationToken)
        {
            var masks = batch.ToDictionary(
                item => item.Material.Path,
                item => new TexelBits(layouts[item.Material.Texture].Width, layouts[item.Material.Texture].Height),
                StringComparer.OrdinalIgnoreCase);
            // (rigid) -> (lod, part) -> materials of this batch.
            var byRigid = new Dictionary<string, Dictionary<(int Lod, int Part), List<GpuRegionMaterialResult>>>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in batch)
            {
                foreach (var (rigid, lod, part) in item.Parts)
                {
                    if (!byRigid.TryGetValue(rigid, out var parts))
                    {
                        parts = [];
                        byRigid[rigid] = parts;
                    }

                    if (!parts.TryGetValue((lod, part), out var list))
                    {
                        list = [];
                        parts[(lod, part)] = list;
                    }

                    list.Add(item);
                }
            }

            foreach (var (rigidPath, parts) in byRigid)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RmvFile? rigid = null;
                try
                {
                    rigid = loadRigid(rigidPath);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    rigid = null;
                }

                foreach (var ((lod, part), users) in parts)
                {
                    var model = rigid?.ModelList != null && lod < rigid.ModelList.Length && part < rigid.ModelList[lod].Length
                        ? rigid.ModelList[lod][part]
                        : null;
                    var vertices = model?.Mesh?.VertexList;
                    var indices = model?.Mesh?.IndexList;
                    if (vertices == null || indices == null)
                    {
                        foreach (var user in users)
                            user.Unresolved ??= "a rigid part that uses the material could not be read";
                        continue;
                    }

                    triangles[(rigidPath, lod, part)] = indices.Length / 3;
                    foreach (var user in users)
                    {
                        if (user.Unresolved != null)
                            continue;

                        var mask = masks[user.Material.Path];
                        for (var index = 0; index + 2 < indices.Length; index += 3)
                        {
                            int a = indices[index], b = indices[index + 1], c = indices[index + 2];
                            if (a >= vertices.Length || b >= vertices.Length || c >= vertices.Length ||
                                !RasterizeUvTriangle(
                                    mask,
                                    vertices[a].Uv.X, vertices[a].Uv.Y,
                                    vertices[b].Uv.X, vertices[b].Uv.Y,
                                    vertices[c].Uv.X, vertices[c].Uv.Y))
                            {
                                user.Unresolved = "a UV of a rigid part that uses the material is not usable";
                                break;
                            }
                        }
                    }
                }
            }

            foreach (var item in batch)
            {
                if (item.Unresolved != null)
                    continue;

                var mask = masks[item.Material.Path];
                item.CoveredTexels = mask.Count();
                var bad0 = bad[item.Material.Texture][0];
                for (var word = 0; word < mask.Words.Length; word++)
                    item.RawBadTexels += System.Numerics.BitOperations.PopCount(mask.Words[word] & bad0.Words[word]);
                item.FirstBadLevel = FindFirstCoveredBadLevel(mask, bad[item.Material.Texture]);
                item.Strict = item.FirstBadLevel < 0;
                item.Loose = item.FirstBadLevel < 0 || item.FirstBadLevel >= GpuOpaqueRegionLooseLevels;
            }
        }

        // Army-weighted LOD0 draws (part draws: one per part per entity at LOD0, as the entity weighting of
        // the other estimates) on the materials the current pass switched, the extra strict ones and the
        // extra loose-only ones, plus the unit split.
        private static void ComputeGpuRegionInstances(
            BatchState state,
            AssetChecksResult checks,
            GpuRegionResult result,
            List<GpuRegionMaterialResult> decided,
            Dictionary<(string Rigid, int Lod, int Part), int> triangles,
            CancellationToken cancellationToken)
        {
            if (state.ArmyResidencyModel == null || checks.Roots.Count == 0)
                return;

            result.Weighted = true;
            var switched = state.OpaqueAlpha!.Switched.Select(entry => Normalize(entry.Path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var category = new Dictionary<string, GpuRegionCategoryStats>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in switched)
                category[path] = result.Switched;
            foreach (var item in decided)
            {
                if (item.Strict)
                    category[item.Material.Path] = result.Strict;
                else if (item.Loose)
                    category[item.Material.Path] = result.LooseOnly;
            }

            result.Switched.Materials = switched.Count;
            result.Strict.Materials = decided.Count(item => item.Strict);
            result.LooseOnly.Materials = decided.Count(item => !item.Strict && item.Loose);
            foreach (var item in decided.Where(item => item.Loose))
            {
                var stats = item.Strict ? result.Strict : result.LooseOnly;
                stats.Parts += item.Parts.Count;
                foreach (var part in item.Parts)
                    stats.Rigids.Add(part.Rigid);
            }

            foreach (var root in checks.Roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var unitWeight = CalculateExpectedCrossRigidArmyDrawWeight(state, root.VmdPath, 1.0, [(1.0, 1.0)]);
                if (unitWeight <= 0)
                    continue;

                foreach (var (wsModelPath, instanceWeight) in root.InstanceWeightByWsModel)
                {
                    if (!checks.Components.TryGetValue(wsModelPath, out var component) ||
                        component.MaterialAssignments.Length == 0)
                    {
                        continue;
                    }

                    var factor = unitWeight * instanceWeight;
                    if (factor <= 0)
                        continue;

                    for (var part = 0; part < component.MaterialAssignments[0].Length; part++)
                    {
                        var material = Normalize(component.MaterialAssignments[0][part]);
                        result.Lod0DrawsAll += factor;
                        if (checks.Materials.TryGetValue(material, out var info) &&
                            info.Status != AssetCheckAlphaStatus.NotAlphaShader)
                        {
                            result.Lod0DrawsAlphaShader += factor;
                        }

                        if (!category.TryGetValue(material, out var stats))
                            continue;

                        stats.Lod0Draws += factor;
                        stats.Lod0Triangles += factor * triangles.GetValueOrDefault((component.RigidPath, 0, part));
                        stats.UnitDraws[root.VmdPath] = stats.UnitDraws.GetValueOrDefault(root.VmdPath) + factor;
                    }
                }
            }
        }

        // A texture can lose its alpha (BC3/BC2 -> BC1, half the bytes) when every material naming it in the
        // output would be on a non-alpha twin (switched now, or switched under the estimate) or reads no alpha
        // of its slot (the compaction's channel table rule). Rigid-embedded users and other mods are not
        // examined here (the compaction would still check them).
        private static void ComputeGpuRegionAlphaDrop(
            BatchState state,
            Wh3ShaderChannelTable? table,
            GpuRegionResult result,
            List<GpuRegionMaterialResult> decided,
            Dictionary<string, DdsLayout> layouts,
            CancellationToken cancellationToken)
        {
            if (table == null)
            {
                result.AlphaDropBlocked["the shader channel table is unavailable"] = decided.Select(item => item.Material.Texture).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                return;
            }

            var texturesOfInterest = decided.Where(item => item.Loose)
                .Select(item => item.Material.Texture)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var uses = new Dictionary<string, List<(string Material, string? Shader, string Slot)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (rawPath, file) in state.Output.GetAllFiles())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!rawPath.EndsWith(".xml.material", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    var document = LoadXml(file);
                    var shader = GetCompactionShaderName(document.SelectSingleNode("/material/shader")?.InnerText);
                    var nodes = document.SelectNodes("/material/textures/texture");
                    if (nodes == null)
                        continue;

                    foreach (XmlNode node in nodes)
                    {
                        var texture = Normalize(node.SelectSingleNode("source")?.InnerText ?? node.InnerText);
                        if (!texturesOfInterest.Contains(texture))
                            continue;

                        if (!uses.TryGetValue(texture, out var list))
                        {
                            list = [];
                            uses[texture] = list;
                        }

                        list.Add((Normalize(rawPath), shader, GetTextureSlot(node)));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // An unreadable material is a user of unknown shader: every texture it might name is blocked
                    // by the compaction itself; this estimate ignores it.
                }
            }

            var downscaled = (state.TextureDownscale?.Rewritten ?? [])
                .Select(item => Normalize(item.Path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var vanillaKnown = GetGameplayTraversalContainers(state).Any(container =>
                container.IsCaPackFile && !ReferenceEquals(container, state.Source));
            var byTexture = decided.Where(item => item.Loose)
                .GroupBy(item => item.Material.Texture, StringComparer.OrdinalIgnoreCase);
            foreach (var group in byTexture)
            {
                var texture = group.Key;
                var strict = group.All(item => item.Strict);
                var estimateMaterials = group.ToDictionary(item => item.Material.Path, item => item, StringComparer.OrdinalIgnoreCase);
                string? blocked = null;
                foreach (var (material, shader, slot) in uses.GetValueOrDefault(texture) ?? [])
                {
                    if (estimateMaterials.TryGetValue(material, out var estimated))
                    {
                        // Switching: strict for the strict materials, loose-only for the rest of a loose result.
                        continue;
                    }

                    var doubt = GetAlphaReadDoubt(table, shader, slot);
                    if (doubt != null)
                    {
                        blocked = $"another material ({shader ?? "no shader"}, {slot}) may read the alpha";
                        break;
                    }
                }

                if (blocked == null && !state.Source.ContainsFile(texture))
                    blocked = "the texture is not owned by the pack";
                if (blocked == null && !vanillaKnown)
                    blocked = "vanilla game data is not loaded";
                if (blocked == null && OverridesVanillaPath(state, texture))
                    blocked = "the texture overrides a vanilla texture";
                if (blocked == null && layouts[texture].Format is not ("BC2" or "BC3"))
                    blocked = $"format {layouts[texture].Format} has no alpha to drop";
                if (blocked != null)
                {
                    result.AlphaDropBlocked[blocked] = result.AlphaDropBlocked.GetValueOrDefault(blocked) + 1;
                    continue;
                }

                // Every material of the texture must switch for the drop; a mixed group is judged per scenario
                // below by the caller (strict = all strict, loose = all loose).
                var allLoose = group.All(item => item.Loose);
                if (!allLoose)
                    continue;

                var layout = layouts[texture];
                result.AlphaDrop.Add((texture, layout.Format, layout.ChainBytes / 2, strict, downscaled.Contains(texture)));
            }
        }

        private static void AppendGpuOpaqueRegionSection(StringBuilder sb, BatchState state)
        {
            if (!state.ReportDiagnostics)
                return;

            sb.AppendLine("GPU estimate B: alpha-test to opaque by sampled region");
            sb.AppendLine("--------------------------------------------------------");
            var result = state.GpuOpaqueRegionEstimate;
            if (result == null || !result.Ran)
            {
                sb.AppendLine($"Did not run. {result?.Note ?? "The opaque alpha switch pass is off."}".TrimEnd());
                sb.AppendLine();
                return;
            }

            sb.AppendLine(
                "Report only, nothing written. Candidates are the alpha-shader materials the opaque alpha switch rejected only " +
                $"because some texel of the base colour has alpha below {AssetChecksOpaqueMinimumAlpha}. Each material's coverage is the union of the UV0 " +
                "triangles of every rigid part (all LODs) bound to it by a WSModel, rasterised conservatively at mip-0 texel " +
                "resolution (UVs wrap), dilated one texel, then reduced and dilated again per lower mip. STRICT: alpha >= " +
                $"{AssetChecksOpaqueMinimumAlpha} on every covered texel of every mip. LOOSE (looser, labelled): mip 0 to {GpuOpaqueRegionLooseLevels - 1} only. A material with a user that cannot be resolved does not qualify. " +
                "UV transforms in material parameters are not modelled.");
            if (result.Failure != null)
                sb.AppendLine($"Stopped early: {result.Failure}.");
            sb.AppendLine($"Analysis time: {result.Elapsed.TotalMilliseconds:N0} ms ({result.TexturesAnalysed:N0} texture(s) decoded).");
            sb.AppendLine($"Candidates (rejected by the switch pass for alpha below {AssetChecksOpaqueMinimumAlpha}): {result.Candidates:N0}.");
            var other = state.OpaqueAlpha!.Skipped
                .Where(pair => !pair.Key.StartsWith("the alpha texture is not opaque", StringComparison.Ordinal))
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .ToList();
            sb.AppendLine(
                $"Other rejections of the switch pass (not candidates; listed so the baseline is clear): {other.Sum(pair => pair.Value):N0}" +
                (other.Count == 0 ? string.Empty : "; " + string.Join("; ", other.Select(pair => $"{pair.Key}: {pair.Value:N0}"))));
            sb.AppendLine($"Materials switched by the current pass (baseline): {state.OpaqueAlpha.Switched.Count:N0}.");
            sb.AppendLine($"Candidates left unresolved (excluded): {result.Unresolved.Values.Sum():N0}");
            foreach (var (reason, count) in result.Unresolved.OrderByDescending(pair => pair.Value)
                         .ThenBy(pair => pair.Key, StringComparer.Ordinal))
            {
                sb.AppendLine($"  {reason}: {count:N0} (e.g. {string.Join(", ", result.UnresolvedExamples[reason])})");
            }

            var decided = result.Evaluated.Where(item => item.Unresolved == null).ToList();
            var strict = decided.Where(item => item.Strict).ToList();
            var looseOnly = decided.Where(item => !item.Strict && item.Loose).ToList();
            sb.AppendLine(
                $"Evaluated: {decided.Count:N0}. Extra materials qualifying: STRICT {strict.Count:N0}; LOOSE (mip 0-{GpuOpaqueRegionLooseLevels - 1}) " +
                $"{strict.Count + looseOnly.Count:N0} ({looseOnly.Count:N0} more than strict).");
            sb.AppendLine(
                "First covered mip with alpha below the threshold (materials; -1 = none): " +
                string.Join(", ", result.FirstBadLevelHistogram.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}: {pair.Value:N0}")));
            var rawClean = decided.Count(item => item.RawBadTexels == 0);
            sb.AppendLine(
                $"Sanity: {rawClean:N0} of {decided.Count:N0} evaluated material(s) have no texel below the threshold even among the mip-0 texels " +
                $"their triangles touch (no dilation); {decided.Count - rawClean:N0} sample real low-alpha texels " +
                $"(median {(decided.Count == rawClean ? 0 : decided.Where(item => item.RawBadTexels > 0).Select(item => item.RawBadTexels).OrderBy(value => value).ElementAt((decided.Count - rawClean) / 2)):N0} of them).");
            var coverage = decided.Where(item => item.TextureTexels > 0).ToList();
            if (coverage.Count > 0)
            {
                sb.AppendLine(
                    $"Mip-0 texels the meshes touch (before dilation), mean share of the texture: " +
                    $"{coverage.Average(item => item.CoveredTexels / (double)item.TextureTexels):P1}.");
            }

            sb.AppendLine("Qualifying materials (path, shader, alpha texture, format, min alpha of the whole texture, class):");
            foreach (var item in strict.Concat(looseOnly).Take(25))
            {
                sb.AppendLine(
                    $"  {item.Material.Path}: {item.Material.Shader}, {item.Material.Texture}, {item.Material.TextureFormat}, " +
                    $"min alpha {item.Material.MinAlpha}, {(item.Strict ? "strict" : "loose only")}");
            }

            if (strict.Count + looseOnly.Count > 25)
                sb.AppendLine($"  ... and {strict.Count + looseOnly.Count - 25:N0} more");

            if (!result.Weighted)
            {
                sb.AppendLine("Battle weighting: not computed (no army residency model or roots).");
            }
            else
            {
                sb.AppendLine(
                    $"Army-weighted LOD0 part draws per battle (every entity at LOD0): all {result.Lod0DrawsAll:N2}, on an alpha shader " +
                    $"{result.Lod0DrawsAlphaShader:N2} ({FormatLodAuditShare(result.Lod0DrawsAlphaShader, result.Lod0DrawsAll)} of all).");
                void Line(string name, GpuRegionCategoryStats stats, bool extra)
                    => sb.AppendLine(
                        $"  {name}: {stats.Materials:N0} material(s), " +
                        (extra ? $"{stats.Parts:N0} mesh part(s) (all LODs) in {stats.Rigids.Count:N0} rigid(s), " : string.Empty) +
                        $"{stats.Lod0Draws:N2} LOD0 draws " +
                        $"({FormatLodAuditShare(stats.Lod0Draws, result.Lod0DrawsAll)} of all, {FormatLodAuditShare(stats.Lod0Draws, result.Lod0DrawsAlphaShader)} of alpha-shader draws)" +
                        (extra ? $", {stats.Lod0Triangles:N0} LOD0 triangle instances (pixel-work proxy)" : string.Empty));
                Line("switched by the current pass (baseline)", result.Switched, false);
                Line("extra STRICT", result.Strict, true);
                Line("extra LOOSE only (beyond strict)", result.LooseOnly, true);
                sb.AppendLine($"Top {GpuOpaqueRegionTopUnits} units (root VMDs) by extra STRICT + LOOSE-only LOD0 draws:");
                var units = result.Strict.UnitDraws.Keys.Concat(result.LooseOnly.UnitDraws.Keys)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(unit => (
                        Unit: unit,
                        Strict: result.Strict.UnitDraws.GetValueOrDefault(unit),
                        Loose: result.LooseOnly.UnitDraws.GetValueOrDefault(unit)))
                    .OrderByDescending(item => item.Strict + item.Loose)
                    .ThenBy(item => item.Unit, StringComparer.Ordinal)
                    .Take(GpuOpaqueRegionTopUnits)
                    .ToList();
                foreach (var item in units)
                    sb.AppendLine($"  {item.Unit}: strict {item.Strict:N2}, loose-only {item.Loose:N2}");
                if (units.Count == 0)
                    sb.AppendLine("  none");
            }

            var dropStrict = result.AlphaDrop.Where(item => item.Strict).ToList();
            var dropLoose = result.AlphaDrop;
            sb.AppendLine(
                "Alpha drop (BC3/BC2 -> BC1, half the chain; only when every other material naming the texture reads no alpha of its slot, " +
                "the texture is the pack's own and every material of it switches; rigid-embedded users and other mods are left to the compaction):");
            sb.AppendLine(
                $"  STRICT: {dropStrict.Count:N0} texture(s), {FormatMiB(dropStrict.Sum(item => item.Bytes))} " +
                $"({dropStrict.Count(item => item.Downscaled):N0} of them downscaled by this run, which compaction skips: " +
                $"{FormatMiB(dropStrict.Where(item => item.Downscaled).Sum(item => item.Bytes))})");
            sb.AppendLine(
                $"  LOOSE: {dropLoose.Count:N0} texture(s), {FormatMiB(dropLoose.Sum(item => item.Bytes))} " +
                $"({dropLoose.Count(item => item.Downscaled):N0} downscaled: " +
                $"{FormatMiB(dropLoose.Where(item => item.Downscaled).Sum(item => item.Bytes))})");
            foreach (var item in dropLoose.OrderByDescending(item => item.Bytes).Take(10))
                sb.AppendLine($"    {item.Texture}: {item.Format}, {FormatMiB(item.Bytes)} {(item.Strict ? "strict" : "loose only")}{(item.Downscaled ? ", downscaled" : string.Empty)}");
            if (result.AlphaDropBlocked.Count > 0)
            {
                sb.AppendLine("  Textures that could not drop alpha anyway: " + string.Join(
                    "; ",
                    result.AlphaDropBlocked.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Key}: {pair.Value:N0}")));
            }

            sb.AppendLine();
        }
    }
}
