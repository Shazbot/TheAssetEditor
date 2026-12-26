using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;
using Shared.Core.PackFiles.Models;
using Shared.Core.PackFiles.Models.Containers;
using Shared.Core.PackFiles.Models.FileSources;
using Shared.Core.PackFiles.Serialization;

namespace Shared.Core.PackFiles.Utility
{
    /// <summary>
    /// Loads read-only pack containers for service/CLI callers. Unlike
    /// PackFileContainerLoader this class does not consult editor settings,
    /// caches, wait cursors, or dialog services.
    /// </summary>
    public interface IHeadlessPackFileLoader
    {
        IPackFileContainer LoadPack(string packFilePath, bool isCaPackFile = false);

        IReadOnlyList<IPackFileContainer> LoadOrdered(
            IReadOnlyList<string> packFilePaths,
            bool firstPackIsCaPack = true);

        IReadOnlyList<HeadlessPackFileLoadResult> LoadOrderedWithMetadata(
            IReadOnlyList<string> packFilePaths,
            bool firstPackIsCaPack = true);
    }

    public sealed record HeadlessPackFileLoadResult(
        IPackFileContainer Container,
        bool IsVanillaPack,
        bool UsedVanillaFilesCache = false);

    public sealed class HeadlessPackFileLoader : IHeadlessPackFileLoader
    {
        private static readonly ILogger Logger = Logging.Create<HeadlessPackFileLoader>();
        private readonly VanillaPackFilesCacheReader? _vanillaPackFilesCache;
        private readonly double _vanillaCacheFileLoadMs;
        private readonly bool _deferCompressionInfo;

        /// <param name="deferCompressionInfo">
        /// Leaves each compressed entry's header unread until the file is read, so parsed
        /// entries report no <see cref="CompressionFormat"/> or uncompressed size. Only for
        /// containers that are read and never saved.
        /// </param>
        public HeadlessPackFileLoader(string? vanillaPackFilesCachePath = null, bool deferCompressionInfo = false)
        {
            _deferCompressionInfo = deferCompressionInfo;
            if (string.IsNullOrWhiteSpace(vanillaPackFilesCachePath) == false)
            {
                _vanillaPackFilesCache = new VanillaPackFilesCacheReader(vanillaPackFilesCachePath);
                _vanillaCacheFileLoadMs = _vanillaPackFilesCache.LoadElapsedMilliseconds;
            }
        }

        /// <summary>
        /// Builds a read-only container for a vanilla pack from the file index alone. Returns
        /// null when the index has no current entry for the pack (missing, or its size or
        /// timestamp changed); it never parses the pack from disk.
        /// </summary>
        public IPackFileContainer? TryLoadFromVanillaCache(string packFilePath, out int loadOrder, bool isCaPackFile = true)
        {
            if (_vanillaPackFilesCache == null)
                throw new InvalidOperationException("The loader was created without a vanilla pack file index.");

            var fullPath = Path.GetFullPath(packFilePath);
            if (File.Exists(fullPath) == false)
                throw new FileNotFoundException($"Pack file '{fullPath}' was not found.", fullPath);

            var build = _vanillaPackFilesCache.TryBuildContainer(new FileInfo(fullPath));
            if (build == null)
            {
                loadOrder = 0;
                return null;
            }

            loadOrder = (build.Container as VanillaPackFilesCacheReader.LazyVanillaPackFileContainer)?.Header.LoadOrder ?? 0;
            build.Container.IsCaPackFile = isCaPackFile;
            build.Container.IsReadOnly = true;
            return build.Container;
        }

        public IPackFileContainer LoadPack(string packFilePath, bool isCaPackFile = false)
            => LoadPackWithDetails(packFilePath, isCaPackFile).Result.Container;

        public IReadOnlyList<HeadlessPackFileLoadResult> LoadOrderedWithMetadata(
            IReadOnlyList<string> packFilePaths,
            bool firstPackIsCaPack = true)
        {
            ArgumentNullException.ThrowIfNull(packFilePaths);

            var totalStopwatch = Stopwatch.StartNew();
            var normalizedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var containers = new List<HeadlessPackFileLoadResult>(packFilePaths.Count);
            var cacheHits = 0;
            var diskLoads = 0;
            var retainedCachedFiles = 0;
            var skippedWemFiles = 0;
            var pathSetupMs = 0.0;
            var cacheLookupMs = 0.0;
            var cacheMetadataValidationMs = 0.0;
            var cacheFileIndexBuildMs = 0.0;
            var cachedContainerSetupMs = 0.0;
            var allWemFastPathPacks = 0;
            var diskParseMs = 0.0;
            var slowestPacks = new List<PackLoadDetails>();

            foreach (var details in LoadAll(packFilePaths, firstPackIsCaPack, normalizedPaths))
            {
                containers.Add(details.Result);
                pathSetupMs += details.PathSetupMs;
                cacheLookupMs += details.CacheLookupMs;
                cacheMetadataValidationMs += details.CacheMetadataValidationMs;
                cacheFileIndexBuildMs += details.CacheFileIndexBuildMs;
                cachedContainerSetupMs += details.CachedContainerSetupMs;
                if (details.UsedAllWemFastPath)
                    allWemFastPathPacks++;
                diskParseMs += details.DiskParseMs;
                skippedWemFiles += details.SkippedWemCount;
                slowestPacks.Add(details);

                if (details.UsedCache)
                {
                    cacheHits++;
                    retainedCachedFiles += details.RetainedFileCount;
                }
                else
                {
                    diskLoads++;
                }
            }

            totalStopwatch.Stop();
            var orderedLoadMs = totalStopwatch.Elapsed.TotalMilliseconds;
            var totalIncludingCacheFileMs = orderedLoadMs + _vanillaCacheFileLoadMs;
            Logger.Here().Information(
                "Headless pack cold-start breakdown: totalIncludingCacheFile={TotalIncludingCacheFileMs:F1}ms, cacheFileLoad={CacheFileLoadMs:F1}ms, orderedLoad={OrderedLoadMs:F1}ms, pathSetup={PathSetupMs:F1}ms, cacheReadBuild={CacheLookupMs:F1}ms (metadataValidation={CacheMetadataValidationMs:F1}ms, containerSetup={CachedContainerSetupMs:F1}ms, lazyFileIndexBuild={CacheFileIndexBuildMs:F1}ms), diskParse={DiskParseMs:F1}ms (summed over parallel parses), packs={PackCount}, cacheHits={CacheHits}, diskLoads={DiskLoads}, retainedCachedFiles={RetainedCachedFiles}, materializedCachedFilesAtStartup=0, skippedWemFiles={SkippedWemFiles}, allWemFastPathPacks={AllWemFastPathPacks}",
                totalIncludingCacheFileMs,
                _vanillaCacheFileLoadMs,
                orderedLoadMs,
                pathSetupMs,
                cacheLookupMs,
                cacheMetadataValidationMs,
                cachedContainerSetupMs,
                cacheFileIndexBuildMs,
                diskParseMs,
                packFilePaths.Count,
                cacheHits,
                diskLoads,
                retainedCachedFiles,
                skippedWemFiles,
                allWemFastPathPacks);

            Logger.Here().Debug(
                "Headless pack slowest loads: {SlowestPacks}",
                string.Join(", ", slowestPacks
                    .OrderByDescending(x => x.TotalMs)
                    .Take(5)
                    .Select(x => $"{Path.GetFileName(x.PackPath)}={x.TotalMs:F1}ms(files={x.RetainedFileCount},wem={x.SkippedWemCount},cache={x.UsedCache},wemFast={x.UsedAllWemFastPath})")));

            return containers;
        }

        public IReadOnlyList<IPackFileContainer> LoadOrdered(
            IReadOnlyList<string> packFilePaths,
            bool firstPackIsCaPack = true)
            => LoadOrderedWithMetadata(packFilePaths, firstPackIsCaPack)
                .Select(x => x.Container)
                .ToList();

        /// <summary>
        /// Serves what it can from the vanilla index, one pack at a time, and parses the
        /// other packs in parallel. Results are in input order, and the error thrown is
        /// the one a sequential load would have hit first.
        /// </summary>
        private PackLoadDetails[] LoadAll(
            IReadOnlyList<string> packFilePaths,
            bool firstPackIsCaPack,
            HashSet<string> normalizedPaths)
        {
            var loaded = new PackLoadDetails[packFilePaths.Count];
            var pending = new List<(int Index, PackLoadRequest Request)>();
            ExceptionDispatchInfo? inputError = null;
            for (var index = 0; index < packFilePaths.Count; index++)
            {
                try
                {
                    var fullPath = Path.GetFullPath(packFilePaths[index]);
                    if (normalizedPaths.Add(fullPath) == false)
                        throw new InvalidOperationException($"Pack file '{fullPath}' was supplied more than once.");

                    var request = PrepareLoad(fullPath, firstPackIsCaPack && index == 0);
                    if (TryLoadCached(request) is { } cached)
                        loaded[index] = cached;
                    else
                        pending.Add((index, request));
                }
                catch (Exception exception)
                {
                    inputError = ExceptionDispatchInfo.Capture(exception);
                    break;
                }
            }

            var parseErrors = new ExceptionDispatchInfo?[pending.Count];
            Parallel.For(
                0,
                pending.Count,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) },
                index =>
                {
                    try
                    {
                        loaded[pending[index].Index] = ParsePack(pending[index].Request);
                    }
                    catch (Exception exception)
                    {
                        parseErrors[index] = ExceptionDispatchInfo.Capture(exception);
                    }
                });
            parseErrors.FirstOrDefault(x => x != null)?.Throw();
            inputError?.Throw();
            return loaded;
        }

        private PackLoadDetails LoadPackWithDetails(string packFilePath, bool isCaPackFile)
        {
            var request = PrepareLoad(packFilePath, isCaPackFile);
            return TryLoadCached(request) ?? ParsePack(request);
        }

        private static PackLoadRequest PrepareLoad(string packFilePath, bool isCaPackFile)
        {
            var totalStopwatch = Stopwatch.StartNew();
            var pathSetupStopwatch = Stopwatch.StartNew();
            if (string.IsNullOrWhiteSpace(packFilePath))
                throw new ArgumentException("A pack file path is required.", nameof(packFilePath));
            if (File.Exists(packFilePath) == false)
                throw new FileNotFoundException($"Pack file '{packFilePath}' was not found.", packFilePath);

            var fullPath = Path.GetFullPath(packFilePath);
            var fileInfo = new FileInfo(fullPath);
            pathSetupStopwatch.Stop();
            return new PackLoadRequest(fullPath, fileInfo, isCaPackFile, pathSetupStopwatch.Elapsed.TotalMilliseconds, totalStopwatch);
        }

        private PackLoadDetails? TryLoadCached(PackLoadRequest request)
        {
            var (fullPath, fileInfo, isCaPackFile, pathSetupMs, totalStopwatch) = request;
            var cacheLookupStopwatch = Stopwatch.StartNew();
            var cachedBuild = _vanillaPackFilesCache?.TryBuildContainer(fileInfo);
            cacheLookupStopwatch.Stop();
            if (cachedBuild != null)
            {
                cachedBuild.Container.IsCaPackFile = isCaPackFile;
                cachedBuild.Container.IsReadOnly = true;
                totalStopwatch.Stop();

                return new PackLoadDetails(
                    fullPath,
                    new HeadlessPackFileLoadResult(
                        cachedBuild.Container,
                        IsVanillaPack: true,
                        UsedVanillaFilesCache: true),
                    UsedCache: true,
                    cachedBuild.RetainedFileCount,
                    cachedBuild.SkippedWemCount,
                    pathSetupMs,
                    cacheLookupStopwatch.Elapsed.TotalMilliseconds,
                    cachedBuild.MetadataValidationMs,
                    cachedBuild.FileIndexBuildMs,
                    cachedBuild.ContainerSetupMs,
                    DiskParseMs: 0,
                    cachedBuild.UsedAllWemFastPath,
                    totalStopwatch.Elapsed.TotalMilliseconds);
            }

            return null;
        }

        private PackLoadDetails ParsePack(PackLoadRequest request)
        {
            var (fullPath, _, isCaPackFile, pathSetupMs, totalStopwatch) = request;
            totalStopwatch.Restart();
            var skippedWemCount = 0;
            var diskParseStopwatch = Stopwatch.StartNew();
            using var fileStream = File.OpenRead(fullPath);
            using var reader = new BinaryReader(fileStream, Encoding.ASCII);
            var container = PackFileSerializerLoader.Load(
                fullPath,
                fileStream.Length,
                reader,
                new CaPackDuplicateFileResolver(),
                path =>
                {
                    if (!VanillaPackFilesCacheReader.ShouldIgnoreFile(path))
                        return true;

                    skippedWemCount++;
                    return false;
                },
                _deferCompressionInfo);
            diskParseStopwatch.Stop();

            container.Header.FileCount = (uint)container.GetFileCount();

            container.IsCaPackFile = isCaPackFile;
            container.IsReadOnly = true;

            var isVanillaPack = container.Header.PackFileType is
                PackFileCAType.BOOT or
                PackFileCAType.RELEASE or
                PackFileCAType.PATCH or
                PackFileCAType.MOVIE;
            totalStopwatch.Stop();
            return new PackLoadDetails(
                fullPath,
                new HeadlessPackFileLoadResult(container, isVanillaPack),
                UsedCache: false,
                container.GetFileCount(),
                skippedWemCount,
                pathSetupMs,
                CacheLookupMs: 0,
                CacheMetadataValidationMs: 0,
                CacheFileIndexBuildMs: 0,
                CachedContainerSetupMs: 0,
                diskParseStopwatch.Elapsed.TotalMilliseconds,
                UsedAllWemFastPath: false,
                totalStopwatch.Elapsed.TotalMilliseconds);
        }

        private sealed record PackLoadRequest(
            string FullPath,
            FileInfo FileInfo,
            bool IsCaPackFile,
            double PathSetupMs,
            Stopwatch TotalStopwatch);

        private sealed record PackLoadDetails(
            string PackPath,
            HeadlessPackFileLoadResult Result,
            bool UsedCache,
            int RetainedFileCount,
            int SkippedWemCount,
            double PathSetupMs,
            double CacheLookupMs,
            double CacheMetadataValidationMs,
            double CacheFileIndexBuildMs,
            double CachedContainerSetupMs,
            double DiskParseMs,
            bool UsedAllWemFastPath,
            double TotalMs);
    }

}
