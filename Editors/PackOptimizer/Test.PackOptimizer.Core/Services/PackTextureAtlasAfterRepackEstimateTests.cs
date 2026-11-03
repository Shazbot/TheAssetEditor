using System.Reflection;
using System.Text;
using System.Xml;
using Editors.PackOptimizer.Core;
using Moq;
using Shared.Core.PackFiles.Models;

namespace Test.PackOptimizer.Core
{
    // Phase 0 (report only): atlasing after the cross-rigid merges and the shared repack.
    public class PackTextureAtlasAfterRepackEstimateTests
    {
        private const BindingFlags AnyInstance =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const string PagePath = "textures\\asset_editor\\atlases\\page_0.dds";
        private const string WsPath = "variantmeshes\\wh_variantmodels\\a.wsmodel";
        private const string RigidPath = "variantmeshes\\wh_variantmodels\\a.rigid_model_v2";

        private static PackTextureAtlasBatchService.AtlasEstimateTextureRetirementInput Texture(
            string path,
            bool owned,
            int references,
            int rewritten,
            long bytes = 1000)
            => new(path, bytes, owned, false, references, rewritten, rewritten >= references ? bytes : 0);

        [Test]
        public void RepackPage_IsRetiredWhenEveryUserIsAtlased()
        {
            var split = PackTextureAtlasBatchService.ClassifyAtlasEstimateRetirement(
                [Texture(PagePath, owned: true, references: 3, rewritten: 3, bytes: 4096)],
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { PagePath });

            Assert.That(split.PageTextures, Is.EqualTo(1));
            Assert.That(split.PageBytes, Is.EqualTo(4096));
            Assert.That(split.SourceTextures, Is.EqualTo(0));
            Assert.That(split.PartiallyUsedPages, Is.EqualTo(0));
        }

        [Test]
        public void RepackPage_IsNotRetiredWhileAUserKeepsIt()
        {
            var split = PackTextureAtlasBatchService.ClassifyAtlasEstimateRetirement(
                [Texture(PagePath, owned: true, references: 3, rewritten: 2, bytes: 4096)],
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { PagePath });

            Assert.That(split.PageTextures, Is.EqualTo(0));
            Assert.That(split.PageBytes, Is.EqualTo(0));
            Assert.That(split.PartiallyUsedPages, Is.EqualTo(1));
            Assert.That(split.PartiallyUsedPageBytes, Is.EqualTo(4096));
        }

        [Test]
        public void Retirement_SplitsSourceOwnedFromVanilla()
        {
            var split = PackTextureAtlasBatchService.ClassifyAtlasEstimateRetirement(
                [
                    Texture("textures\\mod\\a.dds", owned: true, references: 1, rewritten: 1, bytes: 100),
                    Texture("textures\\vanilla\\b.dds", owned: false, references: 1, rewritten: 1, bytes: 900),
                ],
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { PagePath });

            Assert.That(split.SourceTextures, Is.EqualTo(1));
            Assert.That(split.SourceBytes, Is.EqualTo(100));
            // A vanilla texture is never retired: the pack cannot remove it.
            Assert.That(split.VanillaBytes, Is.EqualTo(0));
            Assert.That(split.PageTextures, Is.EqualTo(0));
        }

        [Test]
        public void Overlay_ServesLiveFirstThenOutputThenSource()
        {
            var sourceFile = PackFile.CreateFromBytes("a.wsmodel", [1]);
            var staleSource = PackFile.CreateFromBytes("b.wsmodel", [2]);
            var page = PackFile.CreateFromBytes("page_0.dds", [3]);
            var liveWs = PackFile.CreateFromBytes("b.wsmodel", [4]);
            var source = new Mock<IPackFileContainer>();
            source.Setup(x => x.FindFile("a.wsmodel")).Returns(sourceFile);
            source.Setup(x => x.FindFile("b.wsmodel")).Returns(staleSource);
            source.Setup(x => x.GetAllFiles()).Returns(new Dictionary<string, PackFile>
            {
                ["a.wsmodel"] = sourceFile,
                ["b.wsmodel"] = staleSource,
            });
            var output = new Mock<IPackFileContainer>();
            output.Setup(x => x.FindFile(PagePath)).Returns(page);
            output.Setup(x => x.GetAllFiles()).Returns(new Dictionary<string, PackFile> { [PagePath] = page });
            var overlay = new PackTextureAtlasBatchService.AtlasEstimateOverlayContainer(
                source.Object,
                output.Object,
                new Dictionary<string, PackFile>(StringComparer.OrdinalIgnoreCase)
                {
                    ["b.wsmodel"] = liveWs,
                    ["generated.wsmodel"] = liveWs,
                });

            Assert.That(overlay.FindFile("a.wsmodel"), Is.SameAs(sourceFile));
            Assert.That(overlay.FindFile("b.wsmodel"), Is.SameAs(liveWs));
            Assert.That(overlay.FindFile(PagePath), Is.SameAs(page));
            Assert.That(overlay.ContainsFile("generated.wsmodel"), Is.True);
            Assert.That(overlay.ContainsFile("missing.dds"), Is.False);
            Assert.That(
                overlay.GetAllFiles().Keys,
                Is.EquivalentTo(new[] { "a.wsmodel", "b.wsmodel", "generated.wsmodel", PagePath }));
        }

        [Test]
        public void EstimateState_ReReadsTheMaterialPathAfterTheRepackRepoint()
        {
            var service = Activator.CreateInstance(
                typeof(PackTextureAtlasBatchService),
                [new Mock<IPackOptimizerPackFiles>().Object, null])!;
            var stateType = typeof(PackTextureAtlasBatchService)
                .GetNestedType("BatchState", BindingFlags.NonPublic)!;
            var rigidFile = PackFile.CreateFromBytes("a.rigid_model_v2", [0]);
            var wsFile = PackFile.CreateFromBytes("a.wsmodel", [0]);
            var files = new Dictionary<string, PackFile>(StringComparer.OrdinalIgnoreCase)
            {
                [WsPath] = wsFile,
                [RigidPath] = rigidFile,
            };
            var source = new Mock<IPackFileContainer>();
            source.Setup(x => x.FindFile(It.IsAny<string>())).Returns((string p) => files.GetValueOrDefault(p));
            source.Setup(x => x.ContainsFile(It.IsAny<string>())).Returns((string p) => files.ContainsKey(p));
            source.Setup(x => x.GetAllFiles()).Returns(files);
            var output = new Mock<IPackFileContainer>();
            output.Setup(x => x.GetAllFiles()).Returns(new Dictionary<string, PackFile>());
            var state = stateType.GetConstructors(AnyInstance).Single().Invoke(
            [
                source.Object,
                output.Object,
                new Mock<IPackOptimizerPackFiles>().Object,
                string.Empty,
                string.Empty,
                string.Empty,
                true,
                true,
                true,
            ]);

            var document = new XmlDocument();
            document.LoadXml(
                $"<model><geometry>{RigidPath}</geometry><materials>" +
                "<material lod_index=\"0\" part_index=\"0\">materials\\old.xml.material</material>" +
                "</materials></model>");
            ((System.Collections.IDictionary)stateType.GetProperty("WsDocuments")!.GetValue(state)!)[WsPath] = document;

            string IndexedMaterial(object s)
            {
                typeof(PackTextureAtlasBatchService)
                    .GetMethod("BuildWsUsageIndex", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(service, [s, CancellationToken.None, null]);
                var usages = (System.Collections.IDictionary)stateType.GetProperty("Usages")!.GetValue(s)!;
                var list = (System.Collections.IList)usages.Values.Cast<object>().Single();
                return (string)list[0]!.GetType().GetProperty("MaterialPath")!.GetValue(list[0])!;
            }

            Assert.That(IndexedMaterial(state), Is.EqualTo("materials\\old.xml.material"));

            // The repack repoints the live node; the copied state indexes the live document.
            document.SelectSingleNode("/model/materials/material")!.InnerText =
                "materials\\asset_editor\\repack_0.xml.material";
            var overlay = new PackTextureAtlasBatchService.AtlasEstimateOverlayContainer(
                source.Object,
                output.Object,
                new Dictionary<string, PackFile>(StringComparer.OrdinalIgnoreCase));
            var estimate = typeof(PackTextureAtlasBatchService)
                .GetMethod("CreateAtlasEstimateState", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [state, overlay])!;

            Assert.That(
                IndexedMaterial(estimate),
                Is.EqualTo("materials\\asset_editor\\repack_0.xml.material"));
            // The real state's own (stale) index is untouched.
            var realUsages = (System.Collections.IDictionary)stateType.GetProperty("Usages")!.GetValue(state)!;
            var realList = (System.Collections.IList)realUsages.Values.Cast<object>().Single();
            Assert.That(
                realList[0]!.GetType().GetProperty("MaterialPath")!.GetValue(realList[0]),
                Is.EqualTo("materials\\old.xml.material"));
        }
    }
}
