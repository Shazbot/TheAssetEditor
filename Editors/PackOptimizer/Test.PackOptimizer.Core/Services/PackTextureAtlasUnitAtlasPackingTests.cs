using System.Xml;
using Editors.PackOptimizer.Core;
using Shared.GameFormats.RigidModel.Types;

namespace Test.PackOptimizer.Core
{
    // Packing variants (charts / rotation / island pieces) of the report-only
    // unit-wide atlas estimate.
    public class PackTextureAtlasUnitAtlasPackingTests
    {
        private const string Base = "t_xml_base_colour";
        private const long Mib = 1024 * 1024;

        private static XmlDocument Material(
            string shader,
            string[] slots,
            params (string Name, string Value)[] parameters)
        {
            var document = new XmlDocument();
            var textures = string.Concat(slots.Select(slot =>
                $"<texture><slot>{slot}</slot><source>t.dds</source></texture>"));
            var parameterText = string.Concat(parameters.Select(parameter =>
                $"<param><name>{parameter.Name}</name><type>float2</type><value>{parameter.Value}</value></param>"));
            document.LoadXml(
                $"<material><shader>{shader}</shader><textures>{textures}</textures>" +
                $"<params>{parameterText}</params></material>");
            return document;
        }

        [Test]
        public void RotationBlock_CharacterShaderIsEligible_OthersAreBlockedWithAReason()
        {
            string? Block(XmlDocument document)
                => PackTextureAtlasBatchService.GetCrossRigidSharedAtlasRotationBlock(
                    document,
                    document.SelectSingleNode("/material/shader")!.InnerText);

            Assert.Multiple(() =>
            {
                Assert.That(
                    Block(Material("shaders/weighted4_character.xml.shader", [Base])),
                    Is.Null);
                Assert.That(
                    Block(Material("shaders/rigidterrain.xml.shader", [Base])),
                    Does.StartWith(PackTextureAtlasBatchService.UnitAtlasBlockDeniedShader));
                Assert.That(
                    Block(Material("shaders/weighted4_flow_overlay.xml.shader", [Base])),
                    Does.StartWith(PackTextureAtlasBatchService.UnitAtlasBlockFlow));
                Assert.That(
                    Block(Material("shaders/weighted4_character.xml.shader", [Base, "t_xml_dissolve_map"])),
                    Does.StartWith(PackTextureAtlasBatchService.UnitAtlasBlockDirection));
                Assert.That(
                    Block(Material(
                        "shaders/weighted4_character.xml.shader",
                        [Base],
                        ("dissolve_uv_scale", "1 1"))),
                    Is.EqualTo(PackTextureAtlasBatchService.UnitAtlasBlockDissolveScale));
                Assert.That(
                    Block(Material(
                        "shaders/weighted4_character.xml.shader",
                        [Base],
                        ("blood_uv_scale", "1,2"))),
                    Is.EqualTo(PackTextureAtlasBatchService.UnitAtlasBlockBlood));
                Assert.That(
                    Block(Material(
                        "shaders/weighted4_character.xml.shader",
                        [Base],
                        ("blood_uv_scale", "2,2"))),
                    Is.Null);
                Assert.That(
                    Block(Material("", [Base])),
                    Is.EqualTo(PackTextureAtlasBatchService.UnitAtlasBlockUnknownShader));
            });
        }

        [Test]
        public void RotationBlock_DistortionHazeSlotsOnlyAllowedForVerifiedShaders_OtherDirectionSlotsStayBlocked()
        {
            const string Distortion = "t_xml_distortion";
            const string Noise = "t_xml_distortion_noise";
            string? Block(XmlDocument document)
                => PackTextureAtlasBatchService.GetCrossRigidSharedAtlasRotationBlock(
                    document,
                    document.SelectSingleNode("/material/shader")!.InnerText);

            Assert.Multiple(() =>
            {
                // Verified haze pass: both slots allowed.
                Assert.That(
                    Block(Material("shaders/weighted4_character.xml.shader", [Base, Distortion, Noise])),
                    Is.Null);
                Assert.That(
                    Block(Material("shaders\\Weighted4_Character.xml.shader", [Base, Distortion, Noise])),
                    Is.Null);
                // Binds the slots but is not in the verified list: blocked as before.
                Assert.That(
                    Block(Material("shaders/weighted4_character_ethereal.xml.shader", [Base, Distortion, Noise])),
                    Does.StartWith(PackTextureAtlasBatchService.UnitAtlasBlockDirection));
                // The emissive distortion is a vector field: still blocked on a verified shader.
                Assert.That(
                    Block(Material(
                        "shaders/weighted4_character_emissive.xml.shader",
                        [Base, Distortion, "t_xml_emissive_distortion"])),
                    Does.StartWith(PackTextureAtlasBatchService.UnitAtlasBlockDirection));
                // Dissolve slots stay blocked even on a verified shader.
                Assert.That(
                    Block(Material("shaders/weighted4_character.xml.shader", [Base, Distortion, "t_xml_dissolve_map"])),
                    Does.StartWith(PackTextureAtlasBatchService.UnitAtlasBlockDirection));
                // A direction slot the shader never binds is dead data and does not block ...
                Assert.That(
                    Block(Material("shaders/weighted4_default.xml.shader", [Base, "t_xml_flow_map"])),
                    Is.Null);
                // (weighted4_default does not bind the distortion slots either, so they are dead data there too.)
                Assert.That(
                    Block(Material("shaders/weighted4_default.xml.shader", [Base, Distortion])),
                    Is.Null);
                Assert.That(
                    PackTextureAtlasBatchService.IsSharedRepackRotationBlockingSlot(
                        "shaders/not_in_the_table.xml.shader", Distortion),
                    Is.True);
                Assert.That(
                    PackTextureAtlasBatchService.IsSharedRepackRotationBlockingSlot(
                        "shaders/weighted4_character.xml.shader", "t_xml_flow_map"),
                    Is.False,
                    "an unbound t_xml_ slot is dead data");
                Assert.That(
                    PackTextureAtlasBatchService.IsSharedRepackRotationBlockingSlot(
                        "shaders/weighted4_character_emissive.xml.shader", "t_xml_emissive_distortion"),
                    Is.True);
            });
        }

        private static (PackTextureAtlasBatchService.SharedAtlasCostInput Input, string[] Materials)
            Fixture(
                int width,
                int height,
                string? rotationBlock,
                ulong[]? grid,
                int materialCount = 1)
        {
            var materials = new Dictionary<string, PackTextureAtlasBatchService.SharedAtlasMaterial>(
                StringComparer.OrdinalIgnoreCase);
            var textures = new Dictionary<string, PackTextureAtlasBatchService.SharedAtlasTexture>(
                StringComparer.OrdinalIgnoreCase);
            var names = new List<string>();
            for (var index = 0; index < materialCount; index++)
            {
                var name = $"m{index}";
                names.Add(name);
                materials[name] = new PackTextureAtlasBatchService.SharedAtlasMaterial(
                    name,
                    null,
                    [new PackTextureAtlasBatchService.SharedAtlasChannelTexture(
                        Base,
                        TextureType.BaseColour,
                        $"tex\\{name}.dds")],
                    [],
                    rotationBlock);
                textures[$"tex\\{name}.dds"] = new PackTextureAtlasBatchService.SharedAtlasTexture(
                    Mib,
                    width,
                    height,
                    0.1);
            }

            var input = new PackTextureAtlasBatchService.SharedAtlasCostInput(
                [],
                material => materials[material],
                texture => textures.GetValueOrDefault(texture),
                new Dictionary<string, List<(string Material, string Slot)>>(),
                _ => null,
                material => new[] { $"rigid\\{material}" },
                null,
                GetCoverageGrid: _ => grid);
            return (input, names.ToArray());
        }

        private static ulong[] Grid(params (int X0, int X1, int Y0, int Y1)[] rectangles)
        {
            var grid = new ulong[256 * 4];
            foreach (var (x0, x1, y0, y1) in rectangles)
            {
                for (var y = y0; y <= y1; y++)
                {
                    for (var x = x0; x <= x1; x++)
                        grid[y * 4 + (x >> 6)] |= 1UL << (x & 63);
                }
            }

            return grid;
        }

        private static PackTextureAtlasBatchService.UnitAtlasFit Fit(
            (PackTextureAtlasBatchService.SharedAtlasCostInput Input, string[] Materials) fixture,
            PackTextureAtlasBatchService.UnitAtlasPacking packing)
            => PackTextureAtlasBatchService.ChooseCrossRigidUnitAtlasFit(
                fixture.Materials,
                fixture.Input with { PackingMode = packing });

        // Two 100x100 coverage-cell blocks one cell apart diagonally: on a 2048
        // texture (one 8 px chart cell per coverage cell) their boxes touch, so
        // the chart layout merges them into one rigid chart with two empty
        // corners; as island pieces they are two plain squares. Twelve such
        // textures hold 24 squares that tile a 5x5 grid of one 4096 page, while
        // the twelve rigid diagonal pairs cannot be packed that tightly.
        private static ulong[] BlocksGrid()
            => Grid((0, 99, 0, 99), (101, 200, 101, 200));

        [Test]
        public void IslandPieces_LetAUnitFitOnePageWhereTheMergedChartDoesNot()
        {
            var fixture = Fixture(2048, 2048, null, BlocksGrid(), 12);

            var charts = Fit(fixture, PackTextureAtlasBatchService.UnitAtlasPacking.Charts);
            var islands = Fit(fixture, PackTextureAtlasBatchService.UnitAtlasPacking.Islands);

            Assert.Multiple(() =>
            {
                Assert.That(charts.Fits, Is.True);
                Assert.That(charts.MipShift, Is.GreaterThan(0));
                Assert.That(charts.NativePages, Is.GreaterThanOrEqualTo(2));
                Assert.That(islands.Fits, Is.True);
                Assert.That(islands.MipShift, Is.EqualTo(0));
                Assert.That(islands.NativePages, Is.EqualTo(1));
                Assert.That(islands.Cost!.Packed!.IslandPieces, Is.True);
                Assert.That(islands.Cost.Packed.Pieces, Is.EqualTo(24));
            });
        }

        [Test]
        public void Variants_NeverNeedMorePagesOrADeeperDownscaleThanCharts()
        {
            var fixtures = new[]
            {
                Fixture(2048, 2048, null, BlocksGrid(), 12),
                Fixture(2048, 2048, "denied", BlocksGrid(), 12),
                Fixture(2048, 2048, null, Grid((0, 120, 0, 120), (122, 255, 122, 255)), 3),
                Fixture(2048, 1024, null, null, 3),
                Fixture(1024, 1024, null, Grid((10, 200, 10, 30), (10, 30, 33, 200)), 4),
            };
            foreach (var fixture in fixtures)
            {
                var charts = Fit(fixture, PackTextureAtlasBatchService.UnitAtlasPacking.Charts);
                foreach (var packing in new[]
                         {
                             PackTextureAtlasBatchService.UnitAtlasPacking.Rotation,
                             PackTextureAtlasBatchService.UnitAtlasPacking.Islands,
                             PackTextureAtlasBatchService.UnitAtlasPacking.Both,
                         })
                {
                    var variant = Fit(fixture, packing);
                    Assert.Multiple(() =>
                    {
                        Assert.That(variant.MipShift, Is.LessThanOrEqualTo(charts.MipShift), packing.ToString());
                        Assert.That(variant.NativePages, Is.LessThanOrEqualTo(charts.NativePages), packing.ToString());
                        if (charts.Fits && variant.MipShift == charts.MipShift)
                        {
                            Assert.That(
                                (long)variant.Cost!.ChartCanvasWidth * variant.Cost.ChartCanvasHeight,
                                Is.LessThanOrEqualTo(
                                    (long)charts.Cost!.ChartCanvasWidth * charts.Cost.ChartCanvasHeight),
                                packing.ToString());
                        }
                    });
                }

                var both = Fit(fixture, PackTextureAtlasBatchService.UnitAtlasPacking.Both);
                var rotation = Fit(fixture, PackTextureAtlasBatchService.UnitAtlasPacking.Rotation);
                var islands = Fit(fixture, PackTextureAtlasBatchService.UnitAtlasPacking.Islands);
                Assert.That(both.MipShift, Is.LessThanOrEqualTo(Math.Min(rotation.MipShift, islands.MipShift)));
            }
        }

        [Test]
        public void Rotation_EligibleSquareTextureCountsPiecesAsRotatable_BlockedOnesDoNot()
        {
            var grid = Grid((0, 100, 0, 20), (0, 20, 23, 120));

            var eligible = Fit(
                Fixture(1024, 1024, null, grid),
                PackTextureAtlasBatchService.UnitAtlasPacking.Rotation).Cost!.Packed!;
            var shader = Fit(
                Fixture(1024, 1024, PackTextureAtlasBatchService.UnitAtlasBlockDeniedShader, grid),
                PackTextureAtlasBatchService.UnitAtlasPacking.Rotation).Cost!.Packed!;
            var nonSquare = Fit(
                Fixture(1024, 512, null, grid),
                PackTextureAtlasBatchService.UnitAtlasPacking.Rotation).Cost!.Packed!;

            Assert.Multiple(() =>
            {
                Assert.That(eligible.Pieces, Is.GreaterThan(0));
                Assert.That(eligible.Rotatable, Is.EqualTo(eligible.Pieces));
                Assert.That(eligible.Blocked, Is.Empty);
                Assert.That(eligible.Rotated, Is.LessThanOrEqualTo(eligible.Rotatable));
                Assert.That(shader.Rotatable, Is.EqualTo(0));
                Assert.That(shader.Rotated, Is.EqualTo(0));
                Assert.That(
                    shader.Blocked[PackTextureAtlasBatchService.UnitAtlasBlockDeniedShader],
                    Is.EqualTo(shader.Pieces));
                Assert.That(nonSquare.Rotatable, Is.EqualTo(0));
                Assert.That(
                    nonSquare.Blocked[PackTextureAtlasBatchService.UnitAtlasBlockNonSquare],
                    Is.EqualTo(nonSquare.Pieces));
            });
        }
    }
}
