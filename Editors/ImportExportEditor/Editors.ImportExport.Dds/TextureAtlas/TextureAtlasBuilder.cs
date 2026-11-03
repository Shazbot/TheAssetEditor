using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Pfim;
using PfimImageFormat = Pfim.ImageFormat;

namespace Editors.ImportExport.TextureAtlas
{
    public sealed record TextureAtlasLayoutSource(
        int Id,
        int SourceWidth,
        int SourceHeight,
        float MinU,
        float MinV,
        float MaxU,
        float MaxV);

    public sealed record TextureAtlasSource(
        int Id,
        byte[] DdsBytes,
        float MinU,
        float MinV,
        float MaxU,
        float MaxV);

    public sealed record TextureAtlasPlacement(
        int Id,
        int SourceWidth,
        int SourceHeight,
        int CropX,
        int CropY,
        int CropWidth,
        int CropHeight,
        int DestinationX,
        int DestinationY,
        int Padding)
    {
        public (float U, float V) TransformUv(float u, float v, int atlasWidth, int atlasHeight)
        {
            var sourceX = u * SourceWidth;
            var sourceY = v * SourceHeight;
            var atlasX = DestinationX + sourceX - CropX;
            var atlasY = DestinationY + sourceY - CropY;
            return (atlasX / atlasWidth, atlasY / atlasHeight);
        }
    }

    // ExactCanvas: the canvas is a chart-packed layout whose size is final (a multiple of the packing
    // unit, not a power of two); CalculateOutputDimensions then scales it without rounding up.
    public sealed record TextureAtlasPlan(
        int Width,
        int Height,
        IReadOnlyList<TextureAtlasPlacement> Placements,
        bool ExactCanvas = false);

    public readonly record struct TextureAtlasConstantColor(
        byte B,
        byte G,
        byte R,
        byte A);

    public sealed record TextureAtlasUvIslandNormalization(
        int ComponentCount,
        int[] IslandIdByVertex,
        int[] TileOffsetUByVertex,
        int[] TileOffsetVByVertex,
        float OriginalMinU,
        float OriginalMinV,
        float OriginalMaxU,
        float OriginalMaxV,
        float NormalizedMinU,
        float NormalizedMinV,
        float NormalizedMaxU,
        float NormalizedMaxV,
        double CutU,
        double CutV,
        float[] ComponentMinU,
        float[] ComponentMinV,
        float[] ComponentMaxU,
        float[] ComponentMaxV);

    public sealed class TextureAtlasBuildStatistics
    {
        public int DecodedSourceCount { get; internal set; }
        public int UniqueDecodedDdsCount { get; internal set; }
        public TimeSpan DdsDecodeElapsed { get; internal set; }
        public TimeSpan ComposeElapsed { get; internal set; }
        public int MipLevelsBuilt { get; internal set; }
        public int RowCopyAttempts { get; internal set; }
        public int RowCopyPlacements { get; internal set; }
        public int RowCopyFallbacks { get; internal set; }
        public long RowCopyPixels { get; internal set; }
        public long MappedCorePixels { get; internal set; }
        public long ConstantCorePixels { get; internal set; }
        public long PaddingPixels { get; internal set; }
    }

    public static class TextureAtlasBuilder
    {
        public const int DefaultPadding = 8;
        public const int DefaultMaxAtlasSize = 8192;

        public static TextureAtlasPlan CreatePlanFromDds(
            IReadOnlyList<TextureAtlasSource> sources,
            int padding = DefaultPadding,
            int maxAtlasSize = DefaultMaxAtlasSize)
        {
            var layoutSources = new List<TextureAtlasLayoutSource>(sources.Count);
            foreach (var source in sources)
            {
                var (width, height) = GetDimensions(source.DdsBytes);
                layoutSources.Add(new TextureAtlasLayoutSource(
                    source.Id,
                    width,
                    height,
                    source.MinU,
                    source.MinV,
                    source.MaxU,
                    source.MaxV));
            }

            return CreatePlan(layoutSources, padding, maxAtlasSize);
        }

        public static TextureAtlasPlan CreatePlan(
            IReadOnlyList<TextureAtlasLayoutSource> sources,
            int padding = DefaultPadding,
            int maxAtlasSize = DefaultMaxAtlasSize)
        {
            if (sources.Count == 0)
                throw new ArgumentException("At least one atlas source is required.", nameof(sources));
            if (padding < 0)
                throw new ArgumentOutOfRangeException(nameof(padding));
            if (maxAtlasSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxAtlasSize));

            var pending = new List<PendingPlacement>(sources.Count);
            foreach (var source in sources)
            {
                ValidateSource(source);

                // Keep the crop in virtual source-pixel space instead of clamping it to the
                // physical texture. UVs outside 0..1 are valid when the material sampler wraps:
                // the atlas copies the required repeated tiles and then remaps the original UVs.
                var cropX = checked((int)MathF.Floor(source.MinU * source.SourceWidth));
                var cropY = checked((int)MathF.Floor(source.MinV * source.SourceHeight));
                var cropRight = checked((int)MathF.Ceiling(source.MaxU * source.SourceWidth));
                var cropBottom = checked((int)MathF.Ceiling(source.MaxV * source.SourceHeight));
                var cropWidth = checked(cropRight - cropX);
                var cropHeight = checked(cropBottom - cropY);

                if (cropWidth <= 0)
                    cropWidth = 1;
                if (cropHeight <= 0)
                    cropHeight = 1;

                pending.Add(new PendingPlacement(
                    source.Id,
                    source.SourceWidth,
                    source.SourceHeight,
                    cropX,
                    cropY,
                    cropWidth,
                    cropHeight,
                    cropWidth + padding * 2,
                    cropHeight + padding * 2));
            }

            pending.Sort((a, b) =>
            {
                var heightCompare = b.PaddedHeight.CompareTo(a.PaddedHeight);
                return heightCompare != 0 ? heightCompare : b.PaddedWidth.CompareTo(a.PaddedWidth);
            });

            var largestWidth = pending.Max(x => x.PaddedWidth);
            var largestHeight = pending.Max(x => x.PaddedHeight);
            if (largestWidth > maxAtlasSize || largestHeight > maxAtlasSize)
            {
                throw new InvalidOperationException(
                    $"Selected UV regions do not fit inside a {maxAtlasSize}x{maxAtlasSize} texture atlas.");
            }

            var totalArea = pending.Sum(x => (long)x.PaddedWidth * x.PaddedHeight);
            var minimumWidth = NextPowerOfTwo(Math.Max(1, largestWidth));
            var minimumHeight = NextPowerOfTwo(Math.Max(1, largestHeight));
            var candidateSizes = new List<(int Width, int Height)>();

            for (var width = minimumWidth; width <= maxAtlasSize; width *= 2)
            {
                for (var height = minimumHeight; height <= maxAtlasSize; height *= 2)
                {
                    if ((long)width * height < totalArea)
                        continue;

                    candidateSizes.Add((width, height));
                }
            }

            foreach (var candidate in candidateSizes
                         .OrderBy(x => (long)x.Width * x.Height)
                         .ThenBy(x => Math.Max(x.Width, x.Height))
                         .ThenBy(x => x.Width)
                         .ThenBy(x => x.Height))
            {
                if (TryPack(
                        pending,
                        candidate.Width,
                        candidate.Height,
                        padding,
                        out var placements))
                {
                    return new TextureAtlasPlan(
                        candidate.Width,
                        candidate.Height,
                        placements);
                }
            }

            throw new InvalidOperationException($"Selected UV regions do not fit inside a {maxAtlasSize}x{maxAtlasSize} texture atlas.");
        }

        public static byte[] BuildPng(
            TextureAtlasPlan plan,
            IReadOnlyDictionary<int, byte[]> ddsSources,
            IReadOnlySet<int>? forceOpaqueAlphaSourceIds = null,
            IReadOnlySet<int>? omittedSourceIds = null,
            IReadOnlyDictionary<int, TextureAtlasConstantColor>? constantSources = null)
        {
            var atlasPixels = new byte[checked(plan.Width * plan.Height * 4)];

            foreach (var placement in plan.Placements)
            {
                if (omittedSourceIds?.Contains(placement.Id) == true)
                    continue;

                if (constantSources?.TryGetValue(placement.Id, out var constantColor) == true)
                {
                    CopyConstantRegionAndPadding(
                        atlasPixels,
                        plan.Width,
                        plan.Height,
                        placement,
                        constantColor,
                        forceOpaqueAlphaSourceIds?.Contains(placement.Id) == true);
                    continue;
                }

                if (!ddsSources.TryGetValue(placement.Id, out var ddsBytes))
                    throw new InvalidOperationException($"Missing texture data for atlas source {placement.Id}.");

                using var source = LoadBitmap(ddsBytes);
                var sourcePixels = ReadPixels(source);
                CopyWrappedRegionAndPadding(
                    atlasPixels,
                    plan.Width,
                    plan.Height,
                    sourcePixels,
                    source.Width,
                    source.Height,
                    placement,
                    forceOpaqueAlphaSourceIds?.Contains(placement.Id) == true);
            }

            using var atlas = new Bitmap(plan.Width, plan.Height, PixelFormat.Format32bppArgb);
            WritePixels(atlas, atlasPixels);

            using var stream = new MemoryStream();
            atlas.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            return stream.ToArray();
        }

        public static IReadOnlyList<byte[]> BuildMipPngs(
            TextureAtlasPlan plan,
            IReadOnlyDictionary<int, byte[]> ddsSources,
            IReadOnlySet<int>? forceOpaqueAlphaSourceIds = null,
            IReadOnlySet<int>? omittedSourceIds = null,
            CancellationToken cancellationToken = default,
            Action? heartbeat = null,
            IReadOnlyDictionary<int, TextureAtlasConstantColor>? constantSources = null,
            int? outputWidth = null,
            int? outputHeight = null)
        {
            var atlasWidth = outputWidth ?? plan.Width;
            var atlasHeight = outputHeight ?? plan.Height;
            var mipPixels = BuildMipPixels(
                plan,
                ddsSources,
                forceOpaqueAlphaSourceIds,
                omittedSourceIds,
                cancellationToken,
                heartbeat,
                constantSources,
                outputWidth,
                outputHeight);

            var result = new List<byte[]>(mipPixels.Count);
            var mipWidth = atlasWidth;
            var mipHeight = atlasHeight;
            foreach (var pixels in mipPixels)
            {
                using var bitmap = new Bitmap(mipWidth, mipHeight, PixelFormat.Format32bppArgb);
                WritePixels(bitmap, pixels);
                using var pngStream = new MemoryStream();
                bitmap.Save(pngStream, System.Drawing.Imaging.ImageFormat.Png);
                result.Add(pngStream.ToArray());

                mipWidth = Math.Max(1, mipWidth / 2);
                mipHeight = Math.Max(1, mipHeight / 2);
            }

            return result;
        }

        public static IReadOnlyList<byte[]> BuildMipPixels(
            TextureAtlasPlan plan,
            IReadOnlyDictionary<int, byte[]> ddsSources,
            IReadOnlySet<int>? forceOpaqueAlphaSourceIds = null,
            IReadOnlySet<int>? omittedSourceIds = null,
            CancellationToken cancellationToken = default,
            Action? heartbeat = null,
            IReadOnlyDictionary<int, TextureAtlasConstantColor>? constantSources = null,
            int? outputWidth = null,
            int? outputHeight = null,
            Action<int, int, int, byte[]>? mipConsumer = null,
            bool retainMipPixels = true,
            TextureAtlasBuildStatistics? statistics = null,
            IReadOnlySet<int>? clearBlueSourceIds = null)
        {
            var atlasWidth = outputWidth ?? plan.Width;
            var atlasHeight = outputHeight ?? plan.Height;
            if (atlasWidth <= 0)
                throw new ArgumentOutOfRangeException(nameof(outputWidth));
            if (atlasHeight <= 0)
                throw new ArgumentOutOfRangeException(nameof(outputHeight));
            void Pulse()
            {
                cancellationToken.ThrowIfCancellationRequested();
                heartbeat?.Invoke();
            }

            var decodedSources = new Dictionary<int, IImage>();
            var decodedByDdsBytes = new Dictionary<byte[], IImage>(ReferenceEqualityComparer.Instance);
            try
            {
                Stopwatch? decodeStopwatch =
                    statistics != null ? Stopwatch.StartNew() : null;
                foreach (var (id, ddsBytes) in ddsSources)
                {
                    Pulse();

                    if (!decodedByDdsBytes.TryGetValue(ddsBytes, out var image))
                    {
                        using var stream = new MemoryStream(ddsBytes);
                        image = Pfimage.FromStream(stream);
                        if (image.Format != PfimImageFormat.Rgba32)
                        {
                            image.Dispose();
                            throw new NotSupportedException(
                                $"Unsupported DDS pixel format for texture atlas generation: {image.Format}. Expected RGBA32.");
                        }

                        decodedByDdsBytes.Add(ddsBytes, image);
                    }

                    decodedSources[id] = image;
                }
                decodeStopwatch?.Stop();

                if (statistics != null)
                {
                    statistics.DecodedSourceCount = decodedSources.Count;
                    statistics.UniqueDecodedDdsCount = decodedByDdsBytes.Count;
                    statistics.DdsDecodeElapsed = decodeStopwatch!.Elapsed;
                }

                Stopwatch? composeStopwatch =
                    statistics != null ? Stopwatch.StartNew() : null;
                var mipPixels = new List<byte[]>();
                var mipWidth = atlasWidth;
                var mipHeight = atlasHeight;
                var mipLevel = 0;

                while (true)
                {
                    Pulse();
                    if (statistics != null)
                        statistics.MipLevelsBuilt++;

                    var atlasPixels = new byte[checked(mipWidth * mipHeight * 4)];
                    var coreOccupancy = new bool[checked(mipWidth * mipHeight)];

                    // Write core regions first so padding can never overwrite another source's
                    // real texels when placements converge at lower mip levels.
                    foreach (var placement in plan.Placements)
                    {
                        Pulse();
                        if (omittedSourceIds?.Contains(placement.Id) == true)
                            continue;
                        var constantColor = default(TextureAtlasConstantColor);
                        var isConstant =
                            constantSources != null &&
                            constantSources.TryGetValue(placement.Id, out constantColor);
                        IImage? source = null;
                        MipLevelInfo? sourceMip = null;
                        if (!isConstant)
                        {
                            if (!decodedSources.TryGetValue(placement.Id, out source))
                                throw new InvalidOperationException($"Missing texture data for atlas source {placement.Id}.");
                            sourceMip = GetMipLevelForLayoutMip(
                                source,
                                placement,
                                plan,
                                atlasWidth,
                                atlasHeight,
                                mipLevel);
                        }

                        var bounds = GetMipPlacementBounds(plan, placement, mipWidth, mipHeight);
                        var clearBlueChannel =
                            clearBlueSourceIds?.Contains(placement.Id) == true;

                        if (!isConstant)
                        {
                            if (statistics != null)
                                statistics.RowCopyAttempts++;

                            if (TryCopyCorePlacementRows(
                                    atlasPixels,
                                    coreOccupancy,
                                    source!,
                                    sourceMip!,
                                    plan,
                                    placement,
                                    bounds,
                                    mipWidth,
                                    mipHeight,
                                    forceOpaqueAlphaSourceIds?.Contains(placement.Id) == true,
                                    clearBlueChannel,
                                    requireUnoccupiedCheck: mipLevel != 0))
                            {
                                if (statistics != null)
                                {
                                    statistics.RowCopyPlacements++;
                                    statistics.RowCopyPixels +=
                                        (long)(bounds.Right - bounds.Left) *
                                        (bounds.Bottom - bounds.Top);
                                }

                                continue;
                            }

                            if (statistics != null)
                                statistics.RowCopyFallbacks++;
                        }

                        var forceOpaqueAlpha =
                            forceOpaqueAlphaSourceIds?.Contains(placement.Id) == true;
                        if (!isConstant)
                        {
                            var mappedPixels = CopyMappedCorePlacement(
                                atlasPixels,
                                coreOccupancy,
                                source!,
                                sourceMip!,
                                plan,
                                placement,
                                bounds,
                                mipWidth,
                                mipHeight,
                                forceOpaqueAlpha,
                                clearBlueChannel,
                                collectStatistics: statistics != null);
                            if (statistics != null)
                                statistics.MappedCorePixels += mappedPixels;
                            continue;
                        }

                        long constantCoreSkippedPixels = 0;
                        var collectStatistics = statistics != null;
                        for (var y = bounds.Top; y < bounds.Bottom; y++)
                        {
                            for (var x = bounds.Left; x < bounds.Right; x++)
                            {
                                var index = y * mipWidth + x;
                                if (coreOccupancy[index])
                                {
                                    if (collectStatistics)
                                        constantCoreSkippedPixels++;
                                    continue;
                                }

                                WriteConstantPixel(
                                    atlasPixels,
                                    mipWidth,
                                    x,
                                    y,
                                    constantColor,
                                    forceOpaqueAlpha,
                                    clearBlueChannel);
                                coreOccupancy[index] = true;
                            }
                        }

                        if (statistics != null)
                        {
                            statistics.ConstantCorePixels +=
                                (long)(bounds.Right - bounds.Left) *
                                (bounds.Bottom - bounds.Top) -
                                constantCoreSkippedPixels;
                        }
                    }

                    // Rebuild an edge extrusion independently at every mip level. This avoids
                    // the classic atlas problem where a small base-level gutter disappears as
                    // the whole atlas is downsampled and neighboring/transparent regions bleed
                    // into the material.
                    foreach (var placement in plan.Placements)
                    {
                        Pulse();
                        if (omittedSourceIds?.Contains(placement.Id) == true)
                            continue;
                        var constantColor = default(TextureAtlasConstantColor);
                        var isConstant =
                            constantSources != null &&
                            constantSources.TryGetValue(placement.Id, out constantColor);
                        IImage? source = null;
                        MipLevelInfo? sourceMip = null;
                        if (!isConstant)
                        {
                            if (!decodedSources.TryGetValue(placement.Id, out source))
                                throw new InvalidOperationException($"Missing texture data for atlas source {placement.Id}.");
                            sourceMip = GetMipLevelForLayoutMip(
                                source,
                                placement,
                                plan,
                                atlasWidth,
                                atlasHeight,
                                mipLevel);
                        }

                        var bounds = GetMipPlacementBounds(plan, placement, mipWidth, mipHeight);
                        var paddingX = Math.Max(1, (int)Math.Ceiling((double)placement.Padding * mipWidth / plan.Width));
                        var paddingY = Math.Max(1, (int)Math.Ceiling((double)placement.Padding * mipHeight / plan.Height));

                        var left = Math.Max(0, bounds.Left - paddingX);
                        var top = Math.Max(0, bounds.Top - paddingY);
                        var right = Math.Min(mipWidth, bounds.Right + paddingX);
                        var bottom = Math.Min(mipHeight, bounds.Bottom + paddingY);

                        var forceOpaqueAlpha =
                            forceOpaqueAlphaSourceIds?.Contains(placement.Id) == true;
                        var clearBlueChannel =
                            clearBlueSourceIds?.Contains(placement.Id) == true;

                        // Only visit the actual gutter bands. The old path scanned the full
                        // padded rectangle, including every core texel, merely to discover that
                        // coreOccupancy was already true. On large atlases that effectively
                        // traversed most of the atlas twice.
                        long paddingPixels = 0;
                        paddingPixels += CopyPaddingRectangle(
                            atlasPixels,
                            coreOccupancy,
                            source,
                            sourceMip,
                            plan,
                            placement,
                            constantColor,
                            isConstant,
                            mipWidth,
                            mipHeight,
                            left,
                            top,
                            right,
                            bounds.Top,
                            forceOpaqueAlpha,
                            clearBlueChannel,
                            collectStatistics: statistics != null);

                        paddingPixels += CopyPaddingRectangle(
                            atlasPixels,
                            coreOccupancy,
                            source,
                            sourceMip,
                            plan,
                            placement,
                            constantColor,
                            isConstant,
                            mipWidth,
                            mipHeight,
                            left,
                            bounds.Bottom,
                            right,
                            bottom,
                            forceOpaqueAlpha,
                            clearBlueChannel,
                            collectStatistics: statistics != null);

                        paddingPixels += CopyPaddingRectangle(
                            atlasPixels,
                            coreOccupancy,
                            source,
                            sourceMip,
                            plan,
                            placement,
                            constantColor,
                            isConstant,
                            mipWidth,
                            mipHeight,
                            left,
                            bounds.Top,
                            bounds.Left,
                            bounds.Bottom,
                            forceOpaqueAlpha,
                            clearBlueChannel,
                            collectStatistics: statistics != null);

                        paddingPixels += CopyPaddingRectangle(
                            atlasPixels,
                            coreOccupancy,
                            source,
                            sourceMip,
                            plan,
                            placement,
                            constantColor,
                            isConstant,
                            mipWidth,
                            mipHeight,
                            bounds.Right,
                            bounds.Top,
                            right,
                            bounds.Bottom,
                            forceOpaqueAlpha,
                            clearBlueChannel,
                            collectStatistics: statistics != null);
                        if (statistics != null)
                            statistics.PaddingPixels += paddingPixels;
                    }

                    mipConsumer?.Invoke(mipLevel, mipWidth, mipHeight, atlasPixels);
                    if (retainMipPixels)
                        mipPixels.Add(atlasPixels);

                    if (mipWidth == 1 && mipHeight == 1)
                        break;

                    mipWidth = Math.Max(1, mipWidth / 2);
                    mipHeight = Math.Max(1, mipHeight / 2);
                    mipLevel++;
                }

                composeStopwatch?.Stop();
                if (statistics != null)
                    statistics.ComposeElapsed = composeStopwatch!.Elapsed;

                return mipPixels;
            }
            finally
            {
                foreach (var source in decodedByDdsBytes.Values)
                    source.Dispose();
            }
        }

        public static TextureAtlasUvIslandNormalization CalculateDisconnectedUvIslandNormalization(
            IReadOnlyList<(float U, float V)> uvs,
            IReadOnlyList<ushort> indices)
        {
            if (uvs.Count == 0)
                throw new ArgumentException("At least one UV vertex is required.", nameof(uvs));
            if (indices.Count == 0 || indices.Count % 3 != 0)
                throw new ArgumentException("Triangle indices are required for UV-island normalization.", nameof(indices));

            var parent = Enumerable.Range(0, uvs.Count).ToArray();
            var rank = new byte[uvs.Count];
            var used = new bool[uvs.Count];

            int Find(int vertex)
            {
                while (parent[vertex] != vertex)
                {
                    parent[vertex] = parent[parent[vertex]];
                    vertex = parent[vertex];
                }
                return vertex;
            }

            void Union(int left, int right)
            {
                var leftRoot = Find(left);
                var rightRoot = Find(right);
                if (leftRoot == rightRoot)
                    return;
                if (rank[leftRoot] < rank[rightRoot])
                {
                    parent[leftRoot] = rightRoot;
                    return;
                }
                if (rank[leftRoot] > rank[rightRoot])
                {
                    parent[rightRoot] = leftRoot;
                    return;
                }
                parent[rightRoot] = leftRoot;
                rank[leftRoot]++;
            }

            for (var index = 0; index < indices.Count; index += 3)
            {
                var a = indices[index];
                var b = indices[index + 1];
                var c = indices[index + 2];
                if (a >= uvs.Count || b >= uvs.Count || c >= uvs.Count)
                    throw new ArgumentException("Triangle index references a missing UV vertex.", nameof(indices));

                used[a] = true;
                used[b] = true;
                used[c] = true;
                Union(a, b);
                Union(b, c);
            }

            var verticesByRoot = new Dictionary<int, List<int>>();
            for (var vertex = 0; vertex < uvs.Count; vertex++)
            {
                if (!used[vertex])
                    continue;

                var uv = uvs[vertex];
                if (!float.IsFinite(uv.U) || !float.IsFinite(uv.V))
                    throw new ArgumentException("UV coordinates must be finite.", nameof(uvs));

                var root = Find(vertex);
                if (!verticesByRoot.TryGetValue(root, out var vertices))
                {
                    vertices = [];
                    verticesByRoot[root] = vertices;
                }
                vertices.Add(vertex);
            }

            if (verticesByRoot.Count == 0)
                throw new ArgumentException("Triangle indices do not reference any UV vertices.", nameof(indices));

            var components = verticesByRoot.Values
                .OrderBy(vertices => vertices.Min())
                .Select((vertices, islandId) =>
                {
                    var minU = vertices.Min(vertex => uvs[vertex].U);
                    var minV = vertices.Min(vertex => uvs[vertex].V);
                    var maxU = vertices.Max(vertex => uvs[vertex].U);
                    var maxV = vertices.Max(vertex => uvs[vertex].V);
                    return new UvIslandComponent(islandId, vertices.ToArray(), minU, minV, maxU, maxV);
                })
                .ToList();

            var componentMinU = components.Select(x => x.MinU).ToArray();
            var componentMinV = components.Select(x => x.MinV).ToArray();
            var componentMaxU = components.Select(x => x.MaxU).ToArray();
            var componentMaxV = components.Select(x => x.MaxV).ToArray();
            var islandIdByVertex = BuildIslandIdByVertex(components, uvs.Count);

            var (uOffsetsByIsland, cutU) = CalculateBestIslandTileOffsets(
                components.Select(x => (x.MinU, x.MaxU)).ToArray());
            var (vOffsetsByIsland, cutV) = CalculateBestIslandTileOffsets(
                components.Select(x => (x.MinV, x.MaxV)).ToArray());

            return BuildUvIslandNormalization(
                islandIdByVertex,
                componentMinU,
                componentMinV,
                componentMaxU,
                componentMaxV,
                uOffsetsByIsland,
                vOffsetsByIsland,
                cutU,
                cutV);
        }

        public static TextureAtlasUvIslandNormalization RecalculateDisconnectedUvIslandNormalization(
            TextureAtlasUvIslandNormalization analysis,
            double cutU,
            double cutV)
        {
            var uIntervals = analysis.ComponentMinU
                .Select((min, index) => (Min: min, Max: analysis.ComponentMaxU[index]))
                .ToArray();
            var vIntervals = analysis.ComponentMinV
                .Select((min, index) => (Min: min, Max: analysis.ComponentMaxV[index]))
                .ToArray();
            var uOffsetsByIsland = CalculateIslandTileOffsetsForCut(uIntervals, cutU);
            var vOffsetsByIsland = CalculateIslandTileOffsetsForCut(vIntervals, cutV);

            return BuildUvIslandNormalization(
                analysis.IslandIdByVertex,
                analysis.ComponentMinU,
                analysis.ComponentMinV,
                analysis.ComponentMaxU,
                analysis.ComponentMaxV,
                uOffsetsByIsland,
                vOffsetsByIsland,
                cutU,
                cutV);
        }

        public static (float Min, float Max) CalculateDisconnectedUvIslandAxisBoundsForCut(
            TextureAtlasUvIslandNormalization analysis,
            double cut,
            bool useU)
        {
            var mins = useU ? analysis.ComponentMinU : analysis.ComponentMinV;
            var maxs = useU ? analysis.ComponentMaxU : analysis.ComponentMaxV;
            var intervals = mins
                .Select((min, index) => (Min: min, Max: maxs[index]))
                .ToArray();
            var offsets = CalculateIslandTileOffsetsForCut(intervals, cut);

            var minBound = float.PositiveInfinity;
            var maxBound = float.NegativeInfinity;
            for (var index = 0; index < intervals.Length; index++)
            {
                minBound = Math.Min(minBound, intervals[index].Min + offsets[index]);
                maxBound = Math.Max(maxBound, intervals[index].Max + offsets[index]);
            }

            return (minBound, maxBound);
        }

        private static int[] BuildIslandIdByVertex(
            IReadOnlyList<UvIslandComponent> components,
            int vertexCount)
        {
            var islandIdByVertex = Enumerable.Repeat(-1, vertexCount).ToArray();
            foreach (var component in components)
            {
                foreach (var vertex in component.Vertices)
                    islandIdByVertex[vertex] = component.Id;
            }
            return islandIdByVertex;
        }

        private static TextureAtlasUvIslandNormalization BuildUvIslandNormalization(
            int[] islandIdByVertex,
            float[] componentMinU,
            float[] componentMinV,
            float[] componentMaxU,
            float[] componentMaxV,
            int[] uOffsetsByIsland,
            int[] vOffsetsByIsland,
            double cutU,
            double cutV)
        {
            var tileOffsetUByVertex = new int[islandIdByVertex.Length];
            var tileOffsetVByVertex = new int[islandIdByVertex.Length];
            for (var vertex = 0; vertex < islandIdByVertex.Length; vertex++)
            {
                var islandId = islandIdByVertex[vertex];
                if (islandId < 0)
                    continue;

                tileOffsetUByVertex[vertex] = uOffsetsByIsland[islandId];
                tileOffsetVByVertex[vertex] = vOffsetsByIsland[islandId];
            }

            var originalMinU = componentMinU.Min();
            var originalMinV = componentMinV.Min();
            var originalMaxU = componentMaxU.Max();
            var originalMaxV = componentMaxV.Max();
            var normalizedMinU = componentMinU
                .Select((value, index) => value + uOffsetsByIsland[index])
                .Min();
            var normalizedMinV = componentMinV
                .Select((value, index) => value + vOffsetsByIsland[index])
                .Min();
            var normalizedMaxU = componentMaxU
                .Select((value, index) => value + uOffsetsByIsland[index])
                .Max();
            var normalizedMaxV = componentMaxV
                .Select((value, index) => value + vOffsetsByIsland[index])
                .Max();

            return new TextureAtlasUvIslandNormalization(
                componentMinU.Length,
                islandIdByVertex,
                tileOffsetUByVertex,
                tileOffsetVByVertex,
                originalMinU,
                originalMinV,
                originalMaxU,
                originalMaxV,
                normalizedMinU,
                normalizedMinV,
                normalizedMaxU,
                normalizedMaxV,
                cutU,
                cutV,
                componentMinU,
                componentMinV,
                componentMaxU,
                componentMaxV);
        }

        private static (int[] Offsets, double Cut) CalculateBestIslandTileOffsets(
            IReadOnlyList<(float Min, float Max)> intervals)
        {
            if (intervals.Count == 0)
                return ([], 0);

            var fractionalStarts = new double[intervals.Count];
            for (var index = 0; index < intervals.Count; index++)
            {
                var floor = Math.Floor(intervals[index].Min);
                fractionalStarts[index] = intervals[index].Min - floor;
            }

            var candidateCuts = fractionalStarts
                .Append(0)
                .Distinct()
                .OrderBy(x => x)
                .ToArray();

            int[]? bestOffsets = null;
            var bestCut = 0.0;
            double bestSpan = double.PositiveInfinity;
            var bestShiftedCount = int.MaxValue;
            long bestAbsoluteShift = long.MaxValue;
            const double epsilon = 1e-7;

            foreach (var cut in candidateCuts)
            {
                var offsets = CalculateIslandTileOffsetsForCut(intervals, cut);
                var min = double.PositiveInfinity;
                var max = double.NegativeInfinity;
                var shiftedCount = 0;
                long absoluteShift = 0;

                for (var index = 0; index < intervals.Count; index++)
                {
                    min = Math.Min(min, intervals[index].Min + offsets[index]);
                    max = Math.Max(max, intervals[index].Max + offsets[index]);
                    if (offsets[index] != 0)
                        shiftedCount++;
                    absoluteShift = checked(absoluteShift + Math.Abs((long)offsets[index]));
                }

                var span = max - min;
                if (span < bestSpan - epsilon ||
                    (Math.Abs(span - bestSpan) <= epsilon &&
                     (shiftedCount < bestShiftedCount ||
                      (shiftedCount == bestShiftedCount &&
                       absoluteShift < bestAbsoluteShift))))
                {
                    bestSpan = span;
                    bestShiftedCount = shiftedCount;
                    bestAbsoluteShift = absoluteShift;
                    bestOffsets = offsets;
                    bestCut = cut;
                }
            }

            return (bestOffsets ?? new int[intervals.Count], bestCut);
        }

        private static int[] CalculateIslandTileOffsetsForCut(
            IReadOnlyList<(float Min, float Max)> intervals,
            double cut)
        {
            if (intervals.Count == 0)
                return [];

            var offsets = new int[intervals.Count];
            const double epsilon = 1e-7;
            for (var index = 0; index < intervals.Count; index++)
            {
                var floor = Math.Floor(intervals[index].Min);
                var fractionalStart = intervals[index].Min - floor;
                offsets[index] = checked(
                    -(int)floor +
                    (fractionalStart + epsilon < cut ? 1 : 0));
            }

            var commonOffset = offsets
                .GroupBy(x => x)
                .OrderByDescending(x => x.Count())
                .ThenBy(x => Math.Abs((long)x.Key))
                .ThenBy(x => x.Key)
                .First()
                .Key;
            for (var index = 0; index < offsets.Length; index++)
                offsets[index] = checked(offsets[index] - commonOffset);

            return offsets;
        }

        public static int CalculateMipLevelCount(int width, int height)
        {
            if (width <= 0)
                throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0)
                throw new ArgumentOutOfRangeException(nameof(height));

            var count = 1;
            while (width > 1 || height > 1)
            {
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
                count++;
            }

            return count;
        }

        public static (int Width, int Height) CalculateOutputDimensions(
            TextureAtlasPlan plan,
            IReadOnlyDictionary<int, (int Width, int Height)> sourceDimensions,
            int maxAtlasSize = DefaultMaxAtlasSize,
            double resolutionScale = 1.0)
        {
            if (maxAtlasSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxAtlasSize));
            if (!double.IsFinite(resolutionScale) ||
                resolutionScale <= 0 ||
                resolutionScale > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(resolutionScale));
            }

            if (plan.ExactCanvas)
            {
                double exactScaleX = 0;
                double exactScaleY = 0;
                foreach (var placement in plan.Placements)
                {
                    if (!sourceDimensions.TryGetValue(placement.Id, out var dimensions))
                        continue;
                    if (dimensions.Width <= 0 || dimensions.Height <= 0)
                        throw new ArgumentOutOfRangeException(nameof(sourceDimensions));
                    exactScaleX = Math.Max(exactScaleX, (double)dimensions.Width / placement.SourceWidth);
                    exactScaleY = Math.Max(exactScaleY, (double)dimensions.Height / placement.SourceHeight);
                }

                if (exactScaleX <= 0 || exactScaleY <= 0)
                    exactScaleX = exactScaleY = 1;
                var exactWidth = checked((int)Math.Ceiling(plan.Width * exactScaleX * resolutionScale - 1e-6));
                var exactHeight = checked((int)Math.Ceiling(plan.Height * exactScaleY * resolutionScale - 1e-6));
                if (exactWidth < 4 || exactHeight < 4 || exactWidth % 4 != 0 || exactHeight % 4 != 0 ||
                    Math.Abs(plan.Width * exactScaleX * resolutionScale - exactWidth) > 1e-3 ||
                    Math.Abs(plan.Height * exactScaleY * resolutionScale - exactHeight) > 1e-3)
                {
                    throw new InvalidOperationException(
                        $"Chart atlas canvas {plan.Width}x{plan.Height} does not scale to whole BC blocks.");
                }

                if (exactWidth > maxAtlasSize || exactHeight > maxAtlasSize)
                {
                    throw new InvalidOperationException(
                        $"Channel atlas requires {exactWidth}x{exactHeight}, exceeding the {maxAtlasSize}x{maxAtlasSize} atlas limit.");
                }

                return (exactWidth, exactHeight);
            }

            if (sourceDimensions.Count == 0)
            {
                var scaledWidth = NextPowerOfTwo(Math.Max(
                    1,
                    checked((int)Math.Ceiling(plan.Width * resolutionScale))));
                var scaledHeight = NextPowerOfTwo(Math.Max(
                    1,
                    checked((int)Math.Ceiling(plan.Height * resolutionScale))));
                if (scaledWidth > maxAtlasSize || scaledHeight > maxAtlasSize)
                {
                    throw new InvalidOperationException(
                        $"Channel atlas requires {scaledWidth}x{scaledHeight}, exceeding the {maxAtlasSize}x{maxAtlasSize} atlas limit.");
                }

                return (scaledWidth, scaledHeight);
            }

            double requiredScaleX = 0;
            double requiredScaleY = 0;

            foreach (var placement in plan.Placements)
            {
                if (!sourceDimensions.TryGetValue(placement.Id, out var dimensions))
                    continue;
                if (dimensions.Width <= 0 || dimensions.Height <= 0)
                    throw new ArgumentOutOfRangeException(nameof(sourceDimensions));

                requiredScaleX = Math.Max(
                    requiredScaleX,
                    (double)dimensions.Width / placement.SourceWidth);
                requiredScaleY = Math.Max(
                    requiredScaleY,
                    (double)dimensions.Height / placement.SourceHeight);
            }

            if (requiredScaleX <= 0 || requiredScaleY <= 0)
            {
                requiredScaleX = 1;
                requiredScaleY = 1;
            }

            var width = NextPowerOfTwo(Math.Max(
                1,
                checked((int)Math.Ceiling(plan.Width * requiredScaleX * resolutionScale))));
            var height = NextPowerOfTwo(Math.Max(
                1,
                checked((int)Math.Ceiling(plan.Height * requiredScaleY * resolutionScale))));

            if (width > maxAtlasSize || height > maxAtlasSize)
            {
                throw new InvalidOperationException(
                    $"Channel atlas requires {width}x{height}, exceeding the {maxAtlasSize}x{maxAtlasSize} atlas limit.");
            }

            return (width, height);
        }

        private static MipLevelInfo GetMipLevelForLayoutMip(
            IImage source,
            TextureAtlasPlacement placement,
            TextureAtlasPlan plan,
            int atlasWidth,
            int atlasHeight,
            int atlasMipLevel)
        {
            // The shared UV plan is expressed in layout pixels, while a physical atlas channel
            // may allocate either more or fewer texels for a placement. Pick the authored mip
            // whose native density most closely matches the physical destination rectangle.
            //
            // Upscaling delays authored mips (the existing behavior). Downscaling advances into
            // authored mips even for atlas mip 0, avoiding point-sampling a 4K source directly
            // into a much smaller texel-density-normalized atlas rectangle.
            var destinationWidth = placement.SourceWidth * (double)atlasWidth / plan.Width;
            var destinationHeight = placement.SourceHeight * (double)atlasHeight / plan.Height;
            var scaleX = destinationWidth / source.Width;
            var scaleY = destinationHeight / source.Height;
            var layoutScale = Math.Max(
                double.Epsilon,
                Math.Max(scaleX, scaleY));

            int sourceMipLevel;
            if (layoutScale >= 1.0)
            {
                var delayedMipLevels = (int)Math.Ceiling(Math.Log2(layoutScale));
                sourceMipLevel = Math.Max(0, atlasMipLevel - delayedMipLevels);
            }
            else
            {
                var advancedMipLevels = (int)Math.Floor(Math.Log2(1.0 / layoutScale));
                sourceMipLevel = Math.Max(0, atlasMipLevel + advancedMipLevels);
            }

            return GetMipLevel(source, sourceMipLevel);
        }

        private static MipLevelInfo GetMipLevel(IImage source, int requestedLevel)
        {
            if (requestedLevel <= 0 || source.MipMaps.Length == 0)
                return new MipLevelInfo(source.Width, source.Height, source.Stride, 0);

            var mipIndex = Math.Min(requestedLevel - 1, source.MipMaps.Length - 1);
            var mip = source.MipMaps[mipIndex];
            return new MipLevelInfo(mip.Width, mip.Height, mip.Stride, mip.DataOffset);
        }

        private static MipPlacementBounds GetMipPlacementBounds(
            TextureAtlasPlan plan,
            TextureAtlasPlacement placement,
            int mipWidth,
            int mipHeight)
        {
            var left = Math.Clamp(
                (int)Math.Floor((double)placement.DestinationX * mipWidth / plan.Width),
                0,
                mipWidth - 1);
            var top = Math.Clamp(
                (int)Math.Floor((double)placement.DestinationY * mipHeight / plan.Height),
                0,
                mipHeight - 1);
            var right = Math.Clamp(
                (int)Math.Ceiling((double)(placement.DestinationX + placement.CropWidth) * mipWidth / plan.Width),
                left + 1,
                mipWidth);
            var bottom = Math.Clamp(
                (int)Math.Ceiling((double)(placement.DestinationY + placement.CropHeight) * mipHeight / plan.Height),
                top + 1,
                mipHeight);

            return new MipPlacementBounds(left, top, right, bottom);
        }

        private static bool TryCopyCorePlacementRows(
            byte[] atlasPixels,
            bool[] coreOccupancy,
            IImage source,
            MipLevelInfo sourceMip,
            TextureAtlasPlan plan,
            TextureAtlasPlacement placement,
            MipPlacementBounds bounds,
            int mipWidth,
            int mipHeight,
            bool forceOpaqueAlpha,
            bool clearBlueChannel,
            bool requireUnoccupiedCheck)
        {
            if (forceOpaqueAlpha ||
                placement.CropX < 0 ||
                placement.CropY < 0 ||
                placement.CropX + placement.CropWidth > placement.SourceWidth ||
                placement.CropY + placement.CropHeight > placement.SourceHeight)
            {
                return false;
            }

            // If source and destination advance at exactly one source texel per atlas texel,
            // any mip can be copied a row at a time instead of doing floating-point UV mapping,
            // floor and modulo operations for every individual pixel. Lower mips first verify
            // that rounding has not caused this core rectangle to overlap an earlier placement.
            if ((long)sourceMip.Width * plan.Width != (long)placement.SourceWidth * mipWidth ||
                (long)sourceMip.Height * plan.Height != (long)placement.SourceHeight * mipHeight)
            {
                return false;
            }

            var copyWidth = bounds.Right - bounds.Left;
            var copyHeight = bounds.Bottom - bounds.Top;
            if (copyWidth <= 0 || copyHeight <= 0)
                return false;

            var atlasBaseX = (bounds.Left + 0.5) * plan.Width / mipWidth;
            var atlasBaseY = (bounds.Top + 0.5) * plan.Height / mipHeight;
            var sourceBaseX = placement.CropX + (atlasBaseX - placement.DestinationX);
            var sourceBaseY = placement.CropY + (atlasBaseY - placement.DestinationY);
            var sourceStartX = (int)Math.Floor(sourceBaseX * sourceMip.Width / placement.SourceWidth);
            var sourceStartY = (int)Math.Floor(sourceBaseY * sourceMip.Height / placement.SourceHeight);

            if (sourceStartX < 0 ||
                sourceStartY < 0 ||
                sourceStartX + copyWidth > sourceMip.Width ||
                sourceStartY + copyHeight > sourceMip.Height)
            {
                return false;
            }

            if (requireUnoccupiedCheck)
            {
                for (var row = 0; row < copyHeight; row++)
                {
                    var destinationPixelOffset =
                        checked((bounds.Top + row) * mipWidth + bounds.Left);
                    if (Array.IndexOf(
                            coreOccupancy,
                            true,
                            destinationPixelOffset,
                            copyWidth) >= 0)
                    {
                        return false;
                    }
                }
            }

            for (var row = 0; row < copyHeight; row++)
            {
                var sourceOffset = checked(
                    sourceMip.DataOffset +
                    (sourceStartY + row) * sourceMip.Stride +
                    sourceStartX * 4);
                var destinationPixelOffset = checked((bounds.Top + row) * mipWidth + bounds.Left);
                var destinationOffset = checked(destinationPixelOffset * 4);

                if (!clearBlueChannel)
                {
                    Buffer.BlockCopy(
                        source.Data,
                        sourceOffset,
                        atlasPixels,
                        destinationOffset,
                        checked(copyWidth * 4));
                }
                else
                {
                    for (var column = 0; column < copyWidth; column++)
                    {
                        var sourcePixelOffset = sourceOffset + column * 4;
                        var destinationByteOffset = destinationOffset + column * 4;
                        atlasPixels[destinationByteOffset] = 0;
                        atlasPixels[destinationByteOffset + 1] = source.Data[sourcePixelOffset + 1];
                        atlasPixels[destinationByteOffset + 2] = source.Data[sourcePixelOffset + 2];
                        atlasPixels[destinationByteOffset + 3] = source.Data[sourcePixelOffset + 3];
                    }
                }

                Array.Fill(coreOccupancy, true, destinationPixelOffset, copyWidth);
            }

            return true;
        }

        private static long CopyMappedCorePlacement(
            byte[] atlasPixels,
            bool[] coreOccupancy,
            IImage source,
            MipLevelInfo sourceMip,
            TextureAtlasPlan plan,
            TextureAtlasPlacement placement,
            MipPlacementBounds bounds,
            int mipWidth,
            int mipHeight,
            bool forceOpaqueAlpha,
            bool clearBlueChannel,
            bool collectStatistics)
        {
            var width = bounds.Right - bounds.Left;
            if (width <= 0 || bounds.Bottom <= bounds.Top)
                return 0;

            long skippedPixels = 0;

            // X mapping is identical for every destination row. Precompute it once instead of
            // repeating floating-point transform/floor/modulo work for every pixel.
            var sourceXOffsets = new int[width];
            for (var localX = 0; localX < width; localX++)
            {
                var atlasX = bounds.Left + localX;
                var atlasBaseX = (atlasX + 0.5) * plan.Width / mipWidth;
                var sourceBaseX =
                    placement.CropX + (atlasBaseX - placement.DestinationX);
                var sourceX = PositiveModulo(
                    (int)Math.Floor(
                        sourceBaseX * sourceMip.Width / placement.SourceWidth),
                    sourceMip.Width);
                sourceXOffsets[localX] = sourceX * 4;
            }

            for (var y = bounds.Top; y < bounds.Bottom; y++)
            {
                var atlasBaseY = (y + 0.5) * plan.Height / mipHeight;
                var sourceBaseY =
                    placement.CropY + (atlasBaseY - placement.DestinationY);
                var sourceY = PositiveModulo(
                    (int)Math.Floor(
                        sourceBaseY * sourceMip.Height / placement.SourceHeight),
                    sourceMip.Height);
                var sourceRowOffset =
                    sourceMip.DataOffset + sourceY * sourceMip.Stride;
                var destinationPixelOffset = y * mipWidth + bounds.Left;
                var destinationOffset = destinationPixelOffset * 4;

                for (var localX = 0; localX < width; localX++)
                {
                    var occupancyIndex = destinationPixelOffset + localX;
                    if (coreOccupancy[occupancyIndex])
                    {
                        if (collectStatistics)
                            skippedPixels++;
                        continue;
                    }

                    var sourceOffset = sourceRowOffset + sourceXOffsets[localX];
                    var pixelOffset = destinationOffset + localX * 4;
                    atlasPixels[pixelOffset] = clearBlueChannel
                        ? (byte)0
                        : source.Data[sourceOffset];
                    atlasPixels[pixelOffset + 1] = source.Data[sourceOffset + 1];
                    atlasPixels[pixelOffset + 2] = source.Data[sourceOffset + 2];
                    atlasPixels[pixelOffset + 3] = forceOpaqueAlpha
                        ? byte.MaxValue
                        : source.Data[sourceOffset + 3];
                    coreOccupancy[occupancyIndex] = true;
                }
            }

            return collectStatistics
                ? (long)width * (bounds.Bottom - bounds.Top) - skippedPixels
                : 0;
        }

        private static long CopyPaddingRectangle(
            byte[] atlasPixels,
            bool[] coreOccupancy,
            IImage? source,
            MipLevelInfo? sourceMip,
            TextureAtlasPlan plan,
            TextureAtlasPlacement placement,
            TextureAtlasConstantColor constantColor,
            bool isConstant,
            int mipWidth,
            int mipHeight,
            int left,
            int top,
            int right,
            int bottom,
            bool forceOpaqueAlpha,
            bool clearBlueChannel,
            bool collectStatistics)
        {
            if (left >= right || top >= bottom)
                return 0;

            long skippedPixels = 0;
            var totalPixels = (long)(right - left) * (bottom - top);

            if (isConstant)
            {
                for (var y = top; y < bottom; y++)
                {
                    var occupancyIndex = y * mipWidth + left;
                    for (var x = left; x < right; x++, occupancyIndex++)
                    {
                        if (coreOccupancy[occupancyIndex])
                        {
                            if (collectStatistics)
                                skippedPixels++;
                            continue;
                        }

                        WriteConstantPixel(
                            atlasPixels,
                            mipWidth,
                            x,
                            y,
                            constantColor,
                            forceOpaqueAlpha,
                            clearBlueChannel);
                    }
                }

                return collectStatistics ? totalPixels - skippedPixels : 0;
            }

            if (source == null || sourceMip == null)
                throw new InvalidOperationException(
                    $"Missing decoded source for atlas placement {placement.Id}.");

            var width = right - left;
            var sourceXOffsets = new int[width];
            for (var localX = 0; localX < width; localX++)
            {
                var atlasX = left + localX;
                var atlasBaseX = (atlasX + 0.5) * plan.Width / mipWidth;
                atlasBaseX = Math.Clamp(
                    atlasBaseX,
                    placement.DestinationX + 0.5,
                    placement.DestinationX + placement.CropWidth - 0.5);
                var sourceBaseX =
                    placement.CropX + (atlasBaseX - placement.DestinationX);
                var sourceX = PositiveModulo(
                    (int)Math.Floor(
                        sourceBaseX * sourceMip.Width / placement.SourceWidth),
                    sourceMip.Width);
                sourceXOffsets[localX] = sourceX * 4;
            }

            for (var y = top; y < bottom; y++)
            {
                var atlasBaseY = (y + 0.5) * plan.Height / mipHeight;
                atlasBaseY = Math.Clamp(
                    atlasBaseY,
                    placement.DestinationY + 0.5,
                    placement.DestinationY + placement.CropHeight - 0.5);
                var sourceBaseY =
                    placement.CropY + (atlasBaseY - placement.DestinationY);
                var sourceY = PositiveModulo(
                    (int)Math.Floor(
                        sourceBaseY * sourceMip.Height / placement.SourceHeight),
                    sourceMip.Height);
                var sourceRowOffset =
                    sourceMip.DataOffset + sourceY * sourceMip.Stride;
                var destinationPixelOffset = y * mipWidth + left;
                var destinationOffset = destinationPixelOffset * 4;

                for (var localX = 0; localX < width; localX++)
                {
                    var occupancyIndex = destinationPixelOffset + localX;
                    if (coreOccupancy[occupancyIndex])
                    {
                        if (collectStatistics)
                            skippedPixels++;
                        continue;
                    }

                    var sourceOffset = sourceRowOffset + sourceXOffsets[localX];
                    var pixelOffset = destinationOffset + localX * 4;
                    atlasPixels[pixelOffset] = clearBlueChannel
                        ? (byte)0
                        : source.Data[sourceOffset];
                    atlasPixels[pixelOffset + 1] = source.Data[sourceOffset + 1];
                    atlasPixels[pixelOffset + 2] = source.Data[sourceOffset + 2];
                    atlasPixels[pixelOffset + 3] = forceOpaqueAlpha
                        ? byte.MaxValue
                        : source.Data[sourceOffset + 3];
                }
            }

            return collectStatistics ? totalPixels - skippedPixels : 0;
        }

        public static (int Width, int Height) GetDimensions(byte[] ddsBytes)
        {
            // DDS dimensions live in the fixed header. Reading them directly avoids decoding
            // the full BC texture merely to discover width/height during pack planning.
            if (ddsBytes.Length < 20 ||
                BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.AsSpan(0, 4)) != 0x20534444)
            {
                throw new InvalidDataException("Texture is not a valid DDS file.");
            }

            var height = BinaryPrimitives.ReadInt32LittleEndian(ddsBytes.AsSpan(12, 4));
            var width = BinaryPrimitives.ReadInt32LittleEndian(ddsBytes.AsSpan(16, 4));
            if (width <= 0 || height <= 0)
                throw new InvalidDataException($"DDS has invalid dimensions {width}x{height}.");

            return (width, height);
        }

        public static string ComputeWrappedRegionContentHash(
            byte[] ddsBytes,
            int layoutSourceWidth,
            int layoutSourceHeight,
            int cropX,
            int cropY,
            int cropWidth,
            int cropHeight)
        {
            if (layoutSourceWidth <= 0)
                throw new ArgumentOutOfRangeException(nameof(layoutSourceWidth));
            if (layoutSourceHeight <= 0)
                throw new ArgumentOutOfRangeException(nameof(layoutSourceHeight));
            if (cropWidth <= 0)
                throw new ArgumentOutOfRangeException(nameof(cropWidth));
            if (cropHeight <= 0)
                throw new ArgumentOutOfRangeException(nameof(cropHeight));

            using var stream = new MemoryStream(ddsBytes);
            using var image = Pfimage.FromStream(stream);
            if (image.Format != PfimImageFormat.Rgba32)
            {
                throw new NotSupportedException(
                    $"Unsupported DDS pixel format for texture atlas hashing: {image.Format}. Expected RGBA32.");
            }

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> metadata = stackalloc byte[20];

            BinaryPrimitives.WriteInt32LittleEndian(metadata[..4], layoutSourceWidth);
            BinaryPrimitives.WriteInt32LittleEndian(metadata.Slice(4, 4), layoutSourceHeight);
            BinaryPrimitives.WriteInt32LittleEndian(metadata.Slice(8, 4), cropWidth);
            BinaryPrimitives.WriteInt32LittleEndian(metadata.Slice(12, 4), cropHeight);
            BinaryPrimitives.WriteInt32LittleEndian(metadata.Slice(16, 4), image.MipMaps.Length + 1);
            hasher.AppendData(metadata);

            for (var mipLevel = 0; mipLevel <= image.MipMaps.Length; mipLevel++)
            {
                var mip = GetMipLevel(image, mipLevel);
                var cropRight = checked((long)cropX + cropWidth);
                var cropBottom = checked((long)cropY + cropHeight);
                var left = checked((int)Math.Floor(
                    cropX * (double)mip.Width / layoutSourceWidth));
                var top = checked((int)Math.Floor(
                    cropY * (double)mip.Height / layoutSourceHeight));
                var right = checked((int)Math.Ceiling(
                    cropRight * (double)mip.Width / layoutSourceWidth));
                var bottom = checked((int)Math.Ceiling(
                    cropBottom * (double)mip.Height / layoutSourceHeight));
                var sampledWidth = Math.Max(1, checked(right - left));
                var sampledHeight = Math.Max(1, checked(bottom - top));

                BinaryPrimitives.WriteInt32LittleEndian(metadata[..4], mip.Width);
                BinaryPrimitives.WriteInt32LittleEndian(metadata.Slice(4, 4), mip.Height);
                BinaryPrimitives.WriteInt32LittleEndian(metadata.Slice(8, 4), sampledWidth);
                BinaryPrimitives.WriteInt32LittleEndian(metadata.Slice(12, 4), sampledHeight);
                BinaryPrimitives.WriteInt32LittleEndian(metadata.Slice(16, 4), mipLevel);
                hasher.AppendData(metadata);

                for (var localY = 0; localY < sampledHeight; localY++)
                {
                    var sourceY = PositiveModulo(top + localY, mip.Height);
                    var remaining = sampledWidth;
                    var sourceX = PositiveModulo(left, mip.Width);

                    while (remaining > 0)
                    {
                        var runWidth = Math.Min(remaining, mip.Width - sourceX);
                        var sourceOffset = checked(
                            mip.DataOffset +
                            sourceY * mip.Stride +
                            sourceX * 4);
                        hasher.AppendData(image.Data.AsSpan(
                            sourceOffset,
                            checked(runWidth * 4)));

                        remaining -= runWidth;
                        sourceX = 0;
                    }
                }
            }

            return Convert.ToHexString(hasher.GetHashAndReset());
        }

        public static bool TryGetUniformColor(
            byte[] ddsBytes,
            out TextureAtlasConstantColor color)
        {
            color = default;

            using var stream = new MemoryStream(ddsBytes);
            using var image = Pfimage.FromStream(stream);
            if (image.Format != PfimImageFormat.Rgba32 || image.Width <= 0 || image.Height <= 0)
                return false;

            TextureAtlasConstantColor? expected = null;
            if (!TryValidateUniformLevel(
                    image,
                    image.Width,
                    image.Height,
                    image.Stride,
                    0,
                    ref expected))
                return false;

            foreach (var mip in image.MipMaps)
            {
                if (!TryValidateUniformLevel(
                        image,
                        mip.Width,
                        mip.Height,
                        mip.Stride,
                        mip.DataOffset,
                        ref expected))
                    return false;
            }

            if (!expected.HasValue)
                return false;

            color = expected.Value;
            return true;
        }

        private static bool TryValidateUniformLevel(
            IImage image,
            int width,
            int height,
            int stride,
            int dataOffset,
            ref TextureAtlasConstantColor? expected)
        {
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var offset = dataOffset + y * stride + x * 4;
                    var current = new TextureAtlasConstantColor(
                        image.Data[offset],
                        image.Data[offset + 1],
                        image.Data[offset + 2],
                        image.Data[offset + 3]);

                    if (!expected.HasValue)
                    {
                        expected = current;
                        continue;
                    }

                    if (current != expected.Value)
                        return false;
                }
            }

            return true;
        }

        private static void WriteConstantPixel(
            byte[] atlasPixels,
            int atlasWidth,
            int x,
            int y,
            TextureAtlasConstantColor color,
            bool forceOpaqueAlpha,
            bool clearBlueChannel = false)
        {
            var offset = (y * atlasWidth + x) * 4;
            atlasPixels[offset] = clearBlueChannel ? (byte)0 : color.B;
            atlasPixels[offset + 1] = color.G;
            atlasPixels[offset + 2] = color.R;
            atlasPixels[offset + 3] = forceOpaqueAlpha ? byte.MaxValue : color.A;
        }

        private static void CopyConstantRegionAndPadding(
            byte[] atlasPixels,
            int atlasWidth,
            int atlasHeight,
            TextureAtlasPlacement placement,
            TextureAtlasConstantColor color,
            bool forceOpaqueAlpha)
        {
            for (var localY = -placement.Padding;
                 localY < placement.CropHeight + placement.Padding;
                 localY++)
            {
                var destinationY = placement.DestinationY + localY;
                if (destinationY < 0 || destinationY >= atlasHeight)
                    throw new InvalidOperationException($"Atlas placement {placement.Id} exceeds atlas bounds.");

                for (var localX = -placement.Padding;
                     localX < placement.CropWidth + placement.Padding;
                     localX++)
                {
                    var destinationX = placement.DestinationX + localX;
                    if (destinationX < 0 || destinationX >= atlasWidth)
                        throw new InvalidOperationException($"Atlas placement {placement.Id} exceeds atlas bounds.");

                    WriteConstantPixel(
                        atlasPixels,
                        atlasWidth,
                        destinationX,
                        destinationY,
                        color,
                        forceOpaqueAlpha);
                }
            }
        }

        private static void CopyWrappedRegionAndPadding(
            byte[] atlasPixels,
            int atlasWidth,
            int atlasHeight,
            byte[] sourcePixels,
            int sourceWidth,
            int sourceHeight,
            TextureAtlasPlacement placement,
            bool forceOpaqueAlpha)
        {
            var padding = placement.Padding;

            for (var localY = -padding; localY < placement.CropHeight + padding; localY++)
            {
                var destinationY = placement.DestinationY + localY;
                if (destinationY < 0 || destinationY >= atlasHeight)
                    throw new InvalidOperationException($"Atlas placement {placement.Id} exceeds atlas bounds.");

                // Padding is an edge extrusion, not another wrapped tile. Clamp to the virtual
                // crop edge first, then wrap that virtual source coordinate into the DDS.
                var cropLocalY = Math.Clamp(localY, 0, placement.CropHeight - 1);
                var virtualSourceY = checked(placement.CropY + cropLocalY);
                var sourceY = PositiveModulo(
                    (int)Math.Floor(virtualSourceY * (double)sourceHeight / placement.SourceHeight),
                    sourceHeight);

                for (var localX = -padding; localX < placement.CropWidth + padding; localX++)
                {
                    var destinationX = placement.DestinationX + localX;
                    if (destinationX < 0 || destinationX >= atlasWidth)
                        throw new InvalidOperationException($"Atlas placement {placement.Id} exceeds atlas bounds.");

                    var cropLocalX = Math.Clamp(localX, 0, placement.CropWidth - 1);
                    var virtualSourceX = checked(placement.CropX + cropLocalX);
                    var sourceX = PositiveModulo(
                        (int)Math.Floor(virtualSourceX * (double)sourceWidth / placement.SourceWidth),
                        sourceWidth);

                    var sourceOffset = (sourceY * sourceWidth + sourceX) * 4;
                    var destinationOffset = (destinationY * atlasWidth + destinationX) * 4;

                    atlasPixels[destinationOffset] = sourcePixels[sourceOffset];
                    atlasPixels[destinationOffset + 1] = sourcePixels[sourceOffset + 1];
                    atlasPixels[destinationOffset + 2] = sourcePixels[sourceOffset + 2];
                    atlasPixels[destinationOffset + 3] = forceOpaqueAlpha
                        ? byte.MaxValue
                        : sourcePixels[sourceOffset + 3];
                }
            }
        }

        private static byte[] ReadPixels(Bitmap bitmap)
        {
            var rectangle = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var bitmapData = bitmap.LockBits(rectangle, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var pixels = new byte[checked(bitmap.Width * bitmap.Height * 4)];
                var rowBytes = bitmap.Width * 4;

                for (var y = 0; y < bitmap.Height; y++)
                {
                    var rowPointer = IntPtr.Add(bitmapData.Scan0, y * bitmapData.Stride);
                    Marshal.Copy(rowPointer, pixels, y * rowBytes, rowBytes);
                }

                return pixels;
            }
            finally
            {
                bitmap.UnlockBits(bitmapData);
            }
        }

        private static void WritePixels(Bitmap bitmap, byte[] pixels)
        {
            var rectangle = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var bitmapData = bitmap.LockBits(rectangle, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                var expectedLength = checked(bitmap.Width * bitmap.Height * 4);
                if (pixels.Length != expectedLength)
                    throw new ArgumentException($"Expected {expectedLength} pixel bytes, got {pixels.Length}.", nameof(pixels));

                var rowBytes = bitmap.Width * 4;
                for (var y = 0; y < bitmap.Height; y++)
                {
                    var rowPointer = IntPtr.Add(bitmapData.Scan0, y * bitmapData.Stride);
                    Marshal.Copy(pixels, y * rowBytes, rowPointer, rowBytes);
                }
            }
            finally
            {
                bitmap.UnlockBits(bitmapData);
            }
        }

        private static int PositiveModulo(int value, int modulus)
        {
            var result = value % modulus;
            return result < 0 ? result + modulus : result;
        }

        private static Bitmap LoadBitmap(byte[] ddsBytes)
        {
            using var stream = new MemoryStream(ddsBytes);
            using var image = Pfimage.FromStream(stream);

            if (image.Format != PfimImageFormat.Rgba32)
            {
                throw new NotSupportedException(
                    $"Unsupported DDS pixel format for texture atlas generation: {image.Format}. Expected RGBA32.");
            }

            // Pfim's Rgba32 buffer is already laid out exactly as GDI+'s
            // Format32bppArgb expects in memory. Do not swap red/blue here.
            var bitmap = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb);
            var rectangle = new Rectangle(0, 0, image.Width, image.Height);
            var bitmapData = bitmap.LockBits(rectangle, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);

            try
            {
                var rowBytes = checked(image.Width * 4);
                for (var y = 0; y < image.Height; y++)
                {
                    var rowPointer = IntPtr.Add(bitmapData.Scan0, y * bitmapData.Stride);
                    Marshal.Copy(image.Data, y * image.Stride, rowPointer, rowBytes);
                }
            }
            finally
            {
                bitmap.UnlockBits(bitmapData);
            }

            return bitmap;
        }

        private static void ValidateSource(TextureAtlasLayoutSource source)
        {
            if (source.SourceWidth <= 0 || source.SourceHeight <= 0)
                throw new ArgumentException($"Atlas source {source.Id} has invalid texture dimensions.");

            if (!float.IsFinite(source.MinU) ||
                !float.IsFinite(source.MinV) ||
                !float.IsFinite(source.MaxU) ||
                !float.IsFinite(source.MaxV))
            {
                throw new ArgumentException($"Atlas source {source.Id} has non-finite UV coordinates.");
            }

            if (source.MaxU < source.MinU || source.MaxV < source.MinV)
                throw new ArgumentException($"Atlas source {source.Id} has invalid UV bounds.");
        }

        private static bool TryPack(
            IReadOnlyList<PendingPlacement> pending,
            int atlasWidth,
            int atlasHeight,
            int padding,
            out IReadOnlyList<TextureAtlasPlacement> placements)
        {
            var sizes = new (int Width, int Height)[pending.Count];
            for (var i = 0; i < sizes.Length; i++)
                sizes[i] = (pending[i].PaddedWidth, pending[i].PaddedHeight);

            if (!TextureAtlasRectPacker.TryPack(sizes, atlasWidth, atlasHeight, out var positions))
            {
                placements = [];
                return false;
            }

            // Placements stay in `pending` order (height desc, width desc) regardless of which
            // packing strategy won; only the coordinates differ.
            var output = new List<TextureAtlasPlacement>(pending.Count);
            for (var i = 0; i < pending.Count; i++)
            {
                var item = pending[i];
                output.Add(new TextureAtlasPlacement(
                    item.Id,
                    item.SourceWidth,
                    item.SourceHeight,
                    item.CropX,
                    item.CropY,
                    item.CropWidth,
                    item.CropHeight,
                    positions[i].X + padding,
                    positions[i].Y + padding,
                    padding));
            }

            placements = output;
            return true;
        }

        private static int NextPowerOfTwo(int value)
        {
            var result = 1;
            while (result < value)
                result <<= 1;
            return result;
        }

        private sealed record UvIslandComponent(
            int Id,
            int[] Vertices,
            float MinU,
            float MinV,
            float MaxU,
            float MaxV);

        private sealed record MipLevelInfo(int Width, int Height, int Stride, int DataOffset);

        private sealed record MipPlacementBounds(int Left, int Top, int Right, int Bottom);

        private sealed record PendingPlacement(
            int Id,
            int SourceWidth,
            int SourceHeight,
            int CropX,
            int CropY,
            int CropWidth,
            int CropHeight,
            int PaddedWidth,
            int PaddedHeight);
    }
}
