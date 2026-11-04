using System.Reflection;
using Editors.PackOptimizer.Core;
using Shared.GameFormats.RigidModel.Types;

namespace Test.PackOptimizer.Core
{
    // Scenario accounting (report only) of the Phase 0 shared-atlas model:
    // retirement credit including vanilla textures, residency-weighted atlas
    // cost, lost repack scale and the chart page.
    public class PackTextureAtlasSharedAtlasScenarioCostTests
    {
        private const string Base = "t_xml_base_colour";
        private const long Mib = 1024 * 1024;
        private const string WsA = @"models\a.wsmodel";
        private const string WsB = @"models\b.wsmodel";

        // P(any consumer resident) = 1 - prod(1 - p_i * weight_i); a displaceable
        // consumer takes the weight of its remaining share, a fixed one stays 1.
        private static PackTextureAtlasBatchService.SharedAtlasScenarioTexture Texture(
            long bytes,
            bool vanilla,
            Dictionary<string, double> displaceable,
            Dictionary<string, double>? fixedConsumers = null,
            string? retained = null)
        {
            fixedConsumers ??= [];
            return new PackTextureAtlasBatchService.SharedAtlasScenarioTexture(
                bytes,
                vanilla,
                retained,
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

                    foreach (var p in fixedConsumers.Values)
                        none *= 1.0 - p;
                    return (1.0 - none, true);
                });
        }

        private sealed class Fixture
        {
            public Dictionary<string, PackTextureAtlasBatchService.SharedAtlasMaterial> Materials { get; } =
                new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, PackTextureAtlasBatchService.SharedAtlasTexture> Textures { get; } =
                new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, PackTextureAtlasBatchService.SharedAtlasScenarioTexture?> Scenario { get; } =
                new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> Blocks { get; } =
                new(StringComparer.OrdinalIgnoreCase);
            public List<PackTextureAtlasBatchService.SharedAtlasPayload> Payloads { get; } = [];
            public List<PackTextureAtlasBatchService.SharedAtlasRepackTexture>? Repack { get; set; }
            public Dictionary<string, double> Mass { get; } =
                new(StringComparer.OrdinalIgnoreCase);
            public List<IReadOnlyCollection<string>> AtlasQueries { get; } = [];
            public double AtlasProbability { get; set; } = 1.0;

            public string AddMaterial(string material, long bytes, bool vanilla)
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
                    512,
                    512,
                    null);
                if (vanilla)
                    Blocks[texture] = "vanilla";
                return texture;
            }

            public void AddPayload(double mass, params string[][] groups)
            {
                Payloads.Add(new PackTextureAtlasBatchService.SharedAtlasPayload(
                    WsA + "\u001e" + WsB,
                    10,
                    Mib,
                    groups,
                    mass));
            }

            public PackTextureAtlasBatchService.SharedAtlasScenarioResult Run()
            {
                var input = new PackTextureAtlasBatchService.SharedAtlasCostInput(
                    Payloads,
                    material => Materials[material],
                    texture => Textures.GetValueOrDefault(texture),
                    new Dictionary<string, List<(string Material, string Slot)>>(),
                    texture => Blocks.GetValueOrDefault(texture),
                    material => new[] { $"rigid\\{material}" },
                    Repack);
                var scenario = new PackTextureAtlasBatchService.SharedAtlasScenarioInput(
                    wsModels =>
                    {
                        AtlasQueries.Add(wsModels.ToArray());
                        return AtlasProbability;
                    },
                    texture => Scenario.GetValueOrDefault(texture),
                    wsModel => Mass.GetValueOrDefault(wsModel, 1.0),
                    _ => null,
                    material => Materials[material].Textures
                        .Select(texture => (texture.Path, texture.Slot))
                        .ToArray(),
                    0.75);
                return PackTextureAtlasBatchService.ComputeCrossRigidSharedAtlasScenario(
                    input,
                    scenario);
            }
        }

        [Test]
        public void VanillaTexture_IsDisplacedWhenNoScenarioUserRemains()
        {
            var fixture = new Fixture();
            fixture.AddMaterial("m1", 2 * Mib, vanilla: false);
            var vanillaTexture = fixture.AddMaterial("m2", 8 * Mib, vanilla: true);
            // Only the two covered WSModels use the vanilla texture; each is
            // resident in 40 % of the scenarios and fully covered by the payload.
            fixture.Scenario[vanillaTexture] = Texture(
                8 * Mib,
                vanilla: true,
                new Dictionary<string, double> { [WsA] = 0.4, [WsB] = 0.4 });
            fixture.AddPayload(1.0, ["m1", "m2"]);

            var result = fixture.Run();

            var expected = 8 * Mib * (1.0 - 0.6 * 0.6);
            Assert.Multiple(() =>
            {
                Assert.That(result.RetiredGlobalBytes, Is.EqualTo(0),
                    "a vanilla texture is never retired globally");
                Assert.That(result.RetiredScenarioVanillaBytes,
                    Is.EqualTo(expected).Within(1));
                Assert.That(result.RetiredScenarioBytes,
                    Is.EqualTo(expected).Within(1));
                Assert.That(result.CreditedVanillaTextureCount, Is.EqualTo(1));
                Assert.That(result.RetiredScenarioCeilingBytes,
                    Is.EqualTo(expected).Within(1));
            });
        }

        [Test]
        public void VanillaTexture_IsNotDisplacedWhenARetainedSourceRigidStillUsesIt()
        {
            var fixture = new Fixture();
            fixture.AddMaterial("m1", 2 * Mib, vanilla: false);
            var vanillaTexture = fixture.AddMaterial("m2", 8 * Mib, vanilla: true);
            // A unit rigid the payload does not cover (always resident) keeps it.
            fixture.Scenario[vanillaTexture] = Texture(
                8 * Mib,
                vanilla: true,
                new Dictionary<string, double> { [WsA] = 0.4, [WsB] = 0.4 },
                new Dictionary<string, double> { ["unit_rigid"] = 1.0 });
            fixture.AddPayload(1.0, ["m1", "m2"]);

            var result = fixture.Run();

            Assert.Multiple(() =>
            {
                Assert.That(result.RetiredScenarioBytes, Is.EqualTo(0).Within(1e-6));
                Assert.That(result.CreditedTextureCount, Is.EqualTo(0));
                // the ceiling still sees the bytes resident through the covered users
                Assert.That(result.RetiredScenarioCeilingBytes, Is.GreaterThan(0));
                Assert.That(
                    result.StatusCounts.ContainsKey(
                        PackTextureAtlasBatchService.SharedAtlasStatusStillResident),
                    Is.True);
            });
        }

        [Test]
        public void Texture_KeepsTheShareOfConfigurationsNoPayloadCovers()
        {
            var fixture = new Fixture();
            fixture.AddMaterial("m1", 2 * Mib, vanilla: false);
            var texture = fixture.AddMaterial("m2", 8 * Mib, vanilla: false);
            // The WSModels appear in twice the probability mass the payload
            // covers: half of their use keeps the source rigids.
            fixture.Mass[WsA] = 2.0;
            fixture.Mass[WsB] = 2.0;
            fixture.Scenario[texture] = Texture(
                8 * Mib,
                vanilla: false,
                new Dictionary<string, double> { [WsA] = 0.4, [WsB] = 0.4 });
            fixture.AddPayload(1.0, ["m1", "m2"]);

            var result = fixture.Run();

            var expected = 8 * Mib * ((1.0 - 0.6 * 0.6) - (1.0 - 0.8 * 0.8));
            Assert.That(result.RetiredScenarioBytes, Is.EqualTo(expected).Within(1));
        }

        [Test]
        public void AtlasCost_IsWeightedByTheResidencyOfTheUsers()
        {
            var fixture = new Fixture();
            fixture.AddMaterial("m1", 2 * Mib, vanilla: false);
            fixture.AddMaterial("m2", 2 * Mib, vanilla: false);
            fixture.AddPayload(1.0, ["m1", "m2"]);
            fixture.AtlasProbability = 0.25;

            var result = fixture.Run();

            Assert.Multiple(() =>
            {
                Assert.That(result.AtlasBboxBytes, Is.GreaterThan(0));
                Assert.That(
                    result.AtlasBboxScenarioBytes,
                    Is.EqualTo(0.25 * result.AtlasBboxBytes).Within(1));
                Assert.That(
                    result.AtlasChartScenarioBytes,
                    Is.EqualTo(0.25 * result.AtlasChartBytes).Within(1));
                Assert.That(result.AtlasChartBytes, Is.LessThanOrEqualTo(result.AtlasBboxBytes));
                // The probability is asked for the payload's WSModels.
                Assert.That(
                    fixture.AtlasQueries.Any(query =>
                        query.Contains(WsA) && query.Contains(WsB)),
                    Is.True);
            });
        }

        [Test]
        public void LostRepack_IsScaledAndWeightedByResidency()
        {
            var fixture = new Fixture();
            fixture.AddMaterial("m1", 2 * Mib, vanilla: false);
            fixture.AddMaterial("m2", 2 * Mib, vanilla: false);
            fixture.AddPayload(1.0, ["m1", "m2"]);
            fixture.AtlasProbability = 0.3;
            fixture.Repack =
            [
                new PackTextureAtlasBatchService.SharedAtlasRepackTexture(
                    "tex\\other.dds",
                    4 * Mib,
                    ["rigid\\m1"]),
            ];

            var result = fixture.Run();

            Assert.Multiple(() =>
            {
                Assert.That(result.LostRepackGlobalBytes, Is.EqualTo(4 * Mib));
                Assert.That(result.LostRepackGlobalScaledBytes,
                    Is.EqualTo(0.75 * 4 * Mib).Within(1));
                // not in the consumer index: the batch residency (0.3) applies
                Assert.That(result.LostRepackScenarioScaledBytes,
                    Is.EqualTo(0.75 * 4 * Mib * 0.3).Within(1));
            });
        }

        [Test]
        public void ResidualShare_IsOneWithoutMassAndShrinksWithCoverage()
        {
            Assert.Multiple(() =>
            {
                Assert.That(
                    PackTextureAtlasBatchService.CalculateSharedAtlasResidualShare(0, 5),
                    Is.EqualTo(1.0));
                Assert.That(
                    PackTextureAtlasBatchService.CalculateSharedAtlasResidualShare(2, 0.5),
                    Is.EqualTo(0.75).Within(1e-12));
                Assert.That(
                    PackTextureAtlasBatchService.CalculateSharedAtlasResidualShare(2, 3),
                    Is.EqualTo(0.0));
            });
        }

        [Test]
        public void Credit_UnresolvedConsumerMappingEarnsNothing()
        {
            var texture = new PackTextureAtlasBatchService.SharedAtlasScenarioTexture(
                Mib,
                true,
                null,
                [WsA],
                weights => (weights == null ? 0.5 : 0.0, weights != null));

            var credit = PackTextureAtlasBatchService.CalculateSharedAtlasScenarioCredit(
                texture,
                new Dictionary<string, double> { [WsA] = 0.0 });

            Assert.Multiple(() =>
            {
                Assert.That(credit.Credit, Is.EqualTo(0));
                Assert.That(
                    credit.Status,
                    Is.EqualTo(PackTextureAtlasBatchService.SharedAtlasStatusUnresolved));
            });
        }

        [Test]
        public void ArmyProbability_WeightsScaleTheTargetsUse()
        {
            var state = new object();
            var model = PackTextureAtlasValueGateTests
                .CreateSyntheticArmyResidencyModelForFallbackTest();
            var method = typeof(PackTextureAtlasBatchService)
                .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
                .Single(candidate =>
                    candidate.Name == "GetExpectedArmyResidentProbability" &&
                    candidate.GetParameters().Length == 6);
            double Probability(Dictionary<string, double>? weights)
                => (double)method.Invoke(
                    null,
                    [
                        model,
                        new[] { @"models\partial.wsmodel" },
                        Array.Empty<string>(),
                        CancellationToken.None,
                        null,
                        weights,
                    ])!;

            var full = Probability(null);
            var explicitOne = Probability(new() { [@"models\partial.wsmodel"] = 1.0 });
            var half = Probability(new() { [@"models\partial.wsmodel"] = 0.5 });
            var zero = Probability(new() { [@"models\partial.wsmodel"] = 0.0 });

            Assert.Multiple(() =>
            {
                Assert.That(state, Is.Not.Null);
                Assert.That(full, Is.GreaterThan(0).And.LessThan(1.0));
                Assert.That(explicitOne, Is.EqualTo(full).Within(1e-12));
                Assert.That(half, Is.GreaterThan(0).And.LessThan(full));
                Assert.That(zero, Is.EqualTo(0).Within(1e-12));
            });
        }

        [Test]
        public void ChartPage_IsSmallerThanTheBoundingBoxForSparseCoverage()
        {
            // Two 1024 textures each using only two opposite corners: the
            // bounding rectangle is the whole texture, the charts are small.
            var grid = new ulong[256 * 4];
            void Fill(int x0, int y0, int count)
            {
                for (var y = y0; y < y0 + count; y++)
                {
                    for (var x = x0; x < x0 + count; x++)
                        grid[y * 4 + (x >> 6)] |= 1UL << (x & 63);
                }
            }

            Fill(0, 0, 32);
            Fill(224, 224, 32);

            var bbox = PackTextureAtlasBatchService.TryPlanCrossRigidSharedAtlasPage(
                [(0, 1024, 1024, 1024, 1024), (1, 1024, 1024, 1024, 1024)]);
            var charts = PackTextureAtlasBatchService.TryPlanCrossRigidSharedAtlasChartPage(
                [(1024, 1024, grid), (1024, 1024, grid)],
                1.0,
                1.0,
                1.0,
                bbox.Width,
                bbox.Height);

            Assert.That(charts, Is.Not.Null);
            Assert.That(
                (long)charts!.Value.Width * charts.Value.Height,
                Is.LessThan((long)bbox.Width * bbox.Height));
        }

        [Test]
        public void ChartPage_FullCoverageNeverExceedsTheBoundingBoxPage()
        {
            var bbox = PackTextureAtlasBatchService.TryPlanCrossRigidSharedAtlasPage(
                [(0, 512, 512, 512, 512), (1, 512, 512, 512, 512)]);

            var charts = PackTextureAtlasBatchService.TryPlanCrossRigidSharedAtlasChartPage(
                [(512, 512, null), (512, 512, null)],
                1.0,
                1.0,
                1.0,
                bbox.Width,
                bbox.Height);

            Assert.That(
                charts == null ||
                (long)charts.Value.Width * charts.Value.Height <=
                (long)bbox.Width * bbox.Height,
                Is.True);
        }
    }
}
