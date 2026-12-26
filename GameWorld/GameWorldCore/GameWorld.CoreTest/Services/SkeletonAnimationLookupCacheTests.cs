using System.Text;
using GameWorld.Core.Services;
using Moq;
using Shared.Core.Events;
using Shared.Core.PackFiles;
using Shared.Core.PackFiles.Models;
using Shared.Core.PackFiles.Models.Containers;
using Shared.Core.PackFiles.Models.FileSources;
using Shared.Core.PackFiles.Serialization;
using Shared.Core.PackFiles.Utility;
using Shared.Core.Settings;

namespace GameWorld.Core.Test.Services
{
    internal class SkeletonAnimationLookupCacheTests
    {
        private string _root = null!;

        [SetUp]
        public void SetUp() => _root = Directory.CreateTempSubdirectory("skeleton-cache-").FullName;

        [TearDown]
        public void TearDown() => Directory.Delete(_root, recursive: true);

        [Test]
        public void HeadersAreReadFromDiskAndCachedPerPackUntilThePackChanges()
        {
            var first = WritePack("first.pack", ("animations\\skeletons\\human.anim", "human"), ("animations\\battle\\a.anim", "human"));
            var second = WritePack("second.pack", ("animations\\battle\\b.anim", "human"));

            Assert.That(Index(first), Is.EquivalentTo(new[] { "animations\\skeletons\\human.anim", "animations\\battle\\a.anim" }));
            var cachePath = Path.Combine(_root, "cache", "animation-index.br");
            Assert.That(File.Exists(cachePath), Is.True);

            // Indexing another pack list keeps the first pack's entry.
            Assert.That(Index(second), Is.EquivalentTo(new[] { "animations\\battle\\b.anim" }));
            Assert.That(CachedPacks(cachePath), Is.EquivalentTo(new[] { first, second }));
            Assert.That(Index(first), Has.Count.EqualTo(2));

            // A deleted pack is dropped, a rewritten one is read again.
            File.Delete(second);
            WritePack("first.pack", ("animations\\battle\\changed_and_longer_name.anim", "human"));
            Assert.That(Index(first), Is.EquivalentTo(new[] { "animations\\battle\\changed_and_longer_name.anim" }));
            Assert.That(CachedPacks(cachePath), Is.EquivalentTo(new[] { first }));
        }

        [Test]
        public void SymlinkedPackIsReadAgainWhenItsTargetChanges()
        {
            var target = WritePack("target.pack", ("animations\\battle\\a.anim", "human"));
            var link = Path.Combine(_root, "linked.pack");
            try
            {
                File.CreateSymbolicLink(link, target);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Assert.Ignore($"This machine does not allow creating symlinks: {exception.Message}");
            }

            Assert.That(Index(link), Is.EquivalentTo(new[] { "animations\\battle\\a.anim" }));
            var cachePath = Path.Combine(_root, "cache", "animation-index.br");
            var written = File.ReadAllBytes(cachePath);

            // A recreated link to the same pack keeps the entry (a new one would carry a new time).
            File.Delete(link);
            File.CreateSymbolicLink(link, target);
            Assert.That(Index(link), Has.Count.EqualTo(1));
            Assert.That(File.ReadAllBytes(cachePath), Is.EqualTo(written));

            WritePack("target.pack", ("animations\\battle\\changed.anim", "human"));
            Assert.That(Index(link), Is.EquivalentTo(new[] { "animations\\battle\\changed.anim" }));
        }

        private List<string> Index(string packPath)
        {
            var container = new HeadlessPackFileLoader().LoadPack(packPath);
            var service = HeadlessPackFileServiceFactory.Create([container]);
            using var helper = new SkeletonAnimationLookUpHelper(
                service,
                new Mock<IGlobalEventHub>().Object,
                new SkeletonAnimationLookupCacheOptions(
                    Path.Combine(_root, "cache"),
                    new HashSet<IPackFileContainer> { container }));
            helper.GetAllSkeletonFileNames();
            return helper.GetAnimationsForSkeleton("human").Select(x => x.AnimationFile).ToList();
        }

        private static List<string> CachedPacks(string cachePath)
        {
            using var file = File.OpenRead(cachePath);
            using var brotli = new System.IO.Compression.BrotliStream(file, System.IO.Compression.CompressionMode.Decompress);
            using var document = System.Text.Json.JsonDocument.Parse(brotli);
            return document.RootElement.GetProperty("packs").EnumerateArray()
                .Select(pack => pack.GetProperty("packPath").GetString()!)
                .ToList();
        }

        private string WritePack(string name, params (string Path, string Skeleton)[] animations)
        {
            var path = Path.Combine(_root, name);
            var container = PackFileContainer.CreatePackFile(name, path, PackFileVersion.PFH5);
            foreach (var (animationPath, skeleton) in animations)
            {
                var bytes = new byte[512];
                BitConverter.GetBytes((short)skeleton.Length).CopyTo(bytes, 12);
                Encoding.ASCII.GetBytes(skeleton).CopyTo(bytes, 14);
                container.AddOrUpdateFile(animationPath, new PackFile(Path.GetFileName(animationPath), new MemorySource(bytes)));
            }
            using var writer = new BinaryWriter(File.Create(path));
            PackFileSerializerWriter.SaveToByteArray(path, container, writer, GameInformationDatabase.GetGameById(GameTypeEnum.Warhammer3));
            return path;
        }
    }
}
