#if FBF_NDMF
using System.Collections.Generic;
using nadena.dev.ndmf.preview;
using Triturbo.FaceBlendShapeFix.Runtime;
using UnityEditor;
using UnityEngine;

namespace Triturbo.FaceBlendShapeFix
{
    [InitializeOnLoad]
    internal static class FaceBlendShapeFixPreviewState
    {
        internal static readonly PublishedValue<bool> PassivePreviewEnabled =
            new(FaceBlendShapeFixEditorSettings.PassivePreviewEnabled);
        internal static readonly PublishedValue<int> ExplicitPreviewTargetVersion = new(0);

        internal static readonly PublishedValue<int> ExplicitPreviewActiveVersion = new(0);
        internal static readonly HashSet<FaceBlendShapeFixComponent> Active = new();

        static FaceBlendShapeFixPreviewState()
        {
            FaceBlendShapeFixEditorSettings.PassivePreviewEnabledChanged += enabled =>
            {
                if (PassivePreviewEnabled.Value != enabled) PassivePreviewEnabled.Value = enabled;
            };
            FaceBlendShapeFixComponent.PreviewTargetChanged += TargetChanged;
            FaceBlendShapeFixComponent.PreviewWeightChanged += component =>
            {
                if (Active.Contains(component)) SceneView.RepaintAll();
            };
            // Unity can restore a private preview request during script hot reload.
            EditorApplication.update += Update;
            EditorApplication.delayCall += RestoreRequests;
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.ExitingEditMode) Stop();
                if (state == PlayModeStateChange.EnteredEditMode) RestoreRequests();
            };
        }

        private static void RestoreRequests()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            foreach (var component in Object.FindObjectsByType<FaceBlendShapeFixComponent>(FindObjectsSortMode.None))
                if (IsPreviewing(component)) TargetChanged(component);
        }

        private static bool IsPreviewing(FaceBlendShapeFixComponent c) =>
            c != null && c.TryGetPreviewRequest(out var req) && req.IsPreviewEnable && req.Target != null;

        private static void TargetChanged(FaceBlendShapeFixComponent component)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            bool changed = IsPreviewing(component) ? Active.Add(component) : Active.Remove(component);
            if (changed) ExplicitPreviewActiveVersion.Value++;
            ExplicitPreviewTargetVersion.Value++;
            SceneView.RepaintAll();
        }

        private static void Update()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            if (Active.Count > 0 && Active.RemoveWhere(c => !IsPreviewing(c)) > 0)
            {
                ExplicitPreviewActiveVersion.Value++;
                ExplicitPreviewTargetVersion.Value++;
            }
        }

        private static void Stop()
        {
            Active.Clear();
            ExplicitPreviewActiveVersion.Value++;
            ExplicitPreviewTargetVersion.Value++;
            SceneView.RepaintAll();
        }

        internal static SkinnedMeshRenderer ObserveTargetRenderer(ComputeContext context, FaceBlendShapeFixComponent component)
        {
            ObserveHierarchy(context, component.transform);
            context.Observe(component, c => c.m_TargetRendererReference?.referencePath);
            context.Observe(component, c => c.m_TargetRendererReference?.TargetObject);
            var renderer = context.Observe(component, c => c.TargetRenderer);
            if (renderer != null) ObserveHierarchy(context, renderer.transform);
            return renderer;
        }

        private static void ObserveHierarchy(ComputeContext context, Transform transform)
        {
            foreach (var ancestor in context.ObservePath(transform))
                context.Observe(ancestor.gameObject, obj => obj.name);
        }
    }
}
#endif
