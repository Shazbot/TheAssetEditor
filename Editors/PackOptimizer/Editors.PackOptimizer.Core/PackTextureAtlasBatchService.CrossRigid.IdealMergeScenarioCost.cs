using System.Xml;
using Editors.ImportExport.TextureAtlas;

namespace Editors.PackOptimizer.Core
{
    public sealed partial class PackTextureAtlasBatchService
    {
        // REPORT-ONLY scenario accounting of the Phase 0 shared-atlas model
        // (IdealMergeNetCost). Nothing here feeds selection, gating, emission
        // or atlas logic.
        //
        // Phase 0 priced the atlas in GLOBAL terms (bytes summed pack-wide, a
        // vanilla texture never retired). The per-rigid atlas value gate prices
        // in SCENARIO terms: bytes weighted by the probability the asset is
        // resident in the modelled battle (ArmyResidencyModel). This file
        // re-prices the same components with the gate's machinery:
        //  * atlas cost  = atlas bytes x GetExpectedArmyResidentProbability of
        //    the WSModels (and their VMD roots) of the payloads using it;
        //  * retirement  = texture bytes x (resident probability now - after),
        //    through GetExpectedArmySourceTextureConsumerProbability on the
        //    consumer projection of EVERY reference to the texture (pack
        //    units, other mods, vanilla units in the scenario). A consumer
        //    stays a consumer for the share of its configuration probability
        //    that no accepted payload covers (the source rigids kept for
        //    uncovered variant combinations), and for every use that is not
        //    an atlased material;
        //  * lost repack = the Phase 0 lost-repack bytes x
        //    AtlasRepackChargeScale x the texture's resident probability;
        //  * chart atlas = the repack's chart mask packer on the measured
        //    UV0 coverage grid of each texture (bbox bytes kept alongside).
        //
        // Draws are unchanged: the Phase 0 payload savings, expected army
        // draws (see CROSS_RIGID_FINDINGS.md for the unit comparison with the
        // per-rigid atlas gate).

        internal static readonly double[] CrossRigidSharedAtlasScenarioBudgetsMiB =
            [0.1, 0.25, 0.5, 1.0];

        private const int SharedAtlasCoverageGridSize = 256;

        // ---- Chart layout on the coverage grid ----

        private static ulong[]? GetCrossRigidSharedAtlasChartGrid(
            SharedAtlasCostInput input,
            string texturePath,
            SharedAtlasTexture info)
            => info.CropFraction == null || input.GetCoverageGrid == null
                ? null
                : input.GetCoverageGrid(texturePath);

        // The canvas (layout pixels of the base-colour layout) the chart mask
        // packer needs for the textures' used cells, or null when the charts
        // do not give a canvas smaller than the bounding-box page. A source
        // without a measured grid (tiled, unassessed) is one filled chart.
        // Approximation: the 256x256 coverage grid is coarser than the real
        // candidate cell extraction (16 layout pixels per cell on a 4096
        // texture against 8), so a chart can be slightly larger than the real
        // one; rotation and island pieces are not used (as in the real layout).
        internal static (int Width, int Height)?
            TryPlanCrossRigidSharedAtlasChartPage(
                IReadOnlyList<(int Width, int Height, ulong[]? Grid)> sources,
                double minimumScale,
                double maximumScaleX,
                double maximumScaleY,
                int bboxWidth,
                int bboxHeight)
        {
            if (sources.Count == 0 ||
                minimumScale <= 0 ||
                minimumScale >= double.MaxValue / 2 ||
                maximumScaleX <= 0 ||
                maximumScaleY <= 0 ||
                bboxWidth <= 0 ||
                bboxHeight <= 0)
            {
                return null;
            }

            var unit = AtlasChartFineCell;
            while (unit * minimumScale < 4)
                unit <<= 1;
            var largest = sources.Max(source =>
                Math.Max(source.Width, source.Height));
            while ((largest + unit - 1) / unit > AtlasChartMaximumCoarseGrid)
                unit <<= 1;
            if (unit > 256)
                return null;

            var entries = new List<AtlasChartEntry>();
            var cellSets = BuildCrossRigidSharedAtlasChartCells(sources, unit);
            for (var id = 0; id < cellSets.Count; id++)
            {
                AddAtlasChartEntries(
                    id,
                    cellSets[id].Cells,
                    cellSets[id].Width,
                    cellSets[id].Height,
                    new int[cellSets[id].Cells.Length],
                    entries);
            }

            if (entries.Count == 0)
                return null;
            var masks = entries.Select(entry => entry.Mask).ToList();
            var limitWidth = (int)(Math.Floor(
                PackAtlasMaxSize / maximumScaleX / unit) * unit);
            var limitHeight = (int)(Math.Floor(
                PackAtlasMaxSize / maximumScaleY / unit) * unit);
            var canvasWidth = Math.Min(
                RoundUpToMultiple(Math.Min(bboxWidth * 2, 8192), unit),
                limitWidth);
            var canvasHeight = Math.Min(
                RoundUpToMultiple(Math.Min(bboxHeight * 2, 8192), unit),
                limitHeight);
            if (canvasWidth <= 0 ||
                canvasHeight <= 0 ||
                masks.Max(mask => mask.Width) * unit > canvasWidth ||
                masks.Max(mask => mask.Height) * unit > canvasHeight)
            {
                return null;
            }

            if (!SharedRepackMaskPacker.TryPackMinimumTrimmedCanvas(
                    masks,
                    unit,
                    canvasWidth,
                    canvasHeight,
                    (right, bottom) => (right, bottom),
                    AtlasChartTrimmedWidths,
                    (long)bboxWidth * bboxHeight,
                    new SharedRepackSimBudget(AtlasChartPackBudget),
                    out var trimmedWidth,
                    out var trimmedHeight,
                    out _))
            {
                return null;
            }

            return (trimmedWidth, trimmedHeight);
        }

        // The touched cells (unit layout pixels per cell) of each source from
        // its 256x256 UV0 coverage grid; a source without a grid is one filled
        // chart.
        private static List<(bool[] Cells, int Width, int Height)>
            BuildCrossRigidSharedAtlasChartCells(
                IReadOnlyList<(int Width, int Height, ulong[]? Grid)> sources,
                int unit)
        {
            const int size = SharedAtlasCoverageGridSize;
            const int words = size / 64;
            var result = new List<(bool[] Cells, int Width, int Height)>();
            for (var id = 0; id < sources.Count; id++)
            {
                var (width, height, grid) = sources[id];
                var fullWidth = Math.Max(1, (width + unit - 1) / unit);
                var fullHeight = Math.Max(1, (height + unit - 1) / unit);

                (int X0, int X1, int Y0, int Y1) Range(int cx, int cy)
                {
                    var x0 = (int)((long)cx * width / size / unit);
                    var x1 = (int)((((long)(cx + 1) * width + size - 1) / size - 1)
                                   / unit);
                    var y0 = (int)((long)cy * height / size / unit);
                    var y1 = (int)((((long)(cy + 1) * height + size - 1) / size - 1)
                                   / unit);
                    return (
                        Math.Min(x0, fullWidth - 1),
                        Math.Clamp(x1, x0, fullWidth - 1),
                        Math.Min(y0, fullHeight - 1),
                        Math.Clamp(y1, y0, fullHeight - 1));
                }

                bool IsSet(int cx, int cy)
                    => (grid![cy * words + (cx >> 6)] >> (cx & 63) & 1UL) != 0;

                int minX = int.MaxValue, minY = int.MaxValue;
                int maxX = -1, maxY = -1;
                if (grid != null && grid.Length >= size * words)
                {
                    for (var cy = 0; cy < size; cy++)
                    {
                        for (var cx = 0; cx < size; cx++)
                        {
                            if (!IsSet(cx, cy))
                                continue;
                            var r = Range(cx, cy);
                            minX = Math.Min(minX, r.X0);
                            maxX = Math.Max(maxX, r.X1);
                            minY = Math.Min(minY, r.Y0);
                            maxY = Math.Max(maxY, r.Y1);
                        }
                    }
                }

                bool[] cells;
                int cellsWidth, cellsHeight;
                if (maxX < 0)
                {
                    cellsWidth = fullWidth;
                    cellsHeight = fullHeight;
                    cells = new bool[cellsWidth * cellsHeight];
                    Array.Fill(cells, true);
                }
                else
                {
                    cellsWidth = maxX - minX + 1;
                    cellsHeight = maxY - minY + 1;
                    cells = new bool[cellsWidth * cellsHeight];
                    for (var cy = 0; cy < size; cy++)
                    {
                        for (var cx = 0; cx < size; cx++)
                        {
                            if (!IsSet(cx, cy))
                                continue;
                            var r = Range(cx, cy);
                            for (var y = r.Y0; y <= r.Y1; y++)
                            {
                                for (var x = r.X0; x <= r.X1; x++)
                                    cells[(y - minY) * cellsWidth + (x - minX)] = true;
                            }
                        }
                    }
                }

                result.Add((cells, cellsWidth, cellsHeight));
            }


            return result;
        }

        // ---- Scenario types ----

        // One texture as the scenario sees it. RetainedReason non-null: its
        // residency is not modelled as displaceable (direct VMD reference,
        // non-material mention), so it earns no credit. Displaceable: the
        // WSModels that consume it through a material and can move to the
        // atlas; every other consumer (embedded rigid materials, fallback VMD
        // roots) is inside Probability and never moves. Probability(null) is
        // the current resident probability; Probability(weights) the one with
        // each displaceable consumer scaled by its remaining share. Resolved
        // false: a consumer has no unit mapping (the gate then keeps the
        // texture fully resident on both sides).
        internal sealed record SharedAtlasScenarioTexture(
            long Bytes,
            bool Vanilla,
            string? RetainedReason,
            IReadOnlyCollection<string> Displaceable,
            Func<IReadOnlyDictionary<string, double>?,
                (double Probability, bool Resolved)> Probability);

        internal sealed record SharedAtlasScenarioInput(
            // Resident probability of the generated atlas used by these WSModels.
            Func<IReadOnlyCollection<string>, double> AtlasResidentProbability,
            // null: the texture is not in the consumer index.
            Func<string, SharedAtlasScenarioTexture?> GetTexture,
            // Sum of the configuration probabilities of every payload
            // (covered or not) holding the WSModel.
            Func<string, double> WsModelMass,
            // Materials the WSModel binds (null: unknown).
            Func<string, IReadOnlyCollection<string>?> WsModelMaterials,
            // (texture, slot) pairs the material names.
            Func<string, IReadOnlyList<(string Texture, string Slot)>>
                MaterialTextures,
            double RepackScale,
            // Sensitivity only: the same probability without the VMD-root
            // fallback (units that field the exact WSModels, no category-level
            // root consumer). Null: not reported.
            Func<IReadOnlyCollection<string>, double>? AtlasTargetsOnlyProbability = null,
            // Unit-atlas estimate: maps a (synthetic, per-unit) material name
            // of a payload group back to the name WsModelMaterials and
            // MaterialTextures use. Null: identity.
            Func<string, string>? CanonicalMaterial = null);

        internal readonly record struct SharedAtlasScenarioCredit(
            double Credit,
            double Before,
            double After,
            string Status);

        internal const string SharedAtlasStatusDisplaced = "displaced";
        internal const string SharedAtlasStatusStillResident =
            "still resident (a consumer stays)";
        internal const string SharedAtlasStatusNoDisplacement =
            "no consumer moves to the atlas";
        internal const string SharedAtlasStatusUnresolved =
            "unresolved consumer mapping";
        internal const string SharedAtlasStatusNotIndexed = "not in consumer index";
        internal const string SharedAtlasStatusFixedOnly =
            "no WSModel consumer (embedded / root consumers only)";
        internal const string SharedAtlasStatusOutsideContexts =
            "consumers outside the analysed contexts";
        internal const string SharedAtlasStatusNotCovered =
            "consumers not covered by credited payloads";

        // The share of a WSModel's configuration probability that no accepted
        // payload covers: those configurations keep the source rigids.
        internal static double CalculateSharedAtlasResidualShare(
            double totalMass,
            double coveredMass)
            => totalMass <= AtlasValueGateExpectedDrawEpsilon
                ? 1.0
                : Math.Clamp(1.0 - coveredMass / totalMass, 0.0, 1.0);

        // Expected scenario bytes of a generated atlas.
        internal static double CalculateSharedAtlasScenarioAtlasBytes(
            long bytes,
            double residentProbability)
            => bytes * Math.Clamp(residentProbability, 0.0, 1.0);

        // The gate's scenario retirement of one texture, given the residual
        // share of each displaceable consumer (1 = still on the original).
        internal static SharedAtlasScenarioCredit
            CalculateSharedAtlasScenarioCredit(
                SharedAtlasScenarioTexture texture,
                IReadOnlyDictionary<string, double> residualShare)
        {
            if (texture.Bytes <= 0)
                return new(0, 0, 0, SharedAtlasStatusNoDisplacement);
            if (texture.RetainedReason != null)
                return new(0, 1, 1, texture.RetainedReason);

            var weights = new Dictionary<string, double>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var consumer in texture.Displaceable)
            {
                weights[consumer] = Math.Clamp(
                    residualShare.GetValueOrDefault(consumer, 1.0),
                    0.0,
                    1.0);
            }

            if (weights.Count == 0 || weights.Values.All(weight => weight >= 1.0))
            {
                var current = texture.Probability(null);
                return new(
                    0,
                    current.Probability,
                    current.Probability,
                    current.Resolved
                        ? SharedAtlasStatusNoDisplacement
                        : SharedAtlasStatusUnresolved);
            }

            var before = texture.Probability(null);
            var after = texture.Probability(weights);
            if (!before.Resolved || !after.Resolved)
                return new(0, 1, 1, SharedAtlasStatusUnresolved);

            var credit = CalculateAtlasValueGateScenarioRetirement(
                texture.Bytes,
                before.Probability,
                after.Probability);
            return new(
                credit,
                before.Probability,
                after.Probability,
                credit > AtlasValueGateExpectedDrawEpsilon
                    ? SharedAtlasStatusDisplaced
                    : SharedAtlasStatusStillResident);
        }

        internal sealed record SharedAtlasScenarioTextureLine(
            string Texture,
            bool Vanilla,
            long Bytes,
            double Credit,
            double Before,
            double After,
            string Status);

        internal sealed record SharedAtlasScenarioResult(
            int SelectedComponentCount,
            int CreditedPayloadCount,
            double Draws,
            long GeometryBytes,
            long AtlasBboxBytes,
            long AtlasChartBytes,
            double AtlasBboxScenarioBytes,
            double AtlasChartScenarioBytes,
            double AtlasChartTargetsOnlyScenarioBytes,
            int ChartPackedComponentCount,
            long RetiredGlobalBytes,
            long VanillaTextureBytes,
            double RetiredScenarioBytes,
            double RetiredScenarioVanillaBytes,
            double RetiredScenarioOwnedBytes,
            // Upper bound: every modelled texture fully displaced (bytes x its
            // current resident probability; retained and unresolved excluded).
            double RetiredScenarioCeilingBytes,
            int ConsideredTextureCount,
            int CreditedTextureCount,
            int CreditedVanillaTextureCount,
            IReadOnlyDictionary<string, (int Count, long Bytes)> StatusCounts,
            IReadOnlyDictionary<string, string> StatusExamples,
            long LostRepackGlobalBytes,
            double LostRepackGlobalScaledBytes,
            double LostRepackScenarioScaledBytes,
            double NetGlobalBboxBytes,
            double NetGlobalChartBytes,
            double NetScenarioBboxBytes,
            double NetScenarioChartBytes,
            IReadOnlyList<SharedAtlasCurvePoint> GlobalChartCurve,
            IReadOnlyList<SharedAtlasReachable> GlobalChartReachable,
            IReadOnlyList<SharedAtlasCurvePoint> ScenarioChartCurve,
            IReadOnlyList<SharedAtlasReachable> ScenarioChartReachable,
            IReadOnlyList<SharedAtlasCurvePoint> ScenarioBboxCurve,
            IReadOnlyList<SharedAtlasReachable> ScenarioBboxReachable,
            IReadOnlyList<SharedAtlasScenarioTextureLine> TopCredits);

        private sealed record SharedAtlasReplayStep(
            int Component,
            IReadOnlyList<int> CompletedPayloads,
            double Draws,
            long Geometry,
            IReadOnlyList<string> RetiredTextures);

        // ---- Order and replay ----

        private static int[] OrderCrossRigidSharedAtlas(
            SharedAtlasPrepared prepared,
            Func<int, double> standaloneNet,
            IReadOnlyDictionary<int, double> standaloneDraws)
        {
            double Ratio(int index)
                => standaloneNet(index) <= 0
                    ? -standaloneDraws[index]
                    : standaloneDraws[index] > AtlasValueGateExpectedDrawEpsilon
                        ? standaloneNet(index) / standaloneDraws[index]
                        : double.PositiveInfinity;
            return prepared.Selected
                .OrderBy(index => standaloneNet(index) <= 0 ? 0 : 1)
                .ThenBy(Ratio)
                .ThenBy(index => prepared.Components[index][0],
                    StringComparer.Ordinal)
                .ToArray();
        }

        private static Dictionary<int, double>
            GetSharedAtlasStandaloneDraws(SharedAtlasPrepared prepared)
        {
            var draws = prepared.Selected.ToDictionary(index => index, _ => 0.0);
            foreach (var index in prepared.Credited)
            {
                var needs = prepared.PayloadComponents[index];
                foreach (var component in needs)
                {
                    draws[component] +=
                        prepared.EligiblePayloads[index].Saving / needs.Length;
                }
            }

            return draws;
        }

        private static List<SharedAtlasReplayStep> ReplayCrossRigidSharedAtlas(
            SharedAtlasPrepared prepared,
            int[] order)
        {
            var remainingPayload = prepared.Credited.ToDictionary(
                index => index,
                index => prepared.PayloadComponents[index].Length);
            var payloadsByComponent = new Dictionary<int, List<int>>();
            foreach (var index in prepared.Credited)
            {
                foreach (var component in prepared.PayloadComponents[index])
                {
                    if (!payloadsByComponent.TryGetValue(component, out var list))
                        payloadsByComponent[component] = list = [];
                    list.Add(index);
                }
            }

            var remainingTexture = prepared.RetireNeeds.ToDictionary(
                entry => entry.Key,
                entry => entry.Value.Count,
                StringComparer.OrdinalIgnoreCase);
            var texturesByComponent = new Dictionary<int, List<string>>();
            foreach (var (texture, needs) in prepared.RetireNeeds)
            {
                foreach (var component in needs)
                {
                    if (!texturesByComponent.TryGetValue(component, out var list))
                        texturesByComponent[component] = list = [];
                    list.Add(texture);
                }
            }

            var steps = new List<SharedAtlasReplayStep>();
            foreach (var component in order)
            {
                var retired = new List<string>();
                foreach (var texture in texturesByComponent.GetValueOrDefault(
                             component) ?? [])
                {
                    if (--remainingTexture[texture] == 0)
                        retired.Add(texture);
                }

                var completed = new List<int>();
                double draws = 0;
                long geometry = 0;
                foreach (var payload in payloadsByComponent.GetValueOrDefault(
                             component) ?? [])
                {
                    if (--remainingPayload[payload] != 0)
                        continue;
                    completed.Add(payload);
                    draws += prepared.EligiblePayloads[payload].Saving;
                    geometry += prepared.EligiblePayloads[payload].GeometryBytes;
                }

                steps.Add(new SharedAtlasReplayStep(
                    component,
                    completed,
                    draws,
                    geometry,
                    retired));
            }

            return steps;
        }

        private static List<SharedAtlasCurvePoint> BuildSharedAtlasCurve(
            SharedAtlasPrepared prepared,
            IReadOnlyList<SharedAtlasReplayStep> steps,
            IReadOnlyList<double> netDelta)
        {
            var curve = new List<SharedAtlasCurvePoint>();
            double draws = 0;
            long geometry = 0;
            double net = 0;
            for (var index = 0; index < steps.Count; index++)
            {
                var step = steps[index];
                draws += step.Draws;
                geometry += step.Geometry;
                net += netDelta[index];
                curve.Add(new SharedAtlasCurvePoint(
                    index + 1,
                    prepared.Components[step.Component][0],
                    draws,
                    geometry,
                    (long)Math.Round(net),
                    (long)Math.Round(netDelta[index]),
                    step.Draws));
            }

            return curve;
        }

        internal static List<SharedAtlasReachable>
            BuildCrossRigidSharedAtlasReachable(
                IReadOnlyList<SharedAtlasCurvePoint> curve,
                IEnumerable<double> limitsMiB)
        {
            var reachable = new List<SharedAtlasReachable>();
            foreach (var limit in limitsMiB)
            {
                var limitBytes = limit * 1024 * 1024;
                double averageDraws = 0;
                var averageRank = 0;
                foreach (var point in curve)
                {
                    if (point.Draws > AtlasValueGateExpectedDrawEpsilon &&
                        point.NetBytes <= limitBytes * point.Draws &&
                        point.Draws > averageDraws)
                    {
                        averageDraws = point.Draws;
                        averageRank = point.Rank;
                    }
                }

                var marginal = curve.Where(point =>
                    point.MarginalDraws > AtlasValueGateExpectedDrawEpsilon &&
                    point.MarginalNetBytes <=
                    limitBytes * point.MarginalDraws).ToArray();
                reachable.Add(new SharedAtlasReachable(
                    limit,
                    averageDraws,
                    averageRank,
                    marginal.Sum(point => point.MarginalDraws),
                    marginal.Length));
            }

            return reachable;
        }

        // ---- The scenario model ----

        internal static SharedAtlasScenarioResult
            ComputeCrossRigidSharedAtlasScenario(
                SharedAtlasCostInput input,
                SharedAtlasScenarioInput scenario)
        {
            var prepared = PrepareCrossRigidSharedAtlas(input);
            var components = prepared.Components;
            var costs = prepared.Costs;
            var eligible = prepared.EligiblePayloads;
            var credited = prepared.Credited;
            var comparer = StringComparer.OrdinalIgnoreCase;

            // Credited payload facts.
            var payloadWsModels = new Dictionary<int, string[]>();
            var payloadMaterials = new Dictionary<int, HashSet<string>>();
            var payloadTextures = new Dictionary<int, HashSet<string>>();
            var payloadsByWsModel = new Dictionary<string, List<int>>(comparer);
            foreach (var index in credited)
            {
                var wsModels = eligible[index].Key
                    .Split('\u001e', StringSplitOptions.RemoveEmptyEntries)
                    .Select(Normalize)
                    .Distinct(comparer)
                    .ToArray();
                payloadWsModels[index] = wsModels;
                var materials = eligible[index].Groups
                    .SelectMany(group => group)
                    .ToHashSet(comparer);
                payloadMaterials[index] = scenario.CanonicalMaterial == null
                    ? materials
                    : materials
                        .Select(scenario.CanonicalMaterial)
                        .ToHashSet(comparer);
                payloadTextures[index] = materials
                    .SelectMany(material =>
                        prepared.MaterialInfo[material].Textures)
                    .Select(texture => texture.Path)
                    .ToHashSet(comparer);
                foreach (var wsModel in wsModels)
                {
                    if (!payloadsByWsModel.TryGetValue(wsModel, out var list))
                        payloadsByWsModel[wsModel] = list = [];
                    list.Add(index);
                }
            }

            // Atlas residency per component and for the whole batch.
            var componentWsModels = prepared.Selected.ToDictionary(
                index => index,
                _ => new HashSet<string>(comparer));
            foreach (var index in credited)
            {
                foreach (var component in prepared.PayloadComponents[index])
                    componentWsModels[component].UnionWith(payloadWsModels[index]);
            }

            var atlasProbability = prepared.Selected.ToDictionary(
                index => index,
                index => componentWsModels[index].Count == 0
                    ? 0.0
                    : scenario.AtlasResidentProbability(componentWsModels[index]));
            var atlasTargetsOnly = prepared.Selected.ToDictionary(
                index => index,
                index => componentWsModels[index].Count == 0 ||
                         scenario.AtlasTargetsOnlyProbability == null
                    ? atlasProbability[index]
                    : scenario.AtlasTargetsOnlyProbability(componentWsModels[index]));
            var batchProbability = credited.Count == 0
                ? 0.0
                : scenario.AtlasResidentProbability(
                    credited.SelectMany(index => payloadWsModels[index])
                        .ToHashSet(comparer));

            // Textures named by selected materials through an atlas slot, and
            // the components that name them.
            var atlasSlots = AtlasChannels
                .Select(channel => channel.Slot)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var componentsByTexture = new Dictionary<string, HashSet<int>>(comparer);
            foreach (var material in prepared.SelectedMaterials)
            {
                var component = prepared.ComponentIndexByMaterial[material];
                foreach (var texture in prepared.MaterialInfo[material].Textures)
                {
                    if (!componentsByTexture.TryGetValue(
                            texture.Path,
                            out var set))
                    {
                        componentsByTexture[texture.Path] = set = [];
                    }

                    set.Add(component);
                }
            }

            long TextureBytes(string texture)
                => input.GetTexture(texture)?.Bytes ?? 0;

            // Scenario credit of a texture once `completed` payloads exist.
            var scenarioTextures = new Dictionary<string, SharedAtlasScenarioTexture?>(
                comparer);
            SharedAtlasScenarioTexture? ScenarioTexture(string texture)
            {
                if (!scenarioTextures.TryGetValue(texture, out var value))
                    scenarioTextures[texture] = value = scenario.GetTexture(texture);
                return value;
            }

            var displaceCache = new Dictionary<(int, string, string), bool>();
            bool Displaces(int payload, string wsModel, string texture)
            {
                if (!payloadTextures[payload].Contains(texture))
                    return false;
                var key = (payload, wsModel, texture);
                if (displaceCache.TryGetValue(key, out var cached))
                    return cached;

                var bound = scenario.WsModelMaterials(wsModel);
                var candidates = bound ?? (IReadOnlyCollection<string>)
                    payloadMaterials[payload];
                var relevant = new List<(string Material, string Slot)>();
                foreach (var material in candidates)
                {
                    foreach (var (name, slot) in scenario.MaterialTextures(material))
                    {
                        if (name.Equals(texture, StringComparison.OrdinalIgnoreCase))
                            relevant.Add((material, slot));
                    }
                }

                // Every use of the texture by this WSModel must be an atlased
                // material in an atlas slot; unknown bindings are optimistic
                // (some use of the payload's materials).
                var result = relevant.Count != 0 &&
                             (bound == null
                                 ? relevant.Any(item =>
                                     payloadMaterials[payload].Contains(item.Material) &&
                                     atlasSlots.Contains(item.Slot))
                                 : relevant.All(item =>
                                     payloadMaterials[payload].Contains(item.Material) &&
                                     atlasSlots.Contains(item.Slot)));
                displaceCache[key] = result;
                return result;
            }

            var creditCache = new Dictionary<string, SharedAtlasScenarioCredit>(
                StringComparer.Ordinal);
            SharedAtlasScenarioCredit Credit(
                string texture,
                IReadOnlyCollection<int> completed)
            {
                var info = ScenarioTexture(texture);
                if (info == null)
                {
                    return new(0, 0, 0, SharedAtlasStatusNotIndexed);
                }

                var touching = completed
                    .Where(payload => payloadTextures[payload].Contains(texture))
                    .OrderBy(payload => payload)
                    .ToArray();
                var cacheKey = texture + "\u001f" + string.Join(",", touching);
                if (creditCache.TryGetValue(cacheKey, out var cached))
                    return cached;

                var residual = new Dictionary<string, double>(comparer);
                foreach (var wsModel in info.Displaceable)
                {
                    double covered = 0;
                    foreach (var payload in payloadsByWsModel.GetValueOrDefault(
                                 wsModel) ?? [])
                    {
                        if (touching.Contains(payload) &&
                            Displaces(payload, wsModel, texture))
                        {
                            covered += eligible[payload].ConfigurationMass;
                        }
                    }

                    residual[wsModel] = CalculateSharedAtlasResidualShare(
                        scenario.WsModelMass(wsModel),
                        covered);
                }

                var credit = CalculateSharedAtlasScenarioCredit(info, residual);
                if (credit.Status == SharedAtlasStatusNoDisplacement)
                {
                    // Say why nothing moves, for the report's status table.
                    var why = info.Displaceable.Count == 0
                        ? SharedAtlasStatusFixedOnly
                        : info.Displaceable.All(wsModel =>
                              scenario.WsModelMass(wsModel) <=
                              AtlasValueGateExpectedDrawEpsilon)
                            ? SharedAtlasStatusOutsideContexts
                            : SharedAtlasStatusNotCovered;
                    credit = credit with { Status = why };
                }

                creditCache[cacheKey] = credit;
                return credit;
            }

            // Lost repack: Phase 0's per-texture repack bytes x scale, scenario
            // share = x max(texture residency, batch residency) as in the gate.
            var repackByRigid = new Dictionary<string, List<SharedAtlasRepackTexture>>(
                comparer);
            if (input.RepackTextures != null)
            {
                foreach (var item in input.RepackTextures)
                {
                    foreach (var rigid in item.Rigids)
                    {
                        if (!repackByRigid.TryGetValue(rigid, out var list))
                            repackByRigid[rigid] = list = [];
                        list.Add(item);
                    }
                }
            }

            var repackProbability = new Dictionary<string, double>(comparer);
            double RepackProbability(string texture)
            {
                if (!repackProbability.TryGetValue(texture, out var value))
                {
                    var info = ScenarioTexture(texture);
                    var current = info == null
                        ? 0.0
                        : info.Probability(null).Probability;
                    repackProbability[texture] =
                        value = Math.Max(current, batchProbability);
                }

                return value;
            }

            // Full-selection credit per texture (ordering shares).
            var fullCredit = new Dictionary<string, SharedAtlasScenarioCredit>(
                comparer);
            foreach (var texture in componentsByTexture.Keys)
                fullCredit[texture] = Credit(texture, credited);

            var standaloneDraws = GetSharedAtlasStandaloneDraws(prepared);

            double GlobalStandalone(int component, Func<int, long> bytes)
            {
                var net = (double)bytes(component);
                foreach (var (texture, needs) in prepared.RetireNeeds)
                {
                    if (needs.Contains(component))
                        net -= (double)TextureBytes(texture) / needs.Count;
                }

                return net;
            }

            double ScenarioStandalone(int component, Func<int, long> bytes)
            {
                var net = CalculateSharedAtlasScenarioAtlasBytes(
                    bytes(component),
                    atlasProbability[component]);
                foreach (var (texture, set) in componentsByTexture)
                {
                    if (set.Contains(component))
                        net -= fullCredit[texture].Credit / set.Count;
                }

                return net;
            }

            Func<int, long> bboxBytes = component => costs[component].AtlasBytes;
            Func<int, long> chartBytes = component => costs[component].ChartBytes;

            // Global-basis replay with chart costs.
            var globalOrder = OrderCrossRigidSharedAtlas(
                prepared,
                component => GlobalStandalone(component, chartBytes),
                standaloneDraws);
            var globalSteps = ReplayCrossRigidSharedAtlas(prepared, globalOrder);
            var globalDelta = globalSteps
                .Select(step => (double)chartBytes(step.Component) -
                                step.RetiredTextures.Sum(TextureBytes))
                .ToArray();
            var globalCurve = BuildSharedAtlasCurve(
                prepared,
                globalSteps,
                globalDelta);

            // Scenario replay for one atlas cost model.
            (List<SharedAtlasCurvePoint> Curve, double Net, double AtlasScenario,
                    double Retired, double RetiredVanilla, double LostScenario,
                    double LostGlobalScaled, long LostGlobal)
                ScenarioReplay(Func<int, long> bytes)
            {
                var order = OrderCrossRigidSharedAtlas(
                    prepared,
                    component => ScenarioStandalone(component, bytes),
                    standaloneDraws);
                var steps = ReplayCrossRigidSharedAtlas(prepared, order);
                var completed = new List<int>();
                var creditNow = new Dictionary<string, double>(comparer);
                var retiredGlobal = new HashSet<string>(comparer);
                var changed = new HashSet<string>(comparer);
                var touched = new Dictionary<string, SharedAtlasRepackTexture>(comparer);
                var deltas = new double[steps.Count];
                double lostScenarioNow = 0;
                double lostGlobalScaledNow = 0;
                long lostGlobalNow = 0;
                double atlasScenarioTotal = 0;
                for (var index = 0; index < steps.Count; index++)
                {
                    var step = steps[index];
                    var atlasScenario = CalculateSharedAtlasScenarioAtlasBytes(
                        bytes(step.Component),
                        atlasProbability[step.Component]);
                    atlasScenarioTotal += atlasScenario;
                    completed.AddRange(step.CompletedPayloads);
                    foreach (var texture in step.RetiredTextures)
                        retiredGlobal.Add(texture);

                    double creditDelta = 0;
                    var affected = step.CompletedPayloads
                        .SelectMany(payload => payloadTextures[payload])
                        .Distinct(comparer);
                    foreach (var texture in affected)
                    {
                        if (!componentsByTexture.ContainsKey(texture))
                            continue;
                        var value = Credit(texture, completed).Credit;
                        creditDelta += value - creditNow.GetValueOrDefault(texture);
                        creditNow[texture] = value;
                    }

                    foreach (var material in components[step.Component])
                    {
                        foreach (var rigid in input.GetMaterialRigids(material))
                        {
                            if (!changed.Add(rigid))
                                continue;
                            foreach (var item in repackByRigid.GetValueOrDefault(
                                         rigid) ?? [])
                            {
                                touched[item.Texture] = item;
                            }
                        }
                    }

                    double lostScenario = 0;
                    double lostGlobalScaled = 0;
                    long lostGlobal = 0;
                    if (input.RepackTextures != null)
                    {
                        foreach (var item in touched.Values)
                        {
                            if (retiredGlobal.Contains(item.Texture))
                                continue;
                            var scaled = ScaleAtlasRepackBytes(
                                item.BytesSaved,
                                scenario.RepackScale);
                            lostGlobal += item.BytesSaved;
                            lostGlobalScaled += scaled;
                            lostScenario += scaled *
                                Math.Clamp(RepackProbability(item.Texture), 0.0, 1.0);
                        }
                    }

                    deltas[index] = atlasScenario - creditDelta +
                                    (lostScenario - lostScenarioNow);
                    lostScenarioNow = lostScenario;
                    lostGlobalScaledNow = lostGlobalScaled;
                    lostGlobalNow = lostGlobal;
                }

                var retiredTotal = creditNow.Values.Sum();
                var retiredVanilla = creditNow
                    .Where(entry => ScenarioTexture(entry.Key)?.Vanilla == true)
                    .Sum(entry => entry.Value);
                return (
                    BuildSharedAtlasCurve(prepared, steps, deltas),
                    deltas.Sum(),
                    atlasScenarioTotal,
                    retiredTotal,
                    retiredVanilla,
                    lostScenarioNow,
                    lostGlobalScaledNow,
                    lostGlobalNow);
            }

            var chartReplay = ScenarioReplay(chartBytes);
            var bboxReplay = ScenarioReplay(bboxBytes);

            // Final-state texture statistics.
            var statusCounts = new Dictionary<string, (int Count, long Bytes)>(
                StringComparer.Ordinal);
            var statusExamples = new Dictionary<string, (string Texture, long Bytes)>(
                StringComparer.Ordinal);
            var topCredits = new List<SharedAtlasScenarioTextureLine>();
            var creditedTextures = 0;
            var creditedVanilla = 0;
            long vanillaBytes = 0;
            double ceilingBytes = 0;
            foreach (var texture in componentsByTexture.Keys
                         .OrderBy(path => path, StringComparer.Ordinal))
            {
                var info = ScenarioTexture(texture);
                var credit = fullCredit[texture];
                var vanilla = info?.Vanilla
                              ?? (input.GetTextureBlockReason(texture) ==
                                  SharedAtlasBlockVanilla);
                var bytes = info?.Bytes ?? TextureBytes(texture);
                if (vanilla)
                    vanillaBytes += bytes;
                if (info is { RetainedReason: null } && info.Bytes > 0)
                {
                    var current = info.Probability(null);
                    if (current.Resolved)
                        ceilingBytes += info.Bytes * current.Probability;
                }

                var status = credit.Status;
                statusCounts.TryGetValue(status, out var count);
                statusCounts[status] = (count.Count + 1, count.Bytes + bytes);
                if (!statusExamples.TryGetValue(status, out var example) ||
                    bytes > example.Bytes)
                {
                    statusExamples[status] = (texture, bytes);
                }

                if (credit.Credit > AtlasValueGateExpectedDrawEpsilon)
                {
                    creditedTextures++;
                    if (vanilla)
                        creditedVanilla++;
                    topCredits.Add(new SharedAtlasScenarioTextureLine(
                        texture,
                        vanilla,
                        bytes,
                        credit.Credit,
                        credit.Before,
                        credit.After,
                        status));
                }
            }

            long RetiredGlobalBytes() => prepared.RetireNeeds.Keys
                .Sum(TextureBytes);
            var atlasBbox = prepared.Selected.Sum(index => costs[index].AtlasBytes);
            var atlasCharts = prepared.Selected.Sum(index => costs[index].ChartBytes);
            var retiredGlobalBytes = RetiredGlobalBytes();
            var lostGlobalFinal = chartReplay.LostGlobal;
            return new SharedAtlasScenarioResult(
                prepared.Selected.Length,
                credited.Count,
                credited.Sum(index => eligible[index].Saving),
                credited.Sum(index => eligible[index].GeometryBytes),
                atlasBbox,
                atlasCharts,
                bboxReplay.AtlasScenario,
                chartReplay.AtlasScenario,
                prepared.Selected.Sum(index => CalculateSharedAtlasScenarioAtlasBytes(
                    costs[index].ChartBytes,
                    atlasTargetsOnly[index])),
                prepared.Selected.Count(index =>
                    costs[index].AtlasBytesCharts >= 0 &&
                    costs[index].AtlasBytesCharts < costs[index].AtlasBytes),
                retiredGlobalBytes,
                vanillaBytes,
                chartReplay.Retired,
                chartReplay.RetiredVanilla,
                chartReplay.Retired - chartReplay.RetiredVanilla,
                ceilingBytes,
                componentsByTexture.Count,
                creditedTextures,
                creditedVanilla,
                statusCounts,
                statusExamples.ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value.Texture,
                    StringComparer.Ordinal),
                lostGlobalFinal,
                chartReplay.LostGlobalScaled,
                chartReplay.LostScenario,
                atlasBbox - retiredGlobalBytes,
                atlasCharts - retiredGlobalBytes,
                bboxReplay.Net,
                chartReplay.Net,
                globalCurve,
                BuildCrossRigidSharedAtlasReachable(
                    globalCurve,
                    CrossRigidSharedAtlasPriceLimitsMiB),
                chartReplay.Curve,
                BuildCrossRigidSharedAtlasReachable(
                    chartReplay.Curve,
                    CrossRigidSharedAtlasScenarioBudgetsMiB),
                bboxReplay.Curve,
                BuildCrossRigidSharedAtlasReachable(
                    bboxReplay.Curve,
                    CrossRigidSharedAtlasScenarioBudgetsMiB),
                topCredits
                    .OrderByDescending(item => item.Credit)
                    .ThenBy(item => item.Texture, StringComparer.Ordinal)
                    .Take(5)
                    .ToArray());
        }

        // ---- State adapter ----

        private sealed class CrossRigidSharedAtlasScenarioContext
        {
            public Dictionary<string, AtlasValueGateSourceTexture>? SourceIndex { get; set; }
            public string? Unavailable { get; set; }
            public Dictionary<string, double> WsModelMass { get; } =
                new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, HashSet<string>> WsModelMaterials { get; } =
                new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, IReadOnlyList<(string Texture, string Slot)>>
                MaterialTextures { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, SharedAtlasScenarioTexture?> Textures { get; } =
                new(StringComparer.OrdinalIgnoreCase);
            public int IndexedTextureCount { get; set; }
            public int RootsCount { get; set; }
            public bool BuiltIndexHere { get; set; }
        }

        private static CrossRigidSharedAtlasScenarioContext
            GetCrossRigidSharedAtlasScenarioContext(
                BatchState state,
                CrossRigidSharedAtlasIndex index,
                IReadOnlyList<CrossRigidIdealMergePayload> allPayloads,
                Func<string, SharedAtlasMaterial> getMaterial,
                IEnumerable<string>? extraMaterials = null)
        {
            if (index.ScenarioContext != null)
                return index.ScenarioContext;

            var context = new CrossRigidSharedAtlasScenarioContext();
            index.ScenarioContext = context;
            try
            {
                if (state.ArmyResidencyModel == null)
                {
                    context.Unavailable = "no army residency model";
                    return context;
                }

                var accounting = state.CrossRigidIdealMergeAccounting;
                foreach (var payload in accounting.Payloads.Values)
                {
                    foreach (var wsModel in payload.Key
                                 .Split('\u001e', StringSplitOptions.RemoveEmptyEntries)
                                 .Select(Normalize)
                                 .Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        context.WsModelMass[wsModel] =
                            context.WsModelMass.GetValueOrDefault(wsModel) +
                            payload.ConfigurationMass;
                    }
                }

                foreach (var (_, usages) in state.Usages)
                {
                    foreach (var usage in usages)
                    {
                        var wsModel = Normalize(usage.AssetPath);
                        var material = Normalize(usage.MaterialPath);
                        if (wsModel.Length == 0 || material.Length == 0)
                            continue;
                        if (!context.WsModelMaterials.TryGetValue(
                                wsModel,
                                out var set))
                        {
                            context.WsModelMaterials[wsModel] = set = new HashSet<string>(
                                StringComparer.OrdinalIgnoreCase);
                        }

                        set.Add(material);
                    }
                }

                // The consumer index. An atlas run already built one for its
                // candidates; a cross-rigid-only run builds it for the textures
                // of the eligible payload materials (and the repack textures).
                if (state.AtlasValueGateSourceTextureIndex != null)
                {
                    context.SourceIndex = state.AtlasValueGateSourceTextureIndex;
                }
                else
                {
                    var targets = new HashSet<string>(
                        StringComparer.OrdinalIgnoreCase);
                    foreach (var material in allPayloads
                                 .Where(payload => payload.IsPayload)
                                 .SelectMany(payload =>
                                     payload.QualifyingMaterialGroups)
                                 .SelectMany(group => group)
                                 .Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        foreach (var texture in getMaterial(material).Textures)
                            targets.Add(Normalize(texture.Path));
                    }

                    foreach (var material in extraMaterials ?? [])
                    {
                        foreach (var texture in getMaterial(material).Textures)
                            targets.Add(Normalize(texture.Path));
                    }

                    if (index.RepackTextures != null)
                    {
                        foreach (var item in index.RepackTextures)
                            targets.Add(Normalize(item.Texture));
                    }

                    context.SourceIndex = BuildAtlasValueGateSourceTextureIndex(
                        state,
                        targets);
                    context.BuiltIndexHere = true;
                }

                context.IndexedTextureCount = context.SourceIndex.Count;
                BuildCandidateRootVmdPaths(state, Array.Empty<AtlasCandidate>());
                context.RootsCount = state.AtlasValueGateRootsByWsModelCache?.Count ?? 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                context.Unavailable = ex.GetType().Name + ": " + ex.Message;
            }

            return context;
        }

        private static IReadOnlyList<(string Texture, string Slot)>
            GetCrossRigidSharedAtlasMaterialTextures(
                BatchState state,
                CrossRigidSharedAtlasScenarioContext context,
                string materialPath)
        {
            var normalized = Normalize(materialPath);
            if (context.MaterialTextures.TryGetValue(normalized, out var cached))
                return cached;

            var result = new List<(string, string)>();
            try
            {
                if (!state.MaterialDocuments.TryGetValue(normalized, out var document))
                {
                    var file = FindForReadStatic(state, normalized);
                    document = file == null ? null : LoadXml(file);
                }

                var nodes = document?.SelectNodes("/material/textures/texture");
                if (nodes != null)
                {
                    foreach (XmlNode node in nodes)
                    {
                        var texture = Normalize(
                            node.SelectSingleNode("source")?.InnerText ??
                            node.InnerText);
                        if (texture.Length != 0 && !IsTexturePlaceholder(texture))
                            result.Add((texture, GetTextureSlot(node)));
                    }
                }
            }
            catch
            {
                // Unreadable material: names nothing.
            }

            context.MaterialTextures[normalized] = result;
            return result;
        }

        private static SharedAtlasScenarioTexture?
            BuildCrossRigidSharedAtlasScenarioTexture(
                BatchState state,
                CrossRigidSharedAtlasIndex index,
                CrossRigidSharedAtlasScenarioContext context,
                string texturePath)
        {
            var normalized = Normalize(texturePath);
            if (context.SourceIndex == null ||
                !context.SourceIndex.TryGetValue(normalized, out var source))
            {
                return null;
            }

            // The WSModels the real cross-rigid writer generated stand for the
            // current selection, not for the hypothetical payloads priced here.
            var references = source.References
                .Where(reference => !state.CrossRigidGeneratedWsModelPaths.Contains(
                    Normalize(reference.ConsumerAssetPath)))
                .ToArray();
            var none = new HashSet<AtlasValueGateSourceReference>();
            var all = BuildAtlasValueGateScenarioConsumerProjection(
                state,
                references,
                none,
                proposedRewrites: null);
            var others = BuildAtlasValueGateScenarioConsumerProjection(
                state,
                references.Where(reference =>
                    reference.Kind != AtlasValueGateSourceReferenceKind.WsModelMaterial),
                none,
                proposedRewrites: null);
            var fixedTargets = others.TargetAssetPaths
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var displaceable = all.TargetAssetPaths
                .Where(path => !fixedTargets.Contains(path))
                .ToArray();

            // A non-material mention or an owned-removal blocker is a use whose
            // residency is not modelled, so it earns no credit. Embedded rigid
            // materials are not listed here: they are already consumers in the
            // reference index (classified through the rigid's direct consumers).
            string? retained = null;
            if (source.HasDirectVmdReference)
                retained = "direct VMD reference";
            else if (index.NonEmbeddedBlockedTextures.Contains(normalized))
                retained = "non-material reference";

            return new SharedAtlasScenarioTexture(
                source.BcnBytes,
                !source.IsOwnedBySourcePack,
                retained,
                displaceable,
                weights =>
                {
                    var result = GetExpectedArmySourceTextureConsumerProbability(
                        state,
                        all,
                        weights);
                    return (result.Probability, result.IsResolved);
                });
        }

        private static SharedAtlasScenarioInput
            BuildCrossRigidSharedAtlasScenarioInput(
                BatchState state,
                CrossRigidSharedAtlasIndex index,
                CrossRigidSharedAtlasScenarioContext context)
        {
            return new SharedAtlasScenarioInput(
                wsModels =>
                {
                    var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var rootsByWsModel = state.AtlasValueGateRootsByWsModelCache;
                    if (rootsByWsModel != null)
                    {
                        foreach (var wsModel in wsModels)
                        {
                            if (rootsByWsModel.TryGetValue(
                                    Normalize(wsModel),
                                    out var set))
                            {
                                roots.UnionWith(set);
                            }
                        }
                    }

                    return GetExpectedArmyResidentProbability(
                        state,
                        wsModels.Select(Normalize).ToArray(),
                        roots);
                },
                texture =>
                {
                    var key = Normalize(texture);
                    if (!context.Textures.TryGetValue(key, out var value))
                    {
                        context.Textures[key] = value =
                            BuildCrossRigidSharedAtlasScenarioTexture(
                                state,
                                index,
                                context,
                                key);
                    }

                    return value;
                },
                wsModel => context.WsModelMass.GetValueOrDefault(Normalize(wsModel)),
                wsModel => context.WsModelMaterials.TryGetValue(
                    Normalize(wsModel),
                    out var materials)
                    ? materials
                    : null,
                material => GetCrossRigidSharedAtlasMaterialTextures(
                    state,
                    context,
                    material),
                state.AtlasRepackChargeScale,
                wsModels => GetExpectedArmyResidentProbability(
                    state,
                    wsModels.Select(Normalize).ToArray(),
                    Array.Empty<string>()));
        }

        // ---- Report lines ----

        internal static List<string> BuildCrossRigidSharedAtlasScenarioLines(
            SharedAtlasScenarioResult result,
            double baselineTotal)
        {
            string Mib(double bytes) => FormatMiB(bytes, 2);
            string Draws(double value)
                => baselineTotal > AtlasValueGateExpectedDrawEpsilon
                    ? $"{value:0.###} ({value / baselineTotal:P1})"
                    : $"{value:0.###}";
            var lines = new List<string>();

            lines.Add(
                $"        shared-atlas scenario [units: expected army draws, the same " +
                $"payload savings as above; scenario = bytes weighted by the " +
                $"ArmyResidencyModel resident probability as the per-rigid gate]: " +
                $"{result.SelectedComponentCount:N0} component(s), " +
                $"{result.CreditedPayloadCount:N0} credited payload(s), draws " +
                $"{Draws(result.Draws)}, geometry {FormatMiB(result.GeometryBytes)}");
            lines.Add(
                $"        shared-atlas scenario atlas: bbox global " +
                $"{Mib(result.AtlasBboxBytes)} / scenario " +
                $"{Mib(result.AtlasBboxScenarioBytes)}; charts global " +
                $"{Mib(result.AtlasChartBytes)} / scenario " +
                $"{Mib(result.AtlasChartScenarioBytes)} (targets-only residency, " +
                $"no VMD-root fallback: {Mib(result.AtlasChartTargetsOnlyScenarioBytes)}) " +
                $"(chart layout = " +
                $"coverage-grid mask packer, smaller than bbox for " +
                $"{result.ChartPackedComponentCount:N0} of " +
                $"{result.SelectedComponentCount:N0} component(s))");
            lines.Add(
                $"        shared-atlas scenario retired: global " +
                $"{Mib(result.RetiredGlobalBytes)} (source-pack only; vanilla " +
                $"textures of the selected materials {Mib(result.VanillaTextureBytes)} " +
                $"never retired globally); scenario {Mib(result.RetiredScenarioBytes)} " +
                $"= vanilla {Mib(result.RetiredScenarioVanillaBytes)} + source " +
                $"pack {Mib(result.RetiredScenarioOwnedBytes)} (ceiling if " +
                $"every modelled consumer moved: " +
                $"{Mib(result.RetiredScenarioCeilingBytes)}); " +
                $"{result.CreditedTextureCount:N0} of " +
                $"{result.ConsideredTextureCount:N0} texture(s) earn credit " +
                $"({result.CreditedVanillaTextureCount:N0} vanilla)");
            lines.Add(
                "        shared-atlas scenario texture status (count / BCn): " +
                string.Join("; ", result.StatusCounts
                    .OrderByDescending(entry => entry.Value.Count)
                    .ThenBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry =>
                        $"{entry.Key} {entry.Value.Count:N0} / " +
                        FormatMiB(entry.Value.Bytes))));
            lines.Add(
                "        shared-atlas scenario status examples (largest texture): " +
                string.Join("; ", result.StatusExamples
                    .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => $"{entry.Key}: {entry.Value}")));
            lines.Add(
                $"        shared-atlas scenario lost repack: global " +
                $"{Mib(result.LostRepackGlobalBytes)} unscaled, " +
                $"{Mib(result.LostRepackGlobalScaledBytes)} x " +
                $"AtlasRepackChargeScale; scenario share " +
                $"{Mib(result.LostRepackScenarioScaledBytes)}");
            lines.Add(
                $"        shared-atlas scenario net (atlas - retired + scaled " +
                $"lost repack, MiB): charts {Mib(result.NetScenarioChartBytes)}, " +
                $"bbox {Mib(result.NetScenarioBboxBytes)}; global basis " +
                $"(atlas - retired, no repack): charts " +
                $"{Mib(result.NetGlobalChartBytes)}, bbox " +
                $"{Mib(result.NetGlobalBboxBytes)}");
            if (result.TopCredits.Count != 0)
            {
                lines.Add(
                    "        shared-atlas scenario largest credits: " +
                    string.Join("; ", result.TopCredits.Select(item =>
                        $"{item.Texture} {(item.Vanilla ? "vanilla" : "pack")} " +
                        $"{FormatMiB(item.Bytes)} credit {Mib(item.Credit)} " +
                        $"(P {item.Before:0.###}->{item.After:0.###})")));
            }

            string Curve(IReadOnlyList<SharedAtlasCurvePoint> curve)
            {
                if (curve.Count == 0)
                    return "empty";
                var points = new List<SharedAtlasCurvePoint>();
                foreach (var rank in CrossRigidSharedAtlasCurveRanks)
                {
                    if (rank < curve.Count)
                        points.Add(curve[rank - 1]);
                }

                points.Add(curve[^1]);
                return string.Join("; ", points.Select(point =>
                    $"#{point.Rank} {point.Draws:0.###} / " +
                    $"{FormatMiB(point.NetBytes)}"));
            }

            string Reach(IReadOnlyList<SharedAtlasReachable> reachable)
                => string.Join("; ", reachable.Select(item =>
                    $"<= {item.LimitMiB:0.##} MiB avg {item.AverageDraws:0.###} " +
                    $"(#{item.AverageRank}), marg {item.MarginalDraws:0.###} " +
                    $"({item.MarginalComponents:N0} comp)"));
            lines.Add(
                "        shared-atlas scenario curve, charts (cumulative rank: " +
                "draws / scenario net): " + Curve(result.ScenarioChartCurve));
            lines.Add(
                "        shared-atlas scenario draws reachable at scenario net " +
                "per draw, charts: " + Reach(result.ScenarioChartReachable));
            lines.Add(
                "        shared-atlas scenario draws reachable at scenario net " +
                "per draw, bbox: " + Reach(result.ScenarioBboxReachable));
            lines.Add(
                "        shared-atlas global-basis draws reachable at net per " +
                "draw, charts: " + Reach(result.GlobalChartReachable));
            return lines;
        }

        private static List<string> BuildCrossRigidSharedAtlasScenarioReport(
            BatchState state,
            IReadOnlyList<CrossRigidIdealMergePayload> atlasPayloads,
            IReadOnlyList<CrossRigidIdealMergePayload> allPayloads,
            double baselineTotal)
        {
            var index = GetCrossRigidSharedAtlasIndex(state);
            var costInput = BuildCrossRigidSharedAtlasCostInput(
                state,
                atlasPayloads,
                withCharts: true);
            var context = GetCrossRigidSharedAtlasScenarioContext(
                state,
                index,
                allPayloads,
                costInput.GetMaterial);
            if (context.Unavailable != null)
            {
                return
                [
                    "        shared-atlas scenario accounting: unavailable (" +
                    context.Unavailable + ")",
                ];
            }

            var result = ComputeCrossRigidSharedAtlasScenario(
                costInput,
                BuildCrossRigidSharedAtlasScenarioInput(state, index, context));
            var lines = BuildCrossRigidSharedAtlasScenarioLines(
                result,
                baselineTotal);
            lines.Insert(
                0,
                $"        shared-atlas scenario inputs: consumer index " +
                $"{context.IndexedTextureCount:N0} texture(s)" +
                (context.BuiltIndexHere
                    ? " (built for this report)"
                    : " (the atlas gate's index)") +
                $", {context.RootsCount:N0} WSModel->root entr(ies), repack scale " +
                $"{state.AtlasRepackChargeScale:0.###}");
            return lines;
        }
    }
}
