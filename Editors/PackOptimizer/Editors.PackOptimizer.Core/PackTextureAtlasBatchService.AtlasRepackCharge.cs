using System.Text;

namespace Editors.PackOptimizer.Core
{
    // ChargeAtlasForLostRepack: atlasing runs before the shared texture repack, and the repack skips
    // every rigid atlasing changed (AtlasChangedRigids). Whatever the repack would have saved on those
    // rigids is therefore lost, and the atlas value gate used to ignore that. This file predicts the
    // loss before atlasing runs and lets the gate add it to a batch's cost.
    //
    // Prediction (the cheapest honest one): the early per-unit repack analysis builds the signature sets
    // the repack acts on (Option C: each texture is in exactly one set; a set's saving is today's bytes
    // of its textures minus its rounded atlas, resident BCn bytes with full mip chains; the sum matches
    // the repack's own "all considered sets" estimate). The set saving is split over its textures by
    // mip-chain bytes. A texture's saving is lost when ANY of its mod-owned users is changed by an
    // atlas, because the repack then drops that texture from the set (the changed rigid keeps naming the
    // original). Approximations:
    //  - the split over textures is proportional, not the exact marginal effect of removing one
    //    texture from the atlas;
    //  - the repack realises only part of its estimate (Albion 74 %: closure drops, actual-bytes gate);
    //    the prediction is the estimate, an upper bound of what is really lost;
    //  - units are resident BCn bytes (the same unit as the gate's generated/retired bytes), not
    //    compressed .pack bytes.
    // A texture the atlas retires anyway (all of its references rewritten) is not charged: the
    // retirement credit already removes more than the crop would have. A texture already charged to an
    // accepted batch is not charged again.
    public sealed partial class PackTextureAtlasBatchService
    {
        internal sealed record AtlasRepackLossTexture(
            string Texture,
            long BytesSaved,
            IReadOnlyCollection<string> Rigids);

        internal sealed class AtlasRepackLossIndex
        {
            public AtlasRepackLossIndex(IEnumerable<AtlasRepackLossTexture> textures)
            {
                foreach (var texture in textures)
                {
                    if (texture.BytesSaved <= 0 || texture.Rigids.Count == 0)
                        continue;

                    Textures[texture.Texture] = texture;
                    foreach (var rigid in texture.Rigids)
                    {
                        if (!ByRigid.TryGetValue(rigid, out var list))
                        {
                            list = [];
                            ByRigid[rigid] = list;
                        }

                        list.Add(texture);
                    }
                }

                TotalBytes = Textures.Values.Sum(texture => texture.BytesSaved);
            }

            public Dictionary<string, AtlasRepackLossTexture> Textures { get; } =
                new(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, List<AtlasRepackLossTexture>> ByRigid { get; } =
                new(StringComparer.OrdinalIgnoreCase);

            public long TotalBytes { get; }
        }

        internal readonly record struct AtlasRepackLoss(
            long Bytes,
            double ExpectedBytes,
            IReadOnlyList<string> Textures,
            int RigidCount)
        {
            public static AtlasRepackLoss None { get; } = new(0, 0, [], 0);
        }

        // Pure core (unit-tested): the textures whose repack saving is lost when
        // `changedRigids` leave the repack, minus the excluded ones (retired by the atlas, or
        // charged to an earlier batch). `scenarioProbability` is the probability the texture is
        // resident in the modelled battle; the scenario share is bytes x probability.
        internal static AtlasRepackLoss CalculateAtlasRepackLoss(
            AtlasRepackLossIndex index,
            IEnumerable<string> changedRigids,
            Func<string, bool> isExcluded,
            Func<string, double> scenarioProbability,
            double scale = 1.0)
        {
            var lost = new SortedDictionary<string, AtlasRepackLossTexture>(StringComparer.OrdinalIgnoreCase);
            var rigids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rigid in changedRigids)
            {
                if (!index.ByRigid.TryGetValue(rigid, out var textures))
                    continue;

                rigids.Add(rigid);
                foreach (var texture in textures)
                {
                    if (lost.ContainsKey(texture.Texture) || isExcluded(texture.Texture))
                        continue;

                    lost[texture.Texture] = texture;
                }
            }

            long bytes = 0;
            double expected = 0;
            foreach (var texture in lost.Values)
            {
                bytes += ScaleAtlasRepackBytes(texture.BytesSaved, scale);
                expected += ScaleAtlasRepackBytes(texture.BytesSaved, scale) *
                            Math.Clamp(scenarioProbability(texture.Texture), 0.0, 1.0);
            }

            return new AtlasRepackLoss(bytes, expected, lost.Keys.ToArray(), rigids.Count);
        }

        // AtlasRepackChargeScale: the charge is the predicted loss times a calibration factor. 1.0 (the
        // default) leaves the bytes untouched.
        internal static long ScaleAtlasRepackBytes(long bytes, double scale)
            => scale == 1.0 ? bytes : (long)Math.Round(bytes * scale);

        private static AtlasRepackLossIndex? GetAtlasRepackLossIndex(BatchState state)
        {
            if (!state.ChargeAtlasForLostRepack)
                return null;
            if (state.AtlasRepackLossIndex != null)
                return state.AtlasRepackLossIndex;

            // The early per-unit repack analysis (it runs before atlasing whenever the repack is
            // enabled) builds the very signature sets the repack acts on. Without it (repack off, or
            // the analysis failed or ran out of budget) there is no prediction and nothing is charged.
            var result = state.UnitTextureRepack;
            if (result == null ||
                result.Failure != null ||
                result.UnavailableReason != null ||
                result.BudgetExhausted)
            {
                return null;
            }

            state.AtlasRepackLossIndex = BuildAtlasRepackLossIndex(
                BuildUnitRepackSetDecisions(result),
                result);
            return state.AtlasRepackLossIndex;
        }

        // Each built (positive-saving) signature set's saving is split over its textures in
        // proportion to their full mip-chain bytes; a texture's rigids are the mod-owned rigids of
        // every unit part that uses it (only those can be changed by an atlas).
        private static AtlasRepackLossIndex BuildAtlasRepackLossIndex(
            IReadOnlyList<UnitRepackSetDecision> decisions,
            UnitTextureRepackResult result)
        {
            var textures = new List<AtlasRepackLossTexture>();
            foreach (var decision in decisions)
            {
                if (!decision.Built || decision.Today <= 0)
                    continue;

                foreach (var item in decision.Set.Items)
                {
                    var rigids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var unitIndex in decision.Set.Units)
                    {
                        if (!result.Units[unitIndex].Textures.TryGetValue(item.Entry, out var use))
                            continue;

                        foreach (var part in use.Parts)
                        {
                            if (result.Rigids.TryGetValue(part.Rigid, out var rigid) && rigid.ModOwned)
                                rigids.Add(Normalize(part.Rigid));
                        }
                    }

                    if (rigids.Count == 0 || item.Entry.Layout == null)
                        continue;

                    var share = (long)Math.Round(
                        (double)decision.Saving * item.Entry.Layout.ChainBytes / decision.Today);
                    textures.Add(new AtlasRepackLossTexture(Normalize(item.Entry.Path), share, rigids));
                }
            }

            return new AtlasRepackLossIndex(textures);
        }

        // Marks the textures an accepted batch has been charged for, so a later batch touching the
        // same textures is not charged twice, and keeps the report lines. The totals count only the
        // textures not charged before (a standalone estimate may predate an earlier acceptance).
        private static AtlasRepackChargeUndo? RecordAtlasRepackChargeAccepted(
            BatchState state,
            IReadOnlyList<AtlasCandidate> batch,
            AtlasValueGateResidencyEstimate residency)
        {
            var index = state.AtlasRepackLossIndex;
            if (index == null || residency.LostRepackTextures is not { Count: > 0 } lostTextures)
                return null;

            long bytes = 0;
            var newlyCharged = new List<string>();
            foreach (var texture in lostTextures)
            {
                if (!state.AtlasRepackChargedTextures.Add(texture))
                    continue;

                newlyCharged.Add(texture);
                if (index.Textures.TryGetValue(texture, out var entry))
                    bytes += ScaleAtlasRepackBytes(entry.BytesSaved, state.AtlasRepackChargeScale);
            }

            if (newlyCharged.Count == 0)
                return null;

            var line =
                $"batch #{state.AtlasValueGateBatchesAccepted}: candidates={batch.Count}, " +
                $"rigids changed with lost repack={residency.LostRepackRigidCount}, " +
                $"textures={newlyCharged.Count}, lost repack={FormatMiB(bytes)}, " +
                $"scenario share={FormatMiB(residency.ExpectedArmyLostRepackBytes)}";
            state.AtlasRepackChargedBytesAccepted += bytes;
            state.AtlasRepackChargedExpectedBytesAccepted += residency.ExpectedArmyLostRepackBytes;
            state.AtlasRepackChargeBatchesCharged++;
            state.AtlasRepackChargeLines.Add(line);
            return new AtlasRepackChargeUndo(
                newlyCharged,
                bytes,
                residency.ExpectedArmyLostRepackBytes,
                line);
        }

        // A batch the sibling invariant drops is not built: its charge goes back.
        private static void UndoAtlasRepackCharge(BatchState state, AtlasRepackChargeUndo? undo)
        {
            if (undo == null)
                return;

            foreach (var texture in undo.Textures)
                state.AtlasRepackChargedTextures.Remove(texture);
            state.AtlasRepackChargedBytesAccepted -= undo.Bytes;
            state.AtlasRepackChargedExpectedBytesAccepted -= undo.ExpectedBytes;
            state.AtlasRepackChargeBatchesCharged--;
            state.AtlasRepackChargeLines.Remove(undo.Line);
        }

        internal sealed record AtlasRepackChargeUndo(
            IReadOnlyList<string> Textures,
            long Bytes,
            double ExpectedBytes,
            string Line);

        internal const string AtlasRepackChargeRejectionMarker = "[repack charge decided]";

        // When the charge turned an otherwise accepted batch into a rejection, say so in the reason
        // (RejectAtlasValueGateGroup counts these) and count the flipped evaluation.
        private static string DescribeAtlasRepackChargeFlip(
            BatchState state,
            AtlasValueGateResidencyEstimate residency,
            Func<double, double, bool> acceptsWithoutCharge)
        {
            if (residency.LostRepackBytes <= 0 && residency.ExpectedArmyLostRepackBytes <= 0)
                return string.Empty;

            var accepted = acceptsWithoutCharge(
                GetChargeableAtlasValueGateBytes(
                    residency.GeneratedBcnBytes,
                    residency.RetiredSourceBcnBytes),
                GetChargeableAtlasValueGateBytes(
                    residency.ExpectedArmyGeneratedBcnBytes,
                    residency.ExpectedArmyRetiredSourceBcnBytes));
            if (!accepted)
                return string.Empty;

            state.AtlasRepackChargeDecisionFlips++;
            return $" {AtlasRepackChargeRejectionMarker} lost shared-repack saving " +
                   $"{FormatMiB(residency.LostRepackBytes)} (scenario " +
                   $"{FormatMiB(residency.ExpectedArmyLostRepackBytes)}) is what exceeded the budget.";
        }

        private static void AppendAtlasRepackChargeReport(StringBuilder sb, BatchState state)
        {
            if (!state.ChargeAtlasForLostRepack)
                return;

            sb.AppendLine();
            sb.AppendLine("Atlas lost-repack charge");
            sb.AppendLine("------------------------");
            var index = state.AtlasRepackLossIndex;
            if (index == null)
            {
                sb.AppendLine("Charge enabled, but no early texture-coverage analysis was available (repack off or analysis incomplete): nothing charged.");
                return;
            }

            sb.AppendLine(
                "Cost added to the gate = resident BCn bytes of the repack saving predicted for every texture used by a mod-owned " +
                "rigid the batch changes (the early per-unit repack analysis' signature-set saving, split over the set's textures by " +
                "mip-chain bytes); scenario share = bytes x the texture's current resident probability (the batch's own probability " +
                "when the texture is not an affected source texture). A texture the atlas retires, or one already charged to an " +
                "accepted batch, is not charged. Approximation: the estimate is the repack's pre-closure figure, an upper bound of " +
                "what it realises.");
            sb.AppendLine(
                $"Textures in the prediction index: {index.Textures.Count:N0} " +
                $"({FormatMiB(index.TotalBytes)} total predicted repack saving, {index.ByRigid.Count:N0} mod-owned rigids).");
            sb.AppendLine($"Charge scale (AtlasRepackChargeScale, multiplies the predicted loss): {state.AtlasRepackChargeScale:0.###}");
            sb.AppendLine($"Batches charged: {state.AtlasRepackChargeBatchesCharged:N0}");
            sb.AppendLine($"Textures charged: {state.AtlasRepackChargedTextures.Count:N0}");
            sb.AppendLine($"Lost repack charged, global: {FormatMiB(state.AtlasRepackChargedBytesAccepted)}");
            sb.AppendLine($"Lost repack charged, scenario share: {FormatMiB(state.AtlasRepackChargedExpectedBytesAccepted)}");
            sb.AppendLine(
                $"Lost repack charged, global, in bytes: {state.AtlasRepackChargedBytesAccepted:N0} " +
                "(the charged loss of the accepted batches; the realised loss is this run's 'Realised' repack saving subtracted from the " +
                "paired atlases-off run's, both printed in the Shared texture repack section; a run cannot know its own atlases-off figure)");
            sb.AppendLine($"Gate evaluations the charge flipped to rejected: {state.AtlasRepackChargeDecisionFlips:N0}");
            sb.AppendLine($"Rejected groups whose rejection hinged on the charge: {state.AtlasRepackChargeGroupsRejected:N0}");
            foreach (var line in state.AtlasRepackChargeLines.Take(200))
                sb.AppendLine("  " + line);
            if (state.AtlasRepackChargeLines.Count > 200)
                sb.AppendLine($"  ... {state.AtlasRepackChargeLines.Count - 200:N0} more");
        }
    }
}
