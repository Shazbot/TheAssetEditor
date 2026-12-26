using System.Text;
using Editors.ImportExport.Exporting.Exporters.RmvToGltf;
using Shared.ByteParsing;
using Shared.Core.PackFiles;
using Shared.Core.PackFiles.Models;
using Shared.Core.PackFiles.Models.Containers;
using Shared.Core.PackFiles.Models.FileSources;
using Shared.Core.PackFiles.Utility;
using Shared.GameFormats.AnimationPack;
using Shared.GameFormats.AnimationPack.AnimPackFileTypes.Wh3;

namespace Test.ImportExport.Exporting.Exporters.RmvToGlft;

public class GltfAnimationMetadataCacheTests
{
    private const string Skeleton = "humanoid01";
    private const string Walk = "animations/walk.anim";
    private string _root = null!;
    private string CacheDirectory => Path.Combine(_root, "cache");
    private string CacheFile => Path.Combine(CacheDirectory, "animation-metadata-index-v5.bin");

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("asset-host-metadata-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    // Vanilla and both mods list the same animation, in fragments that tie on every
    // selection rule but their casing, so the candidate order is observable.
    private Pack[] Packs() =>
    [
        new("vanilla", "shared", "Stand.meta", "animations/a.anim"),
        new("mod_a", "SHARED", "stand.meta", "animations/b.anim"),
        new("mod_b", "Shared", "", "animations/c.anim")
    ];

    [Test]
    public void SecondLoadParsesNothingAndMatchesTheUncachedIndex()
    {
        var packs = Packs();

        Assert.That(Load(packs).Parsed, Is.EqualTo(3));
        AssertMatchesUncached(packs, expectedParsed: 0);
    }

    [Test]
    public void OnlyTheChangedPackIsParsedAgain()
    {
        var packs = Packs();
        Load(packs);
        packs[0] = packs[0] with { Meta = "changed.meta", Version = 2 };

        AssertMatchesUncached(packs, expectedParsed: 1);
        AssertMatchesUncached(packs, expectedParsed: 0);
    }

    [Test]
    public void SwappedLoadOrderReusesTheCache()
    {
        var packs = Packs();
        Load(packs);

        AssertMatchesUncached([packs[0], packs[2], packs[1]], expectedParsed: 0);
    }

    [Test]
    public void RemovedPackIsKeptWhileItsFileExists()
    {
        var packs = Packs();
        Load(packs);

        AssertMatchesUncached(packs[..2], expectedParsed: 0);
        AssertMatchesUncached(packs, expectedParsed: 0);

        var path = PathOf(packs[2]);
        var time = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        File.Delete(path);
        Load(packs[..2]);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, time);
        Assert.That(Load(packs, write: false).Parsed, Is.EqualTo(1), "the entry of the deleted pack was dropped");
    }

    [Test]
    public void SameNamedPackInAnotherFolderIsParsed()
    {
        var packs = Packs();
        Load(packs);
        packs[1] = packs[1] with { Folder = "other" };

        AssertMatchesUncached(packs, expectedParsed: 1);
    }

    [TestCase("garbage")]
    [TestCase("truncated")]
    [TestCase("old schema")]
    [TestCase("bad payload")]
    public void UnusableCacheFileIsRebuilt(string damage)
    {
        var packs = Packs();
        Load(packs);
        var bytes = File.ReadAllBytes(CacheFile);
        switch (damage)
        {
            case "garbage": bytes = [1, 2, 3, 4, 5, 6, 7, 8, 9]; break;
            case "truncated": bytes = bytes[..(bytes.Length / 2)]; break;
            case "old schema": bytes[4] = 4; break;
            default: bytes.AsSpan(bytes.Length - 20).Fill(0xff); break;
        }
        File.WriteAllBytes(CacheFile, bytes);

        AssertMatchesUncached(packs, expectedParsed: damage == "bad payload" ? 1 : 3);
        AssertMatchesUncached(packs, expectedParsed: 0);
    }

    [Test]
    public void ContainerWithoutAPackFileIsNotCached()
    {
        var packs = Packs();
        packs[2] = packs[2] with { OnDisk = false };
        Load(packs);

        AssertMatchesUncached(packs, expectedParsed: 1);
    }

    [Test]
    public void UnreadableAnimPackIsNotCached()
    {
        var packs = Packs();
        packs[1] = packs[1] with { Unreadable = true };
        Load(packs);

        Assert.That(Load(packs).Parsed, Is.EqualTo(1));
    }

    [Test]
    public void SymlinkedPackIsFingerprintedByItsTarget()
    {
        var target = Path.Combine(_root, "target.pack");
        var link = Path.Combine(_root, "data", "linked.pack");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        File.WriteAllText(target, "one");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Ignore($"This machine does not allow creating symlinks: {exception.Message}");
        }

        var pack = new Pack("linked", "shared", "stand.meta", "animations/a.anim", Folder: "data", WriteFile: false);
        Load([pack]);
        Assert.That(Load([pack]).Parsed, Is.EqualTo(0));

        File.WriteAllText(target, "two, longer");
        AssertMatchesUncached([pack with { Meta = "new.meta" }], expectedParsed: 1);

        // Same size, only the target's time differs.
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddHours(-1));
        AssertMatchesUncached([pack with { Meta = "newer.meta" }], expectedParsed: 1);
    }

    private void AssertMatchesUncached(Pack[] packs, int expectedParsed)
    {
        var cached = Load(packs);
        var uncached = Load(packs, useCache: false);

        Assert.That(cached.Parsed, Is.EqualTo(expectedParsed));
        Assert.That(cached.Index, Is.EqualTo(uncached.Index));
    }

    private string PathOf(Pack pack) => Path.Combine(_root, pack.Folder, pack.Name + ".pack");

    private (int Parsed, string Index) Load(Pack[] packs, bool useCache = true, bool write = true)
    {
        var containers = packs.Select(pack => CreateContainer(pack, write)).ToList();
        var service = HeadlessPackFileServiceFactory.Create(containers);
        var resolver = new GltfAnimationMetadataContextResolver(
            service,
            useCache
                ? new GltfAnimationMetadataLookupCacheOptions(CacheDirectory, containers.ToHashSet())
                : null);
        resolver.BuildIndex();

        var output = new StringBuilder();
        foreach (var path in new[] { Walk, "animations/a.anim", "animations/b.anim", "animations/c.anim" })
        {
            foreach (var context in resolver.GetCandidateContexts(path.Replace('/', '\\')))
            {
                output.AppendLine(string.Join('|', path, context.SourceContainer!.Name, context.FragmentPath,
                    context.SkeletonName, context.MetaPath ?? "<null>", context.PersistentMetaPath ?? "<null>",
                    string.Join(',', context.SlotAnimations)));
            }
        }
        foreach (var entry in resolver.GetDefaultEntries(Skeleton))
            output.AppendLine(entry.ToString());

        return (resolver.ParsedAnimPackCount, output.ToString());
    }

    private IPackFileContainer CreateContainer(Pack pack, bool write)
    {
        var systemPath = PathOf(pack);
        if (write && pack.WriteFile)
        {
            // The pack file only serves as the fingerprint, so it stays untouched
            // unless the version changes.
            var content = pack.Name + new string('x', pack.Version);
            Directory.CreateDirectory(Path.GetDirectoryName(systemPath)!);
            if (!File.Exists(systemPath) || File.ReadAllText(systemPath) != content)
                File.WriteAllText(systemPath, content);
        }

        var container = PackFileContainer.CreatePackFile(pack.Name, pack.OnDisk ? systemPath : null!);
        IDataSource source = pack.Unreadable
            ? new UnreadableSource()
            : new MemorySource(BuildAnimPack(pack));
        container.AddOrUpdateFile(
            $"animations\\database\\battle\\{pack.Name}.animpack",
            new PackFile(pack.Name + ".animpack", source));
        return container;
    }

    private static byte[] BuildAnimPack(Pack pack)
    {
        var database = new AnimationPackFileDatabase(pack.Name);
        var bin = new AnimationBinWh3($"animations/database/battle/bin/{pack.Fragment}.bin") { SkeletonName = Skeleton };
        foreach (var (slot, animation) in new[]
        {
            ("STAND_IDLE_2", Walk),
            ("STAND", pack.Own),
            ("DOCK_EQUIPMENT_BACK", pack.Own),
            ("PERSISTENT_METADATA_ALIVE", pack.Own)
        })
        {
            bin.AnimationTableEntries.Add(new AnimationBinEntry
            {
                AnimationId = (uint)AnimationSlotTypeHelperWh3.GetfromValue(slot).Id,
                AnimationRefs =
                [
                    new AnimationBinEntry.AnimationRef
                    {
                        AnimationFile = animation,
                        AnimationMetaFile = pack.Meta,
                        AnimationSoundMetaFile = string.Empty
                    }
                ]
            });
        }
        database.AddFile(bin);
        return AnimationPackSerializer.ConvertToBytes(database);
    }

    private sealed record Pack(
        string Name,
        string Fragment,
        string Meta,
        string Own,
        string Folder = "packs",
        int Version = 1,
        bool OnDisk = true,
        bool Unreadable = false,
        bool WriteFile = true);

    private sealed class UnreadableSource : IDataSource
    {
        public long Size => 0;
        public CompressionFormat CompressionFormat => CompressionFormat.None;
        public byte[] ReadData() => throw new IOException("unreadable");
        public byte[] PeekData(int size) => throw new IOException("unreadable");
        public ByteChunk ReadDataAsChunk() => throw new IOException("unreadable");
    }
}
