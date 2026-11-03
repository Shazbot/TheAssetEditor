using System.Collections;
using System.Reflection;
using System.Xml;
using Editors.PackOptimizer.Core;
using Moq;
using Shared.Core.PackFiles;
using Shared.Core.PackFiles.Models;
using Shared.GameFormats.RigidModel;
using Shared.GameFormats.RigidModel.MaterialHeaders;

namespace Test.PackOptimizer.Core
{
    // ChargeAtlasForLostRepack: the atlas value gate pays for the repack saving it destroys.
    public class PackTextureAtlasRepackChargeTests
    {
        private const BindingFlags AnyInstance =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags AnyStatic =
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const long Mib = 1024 * 1024;
        private static readonly Type ServiceType = typeof(PackTextureAtlasBatchService);

        private static Type Nested(string name)
            => ServiceType.GetNestedType(name, BindingFlags.NonPublic | BindingFlags.Public)
               ?? throw new InvalidOperationException(name);

        private static MethodInfo StaticMethod(string name)
            => ServiceType.GetMethod(name, AnyStatic)
               ?? throw new InvalidOperationException(name);

        private static PackTextureAtlasBatchService.AtlasRepackLossIndex Index(
            params (string Texture, long Bytes, string[] Rigids)[] textures)
            => new(textures.Select(texture => new PackTextureAtlasBatchService.AtlasRepackLossTexture(
                texture.Texture,
                texture.Bytes,
                texture.Rigids.ToHashSet(StringComparer.OrdinalIgnoreCase))));

        // ---- the lost-repack computation ------------------------------------------------------

        [Test]
        public void Loss_IsTheSavingOfEveryTextureAUsedChangedRigidUses()
        {
            var index = Index(
                ("t1", 100, ["a", "b"]),
                ("t2", 50, ["c"]),
                ("t3", 10, ["a"]));

            var loss = PackTextureAtlasBatchService.CalculateAtlasRepackLoss(
                index, ["a"], _ => false, _ => 1.0);

            // t1 is lost even though rigid b stays unchanged: a changed rigid keeps naming t1.
            Assert.That(loss.Bytes, Is.EqualTo(110));
            Assert.That(loss.Textures, Is.EqualTo(new[] { "t1", "t3" }));
            Assert.That(loss.RigidCount, Is.EqualTo(1));
        }

        [Test]
        public void Loss_CountsATextureOnceWhenSeveralChangedRigidsUseIt()
        {
            var index = Index(("t1", 100, ["a", "b"]));

            var loss = PackTextureAtlasBatchService.CalculateAtlasRepackLoss(
                index, ["a", "b"], _ => false, _ => 1.0);

            Assert.That(loss.Bytes, Is.EqualTo(100));
            Assert.That(loss.RigidCount, Is.EqualTo(2));
        }

        [Test]
        public void Loss_DoesNotChargeATextureTheAtlasRetiresOrAnEarlierBatchPaidFor()
        {
            var index = Index(("t1", 100, ["a"]), ("t2", 40, ["a"]), ("t3", 7, ["a"]));
            var retired = new HashSet<string> { "t1" };
            var charged = new HashSet<string> { "t2" };

            var loss = PackTextureAtlasBatchService.CalculateAtlasRepackLoss(
                index,
                ["a"],
                texture => retired.Contains(texture) || charged.Contains(texture),
                _ => 1.0);

            Assert.That(loss.Textures, Is.EqualTo(new[] { "t3" }));
            Assert.That(loss.Bytes, Is.EqualTo(7));
        }

        [Test]
        public void Loss_ScenarioShareWeightsEachTextureByItsResidentProbability()
        {
            var index = Index(("t1", 100, ["a"]), ("t2", 100, ["a"]));

            var loss = PackTextureAtlasBatchService.CalculateAtlasRepackLoss(
                index, ["a"], _ => false, texture => texture == "t1" ? 0.5 : 0.0);

            Assert.That(loss.Bytes, Is.EqualTo(200));
            Assert.That(loss.ExpectedBytes, Is.EqualTo(50).Within(1e-9));
        }

        [Test]
        public void Loss_ScaleMultipliesTheGlobalAndTheScenarioBytes()
        {
            var index = Index(("t1", 100, ["a"]), ("t2", 50, ["a"]));

            var unscaled = PackTextureAtlasBatchService.CalculateAtlasRepackLoss(
                index, ["a"], _ => false, _ => 0.5);
            var scaled = PackTextureAtlasBatchService.CalculateAtlasRepackLoss(
                index, ["a"], _ => false, _ => 0.5, 0.5);

            Assert.That(unscaled.Bytes, Is.EqualTo(150));
            Assert.That(scaled.Bytes, Is.EqualTo(75));
            Assert.That(scaled.ExpectedBytes, Is.EqualTo(unscaled.ExpectedBytes * 0.5).Within(1e-9));
            Assert.That(PackTextureAtlasBatchService.ScaleAtlasRepackBytes(1001, 1.0), Is.EqualTo(1001));
            Assert.That(PackTextureAtlasBatchService.ScaleAtlasRepackBytes(1001, 0.25), Is.EqualTo(250));
        }

        [Test]
        public void Loss_IsZeroWhenNoChangedRigidIsInTheIndex()
        {
            var loss = PackTextureAtlasBatchService.CalculateAtlasRepackLoss(
                Index(("t1", 100, ["a"])), ["zzz"], _ => false, _ => 1.0);

            Assert.That(loss.Bytes, Is.Zero);
            Assert.That(loss.Textures, Is.Empty);
        }

        // ---- the gate cost and decision --------------------------------------------------------

        private static double Chargeable(double generated, double retired, double lost)
            => (double)StaticMethod("GetChargeableAtlasValueGateBytesWithRepack")
                .Invoke(null, [generated, retired, lost])!;

        [Test]
        public void GateCost_AddsTheLostRepackAfterTheRetirementClamp()
        {
            Assert.That(Chargeable(10 * Mib, 4 * Mib, 3 * Mib), Is.EqualTo(9 * Mib));
            // A batch that retires more than it generates still pays for the repack it destroys.
            Assert.That(Chargeable(10 * Mib, 20 * Mib, 3 * Mib), Is.EqualTo(3 * Mib));
            Assert.That(Chargeable(10 * Mib, 4 * Mib, 0), Is.EqualTo(6 * Mib));
        }

        private static string Decide(double expectedDraws, double generated, double retired, double lost)
        {
            var global = Chargeable(generated, retired, lost);
            var expected = Chargeable(generated, retired, lost);
            return StaticMethod("EvaluateAtlasValueGateBudget").Invoke(
                null,
                [true, 0, expectedDraws, global, expected, 0.0, 0.0, 0.0])!.ToString()!;
        }

        [Test]
        public void Gate_RejectsABatchWhoseLostRepackExceedsItsCredit()
        {
            // 2 scenario draws buy 0.5 MiB at 0.25 MiB per draw; a 0.4 MiB atlas passes alone.
            Assert.That(Decide(2.0, Mib * 0.4, 0, 0), Is.EqualTo("Accept"));
            Assert.That(Decide(2.0, Mib * 0.4, 0, Mib * 0.2), Is.EqualTo("ScenarioBudgetExceeded"));
            // The credit can also absorb the lost repack.
            Assert.That(Decide(4.0, Mib * 0.4, 0, Mib * 0.2), Is.EqualTo("Accept"));
        }

        private static object Estimate(long lostBytes, double expectedLost, params string[] textures)
        {
            var type = Nested("AtlasValueGateResidencyEstimate");
            var constructor = type.GetConstructors(AnyInstance).Single(c => c.GetParameters().Length > 1);
            var arguments = constructor.GetParameters().Select(parameter =>
            {
                switch (parameter.Name)
                {
                    case "LostRepackBytes": return (object?)lostBytes;
                    case "ExpectedArmyLostRepackBytes": return expectedLost;
                    case "LostRepackTextures": return textures;
                    case "LostRepackRigidCount": return 1;
                }

                if (parameter.ParameterType.IsGenericType &&
                    parameter.ParameterType.GetGenericTypeDefinition() == typeof(HashSet<>))
                {
                    return Activator.CreateInstance(parameter.ParameterType);
                }

                if (parameter.ParameterType == typeof(IReadOnlyList<string>))
                    return Array.Empty<string>();
                if (parameter.ParameterType.IsGenericType &&
                    parameter.ParameterType.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
                {
                    return Array.CreateInstance(parameter.ParameterType.GetGenericArguments()[0], 0);
                }

                return parameter.ParameterType.IsValueType
                    ? Activator.CreateInstance(parameter.ParameterType)
                    : null;
            }).ToArray();
            return constructor.Invoke(arguments);
        }

        private static object NewState(IPackFileContainer? source = null)
        {
            source ??= new Mock<IPackFileContainer>().Object;
            return Nested("BatchState").GetConstructors(AnyInstance).Single().Invoke(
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
        }

        private static void Set(object state, string property, object value)
            => state.GetType().GetProperty(property, AnyInstance)!.SetValue(state, value);

        private static T Get<T>(object state, string property)
            => (T)state.GetType().GetProperty(property, AnyInstance)!.GetValue(state)!;

        [Test]
        public void ChargeFlip_IsReportedOnlyWhenTheChargeAloneDecidedTheRejection()
        {
            var state = NewState();
            Set(state, "ChargeAtlasForLostRepack", true);
            var estimate = Estimate(Mib, 0.5 * Mib, "t1");
            var describe = StaticMethod("DescribeAtlasRepackChargeFlip");

            var flipped = (string)describe.Invoke(state, [state, estimate, new Func<double, double, bool>((_, _) => true)])!;
            var notFlipped = (string)describe.Invoke(state, [state, estimate, new Func<double, double, bool>((_, _) => false)])!;
            var noCharge = (string)describe.Invoke(
                null, [state, Estimate(0, 0), new Func<double, double, bool>((_, _) => true)])!;

            Assert.That(flipped, Does.Contain(PackTextureAtlasBatchService.AtlasRepackChargeRejectionMarker));
            Assert.That(notFlipped, Is.Empty);
            Assert.That(noCharge, Is.Empty);
            Assert.That(Get<int>(state, "AtlasRepackChargeDecisionFlips"), Is.EqualTo(1));
        }

        [Test]
        public void Accepting_ChargesATextureOnce_AndTheUndoGivesItBack()
        {
            var state = NewState();
            Set(state, "ChargeAtlasForLostRepack", true);
            Set(state, "AtlasRepackLossIndex", Index(("t1", 100, ["a"]), ("t2", 30, ["b"])));
            var candidateType = Nested("AtlasCandidate");
            var batch = Activator.CreateInstance(typeof(List<>).MakeGenericType(candidateType))!;
            var record = StaticMethod("RecordAtlasRepackChargeAccepted");
            var undo = StaticMethod("UndoAtlasRepackCharge");

            var first = record.Invoke(null, [state, batch, Estimate(130, 100, "t1", "t2")]);
            // A second batch whose standalone estimate predates the first still names t1.
            var second = record.Invoke(null, [state, batch, Estimate(100, 80, "t1")]);

            Assert.That(first, Is.Not.Null);
            Assert.That(second, Is.Null, "t1 was already charged");
            Assert.That(Get<long>(state, "AtlasRepackChargedBytesAccepted"), Is.EqualTo(130));
            Assert.That(Get<HashSet<string>>(state, "AtlasRepackChargedTextures"), Has.Count.EqualTo(2));

            undo.Invoke(null, [state, first]);
            Assert.That(Get<long>(state, "AtlasRepackChargedBytesAccepted"), Is.Zero);
            Assert.That(Get<HashSet<string>>(state, "AtlasRepackChargedTextures"), Is.Empty);
        }
    }
}
