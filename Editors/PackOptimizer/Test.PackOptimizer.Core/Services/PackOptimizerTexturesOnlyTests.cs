using System.Reflection;
using System.Text;
using Editors.PackOptimizer.Core;
using Shared.Core.PackFiles.Models;
using Shared.Core.PackFiles.Models.Containers;
using Shared.Core.PackFiles.Models.FileSources;
using Shared.Core.PackFiles.Serialization;
using Shared.Core.PackFiles.Utility;
using Shared.Core.Settings;

namespace Test.PackOptimizer.Core
{
    // Packs without variant meshes, and the dependency list of the output pack.
    [TestFixture]
    public class PackOptimizerTexturesOnlyTests
    {
        private static object? InvokeService(string name, params object[] arguments)
            => typeof(PackTextureAtlasBatchService)
                .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, arguments);

        [TestCase(true, "variantmeshes\\a.wsmodel", "variantmeshes\\tex\\a.DDS")]
        [TestCase(false, "variantmeshes\\a.dds", "variantmeshes\\variantmeshdefinitions\\a.VariantMeshDefinition")]
        [TestCase(true, "variantmeshes\\a.wsmodel", "db\\land_units_tables\\a")]
        [TestCase(false, "script\\a.lua", "db\\land_units_tables\\a")]
        [TestCase(false)]
        public void TexturesOnly_NeedsATextureOrWsModelAndNoVariantMesh(bool expected, params string[] paths)
            => Assert.That(InvokeService("IsTexturesOnlyPack", (object)paths), Is.EqualTo(expected));

        // Campaign map packs have no variant meshes, so the textures-only run saves these.
        [TestCase("campaigns\\wh3_main_combi\\startpos.esf", CompressionFormat.None)]
        [TestCase("campaigns\\wh3_main_combi\\aaaStartPos.esf", CompressionFormat.None)]
        [TestCase("campaign_maps\\map_1\\spd_data.esf", CompressionFormat.Zstd)]
        public void CampaignStartPositions_AreStoredPlain(string path, CompressionFormat expected)
            => Assert.That(
                FileCompression.GetCompressionFormat(GameInformationDatabase.GetGameById(GameTypeEnum.Warhammer3), path),
                Is.EqualTo(expected));

        [Test]
        public void DependencyPacks_SurviveTheOutputPackOnDisk()
        {
            // The second name is longer in UTF-8 than in characters.
            string[] dependencies = ["!b_mixer.pack", "züge_ü.pack"];
            var source = PackFileContainer.CreatePackFile("source", null, PackFileVersion.PFH5);
            source.Header.DependantFiles.AddRange(dependencies);

            var packFiles = new PackOptimizerPackFiles([]);
            var output = (PackFileContainer)packFiles.CreateOutputContainer("output");
            packFiles.AddFilesToPack(output, [new NewPackFileEntry("text", new PackFile("a.txt", new MemorySource(Encoding.UTF8.GetBytes("content"))))]);
            InvokeService("CopyDependencyPacks", source, output);

            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".pack");
            try
            {
                packFiles.SavePackContainer(output, path, GameInformationDatabase.GetGameById(GameTypeEnum.Warhammer3));
                using var stream = File.OpenRead(path);
                using var reader = new BinaryReader(stream);
                var loaded = PackFileSerializerLoader.Load(path, stream.Length, reader, new CaPackDuplicateFileResolver());

                Assert.Multiple(() =>
                {
                    Assert.That(loaded.Header.DependantFiles, Is.EqualTo(dependencies));
                    Assert.That(loaded.FindFile("text\\a.txt"), Is.Not.Null);
                    Assert.That(source.Header.DependantFiles, Is.EqualTo(dependencies));
                    Assert.That(output.Header.DependantFiles, Is.Not.SameAs(source.Header.DependantFiles));
                });
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
