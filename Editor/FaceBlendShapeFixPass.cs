#if FBF_NDMF
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using Triturbo.FaceBlendShapeFix.Runtime;
using UnityEngine;

namespace Triturbo.FaceBlendShapeFix
{
    public class FaceBlendShapeFixPass : Pass<FaceBlendShapeFixPass>
    {
        public override string DisplayName => "Face BlendShape Fix";

        protected override void Execute(BuildContext context)
        {
            var ordered = context.AvatarRootTransform.GetComponentsInChildren<FaceBlendShapeFixComponent>(true)
                .Where(c => c && c.enabled && c.gameObject.activeInHierarchy).Select(c => (c.TargetRenderer, c));
            foreach (var group in BlendShapeFixPlan.GroupComponents(ordered))
            {
                var renderer = group.Key;
                var conflicts = new List<(string Shape, List<FaceBlendShapeFixComponent> Overridden, FaceBlendShapeFixComponent Winner)>();
                var plan = BlendShapeFixPlan.Resolve(renderer.sharedMesh, renderer, group.ToArray(), conflicts: conflicts);
                foreach (var (shape, overridden, winner) in conflicts)
                {
                    var args = new object[overridden.Count + 6];
                    args[0] = shape;
                    args[1] = renderer.name;
                    args[2] = string.Join(", ", overridden.Select(c => c.name));
                    args[3] = winner.name;
                    for (int i = 0; i < overridden.Count; i++) args[4 + i] = overridden[i];
                    args[4 + overridden.Count] = renderer;
                    args[5 + overridden.Count] = winner;
                    ErrorReport.ReportError(Localization.ConsoleLocalizer, ErrorSeverity.Information,
                        "build.duplicate_target_shape", args);
                }
                var bakedMesh = MeshBlendShapeProcessor.BakeCorrectedShapes(renderer.sharedMesh, plan);
                if (bakedMesh != null) renderer.sharedMesh = bakedMesh;
            }
        }
    }
}
#endif
