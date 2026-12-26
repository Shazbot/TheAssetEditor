using Shared.Core.PackFiles.Models;
using Shared.Core.PackFiles.Models.Containers;
using Shared.Core.PackFiles.Models.FileSources;
using Shared.Core.PackFiles.Serialization;
using Shared.Core.PackFiles.Utility;
using Shared.Core.Settings;

namespace Shared.CoreTest.PackFiles.Utility
{
    [TestFixture]
    internal class HeadlessPackFileLoaderTests
    {
        private string _root = null!;

        [SetUp]
        public void SetUp() => _root = Directory.CreateTempSubdirectory("headless-loader-").FullName;

        [TearDown]
        public void TearDown() => Directory.Delete(_root, recursive: true);

        [Test]
        public void LoadOrderedWithMetadata_KeepsInputOrder()
        {
            var paths = Enumerable.Range(0, 24).Select(index => WritePack($"pack{index}.pack")).ToList();

            var loaded = new HeadlessPackFileLoader().LoadOrderedWithMetadata(paths);

            Assert.That(loaded.Select(x => x.Container.SystemFilePath), Is.EqualTo(paths));
            Assert.That(loaded.Select(x => x.Container.IsCaPackFile), Is.EqualTo(paths.Select((_, i) => i == 0)));
        }

        [Test]
        public void LoadOrderedWithMetadata_ThrowsTheFirstFailureInInputOrder()
        {
            var good = WritePack("good.pack");
            var broken = Path.Combine(_root, "broken.pack");
            File.WriteAllText(broken, "PFH9 not a pack");
            var missing = Path.Combine(_root, "missing.pack");
            var loader = new HeadlessPackFileLoader();

            Assert.That(() => loader.LoadOrderedWithMetadata([good, missing, broken]), Throws.TypeOf<FileNotFoundException>());
            Assert.That(() => loader.LoadOrderedWithMetadata([good, broken, missing]), Throws.Exception.Not.TypeOf<FileNotFoundException>());
            Assert.That(() => loader.LoadOrderedWithMetadata([good, good]), Throws.InvalidOperationException.With.Message.Contains("more than once"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LoadPack_ReadsCompressedAndUncompressedEntries(bool deferCompressionInfo)
        {
            var compressible = new string('C', 8192);
            var path = Path.Combine(_root, "mixed.pack");
            var source = PackFileContainer.CreatePackFile("mixed", path, PackFileVersion.PFH5);
            source.AddOrUpdateFile("text\\compressed.xml", PackFile.CreateFromASCII("compressed.xml", compressible));
            source.AddOrUpdateFile("folder\\raw", PackFile.CreateFromASCII("raw", compressible));
            using (var writer = new BinaryWriter(File.Create(path)))
                PackFileSerializerWriter.SaveToByteArray(path, source, writer, GameInformationDatabase.GetGameById(GameTypeEnum.Warhammer3));

            var loaded = new HeadlessPackFileLoader(deferCompressionInfo: deferCompressionInfo).LoadPack(path);

            var compressed = (PackedFileSource)loaded.FindFile("text\\compressed.xml")!.DataSource;
            var raw = (PackedFileSource)loaded.FindFile("folder\\raw")!.DataSource;
            Assert.That(compressed.IsCompressed, Is.True);
            Assert.That(raw.IsCompressed, Is.False);
            Assert.That(compressed.CompressionFormat == CompressionFormat.None, Is.EqualTo(deferCompressionInfo));
            Assert.That(compressed.UncompressedSize, Is.EqualTo(deferCompressionInfo ? 0 : compressible.Length));

            var expected = System.Text.Encoding.ASCII.GetBytes(compressible);
            Parallel.For(0, 32, _ =>
            {
                Assert.That(compressed.ReadData(), Is.EqualTo(expected));
                Assert.That(compressed.PeekData(16), Is.EqualTo(expected.Take(16)));
                Assert.That(raw.ReadData(), Is.EqualTo(expected));
            });
        }

        private string WritePack(string name)
        {
            var path = Path.Combine(_root, name);
            var container = PackFileContainer.CreatePackFile(name, path, PackFileVersion.PFH5);
            container.AddOrUpdateFile("folder\\file.txt", PackFile.CreateFromASCII("file.txt", name));
            using var writer = new BinaryWriter(File.Create(path));
            PackFileSerializerWriter.SaveToByteArray(path, container, writer, GameInformationDatabase.GetGameById(GameTypeEnum.Warhammer3));
            return path;
        }
    }
}
