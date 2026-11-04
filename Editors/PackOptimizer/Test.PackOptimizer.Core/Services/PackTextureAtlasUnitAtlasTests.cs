using Editors.PackOptimizer.Core;
using Shared.GameFormats.RigidModel.Types;

namespace Test.PackOptimizer.Core
{
    // Unit-wide atlas estimate (report only): page fit / downscale, retirement
    // of unit-only textures, textures another scenario unit still uses, and
    // the configuration-limit filter.
    public class PackTextureAtlasUnitAtlasTests
    {
        private const string Base = "t_xml_base_colour";
        private const long Mib = 1024 * 1024;
        private const string WsA = @"models\a.wsmodel";
        private const string WsB = @"models\b.wsmodel";
        private const string WsC = @"models\c.wsmodel";

        private sealed class Fixture
        {
            public Dictionary<string, PackTextureAtlasBatchService.SharedAtlasMaterial> Materials { get; } =
                new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, PackTextureAtlasBatchService.SharedAtlasTexture> Textures { get; } =
                new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, PackTextureAtlasBatchService.SharedAtlasScenarioTexture?> Scenario { get; } =
                new(StringComparer.OrdinalIgnoreCase);

            public string AddMaterial(string material, int size, long bytes)
            {
                var texture = $"tex\\{material}.dds";
                Materials[material] = new PackTextureAtlasBatchService.SharedAtlasMaterial(
                    material,
                    null,
                    [new PackTextureAtlasBatchService.SharedAtlasChannelTexture(
                        Base,
                        TextureType.BaseColour,
                        texture)],
                    []);
                Textures[texture] = new PackTextureAtlasBatchService.SharedAtlasTexture(
                    bytes,
                    size,
                    size,
                    null);
                return texture;
            }

            public PackTextureAtlasBatchService.SharedAtlasCostInput CostInput()
                => new(
                    [],
                    material => Materials[material],
                    texture => Textures.GetValueOrDefault(texture),
                    new Dictionary<string, List<(string Material, string Slot)>>(),
                    _ => null,
                    material => new[] { $"rigid\\{material}" },
                    null);

            public PackTextureAtlasBatchService.SharedAtlasScenarioInput ScenarioInput()
                => new(
                    _ => 1.0,
                    texture => Scenario.GetValueOrDefault(texture),
                    _ => 1.0,
                    _ => null,
                    material => Materials[material].Textures
                        .Select(texture => (texture.Path, texture.Slot))
                        .ToArray(),
                    0.75);
        }

        private static PackTextureAtlasBatchService.SharedAtlasScenarioTexture Texture(
            long bytes,
            Dictionary<string, double> displaceable)
            => new(
                bytes,
                false,
                null,
                displaceable.Keys.ToArray(),
                weights =>
                {
                    var none = 1.0;
                    foreach (var (path, p) in displaceable)
                    {
                        var weight = weights == null
                            ? 1.0
                            : weights.GetValueOrDefault(path, 1.0);
                        none *= 1.0 - p * weight;
                    }

                    return (1.0 - none, true);
                });

        private static PackTextureAtlasBatchService.UnitAtlasUnit Unit(
            string id,
            int configurations,
            double t1,
            params string[] wsModels)
            => new(
                id,
                "vmd\\" + id + ".vmd",
                "attachment",
                configurations,
                t1,
                [new PackTextureAtlasBatchService.UnitAtlasPayload(
                    string.Join("\u001e", wsModels),
                    t1,
                    0,
                    1.0,
                    Mib,
                    [["m1", "m2"]],
                    ["m1", "m2"])]);

        [Test]
        public void PageFit_SmallUnitFitsNativelyOnOnePage()
        {
            var fixture = new Fixture();
            fixture.AddMaterial("m1", 512, Mib);
            fixture.AddMaterial("m2", 512, Mib);

            var fit = PackTextureAtlasBatchService.ChooseCrossRigidUnitAtlasFit(
                ["m1", "m2"],
                fixture.CostInput());

            Assert.Multiple(() =>
            {
                Assert.That(fit.Fits, Is.True);
                Assert.That(fit.MipShift, Is.EqualTo(0));
                Assert.That(fit.NativePages, Is.EqualTo(1));
                Assert.That(fit.NativePagesIsLowerBound, Is.False);
            });
        }

        [Test]
        public void PageFit_OversizedUnitIsDownscaledUniformlyUntilItFitsOnePage()
        {
            var fixture = new Fixture();
            // Four padded 2064x2064 sources (17.0 M px) exceed one 4096 page
            // (16.8 M px); at half resolution they are 4.3 M px and fit.
            for (var index = 0; index < 4; index++)
                fixture.AddMaterial($"m{index}", 2048, Mib);
            var materials = new[] { "m0", "m1", "m2", "m3" };

            var fit = PackTextureAtlasBatchService.ChooseCrossRigidUnitAtlasFit(
                materials,
                fixture.CostInput());
            var native = PackTextureAtlasBatchService.ChooseCrossRigidUnitAtlasFit(
                materials,
                fixture.CostInput(),
                maxMipShift: 0);

            Assert.Multiple(() =>
            {
                Assert.That(native.Fits, Is.False, "does not fit natively");
                Assert.That(fit.Fits, Is.True);
                Assert.That(fit.MipShift, Is.EqualTo(1));
                Assert.That(fit.NativePages, Is.GreaterThanOrEqualTo(2));
                Assert.That(fit.Cost!.PageWidth, Is.LessThanOrEqualTo(4096));
                Assert.That(fit.Cost.PageHeight, Is.LessThanOrEqualTo(4096));
            });
        }

        [Test]
        public void NativePages_ScaleWithTheDownscaleArea()
        {
            const long page = 4096L * 4096;
            Assert.Multiple(() =>
            {
                Assert.That(
                    PackTextureAtlasBatchService.EstimateCrossRigidUnitAtlasNativePages(0, 123),
                    Is.EqualTo(1));
                // Fits at half resolution in a quarter page: the native layout
                // is the same area x4 = one page, but it did not fit one page.
                Assert.That(
                    PackTextureAtlasBatchService.EstimateCrossRigidUnitAtlasNativePages(1, page / 4),
                    Is.EqualTo(2));
                Assert.That(
                    PackTextureAtlasBatchService.EstimateCrossRigidUnitAtlasNativePages(1, page),
                    Is.EqualTo(4));
                Assert.That(
                    PackTextureAtlasBatchService.EstimateCrossRigidUnitAtlasNativePages(2, page),
                    Is.EqualTo(16));
            });
        }

        [Test]
        public void Retirement_UnitOnlyTexturesRetireWhenEveryConfigurationIsCovered()
        {
            var fixture = new Fixture();
            fixture.AddMaterial("m1", 512, 2 * Mib);
            var texture = fixture.AddMaterial("m2", 512, 8 * Mib);
            // Only WsA / WsB use the texture; each is resident in 40 % of the
            // scenarios and the unit's payload covers all their configurations.
            fixture.Scenario[texture] = Texture(
                8 * Mib,
                new Dictionary<string, double> { [WsA] = 0.4, [WsB] = 0.4 });
            var input = fixture.CostInput();
            var prepared = PackTextureAtlasBatchService.PrepareCrossRigidUnitAtlas(
                Unit("u0", 4, 10, WsA, WsB),
                PackTextureAtlasBatchService.UnitAtlasScope.AllPieces,
                input);

            var run = PackTextureAtlasBatchService.RunCrossRigidUnitAtlas(
                [prepared],
                input,
                fixture.ScenarioInput(),
                _ => Mib);

            Assert.Multiple(() =>
            {
                Assert.That(prepared.IsUsable, Is.True);
                Assert.That(run.Draws, Is.EqualTo(10).Within(1e-9));
                Assert.That(
                    run.RetiredScenarioBytes,
                    Is.EqualTo(8 * Mib * (1.0 - 0.6 * 0.6)).Within(1));
                Assert.That(run.AtlasGlobalBytes, Is.GreaterThan(0));
                Assert.That(
                    run.NetScenarioBytes,
                    Is.EqualTo(
                        run.AtlasScenarioBytes - run.RetiredScenarioBytes +
                        run.LostRepackScenarioBytes).Within(1));
            });
        }

        [Test]
        public void Retirement_TextureStaysResidentWhileAnotherScenarioUnitUsesIt()
        {
            var fixture = new Fixture();
            fixture.AddMaterial("m1", 512, 2 * Mib);
            var texture = fixture.AddMaterial("m2", 512, 8 * Mib);
            // WsC belongs to a second unit; its configurations are not covered
            // unless that unit is part of the set.
            fixture.Scenario[texture] = Texture(
                8 * Mib,
                new Dictionary<string, double> { [WsA] = 0.4, [WsB] = 0.4, [WsC] = 0.4 });
            var input = fixture.CostInput();
            var first = PackTextureAtlasBatchService.PrepareCrossRigidUnitAtlas(
                Unit("u0", 4, 10, WsA, WsB),
                PackTextureAtlasBatchService.UnitAtlasScope.AllPieces,
                input);
            var second = PackTextureAtlasBatchService.PrepareCrossRigidUnitAtlas(
                Unit("u1", 4, 5, WsC),
                PackTextureAtlasBatchService.UnitAtlasScope.AllPieces,
                input);

            var scenario = fixture.ScenarioInput();
            var alone = PackTextureAtlasBatchService.RunCrossRigidUnitAtlas(
                [first], input, scenario, _ => Mib);
            var both = PackTextureAtlasBatchService.RunCrossRigidUnitAtlas(
                [first, second], input, scenario, _ => Mib);

            var before = 1.0 - 0.6 * 0.6 * 0.6;
            Assert.Multiple(() =>
            {
                // WsC still uses the texture: only the share the unit's own
                // consumers account for is credited.
                Assert.That(
                    alone.RetiredScenarioBytes,
                    Is.EqualTo(8 * Mib * (before - 0.4)).Within(1));
                Assert.That(
                    both.RetiredScenarioBytes,
                    Is.EqualTo(8 * Mib * before).Within(1));
                Assert.That(both.Draws, Is.EqualTo(15).Within(1e-9));
            });
        }

        [Test]
        public void ConfigurationLimit_KeepsOnlySmallUnitsWithASaving()
        {
            var units = new[]
            {
                Unit("a", 16, 3, WsA),
                Unit("b", 17, 3, WsA),
                Unit("c", 32, 3, WsA),
                Unit("d", 33, 3, WsA),
                Unit("e", 64, 3, WsA),
                Unit("f", 65, 3, WsA),
                Unit("g", 8, 0, WsA),
            };

            Assert.Multiple(() =>
            {
                Assert.That(
                    PackTextureAtlasBatchService.FilterCrossRigidUnitAtlasUnits(units, 16)
                        .Select(unit => unit.Id),
                    Is.EqualTo(new[] { "a" }));
                Assert.That(
                    PackTextureAtlasBatchService.FilterCrossRigidUnitAtlasUnits(units, 32)
                        .Select(unit => unit.Id),
                    Is.EqualTo(new[] { "a", "b", "c" }));
                Assert.That(
                    PackTextureAtlasBatchService.FilterCrossRigidUnitAtlasUnits(units, 64)
                        .Select(unit => unit.Id),
                    Is.EqualTo(new[] { "a", "b", "c", "d", "e" }));
            });
        }

        [Test]
        public void Blocker_IneligibleMemberLosesThePayloadByReason()
        {
            var fixture = new Fixture();
            fixture.AddMaterial("m1", 512, Mib);
            fixture.AddMaterial("m2", 512, Mib);
            fixture.Materials["m2"] = fixture.Materials["m2"] with
            {
                IneligibleReason = "emissive",
            };

            var prepared = PackTextureAtlasBatchService.PrepareCrossRigidUnitAtlas(
                Unit("u0", 4, 10, WsA, WsB),
                PackTextureAtlasBatchService.UnitAtlasScope.AllPieces,
                fixture.CostInput());

            Assert.Multiple(() =>
            {
                Assert.That(prepared.IsUsable, Is.False);
                Assert.That(prepared.LostByReason["emissive"], Is.EqualTo(10).Within(1e-9));
            });
        }
    }
}
