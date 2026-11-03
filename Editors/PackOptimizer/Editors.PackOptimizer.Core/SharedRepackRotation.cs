namespace Editors.PackOptimizer.Core
{
    // The one 90-degree rotation the shared texture repack uses: clockwise in texel space (the top row of a
    // chart becomes its right column). A chart's layout rectangle is w x h (h = its layout height); a texel at
    // offset (x, y) in it lands at (h - 1 - y, x) in the rotated footprint (h wide, w tall). Texel VALUES
    // never change; only where they sit, so the UVs are remapped with the same rule. Every place that moves
    // texels, masks, rectangles or UVs of a rotated chart goes through this class.
    internal static class SharedRepackRotation
    {
        // Texel (x, y) of a rectangle of height h -> its place in the rotated footprint.
        public static (int X, int Y) RotateTexel(int x, int y, int height) => (height - 1 - y, x);

        // The inverse of RotateTexel for a footprint texel.
        public static (int X, int Y) UnrotateTexel(int x, int y, int height) => (y, height - 1 - x);

        // A continuous point (texel centres at +0.5) of a rectangle of height h -> the rotated footprint.
        // Texel centre (x + 0.5, y + 0.5) maps to the centre of the rotated texel (h - 1 - y + 0.5, x + 0.5).
        public static (double X, double Y) RotatePoint(double x, double y, double height) => (height - y, x);

        // A sub-rectangle (x, y, width, height) of a layout rectangle of the given height -> its place in
        // the footprint (width and height swap).
        public static (int X, int Y, int Width, int Height) RotateRectangle(
            int x, int y, int width, int height, int layoutHeight)
            => (layoutHeight - y - height, x, height, width);

        // The UV of a vertex of a rotated chart: local = continuous offset from the chart's source origin
        // (u * referenceWidth - X0, v * referenceHeight - Y0), height = the chart's layout height.
        public static (double U, double V) MapUv(
            double localX, double localY, int layoutHeight, int packX, int packY, double pageWidth, double pageHeight)
        {
            var (x, y) = RotatePoint(localX, localY, layoutHeight);
            return ((packX + x) / pageWidth, (packY + y) / pageHeight);
        }

        // Block formats whose 4x4 blocks can be rotated without touching their endpoints.
        public static bool SupportsBlockRotation(string format)
            => format is "BC1" or "BC2" or "BC3" or "BC4" or "BC5";

        // Rotates one compressed block (clockwise, as RotateTexel with h = 4): destination texel (x', y')
        // reads source texel (y', 3 - x'). Endpoints / palettes are copied, only the index grid permutes, so
        // the block decodes to exactly the rotated source pixels (BC1's 3-colour mode included).
        public static void RotateBlock(string format, ReadOnlySpan<byte> source, Span<byte> destination)
        {
            switch (format)
            {
                case "BC1":
                    RotateColourBlock(source, destination);
                    break;
                case "BC4":
                    RotateIndexBlock(source, destination, 3);
                    break;
                case "BC2":
                    RotateExplicitAlpha(source, destination);
                    RotateColourBlock(source[8..], destination[8..]);
                    break;
                case "BC3":
                    RotateIndexBlock(source, destination, 3);
                    RotateColourBlock(source[8..], destination[8..]);
                    break;
                case "BC5":
                    RotateIndexBlock(source, destination, 3);
                    RotateIndexBlock(source[8..], destination[8..], 3);
                    break;
                default:
                    throw new NotSupportedException($"{format} blocks cannot be rotated");
            }
        }

        // BC1 colour block: two RGB565 endpoints, then four rows of four 2-bit indices (row = one byte).
        private static void RotateColourBlock(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            source[..4].CopyTo(destination);
            for (var y = 0; y < 4; y++)
            {
                var row = 0;
                for (var x = 0; x < 4; x++)
                {
                    // destination (x, y) reads source (y, 3 - x)
                    var index = (source[4 + 3 - x] >> (2 * y)) & 3;
                    row |= index << (2 * x);
                }

                destination[4 + y] = (byte)row;
            }
        }

        // BC4 channel block: two 8-bit endpoints, then sixteen 3-bit indices (pixel i = y * 4 + x) in 48 bits.
        private static void RotateIndexBlock(ReadOnlySpan<byte> source, Span<byte> destination, int bits)
        {
            source[..2].CopyTo(destination);
            ulong packed = 0;
            for (var index = 0; index < 6; index++)
                packed |= (ulong)source[2 + index] << (8 * index);
            ulong rotated = 0;
            var mask = (1UL << bits) - 1;
            for (var y = 0; y < 4; y++)
            {
                for (var x = 0; x < 4; x++)
                {
                    var value = (packed >> (bits * ((3 - x) * 4 + y))) & mask;
                    rotated |= value << (bits * (y * 4 + x));
                }
            }

            for (var index = 0; index < 6; index++)
                destination[2 + index] = (byte)(rotated >> (8 * index));
        }

        // BC2 alpha: sixteen explicit 4-bit values (pixel i = y * 4 + x) in 64 bits.
        private static void RotateExplicitAlpha(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            ulong packed = 0;
            for (var index = 0; index < 8; index++)
                packed |= (ulong)source[index] << (8 * index);
            ulong rotated = 0;
            for (var y = 0; y < 4; y++)
            {
                for (var x = 0; x < 4; x++)
                {
                    var value = (packed >> (4 * ((3 - x) * 4 + y))) & 0xF;
                    rotated |= value << (4 * (y * 4 + x));
                }
            }

            for (var index = 0; index < 8; index++)
                destination[index] = (byte)(rotated >> (8 * index));
        }
    }
}
