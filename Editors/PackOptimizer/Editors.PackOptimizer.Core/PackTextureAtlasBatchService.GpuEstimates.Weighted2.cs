using System.Diagnostics;
using System.Text;

namespace Editors.PackOptimizer.Core
{
    public sealed partial class PackTextureAtlasBatchService
    {
        // REPORT-ONLY GPU estimate A: weighted4 (Cinematic, 4-bone vertex, shaders/weighted4_*) mesh parts
        // whose vertices never use the 3rd / 4th bone weight could switch to the 2-bone vertex format
        // (Weighted) and the weighted2_* twin shader: smaller vertices and less skinning work per soldier.
        // Nothing is written and nothing feeds selection or emission. It is derived from the bone weight
        // audit's rigid pass (which reads every source-owned rigid the LOD audit reached) plus the asset
        // checks' components, materials and roots; it only runs when ReportDiagnostics is on.
        //
        // Tail weight of one vertex, in 1/255 units: what weighted2 skinning cannot reproduce. weighted4
        // applies w0 = b0, w1 = b1, w2 = b2 and an implicit w3 = 255 - (b0+b1+b2) (only when that sum is
        // <= 254); weighted2 applies w0 = b0 and w1 = 255 - b0 on bone indices 0 and 1. The tail is
        // b2 + w3 (or |b0 + b1 - 255| when both are 0); 0 means the two skinnings are identical on this vertex.
        private const int Gpu4To2TopUnits = 10;
        // 2 % and 5 % of 255, rounded down.
        private static readonly int[] Gpu4To2BucketMaxTail = [0, 1, 5, 12];
        private static readonly string[] Gpu4To2BucketNames =
            ["exactly 0", "<= 1/255 (quantisation noise)", "<= 2 %", "<= 5 %", "more than 5 %"];

        private static readonly string[] Gpu4To2SiblingSuffixes = ["", "_alpha", "_blood", "_alpha_blood"];

        internal static int GetWeighted4TailWeight(byte[] weights)
        {
            var sum = weights[0] + weights[1] + weights[2];
            var implicitFourth = sum <= 254 ? 255 - sum : 0;
            var tail = weights[2] + implicitFourth;
            // Without a 3rd/4th weight, weights that do not add to 1 still skin differently (w1 is b1 here
            // and 1 - b0 in weighted2).
            return tail > 0 ? tail : Math.Abs(weights[0] + weights[1] - 255);
        }

        // 0..3 = the first bucket whose cumulative limit holds, 4 = more.
        internal static int GetWeighted4TailBucket(int maxTail)
        {
            for (var bucket = 0; bucket < Gpu4To2BucketMaxTail.Length; bucket++)
            {
                if (maxTail <= Gpu4To2BucketMaxTail[bucket])
                    return bucket;
            }

            return Gpu4To2BucketMaxTail.Length;
        }

        internal enum Weighted2TwinStatus
        {
            Ok,
            NotWeighted4,
            NotInTable,
            NoTwin,
            SiblingWithoutTwin,
        }

        // Shader names as GetCompactionShaderName returns them ("weighted4_character_alpha"). The family is
        // the shader plus its _alpha / _blood / _alpha_blood siblings (the game swaps between them at run
        // time, e.g. on dismemberment), so the twin must exist for every member that exists. sameSlots is
        // true when the weighted4 and the weighted2 shader bind the same slots with the same channels.
        internal static Weighted2TwinStatus EvaluateWeighted2Twin(
            IReadOnlyDictionary<string, Dictionary<string, string>> shaders,
            string shader,
            out string twin,
            out bool sameSlots)
        {
            twin = string.Empty;
            sameSlots = false;
            const string four = "weighted4_";
            const string two = "weighted2_";
            if (!shader.StartsWith(four, StringComparison.Ordinal))
                return Weighted2TwinStatus.NotWeighted4;
            if (!shaders.TryGetValue(shader, out var fourMap))
                return Weighted2TwinStatus.NotInTable;

            twin = two + shader[four.Length..];
            if (!shaders.TryGetValue(twin, out var twoMap))
                return Weighted2TwinStatus.NoTwin;

            var stem = shader[four.Length..];
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var suffix in new[] { "_alpha", "_blood" })
                {
                    if (stem.EndsWith(suffix, StringComparison.Ordinal) && stem.Length > suffix.Length)
                    {
                        stem = stem[..^suffix.Length];
                        changed = true;
                    }
                }
            }

            foreach (var suffix in Gpu4To2SiblingSuffixes)
            {
                var member = four + stem + suffix;
                if (shaders.ContainsKey(member) && !shaders.ContainsKey(two + stem + suffix))
                    return Weighted2TwinStatus.SiblingWithoutTwin;
            }

            sameSlots = fourMap.Count == twoMap.Count &&
                        fourMap.All(pair => twoMap.TryGetValue(pair.Key, out var channels) &&
                                            channels.Equals(pair.Value, StringComparison.OrdinalIgnoreCase));
            return Weighted2TwinStatus.Ok;
        }

        private sealed record Gpu4To2PartInfo(
            int Vertices,
            bool Skinned,
            bool Cinematic,
            int Bucket,
            bool TwinOk,
            int SavedBytesPerVertex);

        private sealed class Gpu4To2BucketStats
        {
            public int Parts { get; set; }
            public HashSet<string> Rigids { get; } = new(StringComparer.OrdinalIgnoreCase);
            public long Vertices { get; set; }
            public long TailVertices { get; set; }
            public long SavedBytes { get; set; }
            public int MaterialsConverted { get; set; }
            public int MaterialsNeedingCopy { get; set; }
            public int PartsOnSharedMaterials { get; set; }
            public double Lod0VertexInstances { get; set; }
            public double ScenarioVertexInstances { get; set; }
            public double Lod0SavedByteInstances { get; set; }
            public Dictionary<string, double> UnitVertexInstances { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class Gpu4To2Result
        {
            public bool Ran { get; set; }
            public string? Failure { get; set; }
            public TimeSpan Elapsed { get; set; }
            public TimeSpan TailMeasure { get; set; }
            public string? Note { get; set; }
            public int Cinematic { get; set; }
            public int CinematicMeasured { get; set; }
            public long CinematicVertices { get; set; }
            public long CinematicTailVertices { get; set; }
            public int NoTwin { get; set; }
            public Dictionary<string, int> TwinStatusParts { get; } = new(StringComparer.Ordinal);
            public Dictionary<string, (int Parts, bool SameSlots)> TwinShaders { get; } = new(StringComparer.Ordinal);
            // Per exclusive tail bucket (all weighted4 parts), then per cumulative bucket (twin-ok parts only).
            public Gpu4To2BucketStats[] Exclusive { get; } = Enumerable.Range(0, 5).Select(_ => new Gpu4To2BucketStats()).ToArray();
            public Gpu4To2BucketStats[] Cumulative { get; } = Enumerable.Range(0, 4).Select(_ => new Gpu4To2BucketStats()).ToArray();
            public int RigidsWithCinematic { get; set; }
            public int[] RigidsFullyConvertible { get; } = new int[4];
            public double AllSkinnedLod0VertexInstances { get; set; }
            public double AllSkinnedScenarioVertexInstances { get; set; }
            public double Cinematic0VertexInstances { get; set; }
            public bool Weighted { get; set; }
        }

        private static void RunGpuWeighted2Estimate(BatchState state, CancellationToken cancellationToken)
        {
            var result = new Gpu4To2Result();
            state.GpuWeighted2Estimate = result;
            var timer = Stopwatch.StartNew();
            try
            {
                var audit = state.BoneWeightAudit;
                var checks = state.AssetChecks;
                if (audit == null || !audit.Ran || checks == null)
                {
                    result.Note = "the bone weight audit or the asset checks did not run";
                    return;
                }

                result.Ran = true;
                result.TailMeasure = TimeSpan.FromSeconds(audit.TailTicks / (double)Stopwatch.Frequency);
                var (table, tableError) = Wh3ShaderChannels.Value;
                if (table == null)
                {
                    result.Note = "the shader channel table is unavailable: " + tableError;
                    return;
                }

                ComputeGpu4To2(state, checks, audit, table, result, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Failure = $"{ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                result.Elapsed = timer.Elapsed;
                state.PhaseDurations["GPU estimate A (weighted4 to 2)"] = result.Elapsed;
            }
        }

        private static void ComputeGpu4To2(
            BatchState state,
            AssetChecksResult checks,
            BoneWeightAuditResult audit,
            Wh3ShaderChannelTable table,
            Gpu4To2Result result,
            CancellationToken cancellationToken)
        {
            // Materials of every (rigid, LOD, part) as the WSModels bind them.
            var materialsByPart = new Dictionary<(string Rigid, int Lod, int Part), HashSet<string>>();
            var usersByMaterial = new Dictionary<string, HashSet<(string Rigid, int Lod, int Part)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var component in checks.Components.Values.Where(item => item.SourceOwnedRigid))
            {
                for (var lod = 0; lod < component.MaterialAssignments.Length; lod++)
                {
                    for (var part = 0; part < component.MaterialAssignments[lod].Length; part++)
                    {
                        var material = Normalize(component.MaterialAssignments[lod][part]);
                        if (material.Length == 0)
                            continue;

                        var key = (component.RigidPath, lod, part);
                        if (!materialsByPart.TryGetValue(key, out var set))
                        {
                            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            materialsByPart[key] = set;
                        }

                        set.Add(material);
                        if (!usersByMaterial.TryGetValue(material, out var users))
                        {
                            users = [];
                            usersByMaterial[material] = users;
                        }

                        users.Add(key);
                    }
                }
            }

            var twinCache = new Dictionary<string, (Weighted2TwinStatus Status, string Twin, bool SameSlots)>(StringComparer.Ordinal);
            (Weighted2TwinStatus Status, string Twin, bool SameSlots) Twin(string materialPath)
            {
                if (!checks.Materials.TryGetValue(materialPath, out var material) || material.Document == null)
                    return (Weighted2TwinStatus.NotInTable, string.Empty, false);

                var name = GetCompactionShaderName(material.Shader) ?? string.Empty;
                if (!twinCache.TryGetValue(name, out var cached))
                {
                    var status = EvaluateWeighted2Twin(table.Shaders, name, out var twin, out var same);
                    cached = (status, twin, same);
                    twinCache[name] = cached;
                }

                return cached;
            }

            var infos = new Dictionary<(string Rigid, int Lod, int Part), Gpu4To2PartInfo>();
            var rigidsWithCinematic = new Dictionary<string, List<(int Lod, int Part, bool Ok, int Bucket)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var mesh in audit.Meshes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var skinned = mesh.Format is "Weighted" or "Cinematic";
                var cinematic = mesh.Format == "Cinematic" && !mesh.Unreadable && mesh.MaxTail >= 0;
                var key = (mesh.Rigid, mesh.Lod, mesh.Part);
                if (!cinematic)
                {
                    infos[key] = new Gpu4To2PartInfo(mesh.Vertices, skinned, false, 4, false, 0);
                    continue;
                }

                result.Cinematic++;
                result.CinematicMeasured++;
                result.CinematicVertices += mesh.Vertices;
                result.CinematicTailVertices += mesh.TailVertices;
                var bucket = GetWeighted4TailBucket(mesh.MaxTail);
                var exclusive = result.Exclusive[bucket];
                exclusive.Parts++;
                exclusive.Rigids.Add(mesh.Rigid);
                exclusive.Vertices += mesh.Vertices;
                exclusive.TailVertices += mesh.TailVertices;

                // Twin: every xml material binding this part needs one; no xml material, no twin known.
                var ok = false;
                var statusName = "no xml material binds the part (embedded material, shader unknown)";
                if (materialsByPart.TryGetValue(key, out var materials) && materials.Count > 0)
                {
                    ok = true;
                    statusName = "ok";
                    foreach (var material in materials)
                    {
                        var (status, twin, same) = Twin(material);
                        if (status != Weighted2TwinStatus.Ok)
                        {
                            ok = false;
                            statusName = status.ToString();
                            break;
                        }

                        var shaderName = GetCompactionShaderName(checks.Materials[material].Shader)!;
                        var current = result.TwinShaders.GetValueOrDefault(shaderName + " -> " + twin);
                        result.TwinShaders[shaderName + " -> " + twin] = (current.Parts + 1, same);
                    }
                }

                result.TwinStatusParts[statusName] = result.TwinStatusParts.GetValueOrDefault(statusName) + 1;
                var saved = mesh.Size4 > mesh.Size2 && mesh.Size2 > 0 ? mesh.Size4 - mesh.Size2 : 0;
                infos[key] = new Gpu4To2PartInfo(mesh.Vertices, true, true, bucket, ok, saved);
                if (!rigidsWithCinematic.TryGetValue(mesh.Rigid, out var list))
                {
                    list = [];
                    rigidsWithCinematic[mesh.Rigid] = list;
                }

                list.Add((mesh.Lod, mesh.Part, ok, bucket));
                for (var cumulative = bucket; cumulative < 4 && ok; cumulative++)
                {
                    var stats = result.Cumulative[cumulative];
                    stats.Parts++;
                    stats.Rigids.Add(mesh.Rigid);
                    stats.Vertices += mesh.Vertices;
                    stats.TailVertices += mesh.TailVertices;
                    stats.SavedBytes += (long)mesh.Vertices * saved;
                }
            }

            result.RigidsWithCinematic = rigidsWithCinematic.Count;
            for (var cumulative = 0; cumulative < 4; cumulative++)
            {
                result.RigidsFullyConvertible[cumulative] = rigidsWithCinematic.Values.Count(parts =>
                    parts.All(part => part.Ok && part.Bucket <= cumulative));

                // A converted part gets the weighted2 twin of its material; a material shared with a part that
                // stays weighted4 (or is not converted in this bucket) needs a copy for the converted ones.
                bool Converted((string Rigid, int Lod, int Part) key)
                    => infos.TryGetValue(key, out var info) && info.Cinematic && info.TwinOk && info.Bucket <= cumulative;
                var stats = result.Cumulative[cumulative];
                foreach (var (material, users) in usersByMaterial)
                {
                    var converted = users.Count(Converted);
                    if (converted == 0)
                        continue;

                    stats.MaterialsConverted++;
                    if (converted < users.Count)
                    {
                        stats.MaterialsNeedingCopy++;
                        stats.PartsOnSharedMaterials += converted;
                    }
                }
            }

            // Battle weighting: per root, entity weight of the army model x WSModel instance weight; LOD0 only
            // (every entity drawn at LOD0) and, secondarily, the scenario LOD probabilities.
            if (state.ArmyResidencyModel == null || checks.Roots.Count == 0)
            {
                result.Note = "the army residency model or the roots are unavailable; battle weighting not computed";
                return;
            }

            result.Weighted = true;
            var scenarioLods = state.LodAudit?.ScenarioLods ?? [];
            var scenarioProbabilities = state.LodAudit?.ScenarioLodProbabilities ?? [];
            foreach (var root in checks.Roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var unitWeight = CalculateExpectedCrossRigidArmyDrawWeight(state, root.VmdPath, 1.0, [(1.0, 1.0)]);
                if (unitWeight <= 0)
                    continue;

                foreach (var (wsModelPath, instanceWeight) in root.InstanceWeightByWsModel)
                {
                    if (!checks.Components.TryGetValue(wsModelPath, out var component) || !component.SourceOwnedRigid)
                        continue;

                    var factor = unitWeight * instanceWeight;
                    if (factor <= 0 || component.MaterialAssignments.Length == 0)
                        continue;

                    for (var part = 0; part < component.MaterialAssignments[0].Length; part++)
                    {
                        if (!infos.TryGetValue((component.RigidPath, 0, part), out var info) || !info.Skinned)
                            continue;

                        var vertexInstances = factor * info.Vertices;
                        result.AllSkinnedLod0VertexInstances += vertexInstances;
                        if (info.Cinematic)
                            result.Cinematic0VertexInstances += vertexInstances;
                        for (var cumulative = info.Bucket; cumulative < 4 && info.TwinOk; cumulative++)
                        {
                            var stats = result.Cumulative[cumulative];
                            stats.Lod0VertexInstances += vertexInstances;
                            stats.Lod0SavedByteInstances += vertexInstances * info.SavedBytesPerVertex;
                            stats.UnitVertexInstances[root.VmdPath] =
                                stats.UnitVertexInstances.GetValueOrDefault(root.VmdPath) + vertexInstances;
                        }
                    }

                    for (var index = 0; index < scenarioLods.Count; index++)
                    {
                        var lod = Math.Min(scenarioLods[index], component.MaterialAssignments.Length - 1);
                        var weight = factor * scenarioProbabilities[index];
                        for (var part = 0; part < component.MaterialAssignments[lod].Length; part++)
                        {
                            if (!infos.TryGetValue((component.RigidPath, lod, part), out var info) || !info.Skinned)
                                continue;

                            var vertexInstances = weight * info.Vertices;
                            result.AllSkinnedScenarioVertexInstances += vertexInstances;
                            for (var cumulative = info.Bucket; cumulative < 4 && info.TwinOk; cumulative++)
                                result.Cumulative[cumulative].ScenarioVertexInstances += vertexInstances;
                        }
                    }
                }
            }
        }

        private static void AppendGpuWeighted2EstimateSection(StringBuilder sb, BatchState state)
        {
            if (!state.ReportDiagnostics)
                return;

            sb.AppendLine("GPU estimate A: weighted4 meshes that only need 2 bones");
            sb.AppendLine("-------------------------------------------------------");
            var result = state.GpuWeighted2Estimate;
            if (result == null || !result.Ran)
            {
                sb.AppendLine($"Did not run. {result?.Note ?? string.Empty}".TrimEnd());
                sb.AppendLine();
                return;
            }

            sb.AppendLine(
                "Report only, nothing written. A weighted4 (Cinematic) part could switch to the 2-bone vertex format and " +
                "the weighted2_* twin shader when its vertices never use the 3rd/4th weight. Tail weight of a vertex (1/255 " +
                "units) = b2 + implicit w3 (255 - (b0+b1+b2) when that sum is <= 254), or |b0+b1-255| when both are 0: what " +
                "weighted2 skinning (w1 = 1 - w0 on bones 0 and 1) cannot reproduce; 0 is lossless. A part's class is the " +
                "maximum over its vertices. Scope: the source-owned rigids the bone weight audit read (all LODs).");
            if (result.Failure != null)
                sb.AppendLine($"Stopped early: {result.Failure}.");
            if (result.Note != null)
                sb.AppendLine(result.Note);
            sb.AppendLine(
                $"Analysis time: {result.Elapsed.TotalMilliseconds:N0} ms (aggregation and battle weighting) plus " +
                $"{result.TailMeasure.TotalMilliseconds:N0} ms measuring tail weights inside the bone weight audit's rigid pass " +
                $"(its rigid reading, shared with that section, is not counted).");
            sb.AppendLine(
                $"Weighted4 (Cinematic) parts measured: {result.CinematicMeasured:N0}, {result.CinematicVertices:N0} vertices, " +
                $"{result.CinematicTailVertices:N0} with a nonzero tail weight ({FormatLodAuditShare(result.CinematicTailVertices, result.CinematicVertices)}); " +
                $"rigids with such parts {result.RigidsWithCinematic:N0}.");

            sb.AppendLine("Classes by maximum tail weight over the part (exclusive; all weighted4 parts, twin or not):");
            for (var bucket = 0; bucket < 5; bucket++)
            {
                var stats = result.Exclusive[bucket];
                sb.AppendLine(
                    $"  {Gpu4To2BucketNames[bucket]}: {stats.Parts:N0} part(s) in {stats.Rigids.Count:N0} rigid(s), " +
                    $"{stats.Vertices:N0} vertices, vertices with a nonzero tail weight " +
                    $"{FormatLodAuditShare(stats.TailVertices, stats.Vertices)}");
            }

            sb.AppendLine("Material shader twins (parts by outcome; a part needs one for every material binding it):");
            foreach (var (status, count) in result.TwinStatusParts.OrderByDescending(pair => pair.Value)
                         .ThenBy(pair => pair.Key, StringComparer.Ordinal))
            {
                sb.AppendLine($"  {status}: {count:N0} part(s)");
            }

            sb.AppendLine("Shader -> twin of the parts with a twin (the twin and its _alpha/_blood siblings all exist in the vanilla shader table):");
            foreach (var (pair, (parts, same)) in result.TwinShaders.OrderByDescending(item => item.Value.Parts)
                         .ThenBy(item => item.Key, StringComparer.Ordinal).Take(15))
            {
                sb.AppendLine($"  {pair}: {parts:N0} part(s); {(same ? "same slot->channel map" : "slot->channel maps DIFFER")}");
            }

            sb.AppendLine("Qualifying parts (cumulative: tail weight up to the class, a weighted2 twin exists), vertex bytes at the RMV version's real sizes:");
            for (var bucket = 0; bucket < 4; bucket++)
            {
                var stats = result.Cumulative[bucket];
                sb.AppendLine(
                    $"  {Gpu4To2BucketNames[bucket]}: {stats.Parts:N0} part(s), {stats.Rigids.Count:N0} rigid(s) " +
                    $"({result.RigidsFullyConvertible[bucket]:N0} fully convertible), {stats.Vertices:N0} vertices, " +
                    $"vertex bytes saved {stats.SavedBytes:N0} ({FormatMiB(stats.SavedBytes)}); materials converted " +
                    $"{stats.MaterialsConverted:N0}, of which shared with a part that stays weighted4 (own copy needed) " +
                    $"{stats.MaterialsNeedingCopy:N0} ({stats.PartsOnSharedMaterials:N0} converted part(s) on them)");
            }

            if (!result.Weighted)
            {
                sb.AppendLine("Battle weighting: not computed.");
                sb.AppendLine("Cross-rigid W-tier blockers removed: not computed (the ideal-merge W tier reports merged payloads, not per-pair blockers).");
                sb.AppendLine();
                return;
            }

            sb.AppendLine(
                $"Army-weighted LOD0 vertex instances per battle (same entity weighting as the other estimates; every entity at LOD0): " +
                $"all skinned (Weighted + Cinematic) {result.AllSkinnedLod0VertexInstances:N0}, weighted4 " +
                $"{result.Cinematic0VertexInstances:N0} ({FormatLodAuditShare(result.Cinematic0VertexInstances, result.AllSkinnedLod0VertexInstances)} of skinned).");
            for (var bucket = 0; bucket < 4; bucket++)
            {
                var stats = result.Cumulative[bucket];
                sb.AppendLine(
                    $"  {Gpu4To2BucketNames[bucket]}: LOD0 vertex instances {stats.Lod0VertexInstances:N0} = " +
                    $"{FormatLodAuditShare(stats.Lod0VertexInstances, result.AllSkinnedLod0VertexInstances)} of skinned, " +
                    $"{FormatLodAuditShare(stats.Lod0VertexInstances, result.Cinematic0VertexInstances)} of weighted4; vertex bytes fetched " +
                    $"per battle frame saved {FormatMiB(stats.Lod0SavedByteInstances)}; with the scenario LOD mix " +
                    $"{stats.ScenarioVertexInstances:N0} of {result.AllSkinnedScenarioVertexInstances:N0} " +
                    $"({FormatLodAuditShare(stats.ScenarioVertexInstances, result.AllSkinnedScenarioVertexInstances)})");
            }

            foreach (var bucket in new[] { 0, 3 })
            {
                sb.AppendLine($"Top {Gpu4To2TopUnits} units (root VMDs) by saved LOD0 vertex instances, class {Gpu4To2BucketNames[bucket]}:");
                var units = result.Cumulative[bucket].UnitVertexInstances
                    .OrderByDescending(pair => pair.Value)
                    .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                    .Take(Gpu4To2TopUnits)
                    .ToList();
                foreach (var (unit, value) in units)
                    sb.AppendLine($"  {unit}: {value:N0}");
                if (units.Count == 0)
                    sb.AppendLine("  none");
            }

            sb.AppendLine("Cross-rigid W-tier blockers removed: not computed (the ideal-merge W tier reports merged payloads, not per-pair blockers).");
            sb.AppendLine();
        }
    }
}
