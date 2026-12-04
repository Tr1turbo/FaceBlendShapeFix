using System;
using UnityEditor;
using UnityEngine;

namespace Triturbo.FaceBlendShapeFix
{
    internal static class FaceBlendShapeFixEditorSettings
    {
        private const string PassivePreviewPrefKey = "triturbo.face-blendshape-fix.passive-preview-enabled";
        private const string EnableBlendDataScrollPrefKey = "triturbo.face-blendshape-fix.enable-blend-data-scroll";
        private const string BlendDataScrollHeightPrefKey = "triturbo.face-blendshape-fix.blend-data-scroll-height";
        private const string EnableDefinitionScrollPrefKey = "triturbo.face-blendshape-fix.enable-definition-scroll";
        private const string DefinitionScrollHeightPrefKey = "triturbo.face-blendshape-fix.definition-scroll-height";
        private const string DefinitionThumbnailsEnabledPrefKey = "triturbo.face-blendshape-fix.definition-thumbnails-enabled";
        private const string DefinitionThumbnailShowHeatmapPrefKey = "triturbo.face-blendshape-fix.definition-thumbnail-show-heatmap";
        private const string DefinitionThumbnailFramingModePrefKey = "triturbo.face-blendshape-fix.definition-thumbnail-framing-mode";
        private const float DefaultBlendDataScrollHeight = 240f;
        private const float DefaultDefinitionScrollHeight = 360f;
        internal const float MinimumBlendDataScrollHeight = 64f;
        internal const float MinimumDefinitionScrollHeight = 120f;

        internal static event Action<bool> PassivePreviewEnabledChanged;

        internal static bool PassivePreviewEnabled
        {
            get => EditorPrefs.GetBool(PassivePreviewPrefKey, true);
            set
            {
                if (value == PassivePreviewEnabled) return;
                EditorPrefs.SetBool(PassivePreviewPrefKey, value);
                PassivePreviewEnabledChanged?.Invoke(value);
            }
        }

        internal static bool BlendDataScrollEnabled
        {
            get => EditorPrefs.GetBool(EnableBlendDataScrollPrefKey, true);
            set => EditorPrefs.SetBool(EnableBlendDataScrollPrefKey, value);
        }

        internal static float BlendDataScrollHeight
        {
            get => Mathf.Max(
                MinimumBlendDataScrollHeight,
                EditorPrefs.GetFloat(BlendDataScrollHeightPrefKey, DefaultBlendDataScrollHeight));
            set => EditorPrefs.SetFloat(
                BlendDataScrollHeightPrefKey,
                Mathf.Max(MinimumBlendDataScrollHeight, value));
        }

        internal static bool DefinitionScrollEnabled
        {
            get => EditorPrefs.GetBool(EnableDefinitionScrollPrefKey, false);
            set => EditorPrefs.SetBool(EnableDefinitionScrollPrefKey, value);
        }

        internal static float DefinitionScrollHeight
        {
            get => Mathf.Max(
                MinimumDefinitionScrollHeight,
                EditorPrefs.GetFloat(DefinitionScrollHeightPrefKey, DefaultDefinitionScrollHeight));
            set => EditorPrefs.SetFloat(
                DefinitionScrollHeightPrefKey,
                Mathf.Max(MinimumDefinitionScrollHeight, value));
        }

        internal static bool DefinitionThumbnailsEnabled
        {
            get => EditorPrefs.GetBool(DefinitionThumbnailsEnabledPrefKey, true);
            set => EditorPrefs.SetBool(DefinitionThumbnailsEnabledPrefKey, value);
        }

        internal static bool DefinitionThumbnailShowHeatmap
        {
            get => EditorPrefs.GetBool(DefinitionThumbnailShowHeatmapPrefKey, false);
            set => EditorPrefs.SetBool(DefinitionThumbnailShowHeatmapPrefKey, value);
        }

        internal static int DefinitionThumbnailFramingMode
        {
            get => Mathf.Clamp(EditorPrefs.GetInt(DefinitionThumbnailFramingModePrefKey, 0), 0, 2);
            set => EditorPrefs.SetInt(DefinitionThumbnailFramingModePrefKey, Mathf.Clamp(value, 0, 2));
        }

        internal static GUIContent PassivePreviewContent => Localization.G("editor.preview.passive_preview");
        internal static GUIContent BlendDataScrollEnabledContent => Localization.G("editor.blend_data_scroll_enabled");
        internal static GUIContent BlendDataScrollHeightContent => Localization.G("editor.blend_data_scroll_height");
        internal static GUIContent DefinitionScrollEnabledContent => Localization.G("editor.definition_scroll_enabled");
        internal static GUIContent DefinitionScrollHeightContent => Localization.G("editor.definition_scroll_height");
    }
}
