using System.Globalization;
using System.Text;

namespace Editors.PackOptimizer.Core
{
    // Bench-only, off by default. Nothing here runs unless the bench sets
    // UnitKeys (--debug-ceiling-units) or ListPath (--debug-ceiling-list).
    internal static class CrossRigidDebugCeiling
    {
        // Unit keys (land_units keys) or root VMD paths.
        public static string[] UnitKeys { get; set; } = [];

        // When set, a TSV of every unit-atlas candidate context (LOD0 parts per
        // soldier before / after) is written here.
        public static string? ListPath { get; set; }

        public static bool Enabled => UnitKeys.Length != 0;
    }

    public sealed partial class PackTextureAtlasBatchService
    {
        // Resolves the ceiling units to root VMDs: every root VMD the army
        // model maps to one of the unit keys, plus VMD paths given directly.
        private static void ResolveCrossRigidCeilingVmds(
            BatchState state,
            IReadOnlyList<string> vmdRoots)
        {
            state.CrossRigidCeilingVmds.Clear();
            state.CrossRigidCeilingActive = false;
            if (!CrossRigidDebugCeiling.Enabled)
                return;

            if (!string.IsNullOrEmpty(CrossRigidDebugCeiling.ListPath))
                File.Delete(CrossRigidDebugCeiling.ListPath + ".payloads.tsv");

            var keys = new HashSet<string>(
                CrossRigidDebugCeiling.UnitKeys.Select(Normalize),
                StringComparer.OrdinalIgnoreCase);
            var model = state.ArmyResidencyModel;
            foreach (var root in vmdRoots)
            {
                var vmd = Normalize(root);
                if (keys.Contains(vmd))
                {
                    state.CrossRigidCeilingVmds.Add(vmd);
                    continue;
                }

                if (model != null &&
                    model.UnitsByVmd.TryGetValue(vmd, out var byCategory) &&
                    byCategory.Values.Any(units => units.Any(unit =>
                        keys.Contains(unit) ||
                        keys.Contains(unit[(unit.IndexOf(':') + 1)..]))))
                {
                    state.CrossRigidCeilingVmds.Add(vmd);
                }
            }
        }

        private static bool IsCrossRigidCeilingPayload(
            BatchState state,
            IEnumerable<CrossRigidMergeAnalysisEntry> plans)
            => state.CrossRigidCeilingVmds.Count != 0 &&
               plans.Any() &&
               plans.All(plan => state.CrossRigidCeilingVmds.Contains(plan.VmdPath));

        // The part of a ceiling bin whose material the merged part keeps: the
        // largest source part (most vertices), ties by material path.
        private static string GetCrossRigidCeilingBinMaterial(
            IEnumerable<CrossRigidGeneratedSourcePart> bin)
            => bin
                .OrderByDescending(part => part.Model.Mesh.VertexList.Length)
                .ThenBy(
                    part => Normalize(part.MaterialPath),
                    StringComparer.OrdinalIgnoreCase)
                .ThenBy(part => part.InstanceIndex)
                .First()
                .MaterialPath;

        // One row per emitted ceiling payload (LOD0): raw source parts, merged
        // output parts and the T1 pooled estimate for the same WSModels.
        private static void LogCrossRigidCeilingPayload(
            BatchState state,
            CrossRigidMergeAnalysisEntry plan,
            string generatedRigidPath,
            int sourceParts,
            int outputParts,
            IReadOnlyDictionary<string, int> sourceLodByWsModel,
            IReadOnlyDictionary<string, CrossRigidAnalysisComponent> components)
        {
            var path = CrossRigidDebugCeiling.ListPath;
            if (string.IsNullOrEmpty(path))
                return;

            var instances = new List<(CrossRigidAnalysisComponent Component, int SourceLodIndex)>();
            foreach (var (wsModel, lod) in sourceLodByWsModel)
            {
                if (components.TryGetValue(wsModel, out var component))
                    instances.Add((component, lod));
            }

            var expected = GetCrossRigidIdealMergeConfigurationDraws(state, instances);
            File.AppendAllText(
                path + ".payloads.tsv",
                string.Join(
                    "\t",
                    plan.VmdPath,
                    plan.AttachmentIdentity,
                    Normalize(generatedRigidPath),
                    sourceParts.ToString(CultureInfo.InvariantCulture),
                    outputParts.ToString(CultureInfo.InvariantCulture),
                    expected[1].ToString(CultureInfo.InvariantCulture),
                    plan.AggregatedConfigurationProbability.ToString("0.000000", CultureInfo.InvariantCulture),
                    string.Join(",", sourceLodByWsModel.Keys.OrderBy(k => k, StringComparer.Ordinal))) +
                Environment.NewLine);
        }

        private static void WriteCrossRigidCeilingCandidateList(BatchState state)
        {
            var path = CrossRigidDebugCeiling.ListPath;
            if (string.IsNullOrEmpty(path))
                return;

            var model = state.ArmyResidencyModel;
            var accounting = state.CrossRigidIdealMergeAccounting;
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine(string.Join(
                "\t",
                "vmd", "attachment", "units", "soldiers", "configs",
                "lod0_before_min", "lod0_before_avg", "lod0_before_max",
                "lod0_t0_avg", "lod0_t1_min", "lod0_t1_avg", "lod0_t1_max",
                "t1_saving_army"));
            foreach (var context in accounting.Contexts)
            {
                if (context.PayloadStats == null)
                    continue;
                var stats = context.PayloadStats
                    .Where(item => item.Payload.Lod0Before >= 0 && item.Mass > 0)
                    .ToArray();
                if (stats.Length == 0)
                    continue;

                double mass = stats.Sum(item => item.Mass);
                double Avg(Func<CrossRigidIdealMergePayload, int> select)
                    => stats.Sum(item => item.Mass * select(item.Payload)) / mass;
                var units = new List<string>();
                var soldiers = new List<string>();
                if (model != null &&
                    model.UnitsByVmd.TryGetValue(context.VmdPath, out var byCategory))
                {
                    foreach (var unit in byCategory.Values
                                 .SelectMany(set => set)
                                 .Distinct(StringComparer.OrdinalIgnoreCase)
                                 .OrderBy(unit => unit, StringComparer.Ordinal))
                    {
                        units.Add(unit);
                        soldiers.Add(
                            model.EntityCountByUnit.TryGetValue(unit, out var count)
                                ? count.ToString(inv)
                                : "?");
                    }
                }

                sb.AppendLine(string.Join(
                    "\t",
                    context.VmdPath,
                    context.AttachmentIdentity,
                    string.Join(",", units),
                    string.Join(",", soldiers),
                    context.ConfigurationCount.ToString(inv),
                    stats.Min(item => item.Payload.Lod0Before).ToString(inv),
                    Avg(payload => payload.Lod0Before).ToString("0.00", inv),
                    stats.Max(item => item.Payload.Lod0Before).ToString(inv),
                    Avg(payload => payload.Lod0T0).ToString("0.00", inv),
                    stats.Min(item => item.Payload.Lod0T1).ToString(inv),
                    Avg(payload => payload.Lod0T1).ToString("0.00", inv),
                    stats.Max(item => item.Payload.Lod0T1).ToString(inv),
                    context.T1Saving.ToString("0.000", inv)));
            }

            File.WriteAllText(path, sb.ToString());
        }
    }
}
