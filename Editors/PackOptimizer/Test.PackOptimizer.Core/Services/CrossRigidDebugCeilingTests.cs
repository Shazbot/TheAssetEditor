using Editors.PackOptimizer.Core;

namespace Test.PackOptimizer.Core.Services
{
    public class CrossRigidDebugCeilingTests
    {
        [Test]
        public void CeilingMode_IsOffByDefault()
        {
            Assert.That(CrossRigidDebugCeiling.Enabled, Is.False);
            Assert.That(CrossRigidDebugCeiling.UnitKeys, Is.Empty);
            Assert.That(CrossRigidDebugCeiling.ListPath, Is.Null);
        }
    }
}
