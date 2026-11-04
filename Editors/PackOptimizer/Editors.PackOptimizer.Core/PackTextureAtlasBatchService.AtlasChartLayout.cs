using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Editors.ImportExport.TextureAtlas;

namespace Editors.PackOptimizer.Core
{
    public sealed partial class PackTextureAtlasBatchService
    {
        // Chart atlases: a batch's sources contribute the gutter-dilated cells their triangles touch
        // (the shared repack's chart masks) instead of the bounding rectangle of their used UVs. This
        // file holds the layout: UV cell extraction per candidate, chart masks per source, the mask
        // packing of a batch into a trimmed canvas, the plan the atlas builder composes (every chart
        // becomes a set of rectangle placements, so the existing mip/padding/constant/alpha machinery is
        // reused unchanged) and the per-vertex UV remap. The value gate prices a batch with it
        // (ChartsEstimate/Charts), the atlas builder lays the batch out with it (Charts).
        //
        // Approximations (documented in CROSS_RIGID_FINDINGS.md): the packing unit is at least 8 layout
        // pixels (the bounding-box path's padding), rotation and island pieces are not used, a source
        // whose UV cells cannot be extracted (fractional content-dedupe shifts) keeps its bounding
        // rectangle as one filled chart, and a batch whose charts fail the geometric check or are not
        // smaller keeps the bounding-box layout.
        private const int AtlasChartFineCell = 8;
        private const int AtlasChartMaximumFineGrid = 2048;
        private const int AtlasChartMaximumCoarseGrid = 512;
        private const int AtlasChartTrimmedWidths = 16;
        private const long AtlasChartPackBudget = 3_000_000;

        private sealed class AtlasChartLayoutStats
        {
            public ConditionalWeakTable<AtlasCandidate, ConcurrentDictionary<(int Width, int Height), AtlasChartCandidateCells>> CandidateCells { get; } = new();
            public ConcurrentDictionary<string, AtlasChartPricing> Pricings { get; } = new();
            public HashSet<string> AcceptedKeys { get; } = [];
            public long Ticks;
            public int Evaluations;
            public int CacheHits;
            public int PlansBuilt;
            public int PlansFellBack;
            public long PiecesBuilt;
            public long ChartsBuilt;
            public Dictionary<string, int> FallbackReasons { get; } = new(StringComparer.Ordinal);
            public List<string> PieceLog { get; } = [];
            public Dictionary<string, string> FallbackExamples { get; } = new(StringComparer.Ordinal);
        }

        // The cells (8 layout pixels) one candidate's triangles touch, relative to (OriginX, OriginY) in
        // fine cells of the candidate's virtual texture space. Grid null: not extractable.
        private sealed class AtlasChartCandidateCells
        {
            public int OriginX { get; init; }
            public int OriginY { get; init; }
            public int Width { get; init; }
            public int Height { get; init; }
            public bool[]? Grid { get; init; }
        }

        // The charts of one source: the coarse cell grid (unit layout pixels per cell) with the chart of
        // every touched cell, and the translation (layout pixels) from the source pixel to the atlas
        // canvas per chart.
        private sealed class AtlasChartSourceLayout
        {
            public int Unit { get; init; }
            public int OriginCellX { get; init; }
            public int OriginCellY { get; init; }
            public int Gw { get; init; }
            public int Gh { get; init; }
            public int SourceWidth { get; init; }
            public int SourceHeight { get; init; }
            public int[] ChartOfCell { get; init; } = [];
            public List<(int Dx, int Dy)> Translations { get; } = [];
            public List<int> GlobalChartIds { get; } = [];
        }

        // What the builder needs next to the piece plan: the sources as the bounding-box layout had them
        // (diagnostics, stats) and the chart layout of each.
        private sealed class AtlasChartBatch
        {
            public List<SharedAtlasSource> OriginalSources { get; init; } = [];
            public TextureAtlasPlan DiagnosticPlan { get; init; } = null!;
            public Dictionary<int, AtlasChartSourceLayout> Sources { get; init; } = [];
            public int ChartCount { get; init; }
        }

        internal readonly record struct AtlasChartEntry(
            int SourceId,
            int LocalChart,
            SharedRepackMask Mask,
            int MaskCellX,
            int MaskCellY);

        // One batch laid out as charts. Ok false: the batch keeps its rectangle layout.
        private sealed class AtlasChartBatchLayout
        {
            public bool Ok { get; init; }
            public string Reason { get; init; } = string.Empty;
            public int Unit { get; init; }
            public int CanvasWidth { get; init; }
            public int CanvasHeight { get; init; }
            public int ChartCount { get; init; }
            public int FilledSources { get; init; }
            public long ChartLayoutPixels { get; init; }
            public long BboxLayoutPixels { get; init; }
            public long BboxCropPixels { get; init; }
            public int SourceCount { get; init; }
            public SharedAtlasBatch? Batch { get; init; }
            public TextureAtlasPlan? Plan { get; init; }
        }

        private readonly record struct AtlasChartChannelInfo(
            string Slot,
            int BytesPerBlock,
            int BboxWidth,
            int BboxHeight,
            double ScaleX,
            double ScaleY);

        // The gate's price of one batch under both layouts.
        private sealed class AtlasChartPricing
        {
            public long BboxBytes { get; init; }
            public long ChartBytes { get; init; }
            public Dictionary<string, long> ChartBytesBySlot { get; init; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, long> BboxBytesBySlot { get; init; } = new(StringComparer.OrdinalIgnoreCase);
            public AtlasChartBatchLayout? Layout { get; init; }
            public int CandidateCount { get; init; }
        }

        // The sources a batch has before any chart split (a chart batch lists its rectangle pieces as sources).
        private static int GetAtlasSourceCount(SharedAtlasBatch batch)
            => batch.Chart?.OriginalSources.Count ?? batch.Sources.Count;

        private static string BuildAtlasChartBatchKey(IReadOnlyList<AtlasCandidate> candidates)
        {
            var sb = new StringBuilder();
            foreach (var key in candidates.Select(c => c.Key.ToString()).OrderBy(x => x, StringComparer.Ordinal))
                sb.Append(key).Append('\u001f');
            return sb.ToString();
        }

        private static long FloorDivide(long value, long divisor)
        {
            var quotient = value / divisor;
            return (value % divisor != 0 && (value < 0) != (divisor < 0)) ? quotient - 1 : quotient;
        }

        private static int RoundUpToMultiple(int value, int multiple)
            => (value + multiple - 1) / multiple * multiple;

        private static AtlasChartCandidateCells GetAtlasChartCandidateCells(
            BatchState state,
            AtlasCandidate candidate,
            int layoutWidth,
            int layoutHeight)
        {
            var perCandidate = state.AtlasChartStats.CandidateCells.GetValue(
                candidate,
                _ => new ConcurrentDictionary<(int Width, int Height), AtlasChartCandidateCells>());
            return perCandidate.GetOrAdd(
                (layoutWidth, layoutHeight),
                size => ExtractAtlasChartCandidateCells(candidate, size.Width, size.Height));
        }

        private static AtlasChartCandidateCells ExtractAtlasChartCandidateCells(
            AtlasCandidate candidate,
            int layoutWidth,
            int layoutHeight)
        {
            var failed = new AtlasChartCandidateCells();
            var mesh = candidate.Model.Mesh;
            var vertices = mesh.VertexList;
            var indices = mesh.IndexList;
            if (indices.Length < 3)
                return failed;

            var islands = candidate.UvIslandNormalization;
            var px = new double[vertices.Length];
            var py = new double[vertices.Length];
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            var used = new bool[vertices.Length];
            foreach (var index in indices)
            {
                if (index < 0 || index >= vertices.Length)
                    return failed;
                used[index] = true;
            }

            for (var vertex = 0; vertex < vertices.Length; vertex++)
            {
                if (!used[vertex])
                    continue;
                var uv = vertices[vertex].Uv;
                var u = uv.X + (islands?.TileOffsetUByVertex[vertex] ?? 0);
                var v = uv.Y + (islands?.TileOffsetVByVertex[vertex] ?? 0);
                if (!float.IsFinite(u) || !float.IsFinite(v))
                    return failed;
                px[vertex] = u * (double)layoutWidth;
                py[vertex] = v * (double)layoutHeight;
                minX = Math.Min(minX, px[vertex]);
                maxX = Math.Max(maxX, px[vertex]);
                minY = Math.Min(minY, py[vertex]);
                maxY = Math.Max(maxY, py[vertex]);
            }

            if (minX > maxX || minY > maxY)
                return failed;

            var originX = (int)FloorDivide((long)Math.Floor(minX), AtlasChartFineCell);
            var originY = (int)FloorDivide((long)Math.Floor(minY), AtlasChartFineCell);
            var endX = (int)FloorDivide((long)Math.Ceiling(maxX) + AtlasChartFineCell - 1, AtlasChartFineCell);
            var endY = (int)FloorDivide((long)Math.Ceiling(maxY) + AtlasChartFineCell - 1, AtlasChartFineCell);
            var width = Math.Max(1, endX - originX);
            var height = Math.Max(1, endY - originY);
            if (width > AtlasChartMaximumFineGrid || height > AtlasChartMaximumFineGrid)
                return failed;

            var grid = new bool[width * height];
            var spanX = width * (double)AtlasChartFineCell;
            var spanY = height * (double)AtlasChartFineCell;
            var offsetX = originX * (double)AtlasChartFineCell;
            var offsetY = originY * (double)AtlasChartFineCell;
            for (var i = 0; i + 2 < indices.Length; i += 3)
            {
                int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                MarkSharedRepackTriangle(
                    grid, width, height,
                    (px[a] - offsetX) / spanX, (py[a] - offsetY) / spanY,
                    (px[b] - offsetX) / spanX, (py[b] - offsetY) / spanY,
                    (px[c] - offsetX) / spanX, (py[c] - offsetY) / spanY);
            }

            return new AtlasChartCandidateCells
            {
                OriginX = originX,
                OriginY = originY,
                Width = width,
                Height = height,
                Grid = grid,
            };
        }

        private static List<AtlasChartChannelInfo> GetAtlasChartChannelInfos(
            IReadOnlyList<AtlasCandidate> candidates,
            (SharedAtlasBatch Batch, TextureAtlasPlan Plan) sharedPlan)
        {
            var result = new List<AtlasChartChannelInfo>();
            foreach (var channel in AtlasChannels)
            {
                var sourceDimensions = new Dictionary<int, (int Width, int Height)>();
                foreach (var source in sharedPlan.Batch.Sources)
                {
                    var representative = source.Representative;
                    if (representative.ResolvedChannels.Contains(channel.Slot) &&
                        representative.ChannelDimensions.TryGetValue(channel.Slot, out var dimensions))
                    {
                        sourceDimensions[source.Id] = GetScaledAtlasDimensions(
                            representative, dimensions.Width, dimensions.Height);
                    }
                }

                var requiresConstantOnlyAtlas = RequiresConstantOnlyMaskAtlas(channel.Slot, sharedPlan.Batch.Sources);
                if (sourceDimensions.Count == 0 && !requiresConstantOnlyAtlas)
                    continue;

                var output = TextureAtlasBuilder.CalculateOutputDimensions(
                    sharedPlan.Plan, sourceDimensions, PackAtlasMaxSize);
                double scaleX = 0, scaleY = 0;
                foreach (var placement in sharedPlan.Plan.Placements)
                {
                    if (!sourceDimensions.TryGetValue(placement.Id, out var dimensions))
                        continue;
                    scaleX = Math.Max(scaleX, (double)dimensions.Width / placement.SourceWidth);
                    scaleY = Math.Max(scaleY, (double)dimensions.Height / placement.SourceHeight);
                }

                if (scaleX <= 0 || scaleY <= 0)
                    scaleX = scaleY = 1;
                result.Add(new AtlasChartChannelInfo(
                    channel.Slot,
                    GetAtlasBytesPerBlock(GetAtlasChannelFormat(candidates, channel.Slot, channel.Type)),
                    output.Width,
                    output.Height,
                    scaleX,
                    scaleY));
            }

            return result;
        }

        // The channel's size for a chart canvas, when it is a whole number of BC blocks within limits.
        private static bool TryGetAtlasChartChannelSize(
            AtlasChartChannelInfo info,
            AtlasChartBatchLayout layout,
            out int width,
            out int height)
        {
            width = height = 0;
            if (!layout.Ok)
                return false;
            var w = layout.CanvasWidth * info.ScaleX;
            var h = layout.CanvasHeight * info.ScaleY;
            width = (int)Math.Ceiling(w - 1e-6);
            height = (int)Math.Ceiling(h - 1e-6);
            return width >= 4 && height >= 4 && width <= PackAtlasMaxSize && height <= PackAtlasMaxSize &&
                   width % 4 == 0 && height % 4 == 0 &&
                   Math.Abs(w - width) < 1e-3 && Math.Abs(h - height) < 1e-3;
        }

        // Lays a batch out as charts. minimumScale: the smallest number of channel pixels one layout pixel
        // spans (so the packing unit is whole BC blocks in every channel).
        private static AtlasChartBatchLayout BuildAtlasChartBatchLayout(
            BatchState state,
            IReadOnlyList<AtlasCandidate> candidates,
            (SharedAtlasBatch Batch, TextureAtlasPlan Plan) sharedPlan,
            double minimumScale,
            double maximumScaleX,
            double maximumScaleY,
            bool validate)
        {
            AtlasChartBatchLayout Fail(string reason) => new() { Reason = reason };
            var plan = sharedPlan.Plan;
            var batch = sharedPlan.Batch;
            var candidateByKey = candidates.GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.First());

            // Packing unit: whole BC blocks in every channel (8 layout pixels at least), and a coarse grid
            // of at most AtlasChartMaximumCoarseGrid cells per side for the largest crop.
            var unit = AtlasChartFineCell;
            while (unit * minimumScale < 4)
                unit <<= 1;
            var largestCrop = plan.Placements.Max(p => Math.Max(p.CropWidth, p.CropHeight));
            while ((largestCrop + unit - 1) / unit > AtlasChartMaximumCoarseGrid)
                unit <<= 1;
            if (unit > 256)
                return Fail("unit above 256");
            var scale = unit / AtlasChartFineCell;

            var entries = new List<AtlasChartEntry>();
            var sourceLayouts = new Dictionary<int, AtlasChartSourceLayout>();
            var originalSources = new List<SharedAtlasSource>();
            var filledSources = 0;
            long bboxCropPixels = 0;
            foreach (var source in batch.Sources)
            {
                var placement = plan.Placements.First(p => p.Id == source.Id);
                originalSources.Add(source);
                var layoutWidth = placement.SourceWidth;
                var layoutHeight = placement.SourceHeight;
                bboxCropPixels += (long)(placement.CropWidth + placement.Padding * 2) *
                                  (placement.CropHeight + placement.Padding * 2);
                var cx0 = (int)FloorDivide(placement.CropX, unit);
                var cy0 = (int)FloorDivide(placement.CropY, unit);
                var gw = (int)FloorDivide((long)placement.CropX + placement.CropWidth + unit - 1, unit) - cx0;
                var gh = (int)FloorDivide((long)placement.CropY + placement.CropHeight + unit - 1, unit) - cy0;
                gw = Math.Max(1, gw);
                gh = Math.Max(1, gh);
                var grid = new bool[gw * gh];
                var filled = false;
                foreach (var (key, mapping) in batch.MappingByMesh)
                {
                    if (mapping.SourceId != source.Id)
                        continue;
                    if (!candidateByKey.TryGetValue(key, out var member))
                    {
                        filled = true;
                        break;
                    }

                    var cells = GetAtlasChartCandidateCells(state, member, layoutWidth, layoutHeight);
                    var shiftX = -(double)mapping.UvOffsetU * layoutWidth / AtlasChartFineCell;
                    var shiftY = -(double)mapping.UvOffsetV * layoutHeight / AtlasChartFineCell;
                    if (cells.Grid == null ||
                        Math.Abs(shiftX - Math.Round(shiftX)) > 1e-3 ||
                        Math.Abs(shiftY - Math.Round(shiftY)) > 1e-3)
                    {
                        filled = true;
                        break;
                    }

                    var dx = (long)Math.Round(shiftX) + cells.OriginX;
                    var dy = (long)Math.Round(shiftY) + cells.OriginY;
                    for (var y = 0; y < cells.Height; y++)
                    {
                        for (var x = 0; x < cells.Width; x++)
                        {
                            if (!cells.Grid[y * cells.Width + x])
                                continue;
                            var cx = (int)Math.Clamp(FloorDivide(dx + x, scale) - cx0, 0, gw - 1);
                            var cy = (int)Math.Clamp(FloorDivide(dy + y, scale) - cy0, 0, gh - 1);
                            grid[cy * gw + cx] = true;
                        }
                    }
                }

                if (filled)
                {
                    filledSources++;
                    Array.Fill(grid, true);
                }

                var layout = new AtlasChartSourceLayout
                {
                    Unit = unit,
                    OriginCellX = cx0,
                    OriginCellY = cy0,
                    Gw = gw,
                    Gh = gh,
                    SourceWidth = layoutWidth,
                    SourceHeight = layoutHeight,
                    ChartOfCell = new int[gw * gh],
                };
                AddAtlasChartEntries(source.Id, grid, gw, gh, layout.ChartOfCell, entries);
                sourceLayouts[source.Id] = layout;
            }

            if (entries.Count == 0)
                return Fail("no charts");

            var masks = entries.Select(entry => entry.Mask).ToList();
            long chartCells = masks.Sum(mask => (long)mask.Area());
            // The canvas of every channel stays within the atlas size limit.
            var limitWidth = (int)(Math.Floor(PackAtlasMaxSize / maximumScaleX / unit) * unit);
            var limitHeight = (int)(Math.Floor(PackAtlasMaxSize / maximumScaleY / unit) * unit);
            var canvasWidth = Math.Min(RoundUpToMultiple(Math.Min(plan.Width * 2, 8192), unit), limitWidth);
            var canvasHeight = Math.Min(RoundUpToMultiple(Math.Min(plan.Height * 2, 8192), unit), limitHeight);
            AtlasChartBatchLayout NoGain(string reason) => new()
            {
                Reason = reason,
                Unit = unit,
                ChartCount = masks.Count,
                FilledSources = filledSources,
                ChartLayoutPixels = chartCells * unit * unit,
                BboxLayoutPixels = (long)plan.Width * plan.Height,
                BboxCropPixels = bboxCropPixels,
                SourceCount = batch.Sources.Count,
            };

            if (masks.Max(m => m.Width) * unit > canvasWidth || masks.Max(m => m.Height) * unit > canvasHeight)
                return NoGain("chart larger than the atlas limit");

            if (!SharedRepackMaskPacker.TryPackMinimumTrimmedCanvas(
                    masks,
                    unit,
                    canvasWidth,
                    canvasHeight,
                    (right, bottom) => (right, bottom),
                    AtlasChartTrimmedWidths,
                    (long)plan.Width * plan.Height,
                    new SharedRepackSimBudget(AtlasChartPackBudget),
                    out var trimmedWidth,
                    out var trimmedHeight,
                    out var positions))
            {
                return NoGain("no smaller canvas");
            }

            // The piece plan: every chart is its mask's rectangles, each a placement of the source texture.
            var pieceSources = new List<SharedAtlasSource>();
            var placements = new List<TextureAtlasPlacement>();
            var sourceById = batch.Sources.ToDictionary(s => s.Id);
            for (var index = 0; index < entries.Count; index++)
            {
                var entry = entries[index];
                var sourceLayout = sourceLayouts[entry.SourceId];
                var original = sourceById[entry.SourceId];
                var (positionX, positionY) = positions[index];
                var originX = (sourceLayout.OriginCellX + entry.MaskCellX) * unit;
                var originY = (sourceLayout.OriginCellY + entry.MaskCellY) * unit;
                while (sourceLayout.Translations.Count <= entry.LocalChart)
                {
                    sourceLayout.Translations.Add((0, 0));
                    sourceLayout.GlobalChartIds.Add(-1);
                }

                sourceLayout.Translations[entry.LocalChart] = (positionX - originX, positionY - originY);
                sourceLayout.GlobalChartIds[entry.LocalChart] = index;
                foreach (var rect in entry.Mask.ToRectangles())
                {
                    var id = pieceSources.Count;
                    var cropX = originX + rect.X * unit;
                    var cropY = originY + rect.Y * unit;
                    var cropWidth = rect.Width * unit;
                    var cropHeight = rect.Height * unit;
                    pieceSources.Add(new SharedAtlasSource(
                        id,
                        original.Representative,
                        new AtlasCrop(cropX, cropY, cropWidth, cropHeight)));
                    placements.Add(new TextureAtlasPlacement(
                        id,
                        sourceLayout.SourceWidth,
                        sourceLayout.SourceHeight,
                        cropX,
                        cropY,
                        cropWidth,
                        cropHeight,
                        positionX + rect.X * unit,
                        positionY + rect.Y * unit,
                        Padding: 0));
                }
            }

            var chartPlan = new TextureAtlasPlan(trimmedWidth, trimmedHeight, placements, ExactCanvas: true);
            var chartBatch = new SharedAtlasBatch(
                pieceSources,
                batch.MappingByMesh,
                batch.ContentPlacementsReused,
                new AtlasChartBatch
                {
                    OriginalSources = originalSources,
                    DiagnosticPlan = plan,
                    Sources = sourceLayouts,
                    ChartCount = entries.Count,
                });
            var result = new AtlasChartBatchLayout
            {
                Ok = true,
                Unit = unit,
                CanvasWidth = trimmedWidth,
                CanvasHeight = trimmedHeight,
                ChartCount = entries.Count,
                FilledSources = filledSources,
                ChartLayoutPixels = chartCells * unit * unit,
                BboxLayoutPixels = (long)plan.Width * plan.Height,
                BboxCropPixels = bboxCropPixels,
                SourceCount = batch.Sources.Count,
                Batch = chartBatch,
                Plan = chartPlan,
            };
            if (validate)
            {
                var problem = ValidateAtlasChartLayout(candidates, chartBatch, chartPlan, entries, positions, unit);
                if (problem != null)
                    return NoGain(problem);
            }

            return result;
        }

        // The charts of one source grid: 8-connected components, merged while their boxes (grown by one
        // cell) touch, each as a mask of its cells grown by one cell (the gutter).
        internal static void AddAtlasChartEntries(
            int sourceId,
            bool[] grid,
            int gw,
            int gh,
            int[] chartOfCell,
            List<AtlasChartEntry> entries,
            bool mergeBoxes = true)
        {
            Array.Fill(chartOfCell, -1);
            var boxes = FindSharedRepackComponents(grid, gw, gh, out var label);
            if (boxes.Count == 0)
                return;

            var parent = Enumerable.Range(0, boxes.Count).ToArray();
            int Find(int node)
            {
                while (parent[node] != node)
                {
                    parent[node] = parent[parent[node]];
                    node = parent[node];
                }

                return node;
            }

            var live = boxes.ToArray();
            var roots = Enumerable.Range(0, boxes.Count).ToList();
            // mergeBoxes false (unit-atlas island estimate): every 8-connected
            // component stays a piece of its own.
            var merged = mergeBoxes;
            while (merged)
            {
                merged = false;
                for (var left = 0; left < roots.Count; left++)
                {
                    for (var right = left + 1; right < roots.Count;)
                    {
                        var a = live[roots[left]];
                        var b = live[roots[right]];
                        if (a.X0 - 1 < b.X1 + 2 && b.X0 - 1 < a.X1 + 2 &&
                            a.Y0 - 1 < b.Y1 + 2 && b.Y0 - 1 < a.Y1 + 2)
                        {
                            parent[roots[right]] = roots[left];
                            live[roots[left]] = (
                                Math.Min(a.X0, b.X0), Math.Min(a.Y0, b.Y0),
                                Math.Max(a.X1, b.X1), Math.Max(a.Y1, b.Y1));
                            roots.RemoveAt(right);
                            merged = true;
                        }
                        else
                        {
                            right++;
                        }
                    }
                }
            }

            var rootIndex = new Dictionary<int, int>();
            var rootMasks = new List<(SharedRepackMask Mask, int X0, int Y0)>();
            foreach (var root in roots.OrderBy(r => live[r].Y0).ThenBy(r => live[r].X0))
            {
                var box = live[root];
                rootIndex[root] = rootMasks.Count;
                rootMasks.Add((new SharedRepackMask(box.X1 - box.X0 + 3, box.Y1 - box.Y0 + 3), box.X0 - 1, box.Y0 - 1));
            }

            for (var y = 0; y < gh; y++)
            {
                for (var x = 0; x < gw; x++)
                {
                    var cell = y * gw + x;
                    if (label[cell] < 0)
                        continue;
                    var chart = rootIndex[Find(label[cell])];
                    chartOfCell[cell] = chart;
                    var (mask, x0, y0) = rootMasks[chart];
                    for (var row = y - 1; row <= y + 1; row++)
                        mask.SetRange(row - y0, x - 1 - x0, x + 2 - x0);
                }
            }

            for (var chart = 0; chart < rootMasks.Count; chart++)
                entries.Add(new AtlasChartEntry(sourceId, chart, rootMasks[chart].Mask, rootMasks[chart].X0, rootMasks[chart].Y0));
        }

        // The chart of every vertex of a candidate (-1: unused vertex), from the chart of its triangles'
        // cells. False when a vertex is claimed by two charts or a triangle touches no chart.
        private static bool TryAssignAtlasChartVertices(
            AtlasCandidate candidate,
            SharedAtlasMeshMapping mapping,
            AtlasChartSourceLayout layout,
            out int[] vertexChart)
        {
            var mesh = candidate.Model.Mesh;
            var vertices = mesh.VertexList;
            var indices = mesh.IndexList;
            vertexChart = new int[vertices.Length];
            Array.Fill(vertexChart, -1);
            var islands = candidate.UvIslandNormalization;
            Span<int> corners = stackalloc int[3];
            for (var i = 0; i + 2 < indices.Length; i += 3)
            {
                corners[0] = indices[i];
                corners[1] = indices[i + 1];
                corners[2] = indices[i + 2];
                double centroidX = 0, centroidY = 0;
                foreach (var vertex in corners)
                {
                    if (vertex < 0 || vertex >= vertices.Length)
                        return false;
                    var uv = vertices[vertex].Uv;
                    centroidX += (uv.X + (islands?.TileOffsetUByVertex[vertex] ?? 0) - mapping.UvOffsetU) / 3.0;
                    centroidY += (uv.Y + (islands?.TileOffsetVByVertex[vertex] ?? 0) - mapping.UvOffsetV) / 3.0;
                }

                var cellX = (int)Math.Clamp(
                    FloorDivide((long)Math.Floor(centroidX * layout.SourceWidth), layout.Unit) - layout.OriginCellX,
                    0,
                    layout.Gw - 1);
                var cellY = (int)Math.Clamp(
                    FloorDivide((long)Math.Floor(centroidY * layout.SourceHeight), layout.Unit) - layout.OriginCellY,
                    0,
                    layout.Gh - 1);
                var chart = layout.ChartOfCell[cellY * layout.Gw + cellX];
                if (chart < 0)
                {
                    // The centroid cell is untouched (only possible on a degenerate triangle): the
                    // first touched cell of the 3x3 neighbourhood.
                    for (var dy = -1; dy <= 1 && chart < 0; dy++)
                    {
                        for (var dx = -1; dx <= 1 && chart < 0; dx++)
                        {
                            var nx = cellX + dx;
                            var ny = cellY + dy;
                            if (nx >= 0 && ny >= 0 && nx < layout.Gw && ny < layout.Gh)
                                chart = layout.ChartOfCell[ny * layout.Gw + nx];
                        }
                    }
                }

                if (chart < 0)
                    return false;
                foreach (var vertex in corners)
                {
                    if (vertexChart[vertex] == -1)
                        vertexChart[vertex] = chart;
                    else if (vertexChart[vertex] != chart)
                        return false;
                }
            }

            return true;
        }

        // The geometric check (the chart layout's counterpart of the repack's compose check): every
        // triangle of every candidate, remapped into the canvas, lies on cells of its own chart's mask,
        // and the masks never overlap. Returns the problem, or null.
        private static string? ValidateAtlasChartLayout(
            IReadOnlyList<AtlasCandidate> candidates,
            SharedAtlasBatch chartBatch,
            TextureAtlasPlan chartPlan,
            List<AtlasChartEntry> entries,
            (int X, int Y)[] positions,
            int unit)
        {
            var gridWidth = chartPlan.Width / unit;
            var gridHeight = chartPlan.Height / unit;
            var owner = new int[gridWidth * gridHeight];
            Array.Fill(owner, -1);
            for (var index = 0; index < entries.Count; index++)
            {
                var mask = entries[index].Mask;
                var (positionX, positionY) = positions[index];
                for (var y = 0; y < mask.Height; y++)
                {
                    for (var x = 0; x < mask.Width; x++)
                    {
                        if (!mask.Get(x, y))
                            continue;
                        var cx = positionX / unit + x;
                        var cy = positionY / unit + y;
                        if (cx >= gridWidth || cy >= gridHeight || owner[cy * gridWidth + cx] != -1)
                            return "chart masks overlap or leave the canvas";
                        owner[cy * gridWidth + cx] = index;
                    }
                }
            }

            // The rectangle pieces the builder composes cover exactly the mask cells, each once.
            var covered = new bool[gridWidth * gridHeight];
            foreach (var placement in chartPlan.Placements)
            {
                if (placement.DestinationX % unit != 0 || placement.DestinationY % unit != 0 ||
                    placement.CropWidth % unit != 0 || placement.CropHeight % unit != 0)
                {
                    return "a piece is not aligned to the packing unit";
                }

                for (var y = placement.DestinationY / unit; y < (placement.DestinationY + placement.CropHeight) / unit; y++)
                {
                    for (var x = placement.DestinationX / unit; x < (placement.DestinationX + placement.CropWidth) / unit; x++)
                    {
                        if (x >= gridWidth || y >= gridHeight || covered[y * gridWidth + x] || owner[y * gridWidth + x] < 0)
                            return "pieces overlap or leave their masks";
                        covered[y * gridWidth + x] = true;
                    }
                }
            }

            for (var cell = 0; cell < owner.Length; cell++)
            {
                if ((owner[cell] >= 0) != covered[cell])
                    return "pieces do not cover their masks";
            }

            var chartBatchInfo = chartBatch.Chart!;
            var candidateByKey = candidates.GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.First());
            foreach (var (key, mapping) in chartBatch.MappingByMesh)
            {
                if (!candidateByKey.TryGetValue(key, out var candidate) ||
                    !chartBatchInfo.Sources.TryGetValue(mapping.SourceId, out var layout))
                {
                    return "member without a chart source";
                }

                if (!TryAssignAtlasChartVertices(candidate, mapping, layout, out var vertexChart))
                    return "vertex claimed by two charts";

                var mesh = candidate.Model.Mesh;
                var islands = candidate.UvIslandNormalization;
                var indices = mesh.IndexList;
                var vertices = mesh.VertexList;
                var coordinates = new double[6];
                for (var i = 0; i + 2 < indices.Length; i += 3)
                {
                    var chart = vertexChart[indices[i]];
                    var (dx, dy) = layout.Translations[chart];
                    var owned = layout.GlobalChartIds[chart];
                    for (var corner = 0; corner < 3; corner++)
                    {
                        int vertex = indices[i + corner];
                        var uv = vertices[vertex].Uv;
                        var sourceX = (double)(uv.X + (islands?.TileOffsetUByVertex[vertex] ?? 0) - mapping.UvOffsetU) * layout.SourceWidth;
                        var sourceY = (double)(uv.Y + (islands?.TileOffsetVByVertex[vertex] ?? 0) - mapping.UvOffsetV) * layout.SourceHeight;
                        coordinates[corner * 2] = (sourceX + dx) / chartPlan.Width;
                        coordinates[corner * 2 + 1] = (sourceY + dy) / chartPlan.Height;
                    }

                    var bad = false;
                    VisitSharedRepackTriangleRows(
                        gridWidth, gridHeight,
                        coordinates[0], coordinates[1], coordinates[2], coordinates[3], coordinates[4], coordinates[5],
                        (row, first, last) =>
                        {
                            for (var x = first; x <= last; x++)
                            {
                                if (owner[row * gridWidth + x] != owned)
                                    bad = true;
                            }
                        });
                    if (bad)
                        return "a triangle leaves its chart";
                }
            }

            return null;
        }

        // Re-lays a bounding-box plan out as charts when that gives smaller atlases (the plan
        // CreateSharedAtlasPlan returns in Charts mode). False: the batch keeps the rectangle layout
        // (the reason is counted in the stats).
        private static bool TryCreateAtlasChartPlan(
            BatchState state,
            IReadOnlyList<AtlasCandidate> candidates,
            (SharedAtlasBatch Batch, TextureAtlasPlan Plan) bboxPlan,
            out (SharedAtlasBatch Batch, TextureAtlasPlan Plan) chartPlan)
        {
            chartPlan = bboxPlan;
            var stats = state.AtlasChartStats;
            bool Fallback(string reason, string? example = null)
            {
                lock (stats.FallbackReasons)
                {
                    stats.FallbackReasons[reason] = stats.FallbackReasons.GetValueOrDefault(reason) + 1;
                    if (example != null)
                        stats.FallbackExamples.TryAdd(reason, example);
                }

                Interlocked.Increment(ref stats.PlansFellBack);
                return false;
            }

            try
            {
                var infos = GetAtlasChartChannelInfos(candidates, bboxPlan);
                if (infos.Count == 0)
                    return Fallback("no channels");
                var layout = BuildAtlasChartBatchLayout(
                    state, candidates, bboxPlan, infos.Min(c => Math.Min(c.ScaleX, c.ScaleY)),
                    infos.Max(c => c.ScaleX), infos.Max(c => c.ScaleY), validate: true);
                if (!layout.Ok)
                    return Fallback(layout.Reason);

                long bboxBytes = 0, chartBytes = 0;
                foreach (var info in infos)
                {
                    if (!TryGetAtlasChartChannelSize(info, layout, out var width, out var height))
                        return Fallback(
                            "canvas size not valid for a channel",
                            $"{info.Slot}: canvas {layout.CanvasWidth}x{layout.CanvasHeight} x scale {info.ScaleX:0.###}x{info.ScaleY:0.###}, unit {layout.Unit}");
                    bboxBytes += CalculateBcnMipChainBytes(info.BboxWidth, info.BboxHeight, info.BytesPerBlock);
                    chartBytes += CalculateBcnMipChainBytes(width, height, info.BytesPerBlock);
                }

                if (chartBytes >= bboxBytes)
                    return Fallback("not smaller");
                chartPlan = (layout.Batch!, layout.Plan!);
                Interlocked.Increment(ref stats.PlansBuilt);
                Interlocked.Add(ref stats.PiecesBuilt, layout.Plan!.Placements.Count);
                Interlocked.Add(ref stats.ChartsBuilt, layout.ChartCount);
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OverflowException)
            {
                return Fallback("exception: " + ex.Message);
            }
        }

        // The mesh's UVs rewritten into the chart canvas (the chart counterpart of the placement
        // TransformUv remap). The candidate's UVs must still be the source texture's.
        private static void RemapCandidateUvsToCharts(
            AtlasCandidate candidate,
            SharedAtlasMeshMapping mapping,
            AtlasChartBatch chartBatch,
            TextureAtlasPlan plan)
        {
            if (!chartBatch.Sources.TryGetValue(mapping.SourceId, out var layout) ||
                !TryAssignAtlasChartVertices(candidate, mapping, layout, out var vertexChart))
            {
                throw new InvalidOperationException(
                    $"Mesh {candidate.Key} has no consistent chart assignment in its chart atlas.");
            }

            var vertices = candidate.Model.Mesh.VertexList;
            var islands = candidate.UvIslandNormalization;
            foreach (var vertexIndex in candidate.Model.Mesh.IndexList.Distinct())
            {
                var chart = vertexChart[vertexIndex];
                if (chart < 0)
                    throw new InvalidOperationException($"Mesh {candidate.Key} vertex {vertexIndex} has no chart.");
                var (dx, dy) = layout.Translations[chart];
                var uv = vertices[vertexIndex].Uv;
                var sourceX = (double)(uv.X + (islands?.TileOffsetUByVertex[vertexIndex] ?? 0) - mapping.UvOffsetU) * layout.SourceWidth;
                var sourceY = (double)(uv.Y + (islands?.TileOffsetVByVertex[vertexIndex] ?? 0) - mapping.UvOffsetV) * layout.SourceHeight;
                vertices[vertexIndex].Uv = new System.Numerics.Vector2(
                    (float)((sourceX + dx) / plan.Width),
                    (float)((sourceY + dy) / plan.Height));
            }
        }

        // Report: the pieces of every built chart atlas page (source texture, crop -> destination), for
        // pixel spot checks of the generated textures.
        private static void RecordAtlasChartPieceLog(
            BatchState state,
            string atlasStem,
            TextureAtlasPlan plan,
            SharedAtlasBatch batch,
            IReadOnlyDictionary<string, string> generatedPaths)
        {
            if (batch.Chart == null)
                return;
            var lines = state.AtlasChartStats.PieceLog;
            lines.Add($"PAGE {atlasStem} canvas={plan.Width}x{plan.Height} " +
                      string.Join(" ", generatedPaths.Select(pair => $"{pair.Key}={pair.Value}")));
            foreach (var source in batch.Sources.Take(4000))
            {
                var placement = plan.Placements.First(p => p.Id == source.Id);
                var sourceSlots = AtlasChannels
                    .Where(c => source.Representative.ResolvedChannels.Contains(c.Slot))
                    .Select(c => $"{c.Slot}={GetTexturePath(source.Representative.MaterialDocument, c.Slot)}");
                lines.Add($"PIECE {placement.SourceWidth}x{placement.SourceHeight} crop={placement.CropX},{placement.CropY},{placement.CropWidth},{placement.CropHeight} " +
                          $"dest={placement.DestinationX},{placement.DestinationY} {string.Join(" ", sourceSlots)}");
            }
        }

        // The value gate's price of a batch under both layouts (cached per candidate set).
        private static AtlasChartPricing GetAtlasChartPricing(
            BatchState state,
            IReadOnlyList<AtlasCandidate> candidates)
        {
            var stats = state.AtlasChartStats;
            var key = BuildAtlasChartBatchKey(candidates);
            if (stats.Pricings.TryGetValue(key, out var cached))
            {
                Interlocked.Increment(ref stats.CacheHits);
                return cached;
            }

            var clock = Stopwatch.StartNew();
            var sharedPlan = CreateSharedAtlasPlan(state, candidates, deduplicateByContent: false);
            var infos = GetAtlasChartChannelInfos(candidates, sharedPlan);
            AtlasChartBatchLayout layout;
            try
            {
                layout = infos.Count == 0
                    ? new AtlasChartBatchLayout { Reason = "no channels" }
                    : BuildAtlasChartBatchLayout(
                        state,
                        candidates,
                        sharedPlan,
                        infos.Min(c => Math.Min(c.ScaleX, c.ScaleY)),
                        infos.Max(c => c.ScaleX),
                        infos.Max(c => c.ScaleY),
                        validate: false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OverflowException)
            {
                layout = new AtlasChartBatchLayout { Reason = ex.Message };
            }

            var bboxBySlot = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var chartBySlot = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var info in infos)
            {
                var bboxBytes = CalculateBcnMipChainBytes(info.BboxWidth, info.BboxHeight, info.BytesPerBlock);
                var chartBytes = bboxBytes;
                if (TryGetAtlasChartChannelSize(info, layout, out var width, out var height))
                    chartBytes = Math.Min(bboxBytes, CalculateBcnMipChainBytes(width, height, info.BytesPerBlock));
                bboxBySlot[info.Slot] = bboxBytes;
                chartBySlot[info.Slot] = chartBytes;
            }

            var pricing = new AtlasChartPricing
            {
                BboxBytes = bboxBySlot.Values.Sum(),
                ChartBytes = chartBySlot.Values.Sum(),
                BboxBytesBySlot = bboxBySlot,
                ChartBytesBySlot = chartBySlot,
                Layout = layout,
                CandidateCount = candidates.Count,
            };
            stats.Pricings[key] = pricing;
            Interlocked.Increment(ref stats.Evaluations);
            Interlocked.Add(ref stats.Ticks, clock.ElapsedTicks);
            return pricing;
        }

        private static void AppendAtlasChartLayoutReport(StringBuilder sb, BatchState state)
        {
            if (state.AtlasLayout == PackOptimizerAtlasLayout.Bbox)
                return;

            var stats = state.AtlasChartStats;
            sb.AppendLine();
            sb.AppendLine("Atlas chart layout");
            sb.AppendLine("------------------");
            sb.AppendLine($"Mode: {state.AtlasLayout}. Chart pricing evaluations: {stats.Evaluations:N0} distinct batches ({stats.CacheHits:N0} cache hits), " +
                          $"{stats.Ticks * 1.0 / Stopwatch.Frequency:0.0} s.");
            if (state.AtlasLayout == PackOptimizerAtlasLayout.Charts)
            {
                sb.AppendLine(
                    $"Chart atlases built: {stats.PlansBuilt:N0} plans ({stats.ChartsBuilt:N0} charts, {stats.PiecesBuilt:N0} rectangle pieces); " +
                    $"kept the rectangle layout: {stats.PlansFellBack:N0}.");
                foreach (var (reason, count) in stats.FallbackReasons.OrderByDescending(x => x.Value))
                    sb.AppendLine($"  rectangle fallback: {reason}: {count:N0}" +
                                  (stats.FallbackExamples.TryGetValue(reason, out var example) ? $" (e.g. {example})" : string.Empty));
            }

            if (stats.PieceLog.Count != 0)
            {
                sb.AppendLine("Chart atlas pieces (PAGE lines: generated textures; PIECE lines: layout size, source crop in layout px, destination in canvas px, source textures)");
                foreach (var line in stats.PieceLog)
                    sb.AppendLine("  " + line);
            }

            var all = stats.Pricings.Values.ToList();
            var chartOk = all.Where(p => p.Layout is { Ok: true }).ToList();
            sb.AppendLine(
                $"Every batch the gate evaluated (accepted and rejected, subsets included): {all.Count:N0}; chart canvas smaller than the rectangle layout for {chartOk.Count:N0}; " +
                $"generated BCn rectangles {FormatMiB(all.Sum(p => p.BboxBytes))} -> charts {FormatMiB(all.Sum(p => p.ChartBytes))}.");
            sb.AppendLine(
                $"Layout pixels (base layout units) rectangles {chartOk.Sum(p => p.Layout!.BboxLayoutPixels):N0} (power-of-two canvas), summed crop+padding rectangles " +
                $"{chartOk.Sum(p => p.Layout!.BboxCropPixels):N0}, chart masks {chartOk.Sum(p => p.Layout!.ChartLayoutPixels):N0}, chart canvas {chartOk.Sum(p => (long)p.Layout!.CanvasWidth * p.Layout.CanvasHeight):N0} (batches with a chart win).");
            var reasons = all.Where(p => p.Layout is { Ok: false })
                .GroupBy(p => p.Layout!.Reason)
                .OrderByDescending(g => g.Count());
            foreach (var group in reasons)
                sb.AppendLine($"  kept rectangles: {group.Key}: {group.Count():N0} batch(es)");

            sb.AppendLine("Accepted batches (final): bbox canvas -> chart canvas (layout px), sources, charts, filled sources, BCn bbox -> charts");
            long acceptedBbox = 0, acceptedChart = 0;
            var rows = 0;
            foreach (var acceptedKey in stats.AcceptedKeys.OrderBy(x => x, StringComparer.Ordinal))
            {
                if (!stats.Pricings.TryGetValue(acceptedKey, out var pricing))
                    continue;
                acceptedBbox += pricing.BboxBytes;
                acceptedChart += pricing.ChartBytes;
                var layout = pricing.Layout!;
                if (rows++ < 400)
                {
                    sb.AppendLine(
                        $"  {pricing.CandidateCount,4} parts, sources {layout.SourceCount,3}, bbox px {layout.BboxLayoutPixels,11:N0} -> " +
                        (layout.Ok
                            ? $"chart canvas {layout.CanvasWidth}x{layout.CanvasHeight} ({(long)layout.CanvasWidth * layout.CanvasHeight:N0}), "
                            : $"kept ({layout.Reason}), ") +
                        $"masks {layout.ChartLayoutPixels:N0} px, charts {layout.ChartCount}, filled {layout.FilledSources}, " +
                        $"{FormatMiB(pricing.BboxBytes)} -> {FormatMiB(pricing.ChartBytes)}");
                }
            }

            sb.AppendLine($"Accepted batches total: {stats.AcceptedKeys.Count:N0}; BCn rectangles {FormatMiB(acceptedBbox)} -> charts {FormatMiB(acceptedChart)}.");
        }
    }
}
