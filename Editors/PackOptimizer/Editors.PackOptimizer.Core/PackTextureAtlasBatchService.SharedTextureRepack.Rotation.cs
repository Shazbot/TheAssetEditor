namespace Editors.PackOptimizer.Core
{
    public sealed partial class PackTextureAtlasBatchService
    {
        // The result of the rotation candidate search of one page.
        private sealed class SharedRepackRotatedLayout
        {
            public int Width { get; init; }
            public int Height { get; init; }
            public (int X, int Y)[] Positions { get; init; } = [];
            // Per page chart (in page order): packed turned 90 degrees clockwise.
            public bool[] Rotated { get; init; } = [];
            // Null: the charts are packed as rectangles. Else their UNROTATED cell masks (page order); the
            // footprint masks are these rotated where Rotated says so.
            public List<SharedRepackMask>? SourceMasks { get; init; }
        }

        // Extra packing candidates for one page that may turn charts 90 degrees (chart.Tuple.MayRotate).
        // Called after the page's unrotated rectangle and mask searches, on the same canvas basis:
        // potWidth x potHeight is the power-of-two canvas the searches cut from and trim the page's trim
        // rule. currentWidth x currentHeight is the page as the unrotated searches left it, cutBytes the
        // page's byte cost. A candidate is returned only when at least one chart is turned AND its
        // cut canvas costs strictly fewer bytes than the best so far (unrotated result or an earlier
        // rotated candidate), so pages without a gain stay exactly as they were.
        private static SharedRepackRotatedLayout? TryPackSharedRepackRotatedCandidate(
            IReadOnlyList<SharedRepackChart> pageCharts,
            int cell,
            int potWidth,
            int potHeight,
            Func<int, int, (int Width, int Height)?> trim,
            IReadOnlyList<(int X, int Y)> slotExponents,
            bool cacheable,
            int currentWidth,
            int currentHeight,
            Func<int, int, long> cutBytes,
            bool allowRectangles,
            bool allowMasks)
        {
            if (SharedRepackRotationDisabled || pageCharts.Count < 2)
                return null;

            var mayRotate = pageCharts.Select(chart => chart.Tuple.MayRotate).ToArray();
            if (!mayRotate.Contains(true))
                return null;

            var sizes = pageCharts.Select(chart => (chart.LayoutWidth, chart.LayoutHeight)).ToList();
            SharedRepackRotatedLayout? best = null;
            var bestWidth = currentWidth;
            var bestHeight = currentHeight;
            var bestBytes = cutBytes(currentWidth, currentHeight);

            if (allowRectangles)
            {
                var (ok, width, height, positions, rotated) = SearchSharedRepackRotatedRect(
                    sizes, mayRotate, cell, potWidth, potHeight, trim, slotExponents, cacheable);
                if (ok && rotated!.Contains(true) && cutBytes(width, height) < bestBytes)
                {
                    best = new SharedRepackRotatedLayout
                    {
                        Width = width, Height = height, Positions = positions, Rotated = rotated,
                    };
                    bestWidth = width;
                    bestHeight = height;
                    bestBytes = cutBytes(width, height);
                }
            }

            if (allowMasks)
            {
                var masks = new List<SharedRepackMask>(pageCharts.Count);
                var emptyCharts = 0;
                foreach (var chart in pageCharts)
                    masks.Add(BuildSharedRepackChartMask(chart, cell, ref emptyCharts));
                var (ok, width, height, positions, rotated) = SearchSharedRepackRotatedMask(
                    masks, mayRotate, cell, potWidth, potHeight, trim, slotExponents, (long)bestWidth * bestHeight, cacheable);
                if (ok && rotated!.Contains(true) && cutBytes(width, height) < bestBytes)
                {
                    best = new SharedRepackRotatedLayout
                    {
                        Width = width, Height = height, Positions = positions, Rotated = rotated, SourceMasks = masks,
                    };
                }
            }

            return best;
        }

        // The two rotated searches, memoised like the unrotated basis searches (and only when cacheable: an
        // aspect-restricted trim depends on more than the key). The cached arrays are only read.
        private static SharedRepackBasisSearchResult SearchSharedRepackRotatedRect(
            IReadOnlyList<(int Width, int Height)> pageSizes,
            bool[] mayRotate,
            int cell,
            int basisWidth,
            int basisHeight,
            Func<int, int, (int Width, int Height)?> trim,
            IReadOnlyList<(int X, int Y)> slotExponents,
            bool cacheable)
            => CacheSharedRepackBasisSearch(
                cacheable,
                SharedRepackBasisSearchKey(
                    "RR", cell, basisWidth, basisHeight, slotExponents,
                    string.Join(",", pageSizes.Select((size, index) => $"{size.Width}x{size.Height}:{(mayRotate[index] ? 1 : 0)}"))),
                () =>
                {
                    var rotated = new bool[pageSizes.Count];
                    return SharedRepackRectPacker.TryPackMinimumTrimmedCanvas(
                        pageSizes, cell, basisWidth, basisHeight, trim, SharedRepackTrimmedPackingWidths,
                        new SharedRepackSimBudget(SharedRepackLayoutOperationBudget),
                        out var width, out var height, out var positions, mayRotate, rotated)
                        ? new(true, width, height, positions, rotated)
                        : default;
                });

        private static SharedRepackBasisSearchResult SearchSharedRepackRotatedMask(
            IReadOnlyList<SharedRepackMask> masks,
            bool[] mayRotate,
            int cell,
            int basisWidth,
            int basisHeight,
            Func<int, int, (int Width, int Height)?> trim,
            IReadOnlyList<(int X, int Y)> slotExponents,
            long areaLimit,
            bool cacheable)
            => CacheSharedRepackBasisSearch(
                cacheable,
                SharedRepackBasisSearchKey(
                    $"MR{areaLimit}", cell, basisWidth, basisHeight, slotExponents,
                    string.Join(",", masks.Select((mask, index) => $"{mask.Width}x{mask.Height}:{mask.Hash():x}:{(mayRotate[index] ? 1 : 0)}"))),
                () =>
                {
                    var rotated = new bool[masks.Count];
                    return SharedRepackMaskPacker.TryPackMinimumTrimmedCanvas(
                        masks, cell, basisWidth, basisHeight, trim, SharedRepackTrimmedPackingWidths,
                        areaLimit, new SharedRepackSimBudget(SharedRepackMaskSimBudget),
                        out var width, out var height, out var positions, mayRotate, rotated)
                        ? new(true, width, height, positions, rotated)
                        : default;
                });

        // The footprint mask of a page chart: its mask, turned when the chart is.
        private static SharedRepackMask GetSharedRepackFootprintMask(SharedRepackMask source, bool rotated)
            => rotated ? source.Rotate90() : source;

        // Charts packed rotated on the pages.
        private static int CountSharedRepackRotatedCharts(IEnumerable<SharedRepackPage> pages)
            => pages.Sum(page => page.Charts.Count(chart => chart.Rotated));
    }
}
