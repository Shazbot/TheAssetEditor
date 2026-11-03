using System.Drawing;
using System.Drawing.Imaging;
using DrawingImageFormat = System.Drawing.Imaging.ImageFormat;
using Editors.ImportExport.Importing.Importers.PngToDds;
using Editors.ImportExport.TextureAtlas;
using MeshImportExport;
using Pfim;
using Shared.Core.Settings;
using Shared.GameFormats.RigidModel.Types;

namespace Test.ImportExport.TextureAtlas
{
    public class TextureAtlasBuilderTests
    {
        [Test]
        public void CreatePlan_CropsToUsedUvBoundsAndKeepsPositiveAxes()
        {
            var sources = new[]
            {
                new TextureAtlasLayoutSource(0, 1024, 1024, 0.25f, 0.25f, 0.5f, 0.5f),
                new TextureAtlasLayoutSource(1, 1024, 1024, 0.5f, 0.0f, 0.75f, 0.25f)
            };

            var plan = TextureAtlasBuilder.CreatePlan(sources);
            var first = plan.Placements.Single(x => x.Id == 0);

            Assert.That(first.CropWidth, Is.EqualTo(256));
            Assert.That(first.CropHeight, Is.EqualTo(256));

            var min = first.TransformUv(0.25f, 0.25f, plan.Width, plan.Height);
            var maxU = first.TransformUv(0.5f, 0.25f, plan.Width, plan.Height);
            var maxV = first.TransformUv(0.25f, 0.5f, plan.Width, plan.Height);

            Assert.That(maxU.U, Is.GreaterThan(min.U));
            Assert.That(maxU.V, Is.EqualTo(min.V).Within(0.000001f));
            Assert.That(maxV.U, Is.EqualTo(min.U).Within(0.000001f));
            Assert.That(maxV.V, Is.GreaterThan(min.V));
        }

        [Test]
        public void CreatePlan_AddsPaddingAroundEveryCrop()
        {
            var source = new TextureAtlasLayoutSource(7, 512, 512, 0.0f, 0.0f, 0.5f, 0.5f);

            var plan = TextureAtlasBuilder.CreatePlan([source], padding: 8);
            var placement = plan.Placements.Single();

            Assert.That(placement.DestinationX, Is.GreaterThanOrEqualTo(8));
            Assert.That(placement.DestinationY, Is.GreaterThanOrEqualTo(8));
            Assert.That(placement.Padding, Is.EqualTo(8));
        }

        [Test]
        public void CreatePlan_UsesSmallestFittingRectangularPowerOfTwoAtlas()
        {
            var plan = TextureAtlasBuilder.CreatePlan(
                [
                    new TextureAtlasLayoutSource(0, 8, 8, 0, 0, 1, 1),
                    new TextureAtlasLayoutSource(1, 8, 8, 0, 0, 1, 1)
                ],
                padding: 0);

            Assert.That((long)plan.Width * plan.Height, Is.EqualTo(128));
            Assert.That(plan.Width, Is.Not.EqualTo(plan.Height));
            Assert.That(plan.Width, Is.AnyOf(8, 16));
            Assert.That(plan.Height, Is.AnyOf(8, 16));
        }

        [Test]
        public void CreatePlan_FitsSmallerPageThanShelfPackerWhenMaxRectsCan()
        {
            var sizes = new (int Width, int Height)[] { (40, 40), (24, 24), (24, 24), (40, 24) };
            var sources = sizes
                .Select((size, id) => new TextureAtlasLayoutSource(id, size.Width, size.Height, 0, 0, 1, 1))
                .ToArray();

            // The legacy shelf packer (height desc, width desc) cannot fit these into 64x64.
            var shelfOrder = sizes.OrderByDescending(x => x.Height).ThenByDescending(x => x.Width).ToArray();
            Assert.That(TextureAtlasRectPacker.TryShelfPack(shelfOrder, 64, 64, out _), Is.False);

            var plan = TextureAtlasBuilder.CreatePlan(sources, padding: 0);

            Assert.That((plan.Width, plan.Height), Is.EqualTo((64, 64)));
            AssertValidPlan(plan, sources, 0);
        }

        [Test]
        public void CreatePlan_RealBenchPageFitsHalfSizeAtlas()
        {
            // Padded rects from a real 2048x4096 shelf-packed bench page (atlas_005, padding 8).
            var crops = new (int Width, int Height)[]
            {
                (144, 83), (1011, 1019), (1001, 953), (1001, 957), (705, 607), (440, 223), (337, 423)
            };
            var sources = crops
                .Select((size, id) => new TextureAtlasLayoutSource(id, size.Width, size.Height, 0, 0, 1, 1))
                .ToArray();

            var plan = TextureAtlasBuilder.CreatePlan(sources, padding: 8);

            Assert.That((plan.Width, plan.Height), Is.EqualTo((2048, 2048)));
            AssertValidPlan(plan, sources, 8);
        }

        [Test]
        public void CreatePlan_RandomInputs_NoOverlapNeverWorseThanShelfAndDeterministic()
        {
            var random = new Random(12345);
            for (var iteration = 0; iteration < 80; iteration++)
            {
                var padding = iteration % 2 == 0 ? 8 : 0;
                var count = random.Next(1, 45);
                var sources = new TextureAtlasLayoutSource[count];
                for (var i = 0; i < count; i++)
                {
                    var width = random.Next(4, 300);
                    var height = random.Next(4, 300);
                    sources[i] = new TextureAtlasLayoutSource(i * 3 + 1, width, height, 0, 0, 1, 1);
                }

                var plan = TextureAtlasBuilder.CreatePlan(sources, padding);
                var again = TextureAtlasBuilder.CreatePlan(sources, padding);

                AssertValidPlan(plan, sources, padding);
                Assert.That((again.Width, again.Height), Is.EqualTo((plan.Width, plan.Height)));
                Assert.That(again.Placements, Is.EqualTo(plan.Placements));

                var padded = sources
                    .Select(x => (Width: x.SourceWidth + padding * 2, Height: x.SourceHeight + padding * 2))
                    .OrderByDescending(x => x.Height)
                    .ThenByDescending(x => x.Width)
                    .ToArray();
                long shelfArea = long.MaxValue;
                for (var w = 1; w <= 8192; w *= 2)
                {
                    for (var h = 1; h <= 8192; h *= 2)
                    {
                        if ((long)w * h < shelfArea && TextureAtlasRectPacker.TryShelfPack(padded, w, h, out _))
                            shelfArea = (long)w * h;
                    }
                }

                Assert.That((long)plan.Width * plan.Height, Is.LessThanOrEqualTo(shelfArea), $"iteration {iteration}");
            }
        }

        private static void AssertValidPlan(
            TextureAtlasPlan plan,
            IReadOnlyList<TextureAtlasLayoutSource> sources,
            int padding)
        {
            Assert.That(plan.Placements.Count, Is.EqualTo(sources.Count));
            Assert.That(plan.Placements.Select(x => x.Id), Is.EquivalentTo(sources.Select(x => x.Id)));

            var rects = plan.Placements
                .Select(p => (Left: p.DestinationX - padding, Top: p.DestinationY - padding,
                    Right: p.DestinationX - padding + p.CropWidth + padding * 2,
                    Bottom: p.DestinationY - padding + p.CropHeight + padding * 2))
                .ToArray();
            foreach (var r in rects)
            {
                Assert.That(r.Left, Is.GreaterThanOrEqualTo(0));
                Assert.That(r.Top, Is.GreaterThanOrEqualTo(0));
                Assert.That(r.Right, Is.LessThanOrEqualTo(plan.Width));
                Assert.That(r.Bottom, Is.LessThanOrEqualTo(plan.Height));
            }

            for (var i = 0; i < rects.Length; i++)
            {
                for (var j = i + 1; j < rects.Length; j++)
                {
                    var disjoint = rects[i].Right <= rects[j].Left || rects[j].Right <= rects[i].Left ||
                        rects[i].Bottom <= rects[j].Top || rects[j].Bottom <= rects[i].Top;
                    Assert.That(disjoint, Is.True, $"placements {i} and {j} overlap");
                }
            }
        }

        [Test]
        public void CreatePlan_PrefersRectangularAtlasOverNextSquareSize()
        {
            var plan = TextureAtlasBuilder.CreatePlan(
                [
                    new TextureAtlasLayoutSource(0, 16, 8, 0, 0, 1, 1),
                    new TextureAtlasLayoutSource(1, 16, 8, 0, 0, 1, 1),
                    new TextureAtlasLayoutSource(2, 16, 8, 0, 0, 1, 1)
                ],
                padding: 0);

            Assert.That((long)plan.Width * plan.Height, Is.EqualTo(512));
            Assert.That(plan.Width, Is.Not.EqualTo(plan.Height));
            Assert.That(Math.Max(plan.Width, plan.Height), Is.EqualTo(32));
            Assert.That(Math.Min(plan.Width, plan.Height), Is.EqualTo(16));
        }

        [Test]
        public void BuildPng_CanForceSelectedSourceAlphaOpaque()
        {
            using var bitmap = new Bitmap(4, 4, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.Clear(Color.FromArgb(0, 120, 80, 40));

            using var pngStream = new MemoryStream();
            bitmap.Save(pngStream, DrawingImageFormat.Png);

            var ddsPack = PngToDdsImporter.ImportRaw(
                pngStream.ToArray(),
                TextureType.BaseColour,
                GameTypeEnum.Warhammer3,
                "source.dds");

            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(0, 4, 4, 0, 0, 1, 1)],
                padding: 0);

            var atlasPng = TextureAtlasBuilder.BuildPng(
                plan,
                new Dictionary<int, byte[]> { [0] = ddsPack.DataSource.ReadData() },
                new HashSet<int> { 0 });

            using var atlasStream = new MemoryStream(atlasPng);
            using var atlasBitmap = new Bitmap(atlasStream);

            Assert.That(atlasBitmap.GetPixel(0, 0).A, Is.EqualTo(255));
            Assert.That(atlasBitmap.GetPixel(3, 3).A, Is.EqualTo(255));
        }

        [Test]
        public void BuildMipPixels_CanClearOnlyBlueChannelForSelectedSource()
        {
            using var bitmap = new Bitmap(4, 4, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.Clear(Color.FromArgb(173, 41, 87, 219));

            using var pngStream = new MemoryStream();
            bitmap.Save(pngStream, DrawingImageFormat.Png);
            var dds = PngToDdsImporter.ImportRaw(
                pngStream.ToArray(),
                TextureType.Mask,
                GameTypeEnum.Warhammer3,
                "mask.dds");
            var sourceBytes = dds.DataSource.ReadData();
            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(0, 4, 4, 0, 0, 1, 1)],
                padding: 0);

            var atlasPixels = TextureAtlasBuilder.BuildMipPixels(
                plan,
                new Dictionary<int, byte[]> { [0] = sourceBytes },
                clearBlueSourceIds: new HashSet<int> { 0 });

            using var sourceStream = new MemoryStream(sourceBytes);
            using var sourceImage = Pfimage.FromStream(sourceStream);
            var expected = ReadPfimPixel(
                sourceImage,
                0,
                sourceImage.Stride,
                2,
                2);
            var destinationOffset = (2 * plan.Width + 2) * 4;
            var firstMip = atlasPixels[0];

            Assert.Multiple(() =>
            {
                Assert.That(firstMip[destinationOffset], Is.EqualTo(0));
                Assert.That(firstMip[destinationOffset + 1], Is.EqualTo(expected.G));
                Assert.That(firstMip[destinationOffset + 2], Is.EqualTo(expected.R));
                Assert.That(firstMip[destinationOffset + 3], Is.EqualTo(expected.A));
            });
        }

        [Test]
        public void CalculateDisconnectedUvIslandNormalization_ShiftsSeparatedWrappedIslandByWholeTile()
        {
            var uvs = new (float U, float V)[]
            {
                (-0.83f, 0.1f), (-0.20f, 0.1f), (-0.50f, 0.8f),
                (0.20f, 0.1f), (0.99f, 0.1f), (0.60f, 0.8f)
            };
            ushort[] indices = [0, 1, 2, 3, 4, 5];

            var result = TextureAtlasBuilder.CalculateDisconnectedUvIslandNormalization(uvs, indices);

            Assert.That(result.ComponentCount, Is.EqualTo(2));
            Assert.That(result.NormalizedMaxU - result.NormalizedMinU,
                Is.LessThan(result.OriginalMaxU - result.OriginalMinU));
            Assert.That(result.TileOffsetUByVertex.Take(3).Distinct().Single(), Is.EqualTo(1));
            Assert.That(result.TileOffsetUByVertex.Skip(3).Distinct().Single(), Is.EqualTo(0));
        }

        [Test]
        public void CalculateDisconnectedUvIslandNormalization_DoesNotSplitConnectedWrappedTriangles()
        {
            var uvs = new (float U, float V)[]
            {
                (-0.8f, 0.1f), (0.2f, 0.1f), (0.9f, 0.8f), (1.1f, 0.8f)
            };
            ushort[] indices = [0, 1, 2, 1, 3, 2];

            var result = TextureAtlasBuilder.CalculateDisconnectedUvIslandNormalization(uvs, indices);

            Assert.That(result.ComponentCount, Is.EqualTo(1));
            Assert.That(result.TileOffsetUByVertex, Is.All.EqualTo(0));
            Assert.That(result.TileOffsetVByVertex, Is.All.EqualTo(0));
            Assert.That(result.NormalizedMinU, Is.EqualTo(result.OriginalMinU));
            Assert.That(result.NormalizedMaxU, Is.EqualTo(result.OriginalMaxU));
        }

        [Test]
        public void CalculateDisconnectedUvIslandNormalization_PreservesWrappedSamplingModuloOne()
        {
            var uvs = new (float U, float V)[]
            {
                (-1.4f, -0.7f), (-1.1f, -0.3f), (-1.2f, -0.5f),
                (0.1f, 0.2f), (0.4f, 0.7f), (0.2f, 0.5f)
            };
            ushort[] indices = [0, 1, 2, 3, 4, 5];

            var result = TextureAtlasBuilder.CalculateDisconnectedUvIslandNormalization(uvs, indices);

            for (var vertex = 0; vertex < uvs.Length; vertex++)
            {
                var shiftedU = uvs[vertex].U + result.TileOffsetUByVertex[vertex];
                var shiftedV = uvs[vertex].V + result.TileOffsetVByVertex[vertex];
                Assert.That(shiftedU - MathF.Floor(shiftedU),
                    Is.EqualTo(uvs[vertex].U - MathF.Floor(uvs[vertex].U)).Within(0.000001f));
                Assert.That(shiftedV - MathF.Floor(shiftedV),
                    Is.EqualTo(uvs[vertex].V - MathF.Floor(uvs[vertex].V)).Within(0.000001f));
            }
        }

        [Test]
        public void RecalculateDisconnectedUvIslandNormalization_UsesRequestedSharedCut()
        {
            var firstUvs = new (float U, float V)[]
            {
                (-0.83f, 0.1f), (-0.20f, 0.1f), (-0.50f, 0.8f),
                (0.20f, 0.1f), (0.99f, 0.1f), (0.60f, 0.8f)
            };
            var secondUvs = new (float U, float V)[]
            {
                (-0.45f, 0.1f), (0.05f, 0.1f), (-0.20f, 0.8f),
                (0.38f, 0.1f), (0.98f, 0.1f), (0.70f, 0.8f)
            };
            ushort[] indices = [0, 1, 2, 3, 4, 5];

            var first = TextureAtlasBuilder.CalculateDisconnectedUvIslandNormalization(
                firstUvs,
                indices);
            var second = TextureAtlasBuilder.CalculateDisconnectedUvIslandNormalization(
                secondUvs,
                indices);
            var sharedCut = first.CutU;

            var firstShared = TextureAtlasBuilder.RecalculateDisconnectedUvIslandNormalization(
                first,
                sharedCut,
                first.CutV);
            var secondShared = TextureAtlasBuilder.RecalculateDisconnectedUvIslandNormalization(
                second,
                sharedCut,
                second.CutV);

            Assert.That(firstShared.CutU, Is.EqualTo(sharedCut));
            Assert.That(secondShared.CutU, Is.EqualTo(sharedCut));

            var firstBounds = TextureAtlasBuilder.CalculateDisconnectedUvIslandAxisBoundsForCut(
                first,
                sharedCut,
                useU: true);
            var secondBounds = TextureAtlasBuilder.CalculateDisconnectedUvIslandAxisBoundsForCut(
                second,
                sharedCut,
                useU: true);

            Assert.That(firstShared.NormalizedMinU, Is.EqualTo(firstBounds.Min));
            Assert.That(secondShared.NormalizedMaxU, Is.EqualTo(secondBounds.Max));
        }

        [Test]
        public void CreatePlan_PreservesVirtualCropForWrappedUvs()
        {
            var source = new TextureAtlasLayoutSource(3, 8, 4, -0.25f, -0.5f, 1.25f, 0.5f);

            var plan = TextureAtlasBuilder.CreatePlan([source], padding: 0);
            var placement = plan.Placements.Single();

            Assert.That(placement.CropX, Is.EqualTo(-2));
            Assert.That(placement.CropY, Is.EqualTo(-2));
            Assert.That(placement.CropWidth, Is.EqualTo(12));
            Assert.That(placement.CropHeight, Is.EqualTo(4));

            var min = placement.TransformUv(-0.25f, -0.5f, plan.Width, plan.Height);
            var max = placement.TransformUv(1.25f, 0.5f, plan.Width, plan.Height);

            Assert.That(min.U, Is.EqualTo((float)placement.DestinationX / plan.Width).Within(0.000001f));
            Assert.That(min.V, Is.EqualTo((float)placement.DestinationY / plan.Height).Within(0.000001f));
            Assert.That(max.U, Is.EqualTo((float)(placement.DestinationX + placement.CropWidth) / plan.Width).Within(0.000001f));
            Assert.That(max.V, Is.EqualTo((float)(placement.DestinationY + placement.CropHeight) / plan.Height).Within(0.000001f));
        }

        [Test]
        public void BuildPng_RepeatsSourcePixelsForWrappedUvs()
        {
            // Use two separate 4x4 BC1 blocks so compression preserves a clear difference
            // between the two halves of the source texture.
            using var bitmap = new Bitmap(8, 4, PixelFormat.Format32bppArgb);
            for (var y = 0; y < bitmap.Height; y++)
            {
                for (var x = 0; x < bitmap.Width; x++)
                    bitmap.SetPixel(x, y, x < 4 ? Color.Black : Color.White);
            }

            using var pngStream = new MemoryStream();
            bitmap.Save(pngStream, DrawingImageFormat.Png);

            var ddsPack = PngToDdsImporter.ImportRaw(
                pngStream.ToArray(),
                TextureType.BaseColour,
                GameTypeEnum.Warhammer3,
                "wrapped-source.dds");

            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(0, 8, 4, -0.5f, 0, 1.5f, 1)],
                padding: 0);

            var atlasPng = TextureAtlasBuilder.BuildPng(
                plan,
                new Dictionary<int, byte[]> { [0] = ddsPack.DataSource.ReadData() });

            using var atlasStream = new MemoryStream(atlasPng);
            using var atlasBitmap = new Bitmap(atlasStream);
            var placement = plan.Placements.Single();
            var sampleY = placement.DestinationY;

            Assert.That(atlasBitmap.GetPixel(placement.DestinationX, sampleY), Is.EqualTo(atlasBitmap.GetPixel(placement.DestinationX + 8, sampleY)));
            Assert.That(atlasBitmap.GetPixel(placement.DestinationX + 4, sampleY), Is.EqualTo(atlasBitmap.GetPixel(placement.DestinationX + 12, sampleY)));
            Assert.That(atlasBitmap.GetPixel(placement.DestinationX, sampleY), Is.Not.EqualTo(atlasBitmap.GetPixel(placement.DestinationX + 4, sampleY)));
        }

        [Test]
        public void BuildPng_PreservesBaseColourChannelOrder()
        {
            using var bitmap = new Bitmap(4, 4, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.Clear(Color.FromArgb(255, 240, 40, 10));

            using var pngStream = new MemoryStream();
            bitmap.Save(pngStream, DrawingImageFormat.Png);

            var ddsPack = PngToDdsImporter.ImportRaw(
                pngStream.ToArray(),
                TextureType.BaseColour,
                GameTypeEnum.Warhammer3,
                "channel-order-source.dds");

            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(0, 4, 4, 0, 0, 1, 1)],
                padding: 0);

            var atlasPng = TextureAtlasBuilder.BuildPng(
                plan,
                new Dictionary<int, byte[]> { [0] = ddsPack.DataSource.ReadData() });

            using var atlasStream = new MemoryStream(atlasPng);
            using var atlasBitmap = new Bitmap(atlasStream);
            var placement = plan.Placements.Single();
            var pixel = atlasBitmap.GetPixel(placement.DestinationX, placement.DestinationY);

            Assert.That(pixel.R, Is.GreaterThan(pixel.B));
            Assert.That(pixel.R, Is.GreaterThan(pixel.G));
        }

        [Test]
        public void BaseColourAtlasRoundTrip_PreservesDecodedMidtoneBrightness()
        {
            using var bitmap = new Bitmap(16, 16, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.Clear(Color.FromArgb(255, 128, 96, 64));

            using var pngStream = new MemoryStream();
            bitmap.Save(pngStream, DrawingImageFormat.Png);

            var sourceDds = PngToDdsImporter.ImportRaw(
                pngStream.ToArray(),
                TextureType.BaseColour,
                GameTypeEnum.Warhammer3,
                "midtone-source.dds");

            var sourceBytes = sourceDds.DataSource.ReadData();
            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(0, 16, 16, 0, 0, 1, 1)],
                padding: 0);

            var atlasPng = TextureAtlasBuilder.BuildPng(
                plan,
                new Dictionary<int, byte[]> { [0] = sourceBytes });

            var atlasDds = PngToDdsImporter.ImportRaw(
                atlasPng,
                TextureType.BaseColour,
                GameTypeEnum.Warhammer3,
                "midtone-atlas.dds");

            using var sourcePngStream = new MemoryStream(TextureHelper.ConvertDdsToPng(sourceBytes));
            using var sourceBitmap = new Bitmap(sourcePngStream);
            using var atlasPngStream = new MemoryStream(TextureHelper.ConvertDdsToPng(atlasDds.DataSource.ReadData()));
            using var atlasBitmap = new Bitmap(atlasPngStream);

            var sourcePixel = sourceBitmap.GetPixel(8, 8);
            var atlasPixel = atlasBitmap.GetPixel(8, 8);

            Assert.That(atlasPixel.R, Is.EqualTo(sourcePixel.R).Within(8));
            Assert.That(atlasPixel.G, Is.EqualTo(sourcePixel.G).Within(8));
            Assert.That(atlasPixel.B, Is.EqualTo(sourcePixel.B).Within(8));
        }

        [Test]
        public void MaterialMapAtlasRoundTrip_PreservesDecodedChannelValues()
        {
            using var bitmap = new Bitmap(16, 16, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.Clear(Color.FromArgb(255, 64, 192, 32));

            using var pngStream = new MemoryStream();
            bitmap.Save(pngStream, DrawingImageFormat.Png);

            var sourceDds = PngToDdsImporter.ImportRaw(
                pngStream.ToArray(),
                TextureType.MaterialMap,
                GameTypeEnum.Warhammer3,
                "material-roundtrip-source.dds");

            var sourceBytes = sourceDds.DataSource.ReadData();
            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(0, 16, 16, 0, 0, 1, 1)],
                padding: 0);

            var atlasPng = TextureAtlasBuilder.BuildPng(
                plan,
                new Dictionary<int, byte[]> { [0] = sourceBytes });

            var atlasDds = PngToDdsImporter.ImportRaw(
                atlasPng,
                TextureType.MaterialMap,
                GameTypeEnum.Warhammer3,
                "material-roundtrip-atlas.dds");

            using var sourcePngStream = new MemoryStream(TextureHelper.ConvertDdsToPng(sourceBytes));
            using var sourceBitmap = new Bitmap(sourcePngStream);
            using var atlasPngStream = new MemoryStream(TextureHelper.ConvertDdsToPng(atlasDds.DataSource.ReadData()));
            using var atlasBitmap = new Bitmap(atlasPngStream);

            var sourcePixel = sourceBitmap.GetPixel(8, 8);
            var atlasPixel = atlasBitmap.GetPixel(8, 8);

            Assert.That(atlasPixel.R, Is.EqualTo(sourcePixel.R).Within(8));
            Assert.That(atlasPixel.G, Is.EqualTo(sourcePixel.G).Within(8));
            Assert.That(atlasPixel.B, Is.EqualTo(sourcePixel.B).Within(8));
        }

        [Test]
        public void ExplicitAtlasMipChain_PreservesAuthoredSourceMipColours()
        {
            var sourceMipPngs = new[]
            {
                CreateSolidPng(16, Color.White),
                CreateSolidPng(8, Color.Red),
                CreateSolidPng(4, Color.Lime),
                CreateSolidPng(2, Color.Blue),
                CreateSolidPng(1, Color.Gray)
            };

            var sourceDds = PngToDdsImporter.ImportRawMipChain(
                sourceMipPngs,
                TextureType.BaseColour,
                GameTypeEnum.Warhammer3,
                "authored-mips-source.dds");

            var sourceBytes = sourceDds.DataSource.ReadData();
            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(0, 16, 16, 0, 0, 1, 1)],
                padding: 8);

            var atlasMipPixels = TextureAtlasBuilder.BuildMipPixels(
                plan,
                new Dictionary<int, byte[]> { [0] = sourceBytes });
            var atlasDds = PngToDdsImporter.ImportRawBgraMipChain(
                atlasMipPixels,
                plan.Width,
                plan.Height,
                TextureType.BaseColour,
                GameTypeEnum.Warhammer3,
                "authored-mips-atlas.dds");

            using var sourceStream = new MemoryStream(sourceBytes);
            using var sourceImage = Pfimage.FromStream(sourceStream);
            using var atlasStream = new MemoryStream(atlasDds.DataSource.ReadData());
            using var atlasImage = Pfimage.FromStream(atlasStream);

            // Mip level 2 was authored as green. Compare the packed atlas sample to the
            // decoded source mip itself so BC1 quantization is accounted for.
            var sourceMip = sourceImage.MipMaps[1];
            var sourcePixel = ReadPfimPixel(
                sourceImage,
                sourceMip.DataOffset,
                sourceMip.Stride,
                sourceMip.Width / 2,
                sourceMip.Height / 2);

            var atlasMip = atlasImage.MipMaps[1];
            var placement = plan.Placements.Single();
            var atlasX = (int)Math.Floor(
                (placement.DestinationX + placement.CropWidth / 2.0) *
                atlasMip.Width / plan.Width);
            var atlasY = (int)Math.Floor(
                (placement.DestinationY + placement.CropHeight / 2.0) *
                atlasMip.Height / plan.Height);
            var atlasPixel = ReadPfimPixel(
                atlasImage,
                atlasMip.DataOffset,
                atlasMip.Stride,
                atlasX,
                atlasY);

            Assert.That(atlasPixel.R, Is.EqualTo(sourcePixel.R).Within(8));
            Assert.That(atlasPixel.G, Is.EqualTo(sourcePixel.G).Within(8));
            Assert.That(atlasPixel.B, Is.EqualTo(sourcePixel.B).Within(8));
            Assert.That(atlasPixel.G, Is.GreaterThan(atlasPixel.R));
            Assert.That(atlasPixel.G, Is.GreaterThan(atlasPixel.B));
        }

        [Test]
        public void BuildMipPixels_DecodesSharedDdsBytesOnlyOnce()
        {
            using var bitmap = new Bitmap(4, 4, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.Clear(Color.CornflowerBlue);

            using var pngStream = new MemoryStream();
            bitmap.Save(pngStream, DrawingImageFormat.Png);

            var ddsPack = PngToDdsImporter.ImportRaw(
                pngStream.ToArray(),
                TextureType.BaseColour,
                GameTypeEnum.Warhammer3,
                "shared-source.dds");
            var sharedBytes = ddsPack.DataSource.ReadData();

            var plan = TextureAtlasBuilder.CreatePlan(
                [
                    new TextureAtlasLayoutSource(0, 4, 4, 0, 0, 1, 1),
                    new TextureAtlasLayoutSource(1, 4, 4, 0, 0, 1, 1)
                ],
                padding: 0);
            var statistics = new TextureAtlasBuildStatistics();

            _ = TextureAtlasBuilder.BuildMipPixels(
                plan,
                new Dictionary<int, byte[]>
                {
                    [0] = sharedBytes,
                    [1] = sharedBytes
                },
                statistics: statistics);

            Assert.That(statistics.DecodedSourceCount, Is.EqualTo(2));
            Assert.That(statistics.UniqueDecodedDdsCount, Is.EqualTo(1));
        }

        [Test]
        public void BuildPng_CanOmitMissingSecondaryAtlasSources()
        {
            using var bitmap = new Bitmap(4, 4, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.Clear(Color.White);

            using var pngStream = new MemoryStream();
            bitmap.Save(pngStream, DrawingImageFormat.Png);

            var ddsPack = PngToDdsImporter.ImportRaw(
                pngStream.ToArray(),
                TextureType.MaterialMap,
                GameTypeEnum.Warhammer3,
                "material-source.dds");

            var plan = TextureAtlasBuilder.CreatePlan(
                [
                    new TextureAtlasLayoutSource(0, 4, 4, 0, 0, 1, 1),
                    new TextureAtlasLayoutSource(1, 4, 4, 0, 0, 1, 1)
                ],
                padding: 0);

            var atlasPng = TextureAtlasBuilder.BuildPng(
                plan,
                new Dictionary<int, byte[]> { [0] = ddsPack.DataSource.ReadData() },
                forceOpaqueAlphaSourceIds: null,
                omittedSourceIds: new HashSet<int> { 1 });

            using var atlasStream = new MemoryStream(atlasPng);
            using var atlasBitmap = new Bitmap(atlasStream);
            var present = plan.Placements.Single(x => x.Id == 0);
            var omitted = plan.Placements.Single(x => x.Id == 1);

            Assert.That(atlasBitmap.GetPixel(present.DestinationX, present.DestinationY).A, Is.GreaterThan(0));
            Assert.That(atlasBitmap.GetPixel(omitted.DestinationX, omitted.DestinationY).A, Is.EqualTo(0));
        }

        [Test]
        public void BuildMipPngs_CanPaintConstantSourceAtVirtualDimensions()
        {
            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(7, 32, 16, 0, 0, 1, 1)],
                padding: 2);

            var constant = new TextureAtlasConstantColor(
                B: 30,
                G: 20,
                R: 10,
                A: 255);

            var mipPngs = TextureAtlasBuilder.BuildMipPngs(
                plan,
                new Dictionary<int, byte[]>(),
                constantSources: new Dictionary<int, TextureAtlasConstantColor>
                {
                    [7] = constant
                });

            using var stream = new MemoryStream(mipPngs[0]);
            using var bitmap = new Bitmap(stream);
            var placement = plan.Placements.Single();
            var pixel = bitmap.GetPixel(
                placement.DestinationX + placement.CropWidth / 2,
                placement.DestinationY + placement.CropHeight / 2);

            Assert.That(pixel.R, Is.EqualTo(10));
            Assert.That(pixel.G, Is.EqualTo(20));
            Assert.That(pixel.B, Is.EqualTo(30));
            Assert.That(pixel.A, Is.EqualTo(255));
        }

        [Test]
        public void CalculateOutputDimensions_SizesChannelAgainstPrimaryPlan()
        {
            var plan = TextureAtlasBuilder.CreatePlan(
                [
                    new TextureAtlasLayoutSource(0, 8, 8, 0, 0, 1, 1),
                    new TextureAtlasLayoutSource(1, 8, 8, 0, 0, 1, 1)
                ],
                padding: 0);

            var baseColour = TextureAtlasBuilder.CalculateOutputDimensions(
                plan,
                new Dictionary<int, (int Width, int Height)>
                {
                    [0] = (8, 8),
                    [1] = (8, 8)
                });
            var highResolutionMask = TextureAtlasBuilder.CalculateOutputDimensions(
                plan,
                new Dictionary<int, (int Width, int Height)>
                {
                    [0] = (32, 32),
                    [1] = (8, 8)
                });
            var lowResolutionNormal = TextureAtlasBuilder.CalculateOutputDimensions(
                plan,
                new Dictionary<int, (int Width, int Height)>
                {
                    [0] = (4, 4),
                    [1] = (4, 4)
                });

            Assert.That(baseColour, Is.EqualTo((plan.Width, plan.Height)));
            Assert.That(
                highResolutionMask,
                Is.EqualTo((plan.Width * 4, plan.Height * 4)));
            Assert.That(
                lowResolutionNormal,
                Is.EqualTo((plan.Width / 2, plan.Height / 2)));
        }

        [Test]
        public void BuildMipPngs_CanEmitSmallerPhysicalChannelAtlas()
        {
            var sourceDds = PngToDdsImporter.ImportRaw(
                CreateSolidPng(4, Color.Orange),
                TextureType.Normal,
                GameTypeEnum.Warhammer3,
                "smaller-physical-channel.dds");
            var sourceBytes = sourceDds.DataSource.ReadData();

            // The UV plan is expressed at the 8x8 primary-texture density, while this
            // channel is natively 4x4 and should therefore emit a 4x4 physical atlas.
            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(0, 8, 8, 0, 0, 1, 1)],
                padding: 0);
            var outputDimensions = TextureAtlasBuilder.CalculateOutputDimensions(
                plan,
                new Dictionary<int, (int Width, int Height)> { [0] = (4, 4) });

            var mipPngs = TextureAtlasBuilder.BuildMipPngs(
                plan,
                new Dictionary<int, byte[]> { [0] = sourceBytes },
                outputWidth: outputDimensions.Width,
                outputHeight: outputDimensions.Height);

            using var atlasStream = new MemoryStream(mipPngs[0]);
            using var atlasBitmap = new Bitmap(atlasStream);

            Assert.That(atlasBitmap.Width, Is.EqualTo(4));
            Assert.That(atlasBitmap.Height, Is.EqualTo(4));
        }

        [Test]
        public void CalculateOutputDimensions_RejectsChannelAboveAtlasLimit()
        {
            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(0, 4096, 4096, 0, 0, 1, 1)],
                padding: 0);

            Assert.That(
                () => TextureAtlasBuilder.CalculateOutputDimensions(
                    plan,
                    new Dictionary<int, (int Width, int Height)>
                    {
                        [0] = (16384, 16384)
                    }),
                Throws.TypeOf<InvalidOperationException>());
        }

        [Test]
        public void BuildPng_ResamplesMixedResolutionChannelIntoSharedLayout()
        {
            using var sourceBitmap = new Bitmap(4, 4, PixelFormat.Format32bppArgb);
            for (var y = 0; y < sourceBitmap.Height; y++)
            {
                for (var x = 0; x < sourceBitmap.Width; x++)
                {
                    sourceBitmap.SetPixel(
                        x,
                        y,
                        Color.FromArgb(255, 20 + x * 40, 30 + y * 40, 10 + (x + y) * 20));
                }
            }

            using var pngStream = new MemoryStream();
            sourceBitmap.Save(pngStream, DrawingImageFormat.Png);
            var sourceDds = PngToDdsImporter.ImportRaw(
                pngStream.ToArray(),
                TextureType.MaterialMap,
                GameTypeEnum.Warhammer3,
                "mixed-resolution-source.dds");
            var sourceBytes = sourceDds.DataSource.ReadData();

            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(0, 8, 8, 0, 0, 1, 1)],
                padding: 0);
            var atlasPng = TextureAtlasBuilder.BuildPng(
                plan,
                new Dictionary<int, byte[]> { [0] = sourceBytes });

            using var sourceStream = new MemoryStream(sourceBytes);
            using var sourceImage = Pfimage.FromStream(sourceStream);
            using var atlasStream = new MemoryStream(atlasPng);
            using var atlasBitmap = new Bitmap(atlasStream);
            var placement = plan.Placements.Single();

            for (var y = 0; y < sourceImage.Height; y++)
            {
                for (var x = 0; x < sourceImage.Width; x++)
                {
                    var expected = ReadPfimPixel(sourceImage, 0, sourceImage.Stride, x, y);
                    var actual = atlasBitmap.GetPixel(
                        placement.DestinationX + x * 2,
                        placement.DestinationY + y * 2);
                    Assert.That(actual.ToArgb(), Is.EqualTo(expected.ToArgb()));
                }
            }
        }

        [Test]
        public void BuildMipPngs_DelaysSourceMipsForUpscaledMixedResolutionChannel()
        {
            var sourceDds = PngToDdsImporter.ImportRawMipChain(
                [
                    CreateSolidPng(4, Color.Red),
                    CreateSolidPng(2, Color.Blue),
                    CreateSolidPng(1, Color.Lime)
                ],
                TextureType.MaterialMap,
                GameTypeEnum.Warhammer3,
                "mixed-resolution-mips-source.dds");
            var sourceBytes = sourceDds.DataSource.ReadData();

            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(0, 8, 8, 0, 0, 1, 1)],
                padding: 0);
            var mipPngs = TextureAtlasBuilder.BuildMipPngs(
                plan,
                new Dictionary<int, byte[]> { [0] = sourceBytes });

            using var sourceStream = new MemoryStream(sourceBytes);
            using var sourceImage = Pfimage.FromStream(sourceStream);
            using var atlasMipStream = new MemoryStream(mipPngs[1]);
            using var atlasMip = new Bitmap(atlasMipStream);

            // The atlas rectangle is twice the source resolution. At atlas mip 1 the
            // rectangle has only just reached the source's native 4x4 density, so it
            // must still sample the authored base level (red), not the 2x2 blue mip.
            var expected = ReadPfimPixel(
                sourceImage,
                0,
                sourceImage.Stride,
                sourceImage.Width / 2,
                sourceImage.Height / 2);
            var actual = atlasMip.GetPixel(atlasMip.Width / 2, atlasMip.Height / 2);

            Assert.That(actual.R, Is.EqualTo(expected.R).Within(8));
            Assert.That(actual.G, Is.EqualTo(expected.G).Within(8));
            Assert.That(actual.B, Is.EqualTo(expected.B).Within(8));
            Assert.That(actual.R, Is.GreaterThan(actual.B));
        }

        [Test]
        public void CalculateOutputDimensions_AppliesResolutionScaleBeforePowerOfTwoSizing()
        {
            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(0, 1024, 1024, 0, 0, 1, 1)],
                padding: 0,
                maxAtlasSize: 4096);
            var sourceDimensions = new Dictionary<int, (int Width, int Height)>
            {
                [0] = (4096, 4096)
            };

            var full = TextureAtlasBuilder.CalculateOutputDimensions(
                plan,
                sourceDimensions,
                maxAtlasSize: 4096);
            var half = TextureAtlasBuilder.CalculateOutputDimensions(
                plan,
                sourceDimensions,
                maxAtlasSize: 4096,
                resolutionScale: 0.5);

            Assert.Multiple(() =>
            {
                Assert.That(full, Is.EqualTo((4096, 4096)));
                Assert.That(half, Is.EqualTo((2048, 2048)));
            });
        }

        [Test]
        public void DownscaledAtlasBaseLevel_UsesMatchingAuthoredSourceMip()
        {
            var sourceDds = PngToDdsImporter.ImportRawMipChain(
                [
                    CreateSolidPng(8, Color.Red),
                    CreateSolidPng(4, Color.Blue),
                    CreateSolidPng(2, Color.Lime),
                    CreateSolidPng(1, Color.Gray)
                ],
                TextureType.BaseColour,
                GameTypeEnum.Warhammer3,
                "downscaled-density-source.dds");
            var sourceBytes = sourceDds.DataSource.ReadData();

            var plan = TextureAtlasBuilder.CreatePlan(
                [new TextureAtlasLayoutSource(0, 8, 8, 0, 0, 1, 1)],
                padding: 0);
            var mipPngs = TextureAtlasBuilder.BuildMipPngs(
                plan,
                new Dictionary<int, byte[]> { [0] = sourceBytes },
                outputWidth: 4,
                outputHeight: 4);

            using var sourceStream = new MemoryStream(sourceBytes);
            using var sourceImage = Pfimage.FromStream(sourceStream);
            using var atlasMipStream = new MemoryStream(mipPngs[0]);
            using var atlasMip = new Bitmap(atlasMipStream);

            var sourceMip = sourceImage.MipMaps[0];
            var expected = ReadPfimPixel(
                sourceImage,
                sourceMip.DataOffset,
                sourceMip.Stride,
                sourceMip.Width / 2,
                sourceMip.Height / 2);
            var actual = atlasMip.GetPixel(atlasMip.Width / 2, atlasMip.Height / 2);

            Assert.That(actual.R, Is.EqualTo(expected.R).Within(8));
            Assert.That(actual.G, Is.EqualTo(expected.G).Within(8));
            Assert.That(actual.B, Is.EqualTo(expected.B).Within(8));
            Assert.That(actual.B, Is.GreaterThan(actual.R));
        }

        [Test]
        public void ComputeWrappedRegionContentHash_MatchesRepeatedRegionsAtDifferentOffsets()
        {
            using var bitmap = new Bitmap(8, 4, PixelFormat.Format32bppArgb);
            for (var y = 0; y < bitmap.Height; y++)
            {
                for (var x = 0; x < bitmap.Width; x++)
                {
                    var localX = x % 4;
                    bitmap.SetPixel(
                        x,
                        y,
                        (localX + y) % 2 == 0 ? Color.Black : Color.White);
                }
            }

            using var pngStream = new MemoryStream();
            bitmap.Save(pngStream, DrawingImageFormat.Png);
            var dds = PngToDdsImporter.ImportRaw(
                pngStream.ToArray(),
                TextureType.BaseColour,
                GameTypeEnum.Warhammer3,
                "repeated-region.dds");
            var bytes = dds.DataSource.ReadData();

            var leftHash = TextureAtlasBuilder.ComputeWrappedRegionContentHash(
                bytes,
                8,
                4,
                0,
                0,
                4,
                4);
            var rightHash = TextureAtlasBuilder.ComputeWrappedRegionContentHash(
                bytes,
                8,
                4,
                4,
                0,
                4,
                4);

            Assert.That(rightHash, Is.EqualTo(leftHash));
        }

        [Test]
        public void ComputeWrappedRegionContentHash_DistinguishesDifferentRegions()
        {
            using var bitmap = new Bitmap(8, 4, PixelFormat.Format32bppArgb);
            for (var y = 0; y < bitmap.Height; y++)
            {
                for (var x = 0; x < bitmap.Width; x++)
                    bitmap.SetPixel(x, y, x < 4 ? Color.Black : Color.White);
            }

            using var pngStream = new MemoryStream();
            bitmap.Save(pngStream, DrawingImageFormat.Png);
            var dds = PngToDdsImporter.ImportRaw(
                pngStream.ToArray(),
                TextureType.BaseColour,
                GameTypeEnum.Warhammer3,
                "different-regions.dds");
            var bytes = dds.DataSource.ReadData();

            var leftHash = TextureAtlasBuilder.ComputeWrappedRegionContentHash(
                bytes,
                8,
                4,
                0,
                0,
                4,
                4);
            var rightHash = TextureAtlasBuilder.ComputeWrappedRegionContentHash(
                bytes,
                8,
                4,
                4,
                0,
                4,
                4);

            Assert.That(rightHash, Is.Not.EqualTo(leftHash));
        }

        [Test]
        public void ComputeWrappedRegionContentHash_IncludesAuthoredMipContent()
        {
            var first = PngToDdsImporter.ImportRawMipChain(
                [
                    CreateSolidPng(8, Color.White),
                    CreateSolidPng(4, Color.Red),
                    CreateSolidPng(2, Color.Gray),
                    CreateSolidPng(1, Color.Black)
                ],
                TextureType.BaseColour,
                GameTypeEnum.Warhammer3,
                "hash-mips-a.dds");
            var second = PngToDdsImporter.ImportRawMipChain(
                [
                    CreateSolidPng(8, Color.White),
                    CreateSolidPng(4, Color.Blue),
                    CreateSolidPng(2, Color.Gray),
                    CreateSolidPng(1, Color.Black)
                ],
                TextureType.BaseColour,
                GameTypeEnum.Warhammer3,
                "hash-mips-b.dds");

            var firstHash = TextureAtlasBuilder.ComputeWrappedRegionContentHash(
                first.DataSource.ReadData(),
                8,
                8,
                0,
                0,
                8,
                8);
            var secondHash = TextureAtlasBuilder.ComputeWrappedRegionContentHash(
                second.DataSource.ReadData(),
                8,
                8,
                0,
                0,
                8,
                8);

            Assert.That(secondHash, Is.Not.EqualTo(firstHash));
        }

        [Test]
        public void TryGetUniformColor_RejectsNonUniformDds()
        {
            using var solid = new Bitmap(8, 8, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(solid))
                graphics.Clear(Color.Black);

            using var solidStream = new MemoryStream();
            solid.Save(solidStream, DrawingImageFormat.Png);
            var solidDds = PngToDdsImporter.ImportRaw(
                solidStream.ToArray(),
                TextureType.Mask,
                GameTypeEnum.Warhammer3,
                "solid.dds");

            Assert.That(
                TextureAtlasBuilder.TryGetUniformColor(
                    solidDds.DataSource.ReadData(),
                    out var constant),
                Is.True);
            Assert.That(constant.R, Is.EqualTo(0));
            Assert.That(constant.G, Is.EqualTo(0));
            Assert.That(constant.B, Is.EqualTo(0));

            using var varied = new Bitmap(8, 8, PixelFormat.Format32bppArgb);
            for (var y = 0; y < varied.Height; y++)
            {
                for (var x = 0; x < varied.Width; x++)
                    varied.SetPixel(x, y, x < 4 ? Color.Black : Color.White);
            }

            using var variedStream = new MemoryStream();
            varied.Save(variedStream, DrawingImageFormat.Png);
            var variedDds = PngToDdsImporter.ImportRaw(
                variedStream.ToArray(),
                TextureType.Mask,
                GameTypeEnum.Warhammer3,
                "varied.dds");

            Assert.That(
                TextureAtlasBuilder.TryGetUniformColor(
                    variedDds.DataSource.ReadData(),
                    out _),
                Is.False);
        }

        [Test]
        public void CalculateOutputDimensions_ExactCanvasKeepsTheChartCanvasSize()
        {
            var placements = new[]
            {
                new TextureAtlasPlacement(0, 1024, 1024, 0, 0, 64, 64, 0, 0, 0),
            };
            var exact = new TextureAtlasPlan(520, 264, placements, ExactCanvas: true);

            var full = TextureAtlasBuilder.CalculateOutputDimensions(
                exact, new Dictionary<int, (int Width, int Height)> { [0] = (1024, 1024) }, 4096);
            var half = TextureAtlasBuilder.CalculateOutputDimensions(
                exact, new Dictionary<int, (int Width, int Height)> { [0] = (512, 512) }, 4096);

            Assert.That(full, Is.EqualTo((520, 264)));
            Assert.That(half, Is.EqualTo((260, 132)));
            Assert.Throws<InvalidOperationException>(() => TextureAtlasBuilder.CalculateOutputDimensions(
                new TextureAtlasPlan(522, 264, placements, ExactCanvas: true),
                new Dictionary<int, (int Width, int Height)> { [0] = (1024, 1024) },
                4096));
        }

        [Test]
        public void BuildMipPixels_ChartPiecesCopyTheirOwnSourceTexels()
        {
            const int size = 64;
            using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            for (var y = 0; y < size; y++)
                for (var x = 0; x < size; x++)
                    bitmap.SetPixel(x, y, Color.FromArgb(255, x * 4, y * 4, 100));

            using var pngStream = new MemoryStream();
            bitmap.Save(pngStream, DrawingImageFormat.Png);
            var sourceBytes = PngToDdsImporter.ImportRaw(
                pngStream.ToArray(), TextureType.Mask, GameTypeEnum.Warhammer3, "chart.dds").DataSource.ReadData();
            // Two charts of a 64x64 texture swapped side by side on a 40x20 (not power of two) canvas.
            var plan = new TextureAtlasPlan(
                40,
                20,
                [
                    new TextureAtlasPlacement(0, size, size, 32, 32, 16, 16, 0, 0, 0),
                    new TextureAtlasPlacement(1, size, size, 0, 0, 16, 8, 20, 4, 0),
                ],
                ExactCanvas: true);
            var sources = new Dictionary<int, byte[]> { [0] = sourceBytes, [1] = sourceBytes };

            var mips = TextureAtlasBuilder.BuildMipPixels(plan, sources, outputWidth: 40, outputHeight: 20);

            using var sourceStream = new MemoryStream(sourceBytes);
            using var sourceImage = Pfimage.FromStream(sourceStream);
            Assert.Multiple(() =>
            {
                foreach (var (placement, width, height) in new[] { (plan.Placements[0], 16, 16), (plan.Placements[1], 16, 8) })
                {
                    for (var y = 0; y < height; y++)
                    {
                        for (var x = 0; x < width; x++)
                        {
                            var expected = ReadPfimPixel(sourceImage, 0, sourceImage.Stride, placement.CropX + x, placement.CropY + y);
                            var offset = ((placement.DestinationY + y) * 40 + placement.DestinationX + x) * 4;
                            Assert.That(
                                (mips[0][offset + 2], mips[0][offset + 1], mips[0][offset], mips[0][offset + 3]),
                                Is.EqualTo((expected.R, expected.G, expected.B, expected.A)),
                                $"piece {placement.Id} texel {x},{y}");
                        }
                    }
                }
            });
        }

        private static byte[] CreateSolidPng(int size, Color color)
        {
            using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.Clear(color);

            using var stream = new MemoryStream();
            bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            return stream.ToArray();
        }

        private static Color ReadPfimPixel(
            IImage image,
            int dataOffset,
            int stride,
            int x,
            int y)
        {
            var offset = dataOffset + y * stride + x * 4;
            return Color.FromArgb(
                image.Data[offset + 3],
                image.Data[offset + 2],
                image.Data[offset + 1],
                image.Data[offset]);
        }

    }
}
