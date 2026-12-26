using Editors.PackOptimizer.Core;
using Reference = Test.PackOptimizer.Core.ReferenceSharedRepackMaskPacker;

namespace Test.PackOptimizer.Core
{
    // The bit-parallel packer against the copy of the original one: same result, same budget accounting.
    public class SharedRepackMaskPackerEquivalenceTests
    {
        private static readonly int[] MaskWidths = [1, 2, 3, 7, 16, 31, 33, 63, 64, 65, 100, 127, 128, 129, 150];
        private static readonly int[] CanvasWidths = [8, 40, 63, 64, 65, 127, 128, 129, 192, 200, 320];

        private static SharedRepackMask RandomMask(Random random, int maximumWidth, int maximumHeight)
        {
            var width = random.Next(3) == 0
                ? Math.Min(maximumWidth, MaskWidths[random.Next(MaskWidths.Length)])
                : random.Next(1, Math.Max(2, maximumWidth / 2));
            var height = random.Next(1, Math.Max(2, maximumHeight / 2));
            var mask = new SharedRepackMask(width, height);
            switch (random.Next(6))
            {
                case 0: // Solid.
                    return SharedRepackMask.Filled(width, height);
                case 1: // Holes.
                    mask = SharedRepackMask.Filled(width, height);
                    var holed = new SharedRepackMask(width, height);
                    var holeX = random.Next(width);
                    var holeY = random.Next(height);
                    for (var y = 0; y < height; y++)
                        for (var x = 0; x < width; x++)
                            if (Math.Abs(x - holeX) > width / 4 || Math.Abs(y - holeY) > height / 4)
                                holed.Set(x, y);
                    return holed;
                case 2: // Sparse cells.
                    for (var cell = random.Next(1, 8); cell > 0; cell--)
                        mask.Set(random.Next(width), random.Next(height));
                    return mask;
                case 3: // Runs, some rows empty.
                    for (var y = 0; y < height; y++)
                    {
                        for (var run = random.Next(0, 4); run > 0; run--)
                        {
                            var left = random.Next(width);
                            mask.SetRange(y, left, left + random.Next(1, width + 1));
                        }
                    }

                    return mask;
                case 4: // L shape.
                    var arm = random.Next(1, width + 1);
                    var foot = random.Next(1, height + 1);
                    for (var y = 0; y < height; y++)
                        mask.SetRange(y, 0, y >= height - foot ? width : Math.Min(arm, Math.Max(1, width / 4)));
                    return mask;
                default: // Noise.
                    for (var y = 0; y < height; y++)
                        for (var x = 0; x < width; x++)
                            if (random.Next(4) != 0)
                                mask.Set(x, y);
                    return mask;
            }
        }

        // Budgets: none, generous, and limits spread over what the unlimited run spends.
        private static IEnumerable<long?> Budgets(Random random, long spent, int small)
        {
            yield return null;
            yield return long.MaxValue;
            yield return spent;
            yield return spent - 1;
            yield return 0;
            yield return -1;
            for (var index = 0; index < small; index++)
            {
                yield return random.NextInt64(0, spent + 2);
                yield return random.NextInt64(0, Math.Min(spent + 2, 300));
                yield return Math.Max(0, spent - random.Next(0, 300));
            }
        }

        private static SharedRepackSimBudget? Budget(long? limit) => limit == null ? null : new SharedRepackSimBudget(limit.Value);

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        public void TryPackMatchesTheReference(int seed)
        {
            var random = new Random(seed);
            for (var trial = 0; trial < 150; trial++)
            {
                var width = CanvasWidths[random.Next(CanvasWidths.Length)];
                var height = random.Next(8, 90);
                var masks = Enumerable.Range(0, random.Next(1, 14)).Select(_ => RandomMask(random, width, height)).ToList();
                if (random.Next(10) == 0)
                    masks.Add(SharedRepackMask.Filled(width + 1, 1));
                var areas = masks.Select(mask => mask.Area()).ToArray();
                var rule = random.Next(2) == 0 ? SharedRepackMaskPacker.FirstFit : SharedRepackMaskPacker.Contact;
                var mode = random.Next(SharedRepackMaskPacker.OrderCount + SharedRepackMaskPacker.ShuffleCount);
                var areaLimit = random.Next(3) == 0 ? random.Next(1, width * height + 1) : 0L;
                var rotatedMasks = random.Next(2) == 0
                    ? masks.Select(mask => random.Next(3) == 0 ? null : mask.Rotate90()).ToArray()
                    : null;

                var probe = new SharedRepackSimBudget(long.MaxValue);
                Reference.TryPack(masks, areas, mode, width, height, probe, out _, out _, out _, rule, areaLimit, rotatedMasks);
                foreach (var limit in Budgets(random, probe.Operations, 6))
                {
                    var expectedBudget = Budget(limit);
                    var actualBudget = Budget(limit);
                    var expectedRotated = new bool[masks.Count];
                    var actualRotated = new bool[masks.Count];
                    var expected = Reference.TryPack(
                        masks, areas, mode, width, height, expectedBudget, out var expectedPositions, out var expectedRight,
                        out var expectedBottom, rule, areaLimit, rotatedMasks, expectedRotated);
                    var actual = SharedRepackMaskPacker.TryPack(
                        masks, areas, mode, width, height, actualBudget, out var positions, out var right,
                        out var bottom, rule, areaLimit, rotatedMasks, actualRotated);

                    var context = $"seed {seed} trial {trial} limit {limit}";
                    Assert.That(actual, Is.EqualTo(expected), context);
                    Assert.That(actualBudget?.Operations, Is.EqualTo(expectedBudget?.Operations), context);
                    Assert.That(positions, Is.EqualTo(expectedPositions), context);
                    Assert.That(actualRotated, Is.EqualTo(expectedRotated), context);
                    Assert.That((right, bottom), Is.EqualTo((expectedRight, expectedBottom)), context);
                }
            }
        }

        [TestCase(11)]
        [TestCase(12)]
        [TestCase(13)]
        public void TryPackMinimumTrimmedCanvasMatchesTheReference(int seed)
        {
            var random = new Random(seed);
            for (var trial = 0; trial < 12; trial++)
            {
                const int unit = 4;
                var gridWidth = CanvasWidths[random.Next(CanvasWidths.Length)];
                var gridHeight = random.Next(8, 70);
                var masks = Enumerable.Range(0, random.Next(1, 10))
                    .Select(_ => RandomMask(random, Math.Min(gridWidth, 140), gridHeight)).ToList();
                var mayRotate = random.Next(2) == 0 ? masks.Select(_ => random.Next(3) != 0).ToArray() : null;
                var areaLimit = random.Next(3) == 0
                    ? (long)random.Next(1, gridWidth * gridHeight + 1) * unit * unit
                    : long.MaxValue;
                Func<int, int, (int Width, int Height)?> trim = random.Next(2) == 0
                    ? (right, bottom) => (right, bottom)
                    : (right, bottom) => right % 8 == 0 ? (right, (bottom + 15) / 16 * 16) : null;

                var probe = new SharedRepackSimBudget(long.MaxValue);
                Reference.TryPackMinimumTrimmedCanvas(
                    masks, unit, gridWidth * unit, gridHeight * unit, trim, 6, areaLimit, probe, out _, out _, out _, mayRotate);
                foreach (var limit in Budgets(random, probe.Operations, 4))
                {
                    var expectedBudget = Budget(limit);
                    var actualBudget = Budget(limit);
                    var expectedRotated = new bool[masks.Count];
                    var actualRotated = new bool[masks.Count];
                    var expected = Reference.TryPackMinimumTrimmedCanvas(
                        masks, unit, gridWidth * unit, gridHeight * unit, trim, 6, areaLimit, expectedBudget,
                        out var expectedWidth, out var expectedHeight, out var expectedPositions, mayRotate, expectedRotated);
                    var actual = SharedRepackMaskPacker.TryPackMinimumTrimmedCanvas(
                        masks, unit, gridWidth * unit, gridHeight * unit, trim, 6, areaLimit, actualBudget,
                        out var width, out var height, out var positions, mayRotate, actualRotated);

                    var context = $"seed {seed} trial {trial} limit {limit}";
                    Assert.That(actual, Is.EqualTo(expected), context);
                    Assert.That(actualBudget?.Operations, Is.EqualTo(expectedBudget?.Operations), context);
                    Assert.That((width, height), Is.EqualTo((expectedWidth, expectedHeight)), context);
                    Assert.That(positions, Is.EqualTo(expectedPositions), context);
                    Assert.That(actualRotated, Is.EqualTo(expectedRotated), context);
                }
            }
        }

        // The run table is cached on the mask, so a later change must rebuild it.
        [Test]
        public void ChangingAPackedMaskIsSeenByTheNextPacking()
        {
            var mask = new SharedRepackMask(4, 1);
            mask.Set(0, 0);
            var masks = new[] { mask, mask };
            Assert.That(SharedRepackMaskPacker.TryPack(masks, [1, 1], 0, 8, 1, null, out var positions, out _, out _), Is.True);
            Assert.That(positions[1], Is.EqualTo((1, 0)));
            mask.SetRange(0, 0, 3);
            Assert.That(SharedRepackMaskPacker.TryPack(masks, [3, 3], 0, 8, 1, null, out positions, out _, out _), Is.True);
            Assert.That(positions[1], Is.EqualTo((3, 0)));
        }
    }
}
