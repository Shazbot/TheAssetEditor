using Editors.ImportExport.Exporting.Exporters.RmvToGltf;
using Shared.Core.PackFiles;
using Shared.Core.PackFiles.Models;
using Shared.Core.PackFiles.Models.Containers;
using Shared.Core.PackFiles.Models.FileSources;
using Shared.Core.PackFiles.Utility;
using Shared.GameFormats.AnimationPack;
using Shared.GameFormats.AnimationPack.AnimPackFileTypes.Wh3;

namespace Test.ImportExport.Exporting.Exporters.RmvToGlft;

public class GltfAnimationDefaultResolverTests
{
    private const string Skeleton = "humanoid01";
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("asset-host-defaults-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public void DefaultsMatchThePerRequestParseFromTheIndexAndFromItsDiskCache()
    {
        var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string Anim(string name)
        {
            available.Add($"animations/{name}.anim");
            return $"animations/{name}.anim";
        }

        // Ties on the idle number and repeated slots make the order observable.
        var containers = new[]
        {
            CreateContainer("vanilla_a",
                ("a1.animpack", [
                    (Skeleton, [("STAND_IDLE_3", Anim("a_idle3")), ("STAND", Anim("a_stand")), ("FLY_IDLE_2", Anim("a_fly2"))]),
                    ("other_skeleton", [("STAND_IDLE_1", Anim("other_idle1"))])]),
                ("a2.animpack", [(Skeleton, [("RIDER_STAND_IDLE_2", Anim("a_rider2")), ("STAND_IDLE_2", Anim("a_idle2"))])])),
            CreateContainer("vanilla_b",
                ("b1.animpack", [
                    (Skeleton, [("STAND_IDLE_2", Anim("b_idle2")), ("FLY_IDLE_2", Anim("b_fly2")), ("RIDER_FLY_STAND", Anim("b_riderfly"))]),
                    (Skeleton, [("STAND", Anim("b_stand")), ("RIDER_STAND_IDLE_2", Anim("b_rider2"))])])),
            CreateContainer("mod",
                ("broken.animpack", null),
                ("m1.animpack", [(Skeleton.ToUpperInvariant(), [("FLY_IDLE_1", Anim("m_fly1")), ("STAND_IDLE_2", "animations/missing.anim")])]))
        };
        var service = HeadlessPackFileServiceFactory.Create(containers);
        var options = new GltfAnimationMetadataLookupCacheOptions(
            Path.Combine(_root, "cache"),
            containers.Take(2).ToHashSet<IPackFileContainer>());

        foreach (var run in new[] { "parsed", "cached" })
        {
            var resolver = new GltfAnimationDefaultResolver(
                new GltfAnimationMetadataContextResolver(service, options));
            foreach (var skeleton in new[] { Skeleton, "other_skeleton", "unknown" })
            {
                var expected = PerRequestDefaults(service, skeleton, available);
                Assert.That(resolver.Resolve(skeleton, available), Is.EqualTo(expected), $"{run}: {skeleton}");
            }
        }

        var defaults = new GltfAnimationDefaultResolver(new GltfAnimationMetadataContextResolver(service, options))
            .Resolve(Skeleton, available)!;
        Assert.That(defaults.Ground!.Path, Does.Contain("a_idle2"), "the first pack wins a tie");
        Assert.That(defaults.Flying!.Path, Does.Contain("m_fly1"));
        Assert.That(File.Exists(Path.Combine(_root, "cache", "animation-metadata-index-v5.bin")), Is.True);
    }

    private IPackFileContainer CreateContainer(
        string name,
        params (string PackName, (string Skeleton, (string Slot, string Animation)[] Entries)[]? Bins)[] animPacks)
    {
        var systemPath = Path.Combine(_root, name + ".pack");
        File.WriteAllText(systemPath, name);
        var container = PackFileContainer.CreatePackFile(name, systemPath);
        foreach (var (packName, bins) in animPacks)
        {
            var bytes = bins == null ? [1, 2, 3] : BuildAnimPack(name + "_" + packName, bins);
            container.AddOrUpdateFile(
                $"animations\\database\\battle\\{name}_{packName}",
                new PackFile(name + "_" + packName, new MemorySource(bytes)));
        }
        return container;
    }

    private static byte[] BuildAnimPack(
        string name,
        (string Skeleton, (string Slot, string Animation)[] Entries)[] bins)
    {
        var database = new AnimationPackFileDatabase(name);
        for (var index = 0; index < bins.Length; index++)
        {
            var bin = new AnimationBinWh3($"animations/database/battle/bin/{name}_{index}.bin")
            {
                SkeletonName = bins[index].Skeleton
            };
            foreach (var (slot, animation) in bins[index].Entries)
            {
                bin.AnimationTableEntries.Add(new AnimationBinEntry
                {
                    AnimationId = (uint)AnimationSlotTypeHelperWh3.GetfromValue(slot).Id,
                    AnimationRefs =
                    [
                        new AnimationBinEntry.AnimationRef
                        {
                            AnimationFile = animation,
                            AnimationMetaFile = string.Empty,
                            AnimationSoundMetaFile = string.Empty
                        }
                    ]
                });
            }
            database.AddFile(bin);
        }
        return AnimationPackSerializer.ConvertToBytes(database);
    }

    /// <summary>The selection as it was made before the entries moved into the metadata index.</summary>
    private static GltfAnimationDefaults? PerRequestDefaults(
        IHeadlessPackFileService service,
        string skeletonName,
        IReadOnlySet<string> available)
    {
        var entries = new List<AnimationBinEntryGenericFormat>();
        foreach (var animationPack in PackFileServiceUtility.GetAllAnimPacks(service))
        {
            try
            {
                var database = AnimationPackSerializer.Load(animationPack, service);
                foreach (var fragment in database.GetGenericAnimationSets()
                    .Where(x => string.Equals(x.SkeletonName, skeletonName, StringComparison.OrdinalIgnoreCase)))
                    entries.AddRange(fragment.Entries);
            }
            catch
            {
            }
        }

        GltfAnimationDefault? Select(string idlePrefix, string standSlot)
        {
            var candidates = entries
                .Where(x => !string.IsNullOrWhiteSpace(x.AnimationFile))
                .Where(x => available.Contains(x.AnimationFile.Replace('\\', '/').Trim()))
                .Where(x => x.SlotName.StartsWith(idlePrefix, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(x.SlotName, standSlot, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var preferred = candidates.FirstOrDefault(x => string.Equals(x.SlotName, idlePrefix + "1", StringComparison.OrdinalIgnoreCase))
                ?? candidates
                    .Where(x => x.SlotName.StartsWith(idlePrefix, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => int.TryParse(x.SlotName[idlePrefix.Length..], out var number) ? number : int.MaxValue)
                    .FirstOrDefault()
                ?? candidates.FirstOrDefault(x => string.Equals(x.SlotName, standSlot, StringComparison.OrdinalIgnoreCase));
            return preferred == null ? null : new GltfAnimationDefault(preferred.AnimationFile, preferred.SlotName);
        }

        var defaults = new GltfAnimationDefaults(
            Select("STAND_IDLE_", "STAND"),
            Select("RIDER_STAND_IDLE_", "RIDER_STAND"),
            Select("FLY_IDLE_", "FLY_STAND"),
            Select("RIDER_FLY_IDLE_", "RIDER_FLY_STAND"));
        return defaults.Ground == null && defaults.Rider == null
            && defaults.Flying == null && defaults.RiderFlying == null
            ? null
            : defaults;
    }
}
