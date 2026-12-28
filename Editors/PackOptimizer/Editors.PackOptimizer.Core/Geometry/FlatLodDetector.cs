using Shared.GameFormats.RigidModel;

namespace Editors.PackOptimizer.Core
{
    /// <summary>
    /// Finds LOD chains that were never reduced: every LOD 1+ has about as many triangles as LOD0 (typically plain
    /// copies of it). These follow no editor schedule, so <see cref="EditorLodDetector"/> does not report them.
    /// </summary>
    public static class FlatLodDetector
    {
        /// <summary>With two LODs an unreduced second one is too weak a sign of a broken chain.</summary>
        public const int MinimumLods = 3;
        /// <summary>Small props are legitimately not reduced, and there is nothing to gain from them.</summary>
        public const int MinimumLod0Triangles = 300;
        /// <summary>CA's own LODs always shrink by far more than this, so a LOD within 5 % of LOD0 was not reduced.</summary>
        public const int TolerancePercent = 5;

        public static bool IsFlat(RmvFile rigid)
        {
            ArgumentNullException.ThrowIfNull(rigid);
            if (rigid.ModelList is not { Length: >= MinimumLods })
                return false;

            var lod0Triangles = Triangles(rigid.ModelList[0]);
            if (lod0Triangles < MinimumLod0Triangles)
                return false;

            // Integer comparison so that exactly 95 % and 105 % count.
            return rigid.ModelList.Skip(1).All(lod =>
            {
                var percentTimesLod0 = Triangles(lod) * 100;
                return percentTimesLod0 >= lod0Triangles * (100 - TolerancePercent) &&
                       percentTimesLod0 <= lod0Triangles * (100 + TolerancePercent);
            });
        }

        private static long Triangles(RmvModel[] lod) => lod.Sum(model => (long)model.Mesh.IndexList.Length / 3);
    }
}
