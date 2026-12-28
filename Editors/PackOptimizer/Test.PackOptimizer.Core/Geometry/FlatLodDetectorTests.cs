using Editors.PackOptimizer.Core;
using Shared.GameFormats.RigidModel;
using Shared.GameFormats.RigidModel.Types;
using Shared.GameFormats.RigidModel.Vertex;

namespace Test.PackOptimizer.Core
{
    public class FlatLodDetectorTests
    {
        [TestCase(true, new[] { 7122, 7122, 7122, 7122 })]
        [TestCase(true, new[] { 1000, 970, 970 })]
        [TestCase(true, new[] { 1000, 950, 1050 })]
        [TestCase(true, new[] { 300, 300, 300 })]
        [TestCase(false, new[] { 1000, 949, 1000 })]
        [TestCase(false, new[] { 1000, 1000, 1051 })]
        [TestCase(false, new[] { 1000, 750, 500, 250 })]
        [TestCase(false, new[] { 1000, 650, 320, 110 })]
        [TestCase(false, new[] { 299, 299, 299 })]
        [TestCase(false, new[] { 1000, 1000 })]
        [TestCase(false, new[] { 560, 420, 328, 328 })]
        [TestCase(false, new[] { 1024, 2176, 2176, 2176 })]
        [TestCase(false, new[] { 1000, 1000, 0 })]
        public void IsFlat_NeedsEveryLaterLodWithinFivePercentOfLod0(bool expected, int[] triangles)
        {
            var rigid = new RmvFile { ModelList = triangles.Select(count => new[] { Model(count) }).ToArray() };

            Assert.That(FlatLodDetector.IsFlat(rigid), Is.EqualTo(expected));
        }

        [Test]
        public void IsFlat_SumsTheTrianglesOfAllParts()
        {
            var rigid = new RmvFile
            {
                ModelList = [[Model(200), Model(200)], [Model(400)], [Model(100), Model(300)]],
            };

            Assert.That(FlatLodDetector.IsFlat(rigid), Is.True);
        }

        [Test]
        public void IsFlat_ALodWithoutParts_IsNotFlat()
        {
            var rigid = new RmvFile { ModelList = [[Model(400)], [Model(400)], []] };

            Assert.That(FlatLodDetector.IsFlat(rigid), Is.False);
        }

        private static RmvModel Model(int triangles)
            => new() { Mesh = new RmvMesh { VertexList = Array.Empty<CommonVertex>(), IndexList = new ushort[triangles * 3] } };
    }
}
