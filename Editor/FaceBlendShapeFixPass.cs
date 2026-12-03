#if FBF_NDMF
using System.Collections.Generic;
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
            var groups = new Dictionary<SkinnedMeshRenderer, List<FaceBlendShapeFixComponent>>();
            foreach (var component in context.AvatarRootTransform.GetComponentsInChildren<FaceBlendShapeFixComponent>(true))
            {
                if (component == null || !component.isActiveAndEnabled) continue;
                var renderer = component.TargetRenderer;
                if (renderer == null || renderer.sharedMesh == null) continue;

                if (!groups.TryGetValue(renderer, out var group))
                {
                    group = new List<FaceBlendShapeFixComponent>();
                    groups.Add(renderer, group);
                }
                group.Add(component);
            }

            foreach (var pair in groups)
            {
                var renderer = pair.Key;
                var bakedMesh = MeshBlendShapeProcessor.BakeCorrectedShapes(renderer.sharedMesh, renderer, pair.Value);
                if (bakedMesh != null) renderer.sharedMesh = bakedMesh;
            }
        }
    }
}
#endif
