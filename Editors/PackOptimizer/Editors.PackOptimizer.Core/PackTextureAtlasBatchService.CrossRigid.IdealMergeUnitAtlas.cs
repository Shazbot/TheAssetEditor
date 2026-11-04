namespace Editors.PackOptimizer.Core
{
    public sealed partial class PackTextureAtlasBatchService
    {
        // REPORT-ONLY estimate of ONE atlas per unit (context = root VMD +
        // attachment identity) for cross-rigid merging, limited to contexts
        // with a small configuration count. Nothing here feeds selection,
        // gating, emission or atlas logic; pack output is unchanged.
        //
        // The atlas is built at emission time and used only by the generated
        // merged meshes, so source rigids and materials are never rewritten.
        // Mesh-level blockers of the in-place atlas ("mesh part used with
        // more than one material", gameplay consumer, rigid used outside the
        // pack, no source user) therefore do not apply: MeshMerge builds a
        // new vertex array for every merged mesh (CreateMergedModel,
        // `vertices.AddRange(model.Mesh.VertexList)`), so a source part that
        // two materials share is simply copied into two generated parts.
        // Material-level checks stay (BuildCrossRigidSharedAtlasMaterial).
        //
        // It reuses the Phase 0 / scenario machinery: the T1 payload
        // accounting, the shared-atlas dry run and chart layout
        // (CostCrossRigidSharedAtlasComponent), and
        // ComputeCrossRigidSharedAtlasScenario (residency-weighted atlas,
        // retirement credit through the consumer projection, lost repack x
        // AtlasRepackChargeScale). Each unit becomes one component by giving
        // its materials unit-specific synthetic names.

        internal static readonly int[] CrossRigidUnitAtlasConfigurationLimits =
            [16, 32, 64];

        internal const int CrossRigidUnitAtlasReportLimit = 64;
        // 0.5^4 = 1/16 linear is the most a unit atlas is downscaled.
        internal const int CrossRigidUnitAtlasMaxMipShift = 4;
        internal const double CrossRigidUnitAtlasTextureBudgetMiB = 0.25;
        private const char UnitAtlasMaterialSeparator = '\u001d';
        private const string UnitAtlasReasonPageFit =
            "does not fit one page even downscaled";

        internal enum UnitAtlasScope
        {
            // Every eligible material of every part of the unit's payloads.
            AllPieces,
            // Only the materials of the qualifying T1 groups.
            QualifyingOnly,
        }

        // One payload as one context sees it: its T1 / strict T0 saving and
        // configuration mass inside the context only.
        internal sealed record UnitAtlasPayload(
            string Key,
            double T1Saving,
            double T0Saving,
            double Mass,
            long GeometryBytes,
            string[][] Groups,
            string[] AllMaterials);

        internal sealed record UnitAtlasUnit(
            string Id,
            string VmdPath,
            string Attachment,
            int ConfigurationCount,
            double T1Saving,
            IReadOnlyList<UnitAtlasPayload> Payloads)
        {
            public double T0Saving => Payloads.Sum(payload => payload.T0Saving);
        }

        // Fits: one page at MipShift (0 = native). NativePages: pages the
        // native-resolution layout needs (an estimate when MipShift > 0).
        internal sealed record UnitAtlasFit(
            bool Fits,
            int MipShift,
            int NativePages,
            bool NativePagesIsLowerBound,
            SharedAtlasComponentCost? Cost);

        internal sealed record UnitAtlasPrepared(
            UnitAtlasUnit Unit,
            UnitAtlasScope Scope,
            IReadOnlyList<UnitAtlasPayload> Survivors,
            IReadOnlyDictionary<string, double> LostByReason,
            double AtlasNeedingT1Saving,
            double NoAtlasT1Saving,
            string[] AtlasMaterials,
            UnitAtlasFit? Fit)
        {
            public double Draws => Survivors.Sum(payload => payload.T1Saving);
            public double T0Draws => Survivors.Sum(payload => payload.T0Saving);
            public long GeometryBytes => Survivors.Sum(payload => payload.GeometryBytes);
            public bool IsUsable => Survivors.Count != 0 && Fit is { Fits: true };
        }

        internal sealed record UnitAtlasRunResult(
            int UnitCount,
            int PayloadCount,
            double Draws,
            double T0Draws,
            long GeometryBytes,
            double GeometryScenarioBytes,
            double FreedSourceGeometryScenarioBytes,
            long AtlasGlobalBytes,
            double AtlasScenarioBytes,
            double RetiredScenarioBytes,
            double RetiredScenarioVanillaBytes,
            double LostRepackScenarioBytes,
            double LostRepackGlobalScaledBytes,
            double NetScenarioBytes,
            IReadOnlyList<SharedAtlasCurvePoint> Curve,
            IReadOnlyList<SharedAtlasReachable> Reachable)
        {
            public static UnitAtlasRunResult Empty { get; } = new(
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, [], []);

            public double TextureNetPerDrawBytes =>
                Draws > AtlasValueGateExpectedDrawEpsilon
                    ? NetScenarioBytes / Draws
                    : double.PositiveInfinity;

            public double GeometryPerDrawBytes =>
                Draws > AtlasValueGateExpectedDrawEpsilon
                    ? (double)GeometryBytes / Draws
                    : double.PositiveInfinity;
        }

        // ---- Pure pieces ----

        // The units a configuration limit keeps (contexts with a T1 saving).
        internal static List<UnitAtlasUnit> FilterCrossRigidUnitAtlasUnits(
            IEnumerable<UnitAtlasUnit> units,
            int configurationLimit)
            => units
                .Where(unit =>
                    unit.ConfigurationCount <= configurationLimit &&
                    unit.T1Saving > AtlasValueGateExpectedDrawEpsilon)
                .ToList();

        // Pages the native-resolution layout needs given the packed canvas
        // area measured at a downscaled mip: linear 2^-shift is 4^-shift in
        // area. The native layout did not fit one page (that is why it was
        // downscaled), so at least two.
        internal static int EstimateCrossRigidUnitAtlasNativePages(
            int mipShift,
            long areaAtShift)
        {
            if (mipShift <= 0)
                return 1;
            var nativeArea = areaAtShift << (2 * mipShift);
            var pages = (nativeArea + CrossRigidIdealMergeAtlasPagePixels - 1) /
                        CrossRigidIdealMergeAtlasPagePixels;
            return (int)Math.Clamp(pages, 2, int.MaxValue);
        }

        // Smallest uniform power-of-two downscale (source mip shift) at which
        // the unit's materials fit one 4096 page (padding 8, chart layout when
        // the coverage grid is known), and the native page count.
        internal static UnitAtlasFit ChooseCrossRigidUnitAtlasFit(
            string[] materials,
            SharedAtlasCostInput input,
            int maxMipShift = CrossRigidUnitAtlasMaxMipShift)
        {
            for (var shift = 0; shift <= maxMipShift; shift++)
            {
                var cost = CostCrossRigidSharedAtlasComponent(
                    materials,
                    input with { MipShift = shift, CostComponent = null });
                if (!cost.Fits)
                    continue;
                var area = cost.AtlasBytesCharts >= 0 &&
                           cost.ChartCanvasWidth > 0 &&
                           cost.ChartCanvasHeight > 0
                    ? (long)cost.ChartCanvasWidth * cost.ChartCanvasHeight
                    : (long)cost.PageWidth * cost.PageHeight;
                return new UnitAtlasFit(
                    true,
                    shift,
                    EstimateCrossRigidUnitAtlasNativePages(shift, area),
                    shift != 0,
                    cost);
            }

            return new UnitAtlasFit(
                false,
                maxMipShift,
                1 << (2 * maxMipShift),
                true,
                null);
        }

        internal static UnitAtlasPrepared PrepareCrossRigidUnitAtlas(
            UnitAtlasUnit unit,
            UnitAtlasScope scope,
            SharedAtlasCostInput input,
            Dictionary<string, UnitAtlasFit>? fitCache = null,
            int maxMipShift = CrossRigidUnitAtlasMaxMipShift)
        {
            var needing = unit.Payloads
                .Where(payload => payload.Groups.Length != 0)
                .ToArray();
            var noAtlas = unit.Payloads
                .Where(payload => payload.Groups.Length == 0)
                .Sum(payload => payload.T1Saving);
            var lost = new SortedDictionary<string, double>(
                StringComparer.Ordinal);
            var survivors = new List<UnitAtlasPayload>();
            foreach (var payload in needing)
            {
                // A payload is lost when any member of its qualifying groups
                // is ineligible (attributed to the alphabetically first one,
                // as the Phase 0 model does).
                var reason = payload.Groups
                    .SelectMany(group => group)
                    .Where(material =>
                        input.GetMaterial(material).IneligibleReason != null)
                    .OrderBy(material => material, StringComparer.Ordinal)
                    .Select(material => input.GetMaterial(material).IneligibleReason)
                    .FirstOrDefault();
                if (reason == null)
                {
                    survivors.Add(payload);
                    continue;
                }

                lost[reason] = lost.GetValueOrDefault(reason) + payload.T1Saving;
            }

            var materials = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var payload in survivors)
            {
                foreach (var material in payload.Groups.SelectMany(group => group))
                    materials.Add(material);
                if (scope != UnitAtlasScope.AllPieces)
                    continue;
                foreach (var material in payload.AllMaterials)
                {
                    if (input.GetMaterial(material).IneligibleReason == null)
                        materials.Add(material);
                }
            }

            var materialArray = materials.ToArray();
            UnitAtlasFit? fit = null;
            if (survivors.Count != 0 && materialArray.Length != 0)
            {
                var key = string.Join("\u001f", materialArray);
                if (fitCache == null ||
                    !fitCache.TryGetValue(key, out fit))
                {
                    fit = ChooseCrossRigidUnitAtlasFit(
                        materialArray,
                        input,
                        maxMipShift);
                    if (fitCache != null)
                        fitCache[key] = fit;
                }

                if (!fit.Fits)
                {
                    lost[UnitAtlasReasonPageFit] =
                        lost.GetValueOrDefault(UnitAtlasReasonPageFit) +
                        survivors.Sum(payload => payload.T1Saving);
                    survivors.Clear();
                }
            }

            return new UnitAtlasPrepared(
                unit,
                scope,
                survivors.ToArray(),
                lost,
                needing.Sum(payload => payload.T1Saving),
                noAtlas,
                materialArray,
                fit);
        }

        // Source geometry the covered configurations no longer need,
        // scenario-weighted: a WSModel's rigid is freed for the share of its
        // configuration mass the merged payloads cover, times its resident
        // probability. Information only (the source rigid stays in the pack
        // for other consumers).
        internal static double CalculateUnitAtlasFreedSourceGeometry(
            IEnumerable<(IReadOnlyCollection<string> WsModels, double Mass)> covered,
            Func<string, double> wsModelMass,
            Func<string, long> wsModelGeometryBytes,
            Func<string, double> wsModelResidentProbability)
        {
            var coveredMass = new Dictionary<string, double>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var (wsModels, mass) in covered)
            {
                foreach (var wsModel in wsModels)
                {
                    coveredMass[wsModel] =
                        coveredMass.GetValueOrDefault(wsModel) + mass;
                }
            }

            double freed = 0;
            foreach (var (wsModel, mass) in coveredMass)
            {
                var residual = CalculateSharedAtlasResidualShare(
                    wsModelMass(wsModel),
                    mass);
                freed += wsModelGeometryBytes(wsModel) *
                         (1.0 - residual) *
                         Math.Clamp(wsModelResidentProbability(wsModel), 0.0, 1.0);
            }

            return freed;
        }

        private static string[] SplitUnitAtlasPayloadKey(string key)
            => key.Split('\u001e', StringSplitOptions.RemoveEmptyEntries)
                .Select(Normalize)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        private static string ToUnitAtlasMaterial(string unitId, string material)
            => unitId + UnitAtlasMaterialSeparator + material;

        private static string FromUnitAtlasMaterial(string name)
        {
            var index = name.LastIndexOf(UnitAtlasMaterialSeparator);
            return index < 0 ? name : name[(index + 1)..];
        }

        private static string GetUnitAtlasUnitId(string name)
        {
            var index = name.IndexOf(UnitAtlasMaterialSeparator);
            return index < 0 ? name : name[..index];
        }

        // Runs the scenario model on the usable units at once: one
        // component (atlas) per unit, retirement credit with the union of
        // the units' coverage, lost repack of the rigids of their materials.
        internal static UnitAtlasRunResult RunCrossRigidUnitAtlas(
            IReadOnlyList<UnitAtlasPrepared> units,
            SharedAtlasCostInput baseInput,
            SharedAtlasScenarioInput scenarioBase,
            Func<string, long> wsModelGeometryBytes)
        {
            var usable = units.Where(unit => unit.IsUsable).ToArray();
            if (usable.Length == 0)
                return UnitAtlasRunResult.Empty;

            var costByUnit = usable.ToDictionary(
                unit => unit.Unit.Id,
                unit => unit.Fit!.Cost!,
                StringComparer.Ordinal);
            var payloads = new List<SharedAtlasPayload>();
            foreach (var unit in usable)
            {
                var group = unit.AtlasMaterials
                    .Select(material => ToUnitAtlasMaterial(unit.Unit.Id, material))
                    .ToArray();
                foreach (var payload in unit.Survivors)
                {
                    payloads.Add(new SharedAtlasPayload(
                        payload.Key,
                        payload.T1Saving,
                        payload.GeometryBytes,
                        [group],
                        payload.Mass));
                }
            }

            var input = baseInput with
            {
                Payloads = payloads,
                GetMaterial = name => baseInput.GetMaterial(
                    FromUnitAtlasMaterial(name)) with { Path = name },
                TextureReferrers =
                    new Dictionary<string, List<(string Material, string Slot)>>(),
                GetMaterialRigids = name => baseInput.GetMaterialRigids(
                    FromUnitAtlasMaterial(name)),
                CostComponent = materials => costByUnit[
                        GetUnitAtlasUnitId(materials[0])]
                    with { Materials = materials },
                MipShift = 0,
                GeneratedOnly = false,
            };
            var scenario = scenarioBase with
            {
                CanonicalMaterial = FromUnitAtlasMaterial,
            };
            var result = ComputeCrossRigidSharedAtlasScenario(input, scenario);

            // Geometry: each distinct generated payload once.
            var distinct = new Dictionary<string, UnitAtlasPayload>(
                StringComparer.Ordinal);
            foreach (var payload in usable.SelectMany(unit => unit.Survivors))
                distinct.TryAdd(payload.Key, payload);
            double geometryScenario = 0;
            foreach (var payload in distinct.Values)
            {
                geometryScenario += payload.GeometryBytes *
                    Math.Clamp(
                        scenarioBase.AtlasResidentProbability(
                            SplitUnitAtlasPayloadKey(payload.Key)),
                        0.0,
                        1.0);
            }

            var freed = CalculateUnitAtlasFreedSourceGeometry(
                usable.SelectMany(unit => unit.Survivors).Select(payload =>
                    ((IReadOnlyCollection<string>)SplitUnitAtlasPayloadKey(
                        payload.Key), payload.Mass)),
                scenarioBase.WsModelMass,
                wsModelGeometryBytes,
                wsModel => scenarioBase.AtlasResidentProbability([wsModel]));
            return new UnitAtlasRunResult(
                usable.Length,
                usable.Sum(unit => unit.Survivors.Count),
                usable.Sum(unit => unit.Draws),
                usable.Sum(unit => unit.T0Draws),
                distinct.Values.Sum(payload => payload.GeometryBytes),
                geometryScenario,
                freed,
                result.AtlasChartBytes,
                result.AtlasChartScenarioBytes,
                result.RetiredScenarioBytes,
                result.RetiredScenarioVanillaBytes,
                result.LostRepackScenarioScaledBytes,
                result.LostRepackGlobalScaledBytes,
                result.NetScenarioChartBytes,
                result.ScenarioChartCurve,
                result.ScenarioChartReachable);
        }

        // ---- Report ----

        private static List<string> BuildCrossRigidUnitAtlasReport(
            BatchState state,
            double baselineTotal)
        {
            var accounting = state.CrossRigidIdealMergeAccounting;
            var lines = new List<string>();
            var contexts = accounting.Contexts
                .Where(context =>
                    context.ConfigurationCount <= CrossRigidUnitAtlasReportLimit &&
                    context.T1Saving > AtlasValueGateExpectedDrawEpsilon &&
                    context.PayloadStats != null)
                .OrderByDescending(context => context.T1Saving)
                .ThenBy(context => context.VmdPath, StringComparer.Ordinal)
                .ThenBy(context => context.AttachmentIdentity, StringComparer.Ordinal)
                .ToArray();
            var units = contexts
                .Select((context, number) => new UnitAtlasUnit(
                    "u" + number,
                    context.VmdPath,
                    context.AttachmentIdentity,
                    context.ConfigurationCount,
                    context.T1Saving,
                    context.PayloadStats!
                        .Select(stat => new UnitAtlasPayload(
                            stat.Payload.Key,
                            stat.T1Saving,
                            stat.T0Saving,
                            stat.Mass,
                            stat.Payload.GeometryBytes,
                            stat.Payload.QualifyingMaterialGroups,
                            stat.Payload.AllMaterials))
                        .OrderBy(payload => payload.Key, StringComparer.Ordinal)
                        .ToArray()))
                .ToArray();

            var index = GetCrossRigidSharedAtlasIndex(state);
            var baseInput = BuildCrossRigidSharedAtlasCostInput(
                state,
                [],
                unitMode: true);
            var allPayloads = accounting.Payloads.Values.ToArray();
            var extraMaterials = units
                .SelectMany(unit => unit.Payloads)
                .SelectMany(payload => payload.AllMaterials
                    .Concat(payload.Groups.SelectMany(group => group)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            // The scenario context needs consumer-index entries for every
            // texture of the unit atlases, not only of the qualifying groups
            // the Phase 0 lines used: build a private one.
            var savedContext = index.ScenarioContext;
            CrossRigidSharedAtlasScenarioContext scenarioContext;
            try
            {
                index.ScenarioContext = null;
                scenarioContext = GetCrossRigidSharedAtlasScenarioContext(
                    state,
                    index,
                    allPayloads,
                    baseInput.GetMaterial,
                    extraMaterials);
            }
            finally
            {
                index.ScenarioContext = savedContext;
            }

            lines.Add(
                "  Unit-wide atlas estimate (REPORT ONLY; contexts with at most " +
                $"{CrossRigidUnitAtlasReportLimit} configurations; one atlas per " +
                "context built at emission time, used by the generated merged " +
                "meshes only; source rigids / materials untouched):");
            if (scenarioContext.Unavailable != null)
            {
                lines.Add(
                    "    unavailable (" + scenarioContext.Unavailable + ")");
                return lines;
            }

            var scenarioBase = BuildCrossRigidSharedAtlasScenarioInput(
                state,
                index,
                scenarioContext);
            long WsGeometry(string wsModel)
                => accounting.WsModelGeometryBytes.GetValueOrDefault(wsModel);
            var geometryBudgetBytes =
                (double)MaxCrossRigidGeneratedGeometryBytesPerExpectedArmyDraw;
            var textureBudgetBytes =
                CrossRigidUnitAtlasTextureBudgetMiB * 1024 * 1024;
            string Mib(double bytes, int decimals = 2)
                => FormatMiB(bytes, decimals);
            string Pct(double draws)
                => baselineTotal > AtlasValueGateExpectedDrawEpsilon
                    ? $"{draws / baselineTotal:P2}"
                    : "n/a";
            string Perf(double bytesPerDraw)
                => double.IsInfinity(bytesPerDraw)
                    ? "inf"
                    : (bytesPerDraw / (1024.0 * 1024.0)).ToString("0.###");

            lines.Add(
                "    definitions: draws = expected army draws, LOD-weighted (T1 = " +
                "tier 1 shared-atlas saving of the context; T0 = the strict-identity " +
                "saving the same merged payloads reach without an atlas); a payload " +
                "= one distinct WSModel combination (configuration); only payloads " +
                "that save draws are merged, other configurations keep the source " +
                "rigids. Atlas = chart-packed (256-grid UV0 coverage), every " +
                "channel, BCn mip chains, 4096 page, padding 8; scenario = bytes " +
                "x ArmyResidencyModel resident probability; net = atlas - " +
                "retired + lost repack x " +
                $"{state.AtlasRepackChargeScale:0.###}; geometry = merged " +
                "WSModel geometry (all LOD rows), global convention 4 MiB per " +
                "draw.");
            lines.Add(
                $"    contexts with T1 saving and <= {CrossRigidUnitAtlasReportLimit} " +
                $"configurations: {units.Length:N0}, T1 saving " +
                $"{units.Sum(unit => unit.T1Saving):0.###} " +
                $"({Pct(units.Sum(unit => unit.T1Saving))} of baseline " +
                $"{baselineTotal:0.###}), strict T0 " +
                $"{units.Sum(unit => unit.T0Saving):0.###}");

            var fitCache = new Dictionary<string, UnitAtlasFit>(
                StringComparer.Ordinal);
            var tiledBlockedInput = BuildCrossRigidSharedAtlasCostInput(
                state,
                [],
                unitMode: true,
                blockTiled: true);
            var variants = new (UnitAtlasScope Scope, bool BlockTiled, string Name)[]
            {
                (UnitAtlasScope.AllPieces, false,
                    "all pieces (every eligible material of the unit's parts; a tiled texture is one filled chart)"),
                (UnitAtlasScope.AllPieces, true,
                    "sensitivity: all pieces, textures whose UV0 tiles are blocked"),
                (UnitAtlasScope.QualifyingOnly, false,
                    "sensitivity: qualifying groups only (materials that must share an atlas)"),
            };
            foreach (var (scope, blockTiled, scopeName) in variants)
            {
                var input = blockTiled ? tiledBlockedInput : baseInput;
                var prepared = units
                    .Select(unit => PrepareCrossRigidUnitAtlas(
                        unit,
                        scope,
                        input,
                        fitCache))
                    .ToArray();
                var standalone = prepared.ToDictionary(
                    unit => unit.Unit.Id,
                    unit => unit.IsUsable
                        ? RunCrossRigidUnitAtlas(
                            [unit],
                            input,
                            scenarioBase,
                            WsGeometry)
                        : UnitAtlasRunResult.Empty,
                    StringComparer.Ordinal);
                lines.Add(
                    $"    ---- atlas scope: {scopeName} ----");

                if (scope == UnitAtlasScope.AllPieces && !blockTiled)
                {
                    lines.Add(
                        "    unit rows (cfg = configurations, pay = merged payloads / " +
                        "payloads saving, T0/T1 context saving, need = T1 of payloads " +
                        "that need an atlas, draws = reachable T1 after blockers, " +
                        "geo = merged geometry, pages = native 4096 pages, shift = " +
                        "uniform downscale to fit one page (0 = native); atlas g/s = " +
                        "global / scenario, ret = scenario retirement credit " +
                        "(of which vanilla), freedGeo = scenario source geometry no " +
                        "longer needed (info), lost = scenario lost repack, net = " +
                        "scenario net, tex/draw = scenario net per draw MiB " +
                        $"(gate {CrossRigidUnitAtlasTextureBudgetMiB}), geo/draw = " +
                        "global geometry MiB per draw (budget 4)):");
                    foreach (var unit in prepared)
                    {
                        var run = standalone[unit.Unit.Id];
                        var blockers = unit.LostByReason.Count == 0
                            ? "none"
                            : string.Join(
                                ", ",
                                unit.LostByReason.Select(entry =>
                                    $"{entry.Key} {entry.Value:0.###}"));
                        var fit = unit.Fit == null
                            ? "n/a"
                            : unit.Fit.Fits
                                ? $"pages {(unit.Fit.NativePagesIsLowerBound ? "~" : string.Empty)}{unit.Fit.NativePages}, shift {unit.Fit.MipShift}, " +
                                  $"{unit.Fit.Cost!.PageWidth}x{unit.Fit.Cost.PageHeight}" +
                                  (unit.Fit.Cost.ChartCanvasWidth > 0
                                      ? $" (charts {unit.Fit.Cost.ChartCanvasWidth}x{unit.Fit.Cost.ChartCanvasHeight})"
                                      : string.Empty)
                                : $"pages >={unit.Fit.NativePages}, no fit at shift {unit.Fit.MipShift}";
                        lines.Add(
                            $"      unit-atlas row | {unit.Unit.VmdPath} | " +
                            $"{unit.Unit.Attachment} | cfg {unit.Unit.ConfigurationCount} | " +
                            $"pay {unit.Survivors.Count}/{unit.Unit.Payloads.Count} | " +
                            $"T0 {unit.Unit.T0Saving:0.###} | T1 {unit.Unit.T1Saving:0.###} | " +
                            $"need {unit.AtlasNeedingT1Saving:0.###} | " +
                            $"draws {run.Draws:0.###} | geo {Mib(run.GeometryBytes)} " +
                            $"(s {Mib(run.GeometryScenarioBytes)}) | {fit} | " +
                            $"atlas g {Mib(run.AtlasGlobalBytes)} s {Mib(run.AtlasScenarioBytes)} | " +
                            $"ret {Mib(run.RetiredScenarioBytes)} (vanilla {Mib(run.RetiredScenarioVanillaBytes)}) | " +
                            $"freedGeo {Mib(run.FreedSourceGeometryScenarioBytes)} | " +
                            $"lost {Mib(run.LostRepackScenarioBytes)} | net {Mib(run.NetScenarioBytes)} | " +
                            $"tex/draw {Perf(run.TextureNetPerDrawBytes)} | " +
                            $"geo/draw {Perf(run.GeometryPerDrawBytes)} | " +
                            $"blockers {blockers}");
                    }
                }

                foreach (var limit in CrossRigidUnitAtlasConfigurationLimits)
                {
                    if ((scope != UnitAtlasScope.AllPieces || blockTiled) &&
                        limit != CrossRigidUnitAtlasReportLimit)
                    {
                        continue;
                    }

                    var kept = FilterCrossRigidUnitAtlasUnits(units, limit)
                        .Select(unit => prepared.First(item =>
                            item.Unit.Id == unit.Id))
                        .ToArray();
                    lines.AddRange(BuildCrossRigidUnitAtlasLimitLines(
                        limit,
                        kept,
                        standalone,
                        input,
                        scenarioBase,
                        WsGeometry,
                        baselineTotal,
                        geometryBudgetBytes,
                        textureBudgetBytes,
                        Mib,
                        Pct,
                        Perf));
                }
            }

            lines.AddRange(BuildCrossRigidUnitAtlasPackingLines(
                units,
                baseInput,
                scenarioBase,
                WsGeometry,
                baselineTotal,
                geometryBudgetBytes,
                textureBudgetBytes,
                Mib,
                Pct,
                Perf));
            return lines;
        }

        private static List<string> BuildCrossRigidUnitAtlasLimitLines(
            int limit,
            UnitAtlasPrepared[] kept,
            IReadOnlyDictionary<string, UnitAtlasRunResult> standalone,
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
            string Mib(double bytes) => mib(bytes, 2);
            var usable = kept.Where(unit => unit.IsUsable).ToArray();
            var blockers = new SortedDictionary<string, double>(
                StringComparer.Ordinal);
            foreach (var unit in kept)
            {
                foreach (var (reason, draws) in unit.LostByReason)
                    blockers[reason] = blockers.GetValueOrDefault(reason) + draws;
            }

            var native = usable.Count(unit => unit.Fit!.MipShift == 0);
            var shifts = usable
                .Where(unit => unit.Fit!.MipShift > 0)
                .GroupBy(unit => unit.Fit!.MipShift)
                .OrderBy(group => group.Key)
                .Select(group =>
                    $"shift {group.Key} (1/{1 << group.Key} linear): {group.Count()} unit(s) / {group.Sum(unit => unit.Draws):0.###} draws")
                .ToArray();
            lines.Add(
                $"    [cfg <= {limit}] units {kept.Length:N0} with T1 " +
                $"{kept.Sum(unit => unit.Unit.T1Saving):0.###} " +
                $"(T0 {kept.Sum(unit => unit.Unit.T0Saving):0.###}); atlas-needing T1 " +
                $"{kept.Sum(unit => unit.AtlasNeedingT1Saving):0.###}, no atlas needed " +
                $"{kept.Sum(unit => unit.NoAtlasT1Saving):0.###}; lost to blockers: " +
                (blockers.Count == 0
                    ? "none"
                    : string.Join(
                        ", ",
                        blockers.Select(entry =>
                            $"{entry.Key} {entry.Value:0.###}"))));
            lines.Add(
                $"    [cfg <= {limit}] usable units {usable.Length:N0}: fit one page " +
                $"natively {native:N0} ({usable.Where(unit => unit.Fit!.MipShift == 0).Sum(unit => unit.Draws):0.###} draws); " +
                "need a uniform downscale " +
                (shifts.Length == 0 ? "none" : string.Join("; ", shifts)) +
                $"; do not fit even 1/{1 << CrossRigidUnitAtlasMaxMipShift}: " +
                $"{kept.Count(unit => unit.Fit is { Fits: false }):N0} " +
                "(draws used = one-page downscale, pieces on different pages " +
                "cannot merge)");

            string Summary(string label, UnitAtlasRunResult run)
                => $"    [cfg <= {limit}] {label}: units {run.UnitCount:N0}, payloads " +
                   $"{run.PayloadCount:N0}, draws {run.Draws:0.###} " +
                   $"({pct(run.Draws)} of baseline; strict T0 {run.T0Draws:0.###}), " +
                   $"atlas g {Mib(run.AtlasGlobalBytes)} / s {Mib(run.AtlasScenarioBytes)}, " +
                   $"retired s {Mib(run.RetiredScenarioBytes)} (vanilla {Mib(run.RetiredScenarioVanillaBytes)}), " +
                   $"lost repack s {Mib(run.LostRepackScenarioBytes)}, net s " +
                   $"{Mib(run.NetScenarioBytes)} => {perf(run.TextureNetPerDrawBytes)} MiB/draw; " +
                   $"geometry g {Mib(run.GeometryBytes)} => {perf(run.GeometryPerDrawBytes)} MiB/draw " +
                   $"(s {Mib(run.GeometryScenarioBytes)}), source geometry freed (info, s) " +
                   $"{Mib(run.FreedSourceGeometryScenarioBytes)}";
            string Curve(UnitAtlasRunResult run)
            {
                if (run.Curve.Count == 0)
                    return "empty";
                var points = new List<SharedAtlasCurvePoint>();
                foreach (var rank in new[] { 1, 2, 4, 8, 16, 32, 64, 128 })
                {
                    if (rank < run.Curve.Count)
                        points.Add(run.Curve[rank - 1]);
                }

                points.Add(run.Curve[^1]);
                return string.Join("; ", points.Select(point =>
                    $"#{point.Rank} {point.Draws:0.###} ({pct(point.Draws)}) / " +
                    $"{Mib(point.NetBytes)} ({(point.Draws > 0 ? perf(point.NetBytes / point.Draws) : "inf")}/draw)"));
            }

            string Reach(UnitAtlasRunResult run)
                => string.Join("; ", run.Reachable.Select(item =>
                    $"<= {item.LimitMiB:0.##} MiB/draw avg {item.AverageDraws:0.###} " +
                    $"({pct(item.AverageDraws)}, #{item.AverageRank}), marg " +
                    $"{item.MarginalDraws:0.###} ({pct(item.MarginalDraws)}, {item.MarginalComponents:N0} units)"));

            // (c) no budget.
            var all = RunCrossRigidUnitAtlas(kept, baseInput, scenarioBase, wsGeometry);
            lines.Add(Summary("(c) no budget", all));
            lines.Add(
                $"    [cfg <= {limit}] (c) curve (units by scenario net per draw; " +
                "rank: draws / cumulative scenario net): " + Curve(all));

            // (b) geometry at 4 MiB per draw, texture budget swept.
            var geometryOk = usable
                .Where(unit => standalone[unit.Unit.Id].GeometryPerDrawBytes <=
                               geometryBudgetBytes)
                .ToArray();
            var geometry = RunCrossRigidUnitAtlas(
                geometryOk,
                baseInput,
                scenarioBase,
                wsGeometry);
            lines.Add(Summary("(b) geometry <= 4 MiB/draw per unit", geometry));
            lines.Add(
                $"    [cfg <= {limit}] (b) curve: " + Curve(geometry));
            lines.Add(
                $"    [cfg <= {limit}] (b) draws reachable at scenario net per draw " +
                "(avg = best cumulative prefix, marg = units whose own marginal price fits): " +
                Reach(geometry));

            // (a) both budgets.
            var both = geometryOk
                .Where(unit => standalone[unit.Unit.Id].TextureNetPerDrawBytes <=
                               textureBudgetBytes)
                .ToArray();
            var bothRun = RunCrossRigidUnitAtlas(
                both,
                baseInput,
                scenarioBase,
                wsGeometry);
            lines.Add(Summary(
                $"(a) both budgets (standalone texture net <= {CrossRigidUnitAtlasTextureBudgetMiB} MiB/draw, geometry <= 4 MiB/draw)",
                bothRun));
            lines.Add(
                $"    [cfg <= {limit}] (a) curve: " + Curve(bothRun));

            // Native-resolution units only.
            var nativeOk = geometryOk
                .Where(unit => unit.Fit!.MipShift == 0)
                .ToArray();
            var nativeRun = RunCrossRigidUnitAtlas(
                nativeOk,
                baseInput,
                scenarioBase,
                wsGeometry);
            lines.Add(Summary("(n) geometry <= 4 MiB/draw, native one page only", nativeRun));
            lines.Add(
                $"    [cfg <= {limit}] (n) draws reachable at scenario net per draw: " +
                Reach(nativeRun));
            return lines;
        }
    }
}
