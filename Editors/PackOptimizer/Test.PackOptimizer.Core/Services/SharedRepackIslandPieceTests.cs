using System.Reflection;
using System.Runtime.CompilerServices;
using Editors.PackOptimizer.Core;

namespace Test.PackOptimizer.Core
{
    public class SharedRepackIslandPieceTests
    {
        private const int Grid = 8;

        // Triangle inside one cell (cell width 0.125) at cell (cx, cy).
        private static (double[] U, double[] V) Triangle(int cx, int cy)
        {
            var u0 = (cx + 0.1) / Grid;
            var v0 = (cy + 0.1) / Grid;
            var u1 = (cx + 0.9) / Grid;
            var v1 = (cy + 0.9) / Grid;
            return ([u0, u1, u0], [v0, v0, v1]);
        }

        private static (double[] U, double[] V, int[] Indices) Soup(params (int X, int Y)[] triangles)
        {
            var u = new List<double>();
            var v = new List<double>();
            var indices = new List<int>();
            foreach (var (x, y) in triangles)
            {
                var (tu, tv) = Triangle(x, y);
                for (var corner = 0; corner < 3; corner++)
                {
                    indices.Add(u.Count);
                    u.Add(tu[corner]);
                    v.Add(tv[corner]);
                }
            }

            return ([.. u], [.. v], [.. indices]);
        }

        private sealed record Result(
            List<(int X0, int Y0, int X1, int Y1, int[] Cells)> Pieces,
            List<int[]> VertexPiece,
            int IndexIslands,
            int WeldedIslands);

        private static Result Build(bool weld, params (double[] U, double[] V, int[] Indices)[] parts)
            => Build(weld, 0, parts);

        private static Result Build(bool weld, double overlap, params (double[] U, double[] V, int[] Indices)[] parts)
        {
            var method = typeof(PackTextureAtlasBatchService).GetMethod(
                "BuildSharedRepackIslandPieceCells", BindingFlags.NonPublic | BindingFlags.Static)!;
            var raw = (ITuple)method.Invoke(
                null,
                [Grid, Grid, parts.Select(part => part.Indices).ToList(), parts.Select(part => part.U).ToList(),
                    parts.Select(part => part.V).ToList(), weld, overlap])!;
            var pieces = ((System.Collections.IEnumerable)raw[0]!)
                .Cast<ITuple>()
                .Select(piece => ((int)piece[0]!, (int)piece[1]!, (int)piece[2]!, (int)piece[3]!, (int[])piece[4]!))
                .ToList();
            return new Result(pieces, (List<int[]>)raw[1]!, (int)raw[2]!, (int)raw[3]!);
        }

        [Test]
        public void TouchingButVertexDisjointIslandsAreSeparatePiecesThatCoverAllCells()
        {
            // Cells (1,1) and (2,1) touch: the 8-connected cell components would be one.
            var part = Soup((1, 1), (2, 1));
            var result = Build(false, part);

            Assert.That(result.IndexIslands, Is.EqualTo(2));
            Assert.That(result.Pieces, Has.Count.EqualTo(2));
            var union = result.Pieces.SelectMany(piece => piece.Cells).Distinct().OrderBy(cell => cell).ToArray();
            Assert.That(union, Is.EqualTo(new[] { 1 * Grid + 1, 1 * Grid + 2 }));
            Assert.That(result.Pieces[0].Cells, Is.EqualTo(new[] { 1 * Grid + 1 }));
            Assert.That(result.Pieces[1].Cells, Is.EqualTo(new[] { 1 * Grid + 2 }));
        }

        [Test]
        public void EveryUsedVertexBelongsToOnePieceThatHoldsAllCellsOfItsTriangles()
        {
            var part = Soup((1, 1), (2, 1), (5, 5));
            var result = Build(false, part);

            Assert.That(result.Pieces, Has.Count.EqualTo(3));
            var pieceOfVertex = result.VertexPiece[0];
            Assert.That(pieceOfVertex, Has.None.EqualTo(-1));
            for (var triangle = 0; triangle < 3; triangle++)
            {
                var pieces = Enumerable.Range(0, 3).Select(corner => pieceOfVertex[triangle * 3 + corner]).Distinct().ToList();
                Assert.That(pieces, Has.Count.EqualTo(1));
                var expected = (new[] { (1, 1), (2, 1), (5, 5) })[triangle];
                Assert.That(result.Pieces[pieces[0]].Cells, Does.Contain(expected.Item2 * Grid + expected.Item1));
            }
        }

        [Test]
        public void IslandsOfDifferentPartsThatShareACellAreOnePiece()
        {
            var lod0 = Soup((1, 1), (2, 1));
            var lod1 = Soup((1, 1));
            var result = Build(false, lod0, lod1);

            Assert.That(result.Pieces, Has.Count.EqualTo(2));
            Assert.That(result.VertexPiece[1][0], Is.EqualTo(result.VertexPiece[0][0]));
        }

        [Test]
        public void WeldingJoinsIslandsThatShareUvPositions()
        {
            // Two triangles with separate vertex indices but identical UV corners at one edge.
            double[] u = [0.1, 0.2, 0.1, 0.2, 0.1, 0.2];
            double[] v = [0.1, 0.1, 0.2, 0.1, 0.2, 0.2];
            int[] indices = [0, 1, 2, 3, 4, 5];
            var withoutWeld = Build(false, (u, v, indices));
            var welded = Build(true, (u, v, indices));

            Assert.That(withoutWeld.IndexIslands, Is.EqualTo(2));
            Assert.That(welded.IndexIslands, Is.EqualTo(2));
            Assert.That(welded.WeldedIslands, Is.EqualTo(1));
            Assert.That(welded.VertexPiece[0].Distinct().Count(), Is.EqualTo(1));
        }

        // A connected ribbon through the cell centres of cells x0..x1 of grid row y (shared vertices).
        private static (double[] U, double[] V, int[] Indices) Strip(int x0, int x1, int y)
        {
            var u = new List<double>();
            var v = new List<double>();
            var indices = new List<int>();
            for (var x = x0; x <= x1; x++)
            {
                u.Add((x + 0.5) / Grid);
                v.Add((y + 0.3) / Grid);
                u.Add((x + 0.5) / Grid);
                v.Add((y + 0.7) / Grid);
            }

            for (var column = 0; column + 1 < x1 - x0 + 1; column++)
            {
                int b0 = column * 2, t0 = b0 + 1, b1 = b0 + 2, t1 = b0 + 3;
                indices.AddRange([b0, b1, t0, t0, b1, t1]);
            }

            return ([.. u], [.. v], [.. indices]);
        }

        [Test]
        public void OverlapRuleKeepsIslandsThatShareOnlyEdgeCellsSeparate()
        {
            // Strips of 5 and 4 cells that share exactly one cell (x = 4).
            var left = Strip(0, 4, 3);
            var right = Strip(4, 7, 3);
            var any = Build(false, 0, left, right);
            var overlap = Build(false, 0.5, left, right);

            Assert.That(any.Pieces, Has.Count.EqualTo(1));
            Assert.That(overlap.Pieces, Has.Count.EqualTo(2));
            Assert.That(overlap.Pieces.SelectMany(piece => piece.Cells).Distinct().Count(), Is.EqualTo(Grid));
        }

        [Test]
        public void OverlapRuleMergesNearIdenticalLodIslands()
        {
            var lod0 = Strip(0, 7, 3);
            var lod1 = Strip(0, 6, 3);
            var result = Build(false, 0.5, lod0, lod1);

            Assert.That(result.Pieces, Has.Count.EqualTo(1));
            Assert.That(result.VertexPiece[1][0], Is.EqualTo(result.VertexPiece[0][0]));
        }
    }
}