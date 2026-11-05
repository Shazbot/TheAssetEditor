using Editors.PackOptimizer.Core;

namespace Test.PackOptimizer.Core
{
    // Report-only GPU estimates A (weighted4 parts that only need 2 bones) and B (alpha-test to opaque by
    // sampled region): the classification and the exact texel coverage / mip logic on small synthetic input.
    public partial class PackTextureAtlasCrossRigidTests
    {
        [TestCase(new byte[] { 255, 0, 0 }, 0)]
        [TestCase(new byte[] { 128, 127, 0 }, 0)]
        [TestCase(new byte[] { 200, 55, 0 }, 0)]
        // Implicit fourth weight 27 (255 - 228).
        [TestCase(new byte[] { 128, 100, 0 }, 27)]
        // A stored third weight.
        [TestCase(new byte[] { 100, 100, 55 }, 55)]
        // Over-normalised by one: no 3rd/4th weight but w1 differs by 1/255.
        [TestCase(new byte[] { 128, 128, 0 }, 1)]
        public void GpuWeighted4Tail_MatchesTheShaderSkinning(byte[] weights, int expected)
        {
            Assert.That(PackTextureAtlasBatchService.GetWeighted4TailWeight(weights), Is.EqualTo(expected));
        }

        [TestCase(0, 0)]
        [TestCase(1, 1)]
        [TestCase(2, 2)]
        [TestCase(5, 2)]
        [TestCase(6, 3)]
        [TestCase(12, 3)]
        [TestCase(13, 4)]
        [TestCase(255, 4)]
        public void GpuWeighted4TailBucket_UsesNoiseTwoAndFivePercentLimits(int maxTail, int bucket)
        {
            Assert.That(PackTextureAtlasBatchService.GetWeighted4TailBucket(maxTail), Is.EqualTo(bucket));
        }

        private static Dictionary<string, Dictionary<string, string>> GpuShaders(params string[] names)
            => names.ToDictionary(
                name => name,
                _ => new Dictionary<string, string> { ["t_xml_base_colour"] = "rgb" },
                StringComparer.OrdinalIgnoreCase);

        [Test]
        public void GpuWeighted2Twin_NeedsTheTwinAndEverySibling()
        {
            var shaders = GpuShaders(
                "weighted4_character", "weighted4_character_alpha", "weighted4_character_blood",
                "weighted2_character", "weighted2_character_alpha", "weighted2_character_blood");
            Assert.That(
                PackTextureAtlasBatchService.EvaluateWeighted2Twin(shaders, "weighted4_character_alpha", out var twin, out var same),
                Is.EqualTo(PackTextureAtlasBatchService.Weighted2TwinStatus.Ok));
            Assert.That(twin, Is.EqualTo("weighted2_character_alpha"));
            Assert.That(same, Is.True);

            // The _blood sibling of the family has no weighted2 twin: the whole family is refused.
            var missingSibling = GpuShaders(
                "weighted4_character", "weighted4_character_blood", "weighted2_character");
            Assert.That(
                PackTextureAtlasBatchService.EvaluateWeighted2Twin(missingSibling, "weighted4_character", out _, out _),
                Is.EqualTo(PackTextureAtlasBatchService.Weighted2TwinStatus.SiblingWithoutTwin));

            Assert.That(
                PackTextureAtlasBatchService.EvaluateWeighted2Twin(GpuShaders("weighted4_wind_alpha"), "weighted4_wind_alpha", out _, out _),
                Is.EqualTo(PackTextureAtlasBatchService.Weighted2TwinStatus.NoTwin));
            Assert.That(
                PackTextureAtlasBatchService.EvaluateWeighted2Twin(shaders, "rigid_character", out _, out _),
                Is.EqualTo(PackTextureAtlasBatchService.Weighted2TwinStatus.NotWeighted4));
            Assert.That(
                PackTextureAtlasBatchService.EvaluateWeighted2Twin(shaders, "weighted4_unknown", out _, out _),
                Is.EqualTo(PackTextureAtlasBatchService.Weighted2TwinStatus.NotInTable));
        }

        [Test]
        public void GpuWeighted2Twin_ReportsDifferentSlotMaps()
        {
            var shaders = GpuShaders("weighted4_x", "weighted2_x");
            shaders["weighted2_x"]["t_xml_extra"] = "r";
            PackTextureAtlasBatchService.EvaluateWeighted2Twin(shaders, "weighted4_x", out _, out var same);
            Assert.That(same, Is.False);
        }

        [Test]
        public void GpuRaster_MarksExactlyTheTrianglesTexels()
        {
            // Triangle (0,0) (4,0) (0,4) texels on an 8x8 grid: the lower-left staircase.
            var mask = new PackTextureAtlasBatchService.TexelBits(8, 8);
            Assert.That(PackTextureAtlasBatchService.RasterizeUvTriangle(mask, 0, 0, 0.5, 0, 0, 0.5), Is.True);
            Assert.That(mask.Count(), Is.EqualTo(10));
            Assert.That(mask.Get(3, 0), Is.True);
            Assert.That(mask.Get(4, 0), Is.False);
            Assert.That(mask.Get(0, 3), Is.True);
            Assert.That(mask.Get(1, 3), Is.False);
            Assert.That(mask.Get(0, 4), Is.False);
        }

        [Test]
        public void GpuRaster_WrapsUvsOutsideTheUnitSquare()
        {
            var mask = new PackTextureAtlasBatchService.TexelBits(8, 8);
            // u from 0.9 to 1.1: texels 7 and, wrapped, 0.
            PackTextureAtlasBatchService.RasterizeUvTriangle(mask, 0.9, 0.1, 1.1, 0.1, 1.0, 0.2);
            Assert.That(mask.Get(7, 0), Is.True);
            Assert.That(mask.Get(0, 0), Is.True);
            Assert.That(mask.Get(4, 0), Is.False);
        }

        [Test]
        public void GpuRaster_RejectsNonFiniteUvs()
        {
            var mask = new PackTextureAtlasBatchService.TexelBits(8, 8);
            Assert.That(PackTextureAtlasBatchService.RasterizeUvTriangle(mask, double.NaN, 0, 1, 0, 0, 1), Is.False);
            Assert.That(mask.Count(), Is.EqualTo(0));
        }

        [Test]
        public void GpuCoverage_DilateAndReduce()
        {
            var cover = new byte[16];
            cover[0] = 1;
            var dilated = PackTextureAtlasBatchService.DilateTexels(cover, 4, 4);
            Assert.That(dilated.Count(value => value != 0), Is.EqualTo(9));
            // Wraps: the opposite corner is a neighbour of texel (0,0).
            Assert.That(dilated[15], Is.EqualTo(1));

            var single = new byte[16];
            single[3 * 4 + 3] = 1;
            var reduced = PackTextureAtlasBatchService.ReduceCoverage(single, 4, 4, out var width, out var height);
            Assert.That((width, height), Is.EqualTo((2, 2)));
            Assert.That(reduced, Is.EqualTo(new byte[] { 0, 0, 0, 1 }));
        }

        private static List<PackTextureAtlasBatchService.TexelBits> GpuBadLevels(params (int Level, int X, int Y)[] bad)
        {
            var levels = new List<PackTextureAtlasBatchService.TexelBits>
            {
                new(8, 8), new(4, 4), new(2, 2), new(1, 1),
            };
            foreach (var (level, x, y) in bad)
                levels[level].Set(x, y);
            return levels;
        }

        private static PackTextureAtlasBatchService.TexelBits GpuCornerRaster()
        {
            var raster = new PackTextureAtlasBatchService.TexelBits(8, 8);
            raster.Set(0, 0);
            return raster;
        }

        [Test]
        public void GpuCoverage_BadTexelOutsideTheFootprintIsIgnored()
        {
            // Mip 0 covers (0,0) dilated: columns/rows 7, 0, 1. A bad texel at (4,4) is not sampled; mips below
            // are all opaque here.
            Assert.That(
                PackTextureAtlasBatchService.FindFirstCoveredBadLevel(GpuCornerRaster(), GpuBadLevels((0, 4, 4))),
                Is.EqualTo(-1));
        }

        [Test]
        public void GpuCoverage_BadTexelInTheDilatedFootprintFailsMipZero()
        {
            Assert.That(
                PackTextureAtlasBatchService.FindFirstCoveredBadLevel(GpuCornerRaster(), GpuBadLevels((0, 1, 1))),
                Is.EqualTo(0));
        }

        [Test]
        public void GpuCoverage_LowerMipsInheritCoverageFromChildrenAndDilate()
        {
            // Mip 0 footprint rows/cols {7,0,1} -> mip 1 texels {3,0} -> dilated {2,3,0,1}: a bad texel at (2,2)
            // of mip 1 is hit, one at... mip 2 (2x2) is covered entirely.
            Assert.That(
                PackTextureAtlasBatchService.FindFirstCoveredBadLevel(GpuCornerRaster(), GpuBadLevels((1, 2, 2))),
                Is.EqualTo(1));
            Assert.That(
                PackTextureAtlasBatchService.FindFirstCoveredBadLevel(GpuCornerRaster(), GpuBadLevels((2, 0, 1))),
                Is.EqualTo(2));
            Assert.That(
                PackTextureAtlasBatchService.FindFirstCoveredBadLevel(GpuCornerRaster(), GpuBadLevels((3, 0, 0))),
                Is.EqualTo(3));
        }

        [Test]
        public void GpuAlphaBadMasks_MarkTheLowAlphaBlocksOfEveryLevel()
        {
            var dds = OaOneLowTexel();
            var levels = PackTextureAtlasBatchService.DecodeAlphaBadMasksForTest(dds, 250);
            Assert.That(levels, Is.Not.Null);
            Assert.That(levels!.Count, Is.EqualTo(7));
            // Block 0 (4x4 texels, alpha 200) of every level is bad; 64x64 level 0 has 16 of 4096 texels there.
            Assert.That(levels[0].Count(), Is.EqualTo(16));
            Assert.That(levels[0].Get(3, 3), Is.True);
            Assert.That(levels[0].Get(4, 0), Is.False);
            Assert.That(levels[4].Count(), Is.EqualTo(16));
            Assert.That(PackTextureAtlasBatchService.DecodeAlphaBadMasksForTest(OaOpaque(), 250)!.All(level => level.Count() == 0), Is.True);
            // A region that does not touch block 0 qualifies; one that does, does not.
            var away = new PackTextureAtlasBatchService.TexelBits(64, 64);
            away.Set(40, 40);
            Assert.That(PackTextureAtlasBatchService.FindFirstCoveredBadLevel(away, levels), Is.EqualTo(3));
            var touching = new PackTextureAtlasBatchService.TexelBits(64, 64);
            touching.Set(2, 2);
            Assert.That(PackTextureAtlasBatchService.FindFirstCoveredBadLevel(touching, levels), Is.EqualTo(0));
        }
    }
}
