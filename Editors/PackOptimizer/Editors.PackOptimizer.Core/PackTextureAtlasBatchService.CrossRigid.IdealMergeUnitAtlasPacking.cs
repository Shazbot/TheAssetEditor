using System.Diagnostics;
using System.Xml;

namespace Editors.PackOptimizer.Core
{
    public sealed partial class PackTextureAtlasBatchService
    {
        // REPORT-ONLY page-packing variants of the unit-wide atlas estimate
        // (IdealMergeUnitAtlas). Nothing here feeds selection, gating,
        // emission or atlas logic; pack output is unchanged.
        //
        // The existing estimate fits a unit when the bounding-box crop plan
        // fits one 4096 page and only prices the charts. These variants use
        // the chart canvas itself as the page: a unit fits natively when the
        // chart mask packer finds a canvas within one page (base-colour layout
        // pixels, every channel at its own ratio within 4096). Four packings:
        //   charts          the 8-connected UV0 coverage components, boxes that
        //                   touch merged (the existing chart layout);
        //   + rotation      charts of textures that are rotation-eligible may
        //                   turn 90 degrees (the repack's mask packer and its
        //                   per-material rules);
        //   + islands       every 8-connected component of the coverage grid
        //                   is a piece of its own (no box merge);
        //   + both.
        // Each variant is the smallest canvas over the candidates it covers,
        // the charts candidate included, so no variant is ever worse than
        // charts alone.
        //
        // Approximations: the 256-grid coverage cannot separate islands that
        // touch in cell space (16 px per cell on a 4096 texture) and carries no
        // triangle data, so the island pieces are the connected components of
        // the grid and a lower bound of the real mesh-island gain (the repack's
        // own island layout needs the meshes). The repack's island fill-ratio
        // pre-screen (SharedRepackIslandMaximumFill) is applied to skip
        // hopeless island packs. Rotation eligibility is per base texture: its
        // materials (denied shader, flow shader, direction/dissolve slot,
        // dissolve scale, anisotropic blood scale; emissive materials are
        // already excluded from the atlas), a square texture, and equal
        // U/V channel scale across the unit's channels. BC1-5 chart turns are
        // lossless, a BC7 chart would be re-encoded: irrelevant for bytes.

        internal enum UnitAtlasPacking
        {
            Charts = 0,
            Rotation = 1,
            Islands = 2,
            Both = 3,
        }

        // The canvas of one packing variant at one source mip, with the piece
        // statistics of the layout it chose.
        internal sealed record UnitAtlasPackedCanvas(
            int Width,
            int Height,
            int Pieces,
            // Pieces whose source texture may rotate.
            int Rotatable,
            // Pieces the packer actually turned.
            int Rotated,
            // Blocked pieces by reason.
            IReadOnlyDictionary<string, int> Blocked,
            bool IslandPieces);

        // Planned false: the chart layout could not be planned at all (no
        // coverage cells, packing unit above 256); the bounding-box plan then
        // decides, as the existing estimate does.
        internal sealed record UnitAtlasPackedSet(
            UnitAtlasPackedCanvas?[] Variants,
            bool Planned = true);

        // Memo (the four variants of one material set at one mip are one
        // plan) and timing of the extra packing work.
        internal sealed class UnitAtlasPackedCache
        {
            public Dictionary<string, UnitAtlasPackedSet> Sets { get; } =
                new(StringComparer.Ordinal);
            public long PackTicks;
            public int Plans;
        }

        internal const string UnitAtlasBlockNonSquare = "non-square reference texture";
        internal const string UnitAtlasBlockAxisScale = "unequal channel U/V scale";
        internal const string UnitAtlasBlockUnknownShader = "unknown shader";
        internal const string UnitAtlasBlockDeniedShader = "denied shader (UV derivatives / terrain / vegetation)";
        internal const string UnitAtlasBlockFlow = "flow shader compensation";
        internal const string UnitAtlasBlockDirection = "direction or dissolve slot";
        internal const string UnitAtlasBlockDissolveScale = "dissolve scale compensation";
        internal const string UnitAtlasBlockBlood = "anisotropic blood scale";

        // Null when the charts of a material may be packed rotated (the
        // repack's GetSharedRepackRotationBlock on the material document).
        internal static string? GetCrossRigidSharedAtlasRotationBlock(
            XmlDocument document,
            string shader)
        {
            if (IsSharedRepackRotationDeniedShader(shader))
            {
                var name = GetSharedRepackShaderName(shader);
                return name.Length == 0
                    ? UnitAtlasBlockUnknownShader
                    : $"{UnitAtlasBlockDeniedShader}: {name}";
            }

            if (IsSharedRepackFlowShader(shader))
                return $"{UnitAtlasBlockFlow}: {GetSharedRepackShaderName(shader)}";
            var textures = document.SelectNodes("/material/textures/texture");
            if (textures != null)
            {
                foreach (XmlNode node in textures)
                {
                    // Only real textures count, as in the repack (a slot that
                    // names a placeholder or a non-dds file binds nothing).
                    if (!IsTextureDownscaleTexturePath(Normalize(
                            node.SelectSingleNode("source")?.InnerText ??
                            node.InnerText)))
                    {
                        continue;
                    }

                    var slot = GetTextureSlot(node);
                    if (IsSharedRepackDirectionSlot(slot) ||
                        slot.Contains("dissolve", StringComparison.OrdinalIgnoreCase))
                    {
                        return $"{UnitAtlasBlockDirection}: {slot.ToLowerInvariant()}";
                    }
                }
            }

            var parameters = document.SelectNodes("/material/params/param");
            if (parameters != null)
            {
                foreach (XmlNode node in parameters)
                {
                    var name = node.SelectSingleNode("name")?.InnerText.Trim() ??
                               string.Empty;
                    if (name.Equals(
                            SharedRepackDissolveScaleParameter,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return UnitAtlasBlockDissolveScale;
                    }

                    if (name.Equals(
                            SharedRepackBloodScaleParameter,
                            StringComparison.OrdinalIgnoreCase) &&
                        TryParseSharedRepackFloats(
                            node.SelectSingleNode("value")?.InnerText ?? string.Empty,
                            2,
                            out var values) &&
                        values[0] != values[1])
                    {
                        return UnitAtlasBlockBlood;
                    }
                }
            }

            return null;
        }

        // The four packings of one unit's sources at one mip. blocks: per
        // source, why its charts may not rotate (null = they may).
        internal static UnitAtlasPackedSet PlanCrossRigidUnitAtlasPackedSet(
            IReadOnlyList<(int Width, int Height, ulong[]? Grid)> sources,
            IReadOnlyList<string?> blocks,
            double minimumScale,
            double maximumScaleX,
            double maximumScaleY)
        {
            var none = new UnitAtlasPackedSet(new UnitAtlasPackedCanvas?[4], false);
            if (sources.Count == 0 ||
                minimumScale <= 0 ||
                minimumScale >= double.MaxValue / 2 ||
                maximumScaleX <= 0 ||
                maximumScaleY <= 0)
            {
                return none;
            }

            var unit = AtlasChartFineCell;
            while (unit * minimumScale < 4)
                unit <<= 1;
            var largest = sources.Max(source =>
                Math.Max(source.Width, source.Height));
            while ((largest + unit - 1) / unit > AtlasChartMaximumCoarseGrid)
                unit <<= 1;
            if (unit > 256)
                return none;

            // One page: the base canvas such that every channel stays within
            // PackAtlasMaxSize, and never beyond a 4096 page itself.
            var limitWidth = (int)(Math.Floor(
                PackAtlasMaxSize / maximumScaleX / unit) * unit);
            var limitHeight = (int)(Math.Floor(
                PackAtlasMaxSize / maximumScaleY / unit) * unit);
            var pageCells = PackAtlasMaxSize / unit * unit;
            var canvasWidth = Math.Min(limitWidth, pageCells);
            var canvasHeight = Math.Min(limitHeight, pageCells);
            if (canvasWidth <= 0 || canvasHeight <= 0)
                return none;

            var cellSets = BuildCrossRigidSharedAtlasChartCells(sources, unit);
            var charts = new List<AtlasChartEntry>();
            var islands = new List<AtlasChartEntry>();
            long occupiedCells = 0;
            for (var id = 0; id < cellSets.Count; id++)
            {
                var set = cellSets[id];
                AddAtlasChartEntries(
                    id,
                    set.Cells,
                    set.Width,
                    set.Height,
                    new int[set.Cells.Length],
                    charts);
                AddAtlasChartEntries(
                    id,
                    set.Cells,
                    set.Width,
                    set.Height,
                    new int[set.Cells.Length],
                    islands,
                    mergeBoxes: false);
                occupiedCells += set.Cells.Count(cell => cell);
            }

            if (charts.Count == 0)
                return none;

            var areaLimit = (long)canvasWidth * canvasHeight + 1;
            UnitAtlasPackedCanvas? Pack(
                List<AtlasChartEntry> entries,
                bool rotate,
                bool islandPieces,
                long budget)
            {
                var masks = entries.Select(entry => entry.Mask).ToList();
                if (masks.Max(mask => mask.Width) * unit > canvasWidth ||
                    masks.Max(mask => mask.Height) * unit > canvasHeight)
                {
                    return null;
                }

                var mayRotate = entries
                    .Select(entry => blocks[entry.SourceId] == null)
                    .ToArray();
                if (rotate && !mayRotate.Contains(true))
                    return null;
                var rotated = new bool[masks.Count];
                if (!SharedRepackMaskPacker.TryPackMinimumTrimmedCanvas(
                        masks,
                        unit,
                        canvasWidth,
                        canvasHeight,
                        (right, bottom) => (right, bottom),
                        AtlasChartTrimmedWidths,
                        areaLimit,
                        new SharedRepackSimBudget(budget),
                        out var width,
                        out var height,
                        out _,
                        rotate ? mayRotate : null,
                        rotate ? rotated : null))
                {
                    return null;
                }

                var blocked = new SortedDictionary<string, int>(
                    StringComparer.Ordinal);
                foreach (var entry in entries)
                {
                    if (blocks[entry.SourceId] is { } reason)
                        blocked[reason] = blocked.GetValueOrDefault(reason) + 1;
                }

                return new UnitAtlasPackedCanvas(
                    width,
                    height,
                    entries.Count,
                    mayRotate.Count(flag => flag),
                    rotated.Count(flag => flag),
                    blocked,
                    islandPieces);
            }

            static UnitAtlasPackedCanvas? Best(
                params UnitAtlasPackedCanvas?[] candidates)
                => candidates
                    .Where(candidate => candidate != null)
                    .OrderBy(candidate => (long)candidate!.Width * candidate.Height)
                    .FirstOrDefault();

            var chartsOnly = Pack(charts, false, false, AtlasChartPackBudget);
            var rotation = Pack(charts, true, false, SharedRepackMaskSimBudget);
            UnitAtlasPackedCanvas? islandsOnly = null;
            UnitAtlasPackedCanvas? islandsRotated = null;
            var screened = chartsOnly != null &&
                           occupiedCells * (double)unit * unit >=
                           SharedRepackIslandMaximumFill *
                           chartsOnly.Width * chartsOnly.Height;
            if (!screened &&
                islands.Count != 0 &&
                islands.Count <= SharedRepackMaximumCharts)
            {
                islandsOnly = Pack(islands, false, true, SharedRepackMaskSimBudget);
                islandsRotated = Pack(islands, true, true, SharedRepackMaskSimBudget);
            }

            return new UnitAtlasPackedSet(
            [
                chartsOnly,
                Best(chartsOnly, rotation),
                Best(chartsOnly, islandsOnly),
                Best(chartsOnly, rotation, islandsOnly, islandsRotated),
            ]);
        }

        // Cost of a component at the chart canvas of one packing variant.
        private static SharedAtlasComponentCost CostCrossRigidUnitAtlasPacked(
            string[] materials,
            SharedAtlasMaterial[] infos,
            (string Path, SharedAtlasTexture Info)[] sized,
            SharedAtlasCostInput input,
            UnitAtlasPacking packing,
            (bool Fits, int Width, int Height) boundingBox,
            Func<int, int, int, int, double[]?, long> bytesWithChart)
        {
            var channelCount = AtlasChannels.Count(channel => infos.Any(info =>
                info.Textures.Any(texture => texture.Slot.Equals(
                    channel.Slot,
                    StringComparison.OrdinalIgnoreCase))));
            SharedAtlasComponentCost NoFit()
                => new(materials, false, false, 0, 0, 0, 0, channelCount);

            var key = input.MipShift + "|" +
                      string.Join("\u001f", materials);
            UnitAtlasPackedSet? set = null;
            var cache = input.PackedCache;
            if (cache == null || !cache.Sets.TryGetValue(key, out set))
            {
                var start = Stopwatch.GetTimestamp();
                var scales = new[] { double.MaxValue, 0.0, 0.0 };
                bytesWithChart(PackAtlasMaxSize, PackAtlasMaxSize, 0, 0, scales);
                var unequal = Math.Abs(scales[1] - scales[2]) > 1e-9;
                var blocks = sized.Select(item =>
                {
                    if (item.Info.Width != item.Info.Height)
                        return UnitAtlasBlockNonSquare;
                    if (unequal)
                        return UnitAtlasBlockAxisScale;
                    return infos
                        .Where(info => info.Textures.Any(texture =>
                            texture.Slot.Equals(
                                "t_xml_base_colour",
                                StringComparison.OrdinalIgnoreCase) &&
                            texture.Path.Equals(
                                item.Path,
                                StringComparison.OrdinalIgnoreCase)))
                        .Select(info => info.RotationBlock)
                        .FirstOrDefault(reason => reason != null);
                }).ToArray();
                set = PlanCrossRigidUnitAtlasPackedSet(
                    sized.Select(item => (
                            ShiftCrossRigidSharedAtlasSize(
                                item.Info.Width,
                                input.MipShift),
                            ShiftCrossRigidSharedAtlasSize(
                                item.Info.Height,
                                input.MipShift),
                            GetCrossRigidSharedAtlasChartGrid(
                                input,
                                item.Path,
                                item.Info)))
                        .ToArray(),
                    blocks,
                    scales[0],
                    scales[1],
                    scales[2]);
                if (cache != null)
                {
                    cache.Sets[key] = set;
                    cache.PackTicks += Stopwatch.GetTimestamp() - start;
                    cache.Plans++;
                }
            }

            var canvas = set.Variants[(int)packing];
            if (!set.Planned)
            {
                if (!boundingBox.Fits)
                    return NoFit();
                var boxBytes = bytesWithChart(
                    boundingBox.Width,
                    boundingBox.Height,
                    0,
                    0,
                    null);
                return new SharedAtlasComponentCost(
                    materials,
                    true,
                    true,
                    boundingBox.Width,
                    boundingBox.Height,
                    boxBytes,
                    boxBytes,
                    channelCount);
            }

            if (canvas == null)
                return NoFit();
            var bytes = bytesWithChart(canvas.Width, canvas.Height, 0, 0, null);
            var chartBytes = bytesWithChart(
                canvas.Width,
                canvas.Height,
                canvas.Width,
                canvas.Height,
                null);
            return new SharedAtlasComponentCost(
                materials,
                true,
                true,
                canvas.Width,
                canvas.Height,
                bytes,
                bytes,
                channelCount,
                0,
                chartBytes,
                canvas.Width,
                canvas.Height,
                canvas);
        }

        private static string DescribeUnitAtlasPacking(
            UnitAtlasPacking packing)
            => packing switch
            {
                UnitAtlasPacking.Charts => "charts (canvas fit)",
                UnitAtlasPacking.Rotation => "charts + rotation",
                UnitAtlasPacking.Islands => "charts + island pieces",
                _ => "charts + rotation + island pieces",
            };

        // The report section: the same unit rows and totals as the existing
        // scope for each packing variant, on the all-pieces scope.
        private static List<string> BuildCrossRigidUnitAtlasPackingLines(
            UnitAtlasUnit[] units,
            SharedAtlasCostInput baseInput,
            SharedAtlasScenarioInput scenarioBase,
            Func<string, long> wsGeometry,
            double baselineTotal,
            double geometryBudgetBytes,
            double textureBudgetBytes,
            Func<double, int, string> mib,
            Func<double, string> pct,
            Func<double, string> perf)
        {
            var lines = new List<string>();
            var total = Stopwatch.StartNew();
            var cache = new UnitAtlasPackedCache();
            lines.Add(
                "    ---- packing variants (all pieces; fit = the chart canvas itself within one " +
                "4096 page, not the bounding-box crop plan the lines above use): charts / " +
                "+ rotation / + island pieces / + both; each variant is the smallest canvas " +
                "over the candidates it covers, so never worse than charts; rotation by the " +
                "repack's rules (see the rotation lines), island pieces = 8-connected " +
                "components of the 256-grid coverage (lower bound of mesh islands) ----");
            foreach (var packing in new[]
                     {
                         UnitAtlasPacking.Charts,
                         UnitAtlasPacking.Rotation,
                         UnitAtlasPacking.Islands,
                         UnitAtlasPacking.Both,
                     })
            {
                var name = DescribeUnitAtlasPacking(packing);
                var input = baseInput with
                {
                    PackingMode = packing,
                    PackedCache = cache,
                };
                var fitCache = new Dictionary<string, UnitAtlasFit>(
                    StringComparer.Ordinal);
                var prepared = units
                    .Select(unit => PrepareCrossRigidUnitAtlas(
                        unit,
                        UnitAtlasScope.AllPieces,
                        input,
                        fitCache))
                    .ToArray();
                var standalone = prepared.ToDictionary(
                    unit => unit.Unit.Id,
                    unit => unit.IsUsable
                        ? RunCrossRigidUnitAtlas([unit], input, scenarioBase, wsGeometry)
                        : UnitAtlasRunResult.Empty,
                    StringComparer.Ordinal);
                lines.Add($"    ---- packing variant: {name} ----");
                lines.Add(
                    "    packing rows (pieces = charts or island pieces of the chosen " +
                    "layout, rot-ok = pieces whose texture may rotate, rotated = turned by " +
                    "the packer, blocked = pieces by reason, pages = native 4096 pages, " +
                    "shift = uniform downscale to fit one page, atlas g/s = global / " +
                    "scenario bytes, draws = reachable T1):");
                var pieces = 0;
                var rotatable = 0;
                var rotated = 0;
                var blocked = new SortedDictionary<string, int>(
                    StringComparer.Ordinal);
                foreach (var unit in prepared)
                {
                    var run = standalone[unit.Unit.Id];
                    var fit = unit.Fit;
                    string fitText;
                    string pieceText = "n/a";
                    if (fit == null)
                    {
                        fitText = "pages n/a";
                    }
                    else if (!fit.Fits)
                    {
                        fitText = $"pages >={fit.NativePages}, no fit at shift {fit.MipShift}";
                    }
                    else
                    {
                        fitText =
                            $"pages {(fit.NativePagesIsLowerBound ? "~" : string.Empty)}{fit.NativePages}, " +
                            $"fits one page {(fit.MipShift == 0 ? "natively" : $"at shift {fit.MipShift}")}, " +
                            $"shift {fit.MipShift}, canvas {fit.Cost!.PageWidth}x{fit.Cost.PageHeight}";
                        if (fit.Cost.Packed is { } packed)
                        {
                            pieces += packed.Pieces;
                            rotatable += packed.Rotatable;
                            rotated += packed.Rotated;
                            foreach (var (reason, count) in packed.Blocked)
                                blocked[reason] = blocked.GetValueOrDefault(reason) + count;
                            pieceText =
                                $"pieces {packed.Pieces}{(packed.IslandPieces ? " (island)" : string.Empty)}, " +
                                $"rot-ok {packed.Rotatable} " +
                                $"({(packed.Pieces == 0 ? 0 : 100.0 * packed.Rotatable / packed.Pieces):0.#}%), " +
                                $"rotated {packed.Rotated}, blocked " +
                                (packed.Blocked.Count == 0
                                    ? "none"
                                    : string.Join(
                                        ", ",
                                        packed.Blocked.Select(entry =>
                                            $"{entry.Key} {entry.Value}")));
                        }
                    }

                    lines.Add(
                        $"      packing row | {name} | {unit.Unit.VmdPath} | " +
                        $"{unit.Unit.Attachment} | cfg {unit.Unit.ConfigurationCount} | " +
                        $"{fitText} | atlas g {mib(run.AtlasGlobalBytes, 2)} s " +
                        $"{mib(run.AtlasScenarioBytes, 2)} | draws {run.Draws:0.###} | {pieceText}");
                }

                lines.Add(
                    $"    [{name}] rotation eligibility (units that fit): pieces {pieces:N0}, " +
                    $"rotation-eligible {rotatable:N0} " +
                    $"({(pieces == 0 ? 0 : 100.0 * rotatable / pieces):0.#}%), turned by the " +
                    $"packer {rotated:N0}; blocked: " +
                    (blocked.Count == 0
                        ? "none"
                        : string.Join(
                            ", ",
                            blocked.Select(entry => $"{entry.Key} {entry.Value:N0}"))));

                var kept = FilterCrossRigidUnitAtlasUnits(
                        units,
                        CrossRigidUnitAtlasReportLimit)
                    .Select(unit => prepared.First(item => item.Unit.Id == unit.Id))
                    .ToArray();
                foreach (var line in BuildCrossRigidUnitAtlasLimitLines(
                             CrossRigidUnitAtlasReportLimit,
                             kept,
                             standalone,
                             input,
                             scenarioBase,
                             wsGeometry,
                             baselineTotal,
                             geometryBudgetBytes,
                             textureBudgetBytes,
                             mib,
                             pct,
                             perf))
                {
                    lines.Add(line.Replace(
                        "    [cfg <= ",
                        $"    [{name}, cfg <= ",
                        StringComparison.Ordinal));
                }
            }

            lines.Add(
                $"    packing variants analysis time: {total.Elapsed.TotalSeconds:0.00} s " +
                "in total (fits, unit runs, budget sweeps of the four variants), of which " +
                $"{TimeSpan.FromTicks(cache.PackTicks * TimeSpan.TicksPerSecond / Stopwatch.Frequency).TotalSeconds:0.00} s " +
                $"packing the charts / rotation / island candidates ({cache.Plans:N0} " +
                "plans, one per material set and mip, shared by the four variants)");
            return lines;
        }
    }
}
