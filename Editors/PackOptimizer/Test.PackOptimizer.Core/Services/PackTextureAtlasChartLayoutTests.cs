using System.Numerics;
using System.Reflection;
using System.Xml;
using Editors.ImportExport.TextureAtlas;
using Editors.PackOptimizer.Core;
using Moq;
using Shared.Core.PackFiles;
using Shared.Core.PackFiles.Models;
using Shared.GameFormats.RigidModel;
using Shared.GameFormats.RigidModel.MaterialHeaders;
using Shared.GameFormats.RigidModel.Vertex;

namespace Test.PackOptimizer.Core
{
    // PackOptimizerAtlasLayout.Charts: atlases built from the used UV charts only.
    public class PackTextureAtlasChartLayoutTests
    {
        private const BindingFlags AnyInstance =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags AnyStatic =
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const int TextureSize = 1024;
        private static readonly Type ServiceType = typeof(PackTextureAtlasBatchService);

        private static Type Nested(string name)
            => ServiceType.GetNestedType(name, BindingFlags.NonPublic | BindingFlags.Public)
               ?? throw new InvalidOperationException(name);

        private static MethodInfo StaticMethod(string name)
            => ServiceType.GetMethod(name, AnyStatic) ?? throw new InvalidOperationException(name);

        private static object NewState(PackOptimizerAtlasLayout layout)
        {
            var source = new Mock<IPackFileContainer>().Object;
            var state = Nested("BatchState").GetConstructors(AnyInstance).Single().Invoke(
            [
                source,
                source,
                new Mock<IPackOptimizerPackFiles>().Object,
                string.Empty,
                string.Empty,
                string.Empty,
                false,
                false,
                false,
            ]);
            state.GetType().GetProperty("AtlasLayout", AnyInstance)!.SetValue(state, layout);
            return state;
        }

        // A 1024x1024 base-colour candidate whose mesh has the given triangles (UV pairs per vertex).
        private static (object Candidate, RmvModel Model) NewCandidate(
            int part,
            (float U, float V)[] uvs,
            ushort[] indices)
        {
            var meshKeyType = Nested("MeshKey");
            var meshKey = meshKeyType.GetConstructors(AnyInstance).Single().Invoke(["models\\chart.rigid_model_v2", 0, part]);
            var commonHeader = RmvCommonHeader.CreateDefault();
            commonHeader.ModelTypeFlag = ModelMaterialEnum.weighted;
            var model = new RmvModel
            {
                CommonHeader = commonHeader,
                Material = new WeightedMaterial { ModelName = "chart" },
                Mesh = new RmvMesh
                {
                    VertexList = uvs.Select(uv => new CommonVertex { Uv = new Vector2(uv.U, uv.V) }).ToArray(),
                    IndexList = indices,
                },
            };

            var uvBoundsType = Nested("UvBounds");
            var bounds = uvBoundsType.GetConstructors(AnyInstance).Single().Invoke(
                [uvs.Min(x => x.U), uvs.Min(x => x.V), uvs.Max(x => x.U), uvs.Max(x => x.V)]);
            var constructor = Nested("AtlasCandidate").GetConstructors(AnyInstance)
                .Single(candidate => candidate.GetParameters().Length > 5);
            var arguments = constructor.GetParameters().Select(parameter =>
            {
                var type = parameter.ParameterType;
                if (type == typeof(string))
                    return (object?)(parameter.Name == "MaterialPath" ? "materials\\chart.xml.material" : "models\\chart.variantmeshdefinition");
                if (type == meshKeyType)
                    return meshKey;
                if (type == typeof(RmvModel))
                    return model;
                if (type == typeof(XmlDocument))
                {
                    var material = new XmlDocument();
                    material.LoadXml("<material />");
                    return material;
                }

                if (type == uvBoundsType)
                    return bounds;
                if (type == typeof(double))
                    return 1.0;
                if (type == typeof(int))
                    return TextureSize;
                if (type == typeof(bool))
                    return false;
                if (type == typeof(HashSet<string>))
                {
                    return new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        "t_xml_base_colour",
                    };
                }

                if (type == typeof(Dictionary<string, (int Width, int Height)>))
                {
                    return new Dictionary<string, (int Width, int Height)>
                    {
                        ["t_xml_base_colour"] = (TextureSize, TextureSize),
                    };
                }

                if (type.IsGenericType &&
                    (type.GetGenericTypeDefinition() == typeof(Dictionary<,>) ||
                     type.GetGenericTypeDefinition() == typeof(List<>)))
                {
                    return Activator.CreateInstance(type);
                }

                return type.IsValueType ? Activator.CreateInstance(type) : null;
            }).ToArray();
            return (constructor.Invoke(arguments), model);
        }

        private static (object Batch, TextureAtlasPlan Plan) CreatePlan(object state, params object[] candidates)
        {
            var list = Activator.CreateInstance(typeof(List<>).MakeGenericType(Nested("AtlasCandidate")))!;
            foreach (var candidate in candidates)
                ((System.Collections.IList)list).Add(candidate);
            var result = StaticMethod("CreateSharedAtlasPlan").Invoke(null, [state, list, true])!;
            var type = result.GetType();
            return (type.GetField("Item1")!.GetValue(result)!, (TextureAtlasPlan)type.GetField("Item2")!.GetValue(result)!);
        }

        private static object? GetChart(object batch)
            => batch.GetType().GetProperty("Chart", AnyInstance)!.GetValue(batch);

        // Two small islands in opposite corners of the texture plus a third one in the middle.
        private static readonly (float U, float V)[] IslandUvs =
        [
            (0.02f, 0.02f), (0.12f, 0.02f), (0.02f, 0.12f),
            (0.86f, 0.86f), (0.96f, 0.86f), (0.86f, 0.96f),
            (0.48f, 0.50f), (0.56f, 0.50f), (0.48f, 0.58f),
        ];

        private static readonly ushort[] IslandIndices = [0, 1, 2, 3, 4, 5, 6, 7, 8];

        [Test]
        public void ChartMasks_PackIslandsIntoACanvasSmallerThanTheBoundingBox()
        {
            const int cells = 64;
            const int unit = 8;
            var grid = new bool[cells * cells];
            void Fill(int x0, int y0, int x1, int y1)
            {
                for (var y = y0; y <= y1; y++)
                    for (var x = x0; x <= x1; x++)
                        grid[y * cells + x] = true;
            }

            Fill(0, 0, 3, 3);
            Fill(60, 60, 63, 63);
            Fill(30, 5, 30, 5);
            var entries = new List<PackTextureAtlasBatchService.AtlasChartEntry>();
            var chartOfCell = new int[cells * cells];

            PackTextureAtlasBatchService.AddAtlasChartEntries(7, grid, cells, cells, chartOfCell, entries);

            Assert.That(entries, Has.Count.EqualTo(3));
            Assert.That(entries.All(entry => entry.SourceId == 7), Is.True);
            // Every island grows by one cell on each side (the gutter).
            Assert.That(entries.Select(e => (e.Mask.Width, e.Mask.Height)).OrderBy(x => x.Width),
                Is.EqualTo(new[] { (3, 3), (6, 6), (6, 6) }));
            Assert.That(chartOfCell.Where(x => x >= 0).Distinct().Count(), Is.EqualTo(3));

            var masks = entries.Select(entry => entry.Mask).ToList();
            var found = SharedRepackMaskPacker.TryPackMinimumTrimmedCanvas(
                masks, unit, 1024, 1024, (right, bottom) => (right, bottom), 16, 512L * 512,
                new SharedRepackSimBudget(1_000_000), out var width, out var height, out var positions);

            Assert.That(found, Is.True);
            Assert.That((long)width * height, Is.LessThan(512L * 512 / 4), "the bounding box covers the whole texture");
            var occupied = new HashSet<(int X, int Y)>();
            for (var index = 0; index < masks.Count; index++)
            {
                for (var y = 0; y < masks[index].Height; y++)
                {
                    for (var x = 0; x < masks[index].Width; x++)
                    {
                        if (!masks[index].Get(x, y))
                            continue;
                        Assert.That(occupied.Add((positions[index].X / unit + x, positions[index].Y / unit + y)), Is.True, "masks overlap");
                    }
                }
            }
        }

        [Test]
        public void ChartPlan_PlacesIslandsInASmallerExactCanvasAndKeepsEveryTexel()
        {
            var state = NewState(PackOptimizerAtlasLayout.Charts);
            var (candidate, model) = NewCandidate(0, IslandUvs, IslandIndices);
            var bbox = CreatePlan(NewState(PackOptimizerAtlasLayout.Bbox), candidate);
            var original = model.Mesh.VertexList.Select(v => v.Uv).ToArray();

            var (batch, plan) = CreatePlan(state, candidate);

            Assert.That(GetChart(bbox.Batch), Is.Null);
            Assert.That(bbox.Plan.ExactCanvas, Is.False);
            var chart = GetChart(batch);
            Assert.That(chart, Is.Not.Null, "the islands do not need the whole texture");
            Assert.That(plan.ExactCanvas, Is.True);
            Assert.That((long)plan.Width * plan.Height, Is.LessThan((long)bbox.Plan.Width * bbox.Plan.Height / 4));
            Assert.That(plan.Width % 8, Is.Zero);
            Assert.That(plan.Height % 8, Is.Zero);

            var mappingByMesh = (System.Collections.IDictionary)batch.GetType()
                .GetProperty("MappingByMesh", AnyInstance)!.GetValue(batch)!;
            var mapping = mappingByMesh.Values.Cast<object>().Single();
            StaticMethod("RemapCandidateUvsToCharts").Invoke(null, [candidate, mapping, chart, plan]);

            // Each vertex lands inside a placed rectangle of the source it came from, on the same texel.
            for (var vertex = 0; vertex < original.Length; vertex++)
            {
                var oldX = original[vertex].X * TextureSize;
                var oldY = original[vertex].Y * TextureSize;
                var newUv = model.Mesh.VertexList[vertex].Uv;
                var newX = newUv.X * plan.Width;
                var newY = newUv.Y * plan.Height;
                Assert.That(newX, Is.InRange(0, plan.Width));
                Assert.That(newY, Is.InRange(0, plan.Height));
                Assert.That(
                    plan.Placements.Any(p =>
                        oldX >= p.CropX && oldX <= p.CropX + p.CropWidth &&
                        oldY >= p.CropY && oldY <= p.CropY + p.CropHeight &&
                        Math.Abs(p.DestinationX + oldX - p.CropX - newX) < 0.01 &&
                        Math.Abs(p.DestinationY + oldY - p.CropY - newY) < 0.01),
                    Is.True,
                    $"vertex {vertex} does not sample its own texel");
            }

            // A triangle keeps its shape: all three vertices of an island moved by the same translation.
            for (var island = 0; island < 3; island++)
            {
                var deltas = Enumerable.Range(island * 3, 3).Select(vertex => (
                    X: model.Mesh.VertexList[vertex].Uv.X * plan.Width - original[vertex].X * TextureSize,
                    Y: model.Mesh.VertexList[vertex].Uv.Y * plan.Height - original[vertex].Y * TextureSize)).ToList();
                Assert.That(deltas.All(d => Math.Abs(d.X - deltas[0].X) < 0.01 && Math.Abs(d.Y - deltas[0].Y) < 0.01), Is.True);
            }
        }

        [Test]
        public void ChartPlan_KeepsTheBoundingBoxWhenChartsAreNotSmaller()
        {
            var state = NewState(PackOptimizerAtlasLayout.Charts);
            // 1008 of 1024 texels used: the rectangle (crop + 8 padding per side) is exactly 1024 and a
            // power of two, the chart canvas (one 8-texel gutter cell per side) is the same size.
            const float low = 8f / 1024;
            const float high = 1016f / 1024;
            (float U, float V)[] uvs = [(low, low), (high, low), (low, high), (high, high)];
            var (candidate, _) = NewCandidate(0, uvs, [0, 1, 2, 1, 3, 2]);

            var (batch, plan) = CreatePlan(state, candidate);

            Assert.That(GetChart(batch), Is.Null, "equal canvases keep the rectangle layout");
            Assert.That(plan.ExactCanvas, Is.False);
            Assert.That(plan.Placements, Has.Count.EqualTo(1));
        }

        [Test]
        public void BboxLayout_NeverBuildsChartPlans()
        {
            var (candidate, _) = NewCandidate(0, IslandUvs, IslandIndices);

            var (batch, plan) = CreatePlan(NewState(PackOptimizerAtlasLayout.Bbox), candidate);
            var estimate = CreatePlan(NewState(PackOptimizerAtlasLayout.ChartsEstimate), candidate);

            Assert.That(GetChart(batch), Is.Null);
            Assert.That(plan.ExactCanvas, Is.False);
            // ChartsEstimate prices with charts but builds the rectangle plan.
            Assert.That(GetChart(estimate.Batch), Is.Null);
            Assert.That(estimate.Plan.Width, Is.EqualTo(plan.Width));
            Assert.That(estimate.Plan.Height, Is.EqualTo(plan.Height));
        }

        [Test]
        public void ChartPricing_IsBelowTheRectanglePriceForIslands()
        {
            var state = NewState(PackOptimizerAtlasLayout.ChartsEstimate);
            var (candidate, _) = NewCandidate(0, IslandUvs, IslandIndices);
            var list = Activator.CreateInstance(typeof(List<>).MakeGenericType(Nested("AtlasCandidate")))!;
            ((System.Collections.IList)list).Add(candidate);
            long bytes = 0;
            object?[] arguments = [state, list, bytes, null];

            var ok = (bool)ServiceType.GetMethods(AnyStatic)
                .Single(m => m.Name == "TryGetGeneratedAtlasBcnCost" && m.GetParameters().Length == 4)
                .Invoke(null, arguments)!;
            var chartBytes = (long)arguments[2]!;
            var bboxState = NewState(PackOptimizerAtlasLayout.Bbox);
            object?[] bboxArguments = [bboxState, list, bytes, null];
            _ = ServiceType.GetMethods(AnyStatic)
                .Single(m => m.Name == "TryGetGeneratedAtlasBcnCost" && m.GetParameters().Length == 4)
                .Invoke(null, bboxArguments);

            Assert.That(ok, Is.True);
            Assert.That(chartBytes, Is.GreaterThan(0));
            Assert.That(chartBytes, Is.LessThan((long)bboxArguments[2]! / 4));
        }
    }
}
