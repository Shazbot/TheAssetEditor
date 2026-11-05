using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Xml;
using Shared.Core.PackFiles.Models;
using Shared.GameFormats.RigidModel;

namespace Editors.PackOptimizer.Core
{
    // Report-only Phase 0: how much would atlasing get if it ran AFTER the cross-rigid merges and
    // the shared texture repack, on their rewritten rigids/materials/pages, ignoring the source
    // textures those stages left unreferenced?
    //
    // The estimate leaves the real pipeline alone (the run is the atlases-off run). It builds a
    // second BatchState whose Source is an overlay view of the live post-repack pack (Output
    // files, in-memory WSModels/rigids/VMDs on top of the source pack), so every existing stage
    // (usage index, candidate discovery, planning, the dry-run value gate) sees the repack pages,
    // the repoint materials, the clone rigids and the cross-rigid generated WSModels as pack-owned
    // assets without a single change to those stages. The estimate only plans: no atlas is built.
    public sealed partial class PackTextureAtlasBatchService
    {
        // View of the pack as it stands after the repack: live in-memory assets first, then the
        // output container (repack pages and materials), then the source pack.
        internal sealed class AtlasEstimateOverlayContainer : IPackFileContainer
        {
            private readonly IPackFileContainer _source;
            private readonly IPackFileContainer? _output;
            private readonly Dictionary<string, PackFile> _live;
            private IReadOnlyDictionary<string, PackFile>? _all;

            public AtlasEstimateOverlayContainer(
                IPackFileContainer source,
                IPackFileContainer? output,
                Dictionary<string, PackFile> live)
            {
                _source = source;
                _output = output;
                _live = live;
            }

            public int LiveFileCount => _live.Count;
            public string Name => _source.Name;
            public bool IsReadOnly { get => true; set { } }
            public bool IsCaPackFile { get => _source.IsCaPackFile; set { } }
            public string? SystemFilePath => _source.SystemFilePath;
            public PackFileSettings PackFileSettings => _source.PackFileSettings;
            public PackFileContainerType ContainerType => _source.ContainerType;

            public void SaveSettings()
            {
            }

            public int GetFileCount() => GetAllFiles().Count;

            public PackFile? FindFile(string path)
            {
                var normalized = Normalize(path);
                if (_live.TryGetValue(normalized, out var live))
                    return live;

                return _output?.FindFile(normalized) ?? _source.FindFile(normalized);
            }

            public bool ContainsFile(string path) => FindFile(path) != null;

            public string? GetFullPath(PackFile file)
                => _source.GetFullPath(file) ?? _output?.GetFullPath(file);

            public IReadOnlyDictionary<string, PackFile> GetAllFiles()
            {
                if (_all != null)
                    return _all;

                var all = new Dictionary<string, PackFile>(StringComparer.OrdinalIgnoreCase);
                foreach (var (path, file) in _source.GetAllFiles())
                    all[path] = file;
                if (_output != null)
                {
                    foreach (var (path, file) in _output.GetAllFiles())
                        all[path] = file;
                }

                foreach (var (path, file) in _live)
                    all[path] = file;
                _all = all;
                return all;
            }

            public SortedDictionary<string, List<string>> GetAllFilesByFolder()
                => _source.GetAllFilesByFolder();

            public List<(string Path, PackFile File)> GetDirectoryContent(string directoryPath)
                => _source.GetDirectoryContent(directoryPath);

            public List<(string Path, PackFile File)> SearchFiles(
                string? textFilter,
                IReadOnlyList<string>? extensions)
                => _source.SearchFiles(textFilter, extensions);
        }

        // One source texture of an accepted atlas batch, as the value gate recorded it.
        internal sealed record AtlasEstimateTextureRetirementInput(
            string TexturePath,
            long BcnBytes,
            bool IsOwnedBySourcePack,
            bool HasDirectVmdReference,
            int ReferenceCount,
            int RewrittenReferenceCountAfter,
            double ExpectedRetiredBcnBytes);

        // The retired-source accounting of the estimate, split by who owned the texture.
        internal sealed record AtlasEstimateRetirementSplit(
            int SourceTextures,
            long SourceBytes,
            double SourceExpectedBytes,
            int PageTextures,
            long PageBytes,
            double PageExpectedBytes,
            int VanillaTextures,
            long VanillaBytes,
            double VanillaExpectedBytes,
            int PartiallyUsedPages,
            long PartiallyUsedPageBytes);

        // A texture counts as retired only when its owner is the pack and every reference to it was
        // rewritten (the gate's own rule). A repack page is pack-owned; a partially used page stays
        // resident and earns no credit. Vanilla textures are never retired.
        internal static AtlasEstimateRetirementSplit ClassifyAtlasEstimateRetirement(
            IEnumerable<AtlasEstimateTextureRetirementInput> diagnostics,
            IReadOnlySet<string> repackPagePaths)
        {
            int sourceTextures = 0, pageTextures = 0, vanillaTextures = 0, partialPages = 0;
            long sourceBytes = 0, pageBytes = 0, vanillaBytes = 0, partialPageBytes = 0;
            double sourceExpected = 0, pageExpected = 0, vanillaExpected = 0;
            foreach (var diagnostic in diagnostics)
            {
                var path = Normalize(diagnostic.TexturePath);
                var isPage = repackPagePaths.Contains(path);
                var retired = IsAtlasValueGateSourceTextureRetired(
                    diagnostic.IsOwnedBySourcePack,
                    diagnostic.HasDirectVmdReference,
                    diagnostic.ReferenceCount,
                    diagnostic.RewrittenReferenceCountAfter);
                if (isPage && !retired && diagnostic.RewrittenReferenceCountAfter > 0)
                {
                    partialPages++;
                    partialPageBytes += diagnostic.BcnBytes;
                }

                if (!diagnostic.IsOwnedBySourcePack)
                {
                    // Never retired, but a vanilla texture can still carry scenario credit: report it.
                    vanillaTextures += retired ? 1 : 0;
                    vanillaExpected += diagnostic.ExpectedRetiredBcnBytes;
                    continue;
                }

                if (isPage)
                {
                    pageExpected += diagnostic.ExpectedRetiredBcnBytes;
                    if (retired)
                    {
                        pageTextures++;
                        pageBytes += diagnostic.BcnBytes;
                    }
                }
                else
                {
                    sourceExpected += diagnostic.ExpectedRetiredBcnBytes;
                    if (retired)
                    {
                        sourceTextures++;
                        sourceBytes += diagnostic.BcnBytes;
                    }
                }
            }

            return new AtlasEstimateRetirementSplit(
                sourceTextures,
                sourceBytes,
                sourceExpected,
                pageTextures,
                pageBytes,
                pageExpected,
                vanillaTextures,
                vanillaBytes,
                vanillaExpected,
                partialPages,
                partialPageBytes);
        }

        // The live (post-repack) in-memory assets that differ from, or are missing in, the source
        // pack and the output container, as pack files the overlay serves.
        private static Dictionary<string, PackFile> BuildAtlasEstimateLiveFiles(
            BatchState state,
            CancellationToken cancellationToken)
        {
            var live = new Dictionary<string, PackFile>(StringComparer.OrdinalIgnoreCase);

            void AddBytes(string path, byte[] data)
            {
                var normalized = Normalize(path);
                live[normalized] = PackFile.CreateFromBytes(Path.GetFileName(normalized), data);
            }

            foreach (var (wsPath, doc) in state.WsDocuments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (state.ModifiedWsModels.Contains(wsPath) ||
                    state.CrossRigidGeneratedWsModelPaths.Contains(wsPath) ||
                    (!state.Source.ContainsFile(wsPath) && state.Output.FindFile(wsPath) == null))
                {
                    AddBytes(wsPath, Encoding.UTF8.GetBytes(doc.OuterXml));
                }
            }

            foreach (var (vmdPath, doc) in state.ModifiedVmdDocuments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddBytes(vmdPath, Encoding.UTF8.GetBytes(doc.OuterXml));
            }

            var rigidPaths = state.RigidModels.Keys
                .Where(path =>
                    state.ModifiedRigids.Contains(path) ||
                    state.CrossRigidGeneratedRigidPaths.Contains(path) ||
                    (!state.Source.ContainsFile(path) && state.Output.FindFile(path) == null))
                .ToArray();
            var rigidFiles = new (string Path, byte[] Data)?[rigidPaths.Length];
            Parallel.For(
                0,
                rigidPaths.Length,
                new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount),
                },
                index =>
                {
                    var path = rigidPaths[index];
                    var rmv = state.RigidModels[path];
                    try
                    {
                        rmv.RecalculateOffsets();
                        var data = ModelFactory.Create().Save(
                            rmv,
                            validateByReloading: false,
                            logProgress: false);
                        rigidFiles[index] = (path, data);
                    }
                    catch (Exception ex) when (
                        ex is InvalidOperationException or
                        ArgumentException or
                        IndexOutOfRangeException)
                    {
                        // Left to the source bytes: the estimate then reads the pre-change rigid.
                    }
                });
            foreach (var rigidFile in rigidFiles)
            {
                if (rigidFile is { } entry)
                    AddBytes(entry.Path, entry.Data);
            }

            return live;
        }

        // A second BatchState sharing the inputs of the real one by copy: every settable property
        // is copied, every collection property is copied by content (the objects inside are shared,
        // but the estimate only reads them). Atlas-owned accumulators and the caches that depend
        // on what the Source container resolves start empty.
        private static readonly HashSet<string> AtlasEstimateFreshProperties =
            new(StringComparer.Ordinal)
            {
                nameof(BatchState.Usages),
                nameof(BatchState.ProcessedMeshes),
                nameof(BatchState.ReachableWsModelsByRoot),
                nameof(BatchState.ReachableWsModelsByRootVersion),
                nameof(BatchState.GameplayTraversalContainerResolutions),
                nameof(BatchState.WsModelConsumerEntries),
                nameof(BatchState.MaterialConsumerEntries),
                nameof(BatchState.SkipDetails),
                nameof(BatchState.PhaseDurations),
                nameof(BatchState.TaintedGameplayWsModels),
                nameof(BatchState.AtlasChangedRigids),
                nameof(BatchState.AtlasChangedParts),
                nameof(BatchState.MaterialDocuments),
                nameof(BatchState.SourceBcnResidency),
                nameof(BatchState.OutputBcnResidency),
            };

        // Bench-only report estimate (atlas order "after-repack-estimate"); WHMM requests never reach
        // it. The reflective Add only targets BatchState's own collections, whose Add methods are
        // also called directly elsewhere, so trimming keeps them.
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
            "Trimming",
            "IL2075",
            Justification = "Bench-only estimate; BatchState collection Add methods are statically referenced.")]
        private static BatchState CreateAtlasEstimateState(
            BatchState real,
            IPackFileContainer overlay)
        {
            var estimate = new BatchState(
                overlay,
                real.Output,
                real.PackFileService,
                real.SourcePath,
                real.OutputPath,
                real.ReportPath,
                real.MergeCompatibleMeshesEnabled,
                real.ShareAtlasesAcrossVmdsEnabled,
                real.OptimizeGeometryEnabled);
            foreach (var property in typeof(BatchState).GetProperties(
                         BindingFlags.Public | BindingFlags.Instance))
            {
                if (!property.CanRead ||
                    property.GetIndexParameters().Length != 0 ||
                    AtlasEstimateFreshProperties.Contains(property.Name) ||
                    property.Name.StartsWith("AtlasValueGate", StringComparison.Ordinal) ||
                    property.Name is nameof(BatchState.Source) or nameof(BatchState.Output))
                {
                    continue;
                }

                var value = property.GetValue(real);
                if (property.GetSetMethod() is { IsPublic: true })
                {
                    property.SetValue(estimate, value);
                    continue;
                }

                if (value == null || value is string)
                    continue;

                var target = property.GetValue(estimate);
                switch (target)
                {
                    case IDictionary targetDictionary when value is IDictionary sourceDictionary:
                        foreach (DictionaryEntry entry in sourceDictionary)
                            targetDictionary[entry.Key] = entry.Value;
                        break;
                    case IList targetList when value is IEnumerable sourceList:
                        foreach (var item in sourceList)
                            targetList.Add(item);
                        break;
                    case not null when value is IEnumerable sourceItems:
                        var add = target.GetType().GetMethod("Add", BindingFlags.Public | BindingFlags.Instance);
                        if (add != null && add.GetParameters().Length == 1)
                        {
                            foreach (var item in sourceItems)
                                add.Invoke(target, [item]);
                        }

                        break;
                }
            }

            estimate.BuildAtlases = true;
            estimate.AtlasAfterRepackEstimateRequested = false;
            estimate.AtlasAfterRepackEstimateReport = null;
            // The "already generated atlas" guard rejects textures\asset_editor\atlases\, which is
            // where the repack writes its pages. Real atlases do not exist in this mode (the run
            // is the atlases-off run), so the guard is exempted here by switching it off.
            estimate.ExistingAtlasOutputDetected = false;
            estimate.ExistingGeneratedAtlasCandidateCount = 0;
            return estimate;
        }

        private void RunAtlasAfterRepackEstimate(
            BatchState real,
            IReadOnlyList<string> atlasVmdRoots,
            bool shareAtlasesAcrossVmds,
            IReadOnlyCollection<string> originalReachable,
            CancellationToken cancellationToken,
            IProgress<TextureAtlasPackProgress>? progress)
        {
            var total = Stopwatch.StartNew();
            var timings = new List<(string Name, TimeSpan Elapsed)>();
            var stopwatch = Stopwatch.StartNew();
            void Lap(string name)
            {
                timings.Add((name, stopwatch.Elapsed));
                stopwatch.Restart();
            }

            var sb = new StringBuilder();
            sb.AppendLine("Atlas after repack (estimate)");
            sb.AppendLine("-----------------------------");
            sb.AppendLine(
                "Report-only dry run: atlas candidates are discovered and gated on the state the " +
                "shared repack leaves (its pages, rewritten materials/rigids/WSModels, clone rigids " +
                "and the cross-rigid generated WSModels). Nothing is built; the output pack is the " +
                "atlases-off pack.");
            if (!shareAtlasesAcrossVmds)
            {
                sb.AppendLine("Not estimated: the estimate plans the pack-wide atlas pass only.");
                real.AtlasAfterRepackEstimateReport = sb.AppendLine().ToString();
                return;
            }

            ReportProgress(progress, "Atlas after repack (estimate): building the post-repack view");
            var live = BuildAtlasEstimateLiveFiles(real, cancellationToken);
            var overlay = new AtlasEstimateOverlayContainer(real.Source, real.Output, live);
            Lap("post-repack view (live WSModels/rigids/VMDs serialised)");
            var estimate = CreateAtlasEstimateState(real, overlay);
            estimate.CancellationToken = cancellationToken;
            Lap("estimate state copy");

            var repackPages = real.SharedRepackTexturePaths
                .Select(Normalize)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            ReportProgress(progress, "Atlas after repack (estimate): indexing WSModels");
            BuildWsUsageIndex(estimate, cancellationToken, progress);
            IndexTaintedGameplayWsModels(estimate, cancellationToken);
            Lap("live WSModel usage index");

            estimate.SourceBcnResidency = CalculateBcnTextureResidency(
                estimate,
                real.Source,
                originalReachable,
                cancellationToken);
            Lap("source BCn residency");

            var discovery = DiscoverAtlasCandidates(
                estimate,
                atlasVmdRoots,
                packWide: true,
                cancellationToken,
                progress);
            var discovered = ApplyMissingTextureDecision(estimate, discovery.Candidates);
            var discoveredCount = discovered.Count;
            discovered = ExcludeCrossRigidChangedAtlasCandidates(estimate, discovered);
            var afterCrossRigidCount = discovered.Count;
            estimate.AtlasValueGateCandidateTexturePaths.Clear();
            estimate.AtlasValueGateCandidateTexturePaths.UnionWith(
                GetAtlasValueGateCandidateTexturePaths(discovered));
            estimate.AtlasValueGateCandidateTexturePathsInitialized = true;
            Lap("discover candidates");

            var pageCandidates = discovered.Count(candidate =>
                AtlasChannels.Any(channel =>
                    repackPages.Contains(Normalize(
                        GetTexturePath(candidate.MaterialDocument, channel.Slot)))));

            // The pack-wide planning front half (ProcessPackWideAtlases without the build).
            var planned = new List<List<AtlasCandidate>>();
            estimate.PackWideCandidateCount = discovered.Count;
            var scaled = ApplyTexelDensityScaling(estimate, discovered);
            scaled = AlignSharedUvIslandCuts(estimate, scaled);
            var formatGroups = SplitCandidatesByKeepAlpha(scaled);
            CountKeepAlphaFormatGroups(estimate, formatGroups);
            var gateTotals = new FormatGroupGateTotals(estimate, formatGroups.Count);
            foreach (var formatGroup in formatGroups)
            {
                gateTotals.BeforeGroup();
                planned.AddRange(CreateBatches(
                    estimate,
                    formatGroup,
                    packWide: true,
                    cancellationToken,
                    progress));
                gateTotals.AfterGroup();
            }

            Lap("plan batches and dry-run value gate");

            var split = ClassifyAtlasEstimateRetirement(
                estimate.AtlasValueGateSourceTextureResidencyDiagnostics.Values.Select(item =>
                    new AtlasEstimateTextureRetirementInput(
                        item.TexturePath,
                        item.BcnBytes,
                        item.IsOwnedBySourcePack,
                        item.HasDirectVmdReference,
                        item.ReferenceCount,
                        item.RewrittenReferenceCountAfter,
                        item.ExpectedRetiredBcnBytes)),
                repackPages);
            var acceptedBatches = estimate.AtlasValueGateAcceptedBatchEconomics;
            var rawDraws = acceptedBatches.Sum(entry => entry.RawDrawsEliminated);
            var plannedCandidates = planned.Sum(batch => batch.Count);

            var repack = real.SharedTextureRepack;
            sb.AppendLine(
                $"Repack in this run: sets built {repack?.Built ?? 0:N0}, pages {real.SharedRepackTexturePaths.Count:N0}, " +
                $"materials {real.SharedRepackMaterialPaths.Count:N0}, rigids repacked {repack?.RepackedRigids.Count ?? 0:N0}, " +
                $"clone rigids {repack?.ClonedRigidPathBySource.Count ?? 0:N0}");
            sb.AppendLine(
                $"Cross-rigid generated rigids/WSModels: {real.CrossRigidGeneratedRigidPaths.Count:N0}/" +
                $"{real.CrossRigidGeneratedWsModelPaths.Count:N0}; live in-memory files in the view: {overlay.LiveFileCount:N0}");
            sb.AppendLine($"Live WSModel usage index: {estimate.Usages.Count:N0} mesh keys");
            sb.AppendLine(
                $"Atlas candidates discovered: {discoveredCount:N0}; after cross-rigid exclusion " +
                $"(rigids the cross-rigid writer built from stay off-limits): {afterCrossRigidCount:N0} " +
                $"(excluded {estimate.AtlasCandidatesExcludedByCrossRigid:N0}); " +
                $"candidates sampling a repack page: {pageCandidates:N0}");
            sb.AppendLine(
                $"Candidates in value-gate-surviving batches: {plannedCandidates:N0} in {planned.Count:N0} batch(es)");
            sb.AppendLine($"Atlas value-gate batches accepted/rejected: {estimate.AtlasValueGateBatchesAccepted:N0}/{estimate.AtlasValueGateBatchesRejected:N0}");
            sb.AppendLine($"Atlas value-gate candidates accepted/rejected: {estimate.AtlasValueGateCandidatesAccepted:N0}/{estimate.AtlasValueGateCandidatesRejected:N0}");
            sb.AppendLine(
                $"Draws eliminated (accepted atlas batches): raw {rawDraws:N0}, scenario-estimated " +
                $"{estimate.AtlasValueGateExpectedDrawsAccepted:N3}; parts retargeted to an atlas: " +
                $"{estimate.AtlasValueGateCandidatesAccepted:N0}");
            sb.AppendLine(
                $"Generated atlas BCn: {FormatMiB(estimate.AtlasValueGateGeneratedBcnBytesAccepted)} " +
                $"(scenario-estimated {FormatMiB(estimate.AtlasValueGateExpectedArmyGeneratedBcnBytesAccepted)})");
            sb.AppendLine(
                $"Retired BCn: global {FormatMiB(estimate.AtlasValueGateRetiredBcnBytesAccepted)}, scenario-estimated " +
                $"{FormatMiB(estimate.AtlasValueGateExpectedArmyRetiredBcnBytesAccepted)}");
            sb.AppendLine(
                $"  source-owned textures: {split.SourceTextures:N0} retired, {FormatMiB(split.SourceBytes)} " +
                $"(scenario {FormatMiB(split.SourceExpectedBytes)})");
            sb.AppendLine(
                $"  repack pages: {split.PageTextures:N0} retired, {FormatMiB(split.PageBytes)} " +
                $"(scenario {FormatMiB(split.PageExpectedBytes)}); partially used pages left resident: " +
                $"{split.PartiallyUsedPages:N0} ({FormatMiB(split.PartiallyUsedPageBytes)})");
            sb.AppendLine(
                $"  vanilla textures: never retired (scenario credit {FormatMiB(split.VanillaExpectedBytes)})");
            sb.AppendLine(
                $"Net BCn: global {FormatMiB(estimate.AtlasValueGateNetBcnBytesAccepted)}; expected resident net " +
                $"(scenario-estimated) {FormatMiB(estimate.AtlasValueGateExpectedArmyNetBcnBytesAccepted)}");
            sb.AppendLine(
                $"Rejected by the gate: generated {FormatMiB(estimate.AtlasValueGateGeneratedBcnBytesRejected)}, " +
                $"retired {FormatMiB(estimate.AtlasValueGateRetiredBcnBytesRejected)}, scenario net " +
                $"{FormatMiB(estimate.AtlasValueGateExpectedArmyNetBcnBytesRejected)}");

            sb.AppendLine("Candidates lost per skip reason (distinct meshes)");
            var skipGroups = estimate.SkipDetails
                .SelectMany(entry => entry.Value.Select(detail => (Mesh: entry.Key, detail.Reason)))
                .GroupBy(item => SummarizeAtlasEstimateSkipReason(item.Reason), StringComparer.Ordinal)
                .Select(group => (Reason: group.Key, Count: group.Select(item => item.Mesh).Distinct().Count()))
                .OrderByDescending(item => item.Count)
                .ThenBy(item => item.Reason, StringComparer.Ordinal)
                .ToList();
            foreach (var (reason, count) in skipGroups.Take(30))
                sb.AppendLine($"  {count,7:N0}  {reason}");
            if (skipGroups.Count == 0)
                sb.AppendLine("  (none)");
            else if (skipGroups.Count > 30)
                sb.AppendLine($"  ... {skipGroups.Count - 30:N0} more reason(s)");

            Lap("report");
            sb.AppendLine("Estimate timing");
            foreach (var (name, elapsed) in timings)
                sb.AppendLine($"  {name}: {elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s");
            sb.AppendLine($"  total: {total.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s");
            sb.AppendLine(
                "Approximations: pre-atlas structural-merge sets and the gameplay mesh dependency index " +
                "are the pre-repack ones (clone rigids have no entries there); rigid bytes in the view are " +
                "re-serialised from the live models; editor-LOD remakes that are not yet committed are not " +
                "re-serialised.");
            sb.AppendLine();
            real.AtlasAfterRepackEstimateReport = sb.ToString();
            foreach (var (name, elapsed) in timings)
                real.PhaseDurations["  Atlas after repack: " + name] = elapsed;
        }

        // Skip reasons embed paths and counts; the head of the sentence is the reason.
        private static string SummarizeAtlasEstimateSkipReason(string reason)
        {
            var cut = reason.IndexOfAny([':', '(']);
            var head = cut > 12 ? reason[..cut] : reason;
            return head.Length > 140 ? head[..140] : head;
        }
    }
}
