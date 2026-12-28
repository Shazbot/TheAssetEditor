using System.Numerics;
using System.Text;
using Editors.PackOptimizer.Core;
using Shared.GameFormats.RigidModel;
using Shared.GameFormats.RigidModel.Vertex;

namespace Test.PackOptimizer.Core
{
    // Rebuilding flat (never reduced) LOD chains; shares the editor LOD remake's helpers.
    public partial class PackTextureAtlasCrossRigidTests
    {
        // CreateEditorLodRigid with every LOD 1+ replaced by a copy of LOD0. A bumpy mesh cannot be
        // simplified at a tiny error cap.
        private static RmvFile CreateFlatLodRigid(int side, bool bumpy = false)
        {
            var rigid = CreateEditorLodRigid(side);
            var lod0 = rigid.ModelList[0][0].Mesh;
            if (bumpy)
            {
                var random = new Random(1);
                foreach (var vertex in lod0.VertexList)
                    vertex.Position = new Vector4(vertex.Position.X, vertex.Position.Y, (float)random.NextDouble() * 2, 1);
            }

            for (var lod = 1; lod < rigid.ModelList.Length; lod++)
                rigid.ModelList[lod][0].Mesh = CopyMesh(lod0);
            return rigid;
        }

        private static RmvMesh CopyMesh(RmvMesh mesh)
            => new()
            {
                VertexList = mesh.VertexList.Select(v => new CommonVertex
                {
                    Position = v.Position,
                    Normal = v.Normal,
                    BiNormal = v.BiNormal,
                    Tangent = v.Tangent,
                    Uv = v.Uv,
                    Uv1 = v.Uv1,
                    Colour = v.Colour,
                    WeightCount = v.WeightCount,
                    BoneIndex = (byte[])v.BoneIndex.Clone(),
                    BoneWeight = (float[])v.BoneWeight.Clone(),
                }).ToArray(),
                IndexList = (ushort[])mesh.IndexList.Clone(),
            };

        private static void OnlyFlatRule(object state)
        {
            SetStateProperty(state, "RemakeEditorLods", false);
            SetStateProperty(state, "RebuildFlatLods", true);
        }

        private static int[] TriangleCounts(RmvFile rigid)
            => rigid.ModelList.Select(lod => lod.Sum(model => model.Mesh.IndexList.Length / 3)).ToArray();

        private static string EditorLodReport(object state)
        {
            var report = new StringBuilder();
            InvokeStaticServiceMethod("AppendEditorLodsSection", report, state);
            return report.ToString();
        }

        // LOD1 may reduce freely; LOD2 and deeper get an error cap under which nothing collapses.
        private static readonly EditorLodLevelSettings[] OnlyLod1Reduces =
            [new EditorLodLevelSettings(1f, false), new EditorLodLevelSettings(1e-7f, true)];

        [Test]
        public void FlatLods_FlatRigid_IsRebuiltWithoutTheEditorRuleAndKeepsItsStructure()
        {
            var rigid = CreateFlatLodRigid(24);
            var lod0 = rigid.ModelList[0][0].Mesh;
            var lod0Positions = lod0.VertexList.Select(v => v.Position).ToArray();
            var lod0Indices = lod0.IndexList.ToArray();
            var distances = rigid.LodHeaders.Select(h => h.LodCameraDistance).ToArray();
            var materials = rigid.ModelList.Select(lod => lod[0].Material).ToArray();

            var (_, state, _) = RunEditorLodRemake(rigid, OnlyFlatRule);

            var counts = TriangleCounts(rigid);
            var report = EditorLodReport(state);
            Assert.Multiple(() =>
            {
                Assert.That(GetStateProperty<HashSet<string>>(state, "EditorLodRemadeRigids"), Is.EquivalentTo(new[] { EditorLodRigidPath }));
                Assert.That(counts[1], Is.LessThan(counts[0]));
                Assert.That(counts, Is.Ordered.Descending);
                Assert.That(rigid.ModelList[0][0].Mesh, Is.SameAs(lod0));
                Assert.That(lod0.VertexList.Select(v => v.Position), Is.EqualTo(lod0Positions));
                Assert.That(lod0.IndexList, Is.EqualTo(lod0Indices));
                Assert.That(rigid.LodHeaders.Select(h => h.LodCameraDistance), Is.EqualTo(distances));
                Assert.That(rigid.ModelList.Select(lod => lod.Length), Is.All.EqualTo(1));
                Assert.That(rigid.ModelList.Select(lod => lod[0].Material), Is.EqualTo(materials));
                Assert.That(report, Does.Contain("editor-schedule LODs off, flat (unreduced) LOD chains on"));
                Assert.That(report, Does.Contain("Remade: 1 (FlatLods=1)"));
                Assert.That(report, Does.Contain($"{EditorLodRigidPath}: {string.Join("/", Enumerable.Repeat(counts[0], 4))} -> {string.Join("/", counts)}"));
            });
        }

        [Test]
        public void FlatLods_OptionOff_LeavesAFlatRigidAlone()
        {
            var rigid = CreateFlatLodRigid(24);
            var meshes = rigid.ModelList.Select(lod => lod[0].Mesh).ToArray();

            var (_, state, _) = RunEditorLodRemake(rigid);

            Assert.That(rigid.ModelList.Select(lod => lod[0].Mesh), Is.EqualTo(meshes));
            Assert.That(GetStateProperty<HashSet<string>>(state, "EditorLodRemadeRigids"), Is.Empty);
            Assert.That(EditorLodSkips(state), Is.Empty);
        }

        [Test]
        public void FlatLods_AloneDoesNotTouchEditorScheduleRigids()
        {
            var rigid = CreateEditorLodRigid(24);
            var meshes = rigid.ModelList.Select(lod => lod[0].Mesh).ToArray();

            var (_, state, _) = RunEditorLodRemake(rigid, OnlyFlatRule);

            Assert.That(rigid.ModelList.Select(lod => lod[0].Mesh), Is.EqualTo(meshes));
            Assert.That(GetStateProperty<HashSet<string>>(state, "EditorLodRemadeRigids"), Is.Empty);
        }

        [Test]
        public void FlatLods_LodThatCannotBeLighter_CopiesTheLightenedLodAbove()
        {
            var rigid = CreateFlatLodRigid(24, bumpy: true);

            var (_, state, _) = RunEditorLodRemake(rigid, OnlyFlatRule, OnlyLod1Reduces);

            var counts = TriangleCounts(rigid);
            var lod1 = rigid.ModelList[1][0].Mesh;
            Assert.That(counts[1], Is.LessThan(counts[0]));
            Assert.Multiple(() =>
            {
                for (var lod = 2; lod < 4; lod++)
                {
                    var copy = rigid.ModelList[lod][0].Mesh;
                    Assert.That(copy, Is.Not.SameAs(lod1));
                    Assert.That(copy.IndexList, Is.Not.SameAs(lod1.IndexList).And.EqualTo(lod1.IndexList));
                    Assert.That(copy.VertexList, Is.Not.SameAs(lod1.VertexList));
                    Assert.That(copy.VertexList.Select(v => v.Position), Is.EqualTo(lod1.VertexList.Select(v => v.Position)));
                    Assert.That(copy.VertexList[0], Is.Not.SameAs(lod1.VertexList[0]));
                    Assert.That(copy.VertexList[0].BoneWeight, Is.Not.SameAs(lod1.VertexList[0].BoneWeight));
                }

                Assert.That(EditorLodReport(state), Does.Contain("took the meshes of the lighter LOD above: 2"));
            });
        }

        [Test]
        public void FlatLods_LodWithAnotherPartLayout_KeepsItsOldMeshes()
        {
            // LOD0 and LOD1 have two parts of one material; LOD2 and LOD3 merge them into one.
            var rigid = CreateFlatLodRigid(17, bumpy: true);
            for (var lod = 0; lod < 2; lod++)
            {
                var second = CreateEditorLodRigid(17).ModelList[0][0];
                second.Mesh = CopyMesh(rigid.ModelList[lod][0].Mesh);
                rigid.ModelList[lod] = [rigid.ModelList[lod][0], second];
            }

            for (var lod = 2; lod < 4; lod++)
            {
                var mesh = rigid.ModelList[lod][0].Mesh;
                var count = mesh.VertexList.Length;
                var merged = CopyMesh(mesh);
                merged.VertexList = [.. merged.VertexList, .. CopyMesh(mesh).VertexList];
                merged.IndexList = [.. mesh.IndexList, .. mesh.IndexList.Select(i => (ushort)(i + count))];
                rigid.ModelList[lod][0].Mesh = merged;
            }

            var lod2 = rigid.ModelList[2][0].Mesh;

            var (_, state, _) = RunEditorLodRemake(rigid, OnlyFlatRule, OnlyLod1Reduces);

            var counts = TriangleCounts(rigid);
            Assert.That(counts[1], Is.LessThan(counts[0]));
            Assert.That(rigid.ModelList[2][0].Mesh, Is.SameAs(lod2));
            Assert.That(EditorLodReport(state), Does.Contain("took the meshes of the lighter LOD above: 0"));
        }

        [Test]
        public void FlatLods_OptionDefaultsToOn()
        {
            Assert.That(new PackOptimizerOptions().RebuildFlatLods, Is.True);
        }
    }
}
