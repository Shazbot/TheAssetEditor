namespace Editors.PackOptimizer.Core
{
    public sealed partial class PackTextureAtlasBatchService
    {
        // Island pieces (report-only experiment): one piece per mesh UV island instead of one per
        // 8-connected component of touched cells. An island is a set of triangles connected through shared
        // vertex indices (optionally also through vertices with identical UVs, the split vertices of a hard
        // edge). Each island is rasterised on its own, so a feather that merely touches a body in cell space
        // is a piece of its own. Islands (also those of different parts: the LODs of one rigid carry the same
        // islands) that share a touched cell are joined into one piece, so the same texels are not copied
        // once per LOD. Every used vertex belongs to exactly one piece, because pieces are unions of
        // vertex-connected components.
        private sealed record SharedRepackIslandLayout(
            List<SharedRepackChart> Pieces,
            List<int[]> VertexPiece,
            int IndexIslands,
            int WeldedIslands,
            string Largest);

        // Test hook: the overlap join rule joins two islands when their shared cells are at least this
        // fraction of the smaller island's cell count.
        private static double SharedRepackIslandOverlapThreshold = 0.5;

        // overlapThreshold 0: islands sharing any cell are joined; otherwise the overlap rule.
        // Null when the layout would have more than maximumPieces pieces.
        private static SharedRepackIslandLayout? BuildSharedRepackIslandPieces(
            SharedRepackTuple tuple, bool weldUv, double overlapThreshold, int maximumPieces = int.MaxValue)
        {
            var parts = tuple.Parts.Where(part => part.Model != null).ToList();
            var layout = BuildSharedRepackIslandPieceCells(
                tuple.GridX,
                tuple.GridY,
                parts.Select(part => part.Model!.Mesh.IndexList.Select(index => (int)index).ToArray()).ToList(),
                parts.Select(part => part.U).ToList(),
                parts.Select(part => part.V).ToList(),
                weldUv,
                overlapThreshold);
            if (layout.Pieces.Count > maximumPieces)
                return null;

            var pieces = new List<SharedRepackChart>(layout.Pieces.Count);
            foreach (var (x0, y0, x1, y1, cells) in layout.Pieces)
            {
                var chart = CreateSharedRepackChart(tuple, pieces.Count, (x0, y0, x1, y1), true, -1);
                chart.OwnCells = cells;
                pieces.Add(chart);
            }

            var largest = layout.Pieces.Count == 0
                ? "none"
                : layout.Pieces.OrderByDescending(piece => piece.Cells.Length).First() is var big
                    ? $"{big.Cells.Length} cells, bbox cells ({big.X0},{big.Y0})-({big.X1},{big.Y1}) of {tuple.GridX}x{tuple.GridY}"
                    : string.Empty;
            return new SharedRepackIslandLayout(pieces, layout.VertexPiece, layout.IndexIslands, layout.WeldedIslands, largest);
        }

        // The pure core: per part the index list (triangles) and the tile-local UVs. Returns the pieces
        // (cell bounding box, sorted touched cell indices), per part the piece of every vertex (-1 = unused)
        // and the island counts (by vertex index only; after welding vertices with identical UVs).
        private static (List<(int X0, int Y0, int X1, int Y1, int[] Cells)> Pieces,
            List<int[]> VertexPiece,
            int IndexIslands,
            int WeldedIslands) BuildSharedRepackIslandPieceCells(
                int gx,
                int gy,
                IReadOnlyList<int[]> partIndices,
                IReadOnlyList<double[]> partU,
                IReadOnlyList<double[]> partV,
                bool weldUv,
                double overlapThreshold)
        {
            var gridSize = gx * gy;
            var indexIslands = 0;
            var weldedIslands = 0;
            // Global islands: (part, root vertex) -> id; the triangles and used vertices of each.
            var islandTriangles = new List<List<int>>();
            var islandPart = new List<int>();
            var vertexIsland = new List<int[]>();
            for (var part = 0; part < partIndices.Count; part++)
            {
                var indices = partIndices[part];
                var count = partU[part].Length;
                var parent = Enumerable.Range(0, count).ToArray();
                var used = new bool[count];
                int Find(int node)
                {
                    while (parent[node] != node)
                    {
                        parent[node] = parent[parent[node]];
                        node = parent[node];
                    }

                    return node;
                }

                void Union(int a, int b)
                {
                    a = Find(a);
                    b = Find(b);
                    if (a != b)
                        parent[b] = a;
                }

                for (var index = 0; index + 2 < indices.Length; index += 3)
                {
                    used[indices[index]] = used[indices[index + 1]] = used[indices[index + 2]] = true;
                    Union(indices[index], indices[index + 1]);
                    Union(indices[index], indices[index + 2]);
                }

                int CountRoots()
                {
                    var roots = new HashSet<int>();
                    for (var vertex = 0; vertex < count; vertex++)
                    {
                        if (used[vertex])
                            roots.Add(Find(vertex));
                    }

                    return roots.Count;
                }

                indexIslands += CountRoots();
                if (weldUv)
                {
                    var first = new Dictionary<(long, long), int>();
                    for (var vertex = 0; vertex < count; vertex++)
                    {
                        if (!used[vertex])
                            continue;

                        var key = (BitConverter.DoubleToInt64Bits(partU[part][vertex]),
                            BitConverter.DoubleToInt64Bits(partV[part][vertex]));
                        if (first.TryGetValue(key, out var other))
                            Union(other, vertex);
                        else
                            first[key] = vertex;
                    }
                }

                weldedIslands += weldUv ? CountRoots() : 0;

                var idOfRoot = new Dictionary<int, int>();
                var triangles = new int[indices.Length / 3];
                for (var triangle = 0; triangle < triangles.Length; triangle++)
                {
                    var root = Find(indices[triangle * 3]);
                    if (!idOfRoot.TryGetValue(root, out var id))
                    {
                        id = islandTriangles.Count;
                        idOfRoot[root] = id;
                        islandTriangles.Add([]);
                        islandPart.Add(part);
                    }

                    triangles[triangle] = id;
                    islandTriangles[id].Add(triangle);
                }

                var vertices = new int[count];
                Array.Fill(vertices, -1);
                for (var vertex = 0; vertex < count; vertex++)
                {
                    if (used[vertex])
                        vertices[vertex] = idOfRoot[Find(vertex)];
                }

                vertexIsland.Add(vertices);
            }

            if (!weldUv)
                weldedIslands = indexIslands;

            // Rasterise every island on its own.
            var mark = new bool[gridSize];
            var touched = new List<int>();
            var islandCells = new int[islandTriangles.Count][];
            for (var island = 0; island < islandTriangles.Count; island++)
            {
                var part = islandPart[island];
                var indices = partIndices[part];
                var u = partU[part];
                var v = partV[part];
                touched.Clear();
                void Visit(int row, int firstCell, int lastCell)
                {
                    for (var x = firstCell; x <= lastCell; x++)
                    {
                        var cell = row * gx + x;
                        if (!mark[cell])
                        {
                            mark[cell] = true;
                            touched.Add(cell);
                        }
                    }
                }

                Action<int, int, int> visit = Visit;
                foreach (var triangle in islandTriangles[island])
                {
                    int a = indices[triangle * 3], b = indices[triangle * 3 + 1], c = indices[triangle * 3 + 2];
                    VisitSharedRepackTriangleRows(gx, gy, u[a], v[a], u[b], v[b], u[c], v[c], visit);
                }

                touched.Sort();
                islandCells[island] = [.. touched];
                foreach (var cell in touched)
                    mark[cell] = false;
            }

            // Islands that share a touched cell become one piece.
            var join = Enumerable.Range(0, islandCells.Length).ToArray();
            int FindIsland(int node)
            {
                while (join[node] != node)
                {
                    join[node] = join[join[node]];
                    node = join[node];
                }

                return node;
            }

            var owners = new Dictionary<int, List<int>>();
            for (var island = 0; island < islandCells.Length; island++)
            {
                foreach (var cell in islandCells[island])
                {
                    if (!owners.TryGetValue(cell, out var list))
                        owners[cell] = list = [];
                    list.Add(island);
                }
            }

            if (overlapThreshold <= 0)
            {
                foreach (var list in owners.Values)
                {
                    for (var index = 1; index < list.Count; index++)
                    {
                        var a = FindIsland(list[0]);
                        var b = FindIsland(list[index]);
                        if (a != b)
                            join[b] = a;
                    }
                }
            }
            else
            {
                var shared = new Dictionary<(int, int), int>();
                foreach (var list in owners.Values)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        for (var j = i + 1; j < list.Count; j++)
                        {
                            var key = (list[i], list[j]);
                            shared[key] = shared.GetValueOrDefault(key) + 1;
                        }
                    }
                }

                foreach (var (pair, count) in shared)
                {
                    var smaller = Math.Min(islandCells[pair.Item1].Length, islandCells[pair.Item2].Length);
                    if (count >= overlapThreshold * smaller)
                    {
                        var a = FindIsland(pair.Item1);
                        var b = FindIsland(pair.Item2);
                        if (a != b)
                            join[b] = a;
                    }
                }
            }

            var cellsOfRoot = new Dictionary<int, SortedSet<int>>();
            for (var island = 0; island < islandCells.Length; island++)
            {
                var root = FindIsland(island);
                if (!cellsOfRoot.TryGetValue(root, out var set))
                    cellsOfRoot[root] = set = [];
                set.UnionWith(islandCells[island]);
            }

            var pieces = cellsOfRoot
                .Select(pair =>
                {
                    var cells = pair.Value.ToArray();
                    int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
                    foreach (var cell in cells)
                    {
                        x0 = Math.Min(x0, cell % gx);
                        x1 = Math.Max(x1, cell % gx);
                        y0 = Math.Min(y0, cell / gx);
                        y1 = Math.Max(y1, cell / gx);
                    }

                    return (Root: pair.Key, Piece: (X0: x0, Y0: y0, X1: x1, Y1: y1, Cells: cells));
                })
                .OrderBy(item => item.Piece.Y0)
                .ThenBy(item => item.Piece.X0)
                .ThenBy(item => item.Piece.Cells[0])
                .ToList();
            var pieceOfRoot = new Dictionary<int, int>();
            for (var index = 0; index < pieces.Count; index++)
                pieceOfRoot[pieces[index].Root] = index;

            var vertexPiece = new List<int[]>();
            foreach (var islands in vertexIsland)
            {
                var result = new int[islands.Length];
                for (var vertex = 0; vertex < islands.Length; vertex++)
                    result[vertex] = islands[vertex] < 0 ? -1 : pieceOfRoot[FindIsland(islands[vertex])];
                vertexPiece.Add(result);
            }

            return (pieces.Select(item => item.Piece).ToList(), vertexPiece, indexIslands, weldedIslands);
        }
    }
}
