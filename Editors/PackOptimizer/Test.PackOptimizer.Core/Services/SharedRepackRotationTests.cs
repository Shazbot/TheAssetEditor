using System.Reflection;
using System.Runtime.InteropServices;
using Editors.ImportExport.Dds.Native;
using Editors.PackOptimizer.Core;

namespace Test.PackOptimizer.Core
{
    public class SharedRepackRotationTests
    {
        private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;

        // ---- mapping -----------------------------------------------------------------------------

        [Test]
        public void TexelMapping_IsClockwiseAndRoundTrips()
        {
            const int height = 7;
            // The top row becomes the right column; the left column becomes the top row.
            Assert.That(SharedRepackRotation.RotateTexel(0, 0, height), Is.EqualTo((height - 1, 0)));
            Assert.That(SharedRepackRotation.RotateTexel(3, 0, height), Is.EqualTo((height - 1, 3)));
            Assert.That(SharedRepackRotation.RotateTexel(0, height - 1, height), Is.EqualTo((0, 0)));
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < 11; x++)
                {
                    var (rx, ry) = SharedRepackRotation.RotateTexel(x, y, height);
                    Assert.That(rx, Is.InRange(0, height - 1));
                    Assert.That(SharedRepackRotation.UnrotateTexel(rx, ry, height), Is.EqualTo((x, y)));
                }
            }
        }

        [Test]
        public void UvMapping_SendsATexelCentreToTheCentreOfTheRotatedTexel()
        {
            const int width = 12, height = 7, packX = 40, packY = 24, pageWidth = 128, pageHeight = 64;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var (u, v) = SharedRepackRotation.MapUv(x + 0.5, y + 0.5, height, packX, packY, pageWidth, pageHeight);
                    var (rx, ry) = SharedRepackRotation.RotateTexel(x, y, height);
                    Assert.That(u * pageWidth, Is.EqualTo(packX + rx + 0.5).Within(1e-9));
                    Assert.That(v * pageHeight, Is.EqualTo(packY + ry + 0.5).Within(1e-9));
                }
            }

            // The sub-rectangle mapping agrees with the texel mapping.
            var turned = SharedRepackRotation.RotateRectangle(4, 2, 5, 3, height);
            Assert.That(turned, Is.EqualTo((height - 2 - 3, 4, 3, 5)));
            var (cornerX, cornerY) = SharedRepackRotation.RotateTexel(4, 2 + 3 - 1, height);
            Assert.That((cornerX, cornerY), Is.EqualTo((turned.X, turned.Y)));
        }

        // ---- masks -------------------------------------------------------------------------------

        [Test]
        public void MaskRotate90_TurnsEveryCellClockwise()
        {
            var mask = new SharedRepackMask(5, 3);
            mask.Set(0, 0);
            mask.Set(4, 0);
            mask.Set(2, 2);
            mask.Set(1, 1);
            var rotated = mask.Rotate90();
            Assert.That((rotated.Width, rotated.Height), Is.EqualTo((3, 5)));
            Assert.That(rotated.Area(), Is.EqualTo(mask.Area()));
            for (var y = 0; y < mask.Height; y++)
            {
                for (var x = 0; x < mask.Width; x++)
                {
                    var (rx, ry) = SharedRepackRotation.RotateTexel(x, y, mask.Height);
                    Assert.That(rotated.Get(rx, ry), Is.EqualTo(mask.Get(x, y)), $"{x},{y}");
                }
            }

            Assert.That(rotated.Get(2, 0), Is.True, "top-left cell goes to the top-right of a tall mask: (h-1, 0)");
            Assert.That(rotated.Rotate90().Rotate90().Rotate90().Hash(), Is.EqualTo(mask.Hash()));
        }

        // ---- packers -----------------------------------------------------------------------------

        private static (int Width, int Height)? TrimTo16(int right, int bottom)
            => ((right + 15) / 16 * 16, (bottom + 15) / 16 * 16);

        [Test]
        public void RectPacker_RotatingTheWideStripGivesASmallerCanvasAndIsOffByDefault()
        {
            List<(int Width, int Height)> sizes = [(112, 592), (464, 64)];
            Assert.That(SharedRepackRectPacker.TryPackMinimumTrimmedCanvas(
                sizes, 16, 512, 1024, TrimTo16, 32, null, out var plainWidth, out var plainHeight, out var plainPositions), Is.True);

            var rotated = new bool[2];
            Assert.That(SharedRepackRectPacker.TryPackMinimumTrimmedCanvas(
                sizes, 16, 512, 1024, TrimTo16, 32, null, out var width, out var height, out var positions,
                [true, true], rotated), Is.True);

            Assert.That((long)width * height, Is.LessThan((long)plainWidth * plainHeight));
            Assert.That(width, Is.LessThanOrEqualTo(192));
            Assert.That(height, Is.LessThanOrEqualTo(608));
            Assert.That(rotated, Is.EqualTo(new[] { false, true }));
            // Footprints stay inside the canvas and do not overlap.
            var footprints = sizes.Select((size, index) => rotated[index] ? (size.Height, size.Width) : size).ToList();
            AssertDisjoint(footprints, positions, width, height);

            // Without rotation the call is unchanged: no flag is set and the plain result comes back.
            var noRotation = new bool[2];
            Assert.That(SharedRepackRectPacker.TryPackMinimumTrimmedCanvas(
                sizes, 16, 512, 1024, TrimTo16, 32, null, out var sameWidth, out var sameHeight, out var samePositions,
                [false, false], noRotation), Is.True);
            Assert.That((sameWidth, sameHeight), Is.EqualTo((plainWidth, plainHeight)));
            Assert.That(samePositions, Is.EqualTo(plainPositions));
            Assert.That(noRotation, Is.EqualTo(new[] { false, false }));
        }

        [Test]
        public void RectPacker_TiesKeepTheUnrotatedRectangle()
        {
            // Two equal squares and a rectangle that fits either way into a roomy canvas: nothing turns.
            List<(int Width, int Height)> sizes = [(8, 8), (8, 8), (4, 2)];
            var rotated = new bool[3];
            Assert.That(SharedRepackRectPacker.TryBest(
                sizes, 32, 32, null, out _, null, [true, true, true], rotated), Is.True);
            Assert.That(rotated, Is.EqualTo(new[] { false, false, false }));
        }

        [Test]
        public void MaskPacker_RotatingTheWideStripGivesASmallerCanvas()
        {
            List<SharedRepackMask> masks = [SharedRepackMask.Filled(7, 37), SharedRepackMask.Filled(29, 4)];
            Assert.That(SharedRepackMaskPacker.TryPackMinimumTrimmedCanvas(
                masks, 16, 512, 1024, TrimTo16, 32, long.MaxValue, null, out var plainWidth, out var plainHeight, out _), Is.True);
            var rotated = new bool[2];
            Assert.That(SharedRepackMaskPacker.TryPackMinimumTrimmedCanvas(
                masks, 16, 512, 1024, TrimTo16, 32, (long)plainWidth * plainHeight, null,
                out var width, out var height, out var positions, [true, true], rotated), Is.True);
            Assert.That((long)width * height, Is.LessThan((long)plainWidth * plainHeight));
            Assert.That(rotated, Is.EqualTo(new[] { false, true }));
            var footprints = masks.Select((mask, index) => rotated[index] ? (mask.Height * 16, mask.Width * 16) : (mask.Width * 16, mask.Height * 16)).ToList();
            AssertDisjoint(footprints, positions, width, height);

            // Not offered (no flags): the same search finds nothing below the plain area.
            Assert.That(SharedRepackMaskPacker.TryPackMinimumTrimmedCanvas(
                masks, 16, 512, 1024, TrimTo16, 32, (long)plainWidth * plainHeight, null, out _, out _, out _), Is.False);
        }

        private static void AssertDisjoint(List<(int Width, int Height)> footprints, (int X, int Y)[] positions, int width, int height)
        {
            for (var a = 0; a < footprints.Count; a++)
            {
                Assert.That(positions[a].X + footprints[a].Width, Is.LessThanOrEqualTo(width));
                Assert.That(positions[a].Y + footprints[a].Height, Is.LessThanOrEqualTo(height));
                for (var b = a + 1; b < footprints.Count; b++)
                {
                    var apart = positions[a].X + footprints[a].Width <= positions[b].X ||
                                positions[b].X + footprints[b].Width <= positions[a].X ||
                                positions[a].Y + footprints[a].Height <= positions[b].Y ||
                                positions[b].Y + footprints[b].Height <= positions[a].Y;
                    Assert.That(apart, Is.True, $"{a} and {b} overlap");
                }
            }
        }

        // ---- block rotation vs decoded pixels ------------------------------------------------------

        private static byte[] EncodeDds(int width, int height, DXGI_FORMAT target, Func<int, int, (byte B, byte G, byte R, byte A)> pixel)
        {
            using var image = TexHelper.Instance.Initialize2D(DXGI_FORMAT.B8G8R8A8_UNORM, width, height, 1, 1, CP_FLAGS.NONE);
            var frame = image.GetImage(0, 0, 0);
            var row = new byte[width * 4];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var (b, g, r, a) = pixel(x, y);
                    row[x * 4] = b;
                    row[x * 4 + 1] = g;
                    row[x * 4 + 2] = r;
                    row[x * 4 + 3] = a;
                }

                Marshal.Copy(row, 0, IntPtr.Add(frame.Pixels, y * (int)frame.RowPitch), row.Length);
            }

            using var compressed = image.Compress(target, TEX_COMPRESS_FLAGS.DEFAULT, 0.5f);
            using var stream = compressed.SaveToDDSMemory(DDS_FLAGS.NONE);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes, 0, bytes.Length);
            return bytes;
        }

        private static byte[] Decode(byte[] dds)
        {
            var handle = GCHandle.Alloc(dds, GCHandleType.Pinned);
            try
            {
                using var image = TexHelper.Instance.LoadFromDDSMemory(handle.AddrOfPinnedObject(), dds.Length, DDS_FLAGS.NONE);
                using var uncompressed = image.Decompress(DXGI_FORMAT.B8G8R8A8_UNORM);
                var frame = uncompressed.GetImage(0, 0, 0);
                var result = new byte[frame.Width * frame.Height * 4];
                for (var y = 0; y < frame.Height; y++)
                    Marshal.Copy(IntPtr.Add(frame.Pixels, y * (int)frame.RowPitch), result, y * frame.Width * 4, frame.Width * 4);
                return result;
            }
            finally
            {
                handle.Free();
            }
        }

        private static (byte B, byte G, byte R, byte A) Noise(int x, int y, int seed)
        {
            var h = (uint)(x * 73856093 ^ y * 19349663 ^ seed * 83492791);
            h ^= h >> 13;
            h *= 0x5bd1e995;
            h ^= h >> 15;
            // Smooth-ish with a few hard edges so blocks carry real index patterns (and BC1 punch-through).
            return ((byte)(x * 7 + (h & 31)), (byte)(y * 9 + ((h >> 5) & 31)), (byte)((x + y) * 5 + ((h >> 10) & 15)),
                (byte)((x * 11 + y * 3 + (h >> 16 & 63)) & 255));
        }

        [TestCase("BC1", 8)]
        [TestCase("BC2", 16)]
        [TestCase("BC3", 16)]
        [TestCase("BC4", 8)]
        [TestCase("BC5", 16)]
        public void RotatedBlockCopy_DecodesToExactlyTheRotatedSourcePixels(string format, int bytesPerBlock)
        {
            var dxgi = format switch
            {
                "BC1" => DXGI_FORMAT.BC1_UNORM,
                "BC2" => DXGI_FORMAT.BC2_UNORM,
                "BC3" => DXGI_FORMAT.BC3_UNORM,
                "BC4" => DXGI_FORMAT.BC4_UNORM,
                _ => DXGI_FORMAT.BC5_UNORM,
            };
            // A 24 x 16 source crop; the sheet is 16 wide x 40 tall (the crop turned: 16 x 24 footprint at 0,8).
            const int width = 24, height = 16;
            var source = EncodeDds(width, height, dxgi, (x, y) => Noise(x, y, 1));
            var sheet = EncodeDds(16, 40, dxgi, (x, y) => ((byte)90, (byte)90, (byte)90, (byte)255));
            var sourceHeader = source.Length - (width / 4) * (height / 4) * bytesPerBlock;
            var sheetHeader = sheet.Length - (16 / 4) * (40 / 4) * bytesPerBlock;
            var sheetBefore = Decode(sheet);

            var fates = new SharedRepackBlockFate[(16 / 4) * (40 / 4)];
            var failures = 0;
            var copied = SharedRepackBlockCopier.CopyRectangleRotated(
                format,
                source.AsSpan(sourceHeader), width / 4, height / 4,
                sheet.AsSpan(sheetHeader), 16 / 4, 40 / 4, bytesPerBlock,
                0, 0, 0, 8, width, height, fates, ref failures);
            Assert.That(copied, Is.EqualTo(width / 4 * (height / 4)));
            Assert.That(failures, Is.Zero);

            var decodedSource = Decode(source);
            var decodedSheet = Decode(sheet);
            for (var y = 0; y < 40; y++)
            {
                for (var x = 0; x < 16; x++)
                {
                    var to = (y * 16 + x) * 4;
                    var inside = y >= 8 && y < 8 + width;
                    for (var c = 0; c < 4; c++)
                    {
                        if (!inside)
                        {
                            Assert.That(decodedSheet[to + c], Is.EqualTo(sheetBefore[to + c]), $"outside {x},{y}");
                            continue;
                        }

                        // footprint texel (x, y - 8) comes from source texel (y - 8, height - 1 - x)
                        var (sx, sy) = SharedRepackRotation.UnrotateTexel(x, y - 8, height);
                        Assert.That(decodedSheet[to + c], Is.EqualTo(decodedSource[(sy * width + sx) * 4 + c]), $"{format} {x},{y} channel {c}");
                    }
                }
            }
        }

        [Test]
        public void RotatedBlockCopy_Bc1ThreeColourModeAndTransparencyStayLossless()
        {
            // Left half opaque gradient, right half transparent: 3-colour blocks with punch-through alpha.
            var source = EncodeDds(16, 16, DXGI_FORMAT.BC1_UNORM, (x, y) =>
                x < 8 ? ((byte)(x * 30), (byte)(y * 15), (byte)(200 - x * 10), (byte)255) : ((byte)0, (byte)0, (byte)0, (byte)0));
            var sheet = EncodeDds(16, 16, DXGI_FORMAT.BC1_UNORM, (x, y) => ((byte)1, (byte)2, (byte)3, (byte)255));
            var fates = new SharedRepackBlockFate[16];
            var failures = 0;
            SharedRepackBlockCopier.CopyRectangleRotated(
                "BC1", source.AsSpan(source.Length - 128), 4, 4, sheet.AsSpan(sheet.Length - 128), 4, 4, 8,
                0, 0, 0, 0, 16, 16, fates, ref failures);
            Assert.That(failures, Is.Zero);
            var a = Decode(source);
            var b = Decode(sheet);
            var transparent = 0;
            for (var y = 0; y < 16; y++)
            {
                for (var x = 0; x < 16; x++)
                {
                    var (sx, sy) = SharedRepackRotation.UnrotateTexel(x, y, 16);
                    for (var c = 0; c < 4; c++)
                        Assert.That(b[(y * 16 + x) * 4 + c], Is.EqualTo(a[(sy * 16 + sx) * 4 + c]));
                    if (b[(y * 16 + x) * 4 + 3] == 0)
                        transparent++;
                }
            }

            Assert.That(transparent, Is.EqualTo(128));
        }

        [Test]
        public void RotatedBlockCopy_UnsupportedFormatsAreMarkedForEncodingAndMisalignedCropsCopyNothing()
        {
            var fates = new SharedRepackBlockFate[16];
            var failures = 0;
            var sheet = new byte[16 * 16];
            Assert.That(SharedRepackBlockCopier.CopyRectangleRotated(
                "BC7", new byte[16 * 16], 4, 4, sheet, 4, 4, 16, 0, 0, 0, 0, 16, 16, fates, ref failures), Is.Zero);
            Assert.That(fates, Is.All.EqualTo(SharedRepackBlockFate.RotatedEncode));

            fates = new SharedRepackBlockFate[16];
            Assert.That(SharedRepackBlockCopier.CopyRectangleRotated(
                "BC1", new byte[8 * 16], 4, 4, new byte[8 * 16], 4, 4, 8, 2, 0, 0, 0, 12, 12, fates, ref failures), Is.Zero);
            Assert.That(fates.Max(), Is.EqualTo(SharedRepackBlockFate.Misaligned));
        }

        // ---- eligibility -------------------------------------------------------------------------

        private static Type ServiceType => typeof(PackTextureAtlasBatchService);

        private static object NewTuple(int width, int height)
        {
            var type = ServiceType.GetNestedType("SharedRepackTuple", BindingFlags.NonPublic)!;
            var tuple = Activator.CreateInstance(type, true)!;
            type.GetProperty("ReferenceWidth")!.SetValue(tuple, width);
            type.GetProperty("ReferenceHeight")!.SetValue(tuple, height);
            return tuple;
        }

        private static string? Blocked(object tuple)
            => (string?)tuple.GetType().GetProperty("RotationBlockedReason")!.GetValue(tuple);

        private static void AddPart(object tuple, bool checkedShader, string? blocked = null)
        {
            var partType = ServiceType.GetNestedType("SharedRepackPart", BindingFlags.NonPublic)!;
            var part = Activator.CreateInstance(partType, true)!;
            partType.GetProperty("RotationChecked")!.SetValue(part, checkedShader);
            partType.GetProperty("RotationBlocked")!.SetValue(part, blocked);
            ((System.Collections.IList)tuple.GetType().GetProperty("Parts")!.GetValue(tuple)!).Add(part);
        }

        [Test]
        public void Eligibility_ExcludedTuplesNeverRotate()
        {
            var plain = NewTuple(512, 512);
            AddPart(plain, true);
            Assert.That(Blocked(plain), Is.Null, "a square, uncompensated, known-shader tuple may rotate");

            Assert.That(Blocked(NewTuple(512, 256)), Is.EqualTo("non-square reference texture"));

            var emissive = NewTuple(512, 512);
            ((HashSet<string>)emissive.GetType().GetProperty("CopySlots")!.GetValue(emissive)!).Add("t_xml_emissive_distortion");
            Assert.That(Blocked(emissive), Is.Not.Null);

            var direction = NewTuple(512, 512);
            ((IDictionary<string, string>)direction.GetType().GetProperty("Slots")!.GetValue(direction)!)["t_xml_flow_map"] = "a.dds";
            Assert.That(Blocked(direction), Is.EqualTo("direction-encoding slot"));

            var exponents = NewTuple(512, 512);
            ((System.Collections.IDictionary)exponents.GetType().GetProperty("SourceExponent")!.GetValue(exponents)!)["t_xml_normal"] = (1, 0);
            Assert.That(Blocked(exponents), Is.EqualTo("unequal slot exponents"));

            var unknownShader = NewTuple(512, 512);
            AddPart(unknownShader, false);
            Assert.That(Blocked(unknownShader), Is.EqualTo("shader unknown"));

            var deniedPart = NewTuple(512, 512);
            AddPart(deniedPart, true, "shader x is denied");
            Assert.That(Blocked(deniedPart), Is.EqualTo("shader x is denied"));

            var disabled = ServiceType.GetField("SharedRepackRotationDisabled", Any)!;
            disabled.SetValue(null, true);
            try
            {
                Assert.That(Blocked(plain), Is.EqualTo("rotation is disabled"));
            }
            finally
            {
                disabled.SetValue(null, false);
            }
        }

        [TestCase("shaders/rigid_campaign_mountain.xml.shader", true)]
        [TestCase("shaders/vfx_parallax_decal.xml.shader", true)]
        [TestCase("shaders\\Terrain_Blend.xml.shader", true)]
        [TestCase("shaders/rigidgrass.xml.shader", true)]
        [TestCase("shaders/some_new_rock_shader.xml.shader", true)]
        [TestCase("", true)]
        [TestCase("shaders/weighted4_character.xml.shader", false)]
        [TestCase("shaders/rigid_character_blood.xml.shader", false)]
        [TestCase("weighted2_character", false)]
        public void DeniedShaders_SetAndNameRule(string shader, bool denied)
            => Assert.That(PackTextureAtlasBatchService.IsSharedRepackRotationDeniedShader(shader), Is.EqualTo(denied));
    }
}
