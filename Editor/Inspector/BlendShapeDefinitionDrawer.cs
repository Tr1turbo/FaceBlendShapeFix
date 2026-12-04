using System;
using System.Collections.Generic;
using System.Reflection;
using Triturbo.FaceBlendShapeFix.Runtime;
using UnityEditor;
using UnityEngine;
using L = Triturbo.FaceBlendShapeFix.Localization;

namespace Triturbo.FaceBlendShapeFix.Inspector
{
    internal sealed class BlendShapeDefinitionDrawer
    {
        private enum DefinitionFilter
        {
            All = 0,
            Eyes = 1,
            Mouth = 2,
            Unset = 3,
            Protected = 4
        }

        private static GUIContent SetAllZeroContent => L.G("editor.blend_data.zero_all");
        private static GUIContent SetAllOneContent => L.G("editor.blend_data.max_all");
        private static GUIContent SetNonZeroOneContent => L.G("editor.blend_data.non_zero_to_one");
        private static GUIContent AutoCalculateContent => L.G("editor.blend_data.auto_calculate");

        private static GUIContent LinkedIcon => EditorGUIUtility.IconContent("Linked");
        private static GUIContent UnlinkedIcon => EditorGUIUtility.IconContent("UnLinked");

        private static string ThumbnailToggleLabel => L.Get("editor.definition.preview.toggle");
        private static string HeatmapToggleLabel => L.Get("editor.definition.preview.heatmap");
        private static string RefreshThumbnailsLabel => L.Get("editor.definition.preview.refresh");

        private const float ThumbnailSize = 78f;
        private const float ThumbnailSpacing = 8f;
        private const float LinkButtonWidth = 18f;
        private const float LinkButtonGap = 3f;
        private static readonly Color ThumbnailHoverBorderColor = new Color(0.35f, 0.7f, 1f, 0.85f);
        private static readonly Color WeightBadgeBgDark = new Color(1f, 1f, 1f, 0.12f);
        private static readonly Color WeightBadgeBgLight = new Color(0f, 0f, 0f, 0.08f);
        private static readonly Color DividerColorDark = new Color(0.14f, 0.14f, 0.14f, 0.65f);
        private static readonly Color DividerColorLight = new Color(0f, 0f, 0f, 0.12f);
        private static readonly Color FrameBorderDark = new Color(0.14f, 0.14f, 0.14f, 1f);
        private static readonly Color FrameBorderLight = new Color(0.55f, 0.55f, 0.55f, 1f);
        private static readonly Color ListBgDark = new Color(0.255f, 0.255f, 0.255f, 1f);
        private static readonly Color ListBgLight = new Color(0.84f, 0.84f, 0.84f, 1f);
        private static readonly Color PopupBgDark = new Color(0.22f, 0.22f, 0.22f, 1f);
        private static readonly Color PopupBgLight = new Color(0.76f, 0.76f, 0.76f, 1f);
        private static readonly Color FilterTabActiveDark = new Color(0.32f, 0.32f, 0.32f, 1f);
        private static readonly Color FilterTabActiveLight = new Color(0.92f, 0.92f, 0.92f, 1f);
        private static readonly Color FilterTabInactiveDark = new Color(0.22f, 0.22f, 0.22f, 1f);
        private static readonly Color FilterTabInactiveLight = new Color(0.78f, 0.78f, 0.78f, 1f);

        private readonly FaceBlendShapeFixEditor editor;
        private readonly List<int> activeDefinitionIndices = new List<int>();
        private readonly List<int> visibleDefinitionIndices = new List<int>();
        private readonly List<(int arrayIndex, int meshIndex)> _indexedScratch = new List<(int, int)>();
        private readonly HashSet<string> _splitEyeShapeNames = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _meshShapeIndexCache = new Dictionary<string, int>(StringComparer.Ordinal);
        private Mesh _cachedIndexMesh;
        private bool _canAutoCalculateCached;

        private SerializedProperty definitionsProperty;
        private BlendShapeThumbnailPreviewer _thumbnailPreviewer;
        private string _hoveredThumbnailShapeName;
        private string _searchQuery = string.Empty;
        private DefinitionFilter _activeFilter = DefinitionFilter.All;
        private int _countAll;
        private int _countEyes;
        private int _countMouth;
        private int _countUnset;
        private int _countProtected;
        private static GUIStyle _badgeStyle;
        private static GUIStyle _placeholderStyle;
        private static GUIStyle _zeroMarginVerticalStyle;
        private static GUIStyle _listBodyStyle;
        private static GUIStyle _flatToolbarStyle;
        private static GUIStyle _filterTabLabelStyle;

        private Vector2 _scrollPosition;
        private Vector2 _lastScrollPosition;
        private readonly List<float> _visibleElementHeights = new List<float>();
        private float _frozenClipMinY = float.NegativeInfinity;
        private float _frozenClipMaxY = float.PositiveInfinity;
        private bool _frozenOuterVisible = true;
        private bool _hasFrozenClip;

        private static readonly Func<Rect> GetGuiClipVisibleRect = CreateGuiClipVisibleRectDelegate();

        internal static bool TryGetVisibleRect(out Rect visibleRect)
        {
            if (GetGuiClipVisibleRect != null)
            {
                visibleRect = GetGuiClipVisibleRect();
                return visibleRect.height > 0f;
            }

            visibleRect = default;
            return false;
        }

        private static Func<Rect> CreateGuiClipVisibleRectDelegate()
        {
            try
            {
                Type guiClipType = typeof(GUI).Assembly.GetType("UnityEngine.GUIClip");
                PropertyInfo prop = guiClipType?.GetProperty("visibleRect", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                MethodInfo getter = prop?.GetGetMethod(true);
                if (getter != null)
                {
                    return (Func<Rect>)Delegate.CreateDelegate(typeof(Func<Rect>), getter);
                }
            }
            catch
            {
                // Fallback to non-clipped drawing if internal API is unavailable
            }

            return null;
        }

        internal bool HasActiveDefinition => activeDefinitionIndices.Count > 0;

        public BlendShapeDefinitionDrawer(FaceBlendShapeFixEditor editor)
        {
            this.editor = editor;
        }

        public void Initialize(SerializedProperty property)
        {
            definitionsProperty = property;
        }

        public void Draw(HashSet<string> activeBlendShapes)
        {
            if (definitionsProperty == null)
            {
                return;
            }

            activeBlendShapes ??= new HashSet<string>();

            Rect rect = EditorGUILayout.GetControlRect();
            var label = EditorGUI.BeginProperty(rect, L.G("editor.blend_shape_definitions"), definitionsProperty);

            definitionsProperty.isExpanded = EditorGUI.BeginFoldoutHeaderGroup(rect, definitionsProperty.isExpanded, label);
            EditorGUI.EndProperty();
            if (definitionsProperty.isExpanded)
            {
                UpdateActiveIndices(activeBlendShapes);

                if (!HasValidTargetRenderer())
                {
                    EditorGUILayout.HelpBox(
                        L.Get("editor.blend_shape_definitions.help.no_renderer"),
                        MessageType.Warning);
                }
                else if (activeBlendShapes.Count == 0)
                {
                    EditorGUILayout.HelpBox(
                        L.Get("editor.blend_shape_definitions.help.no_active_blendshapes"),
                        MessageType.Info);
                }
                else if (activeDefinitionIndices.Count > 0)
                {
                    using (new EditorGUI.DisabledScope(editor == null || editor.component == null))
                    {
                        SyncThumbnailPreviewer();
                        if (Event.current == null || Event.current.type == EventType.Layout)
                        {
                            _canAutoCalculateCached = CanAutoCalculateDefinitions();
                        }

                        // Freeze filter membership while a slider drag or numeric text edit is active
                        // so a row cannot disappear mid-edit (e.g. dragging a weight out of "Unset").
                        bool isEditingControl = GUIUtility.hotControl != 0 || EditorGUIUtility.editingTextField;
                        if (!isEditingControl || visibleDefinitionIndices.Count == 0)
                        {
                            RebuildVisibleIndices();
                        }

                        EnsureLayoutStyles();

                        // Uniform spacing across all three rows
                        const float rowGap = 4f;
                        GUILayout.Space(rowGap);

                        // Row 1: Connected mini-button bulk actions
                        DrawDefinitionBulkButtons();
                        GUILayout.Space(rowGap);

                        // Row 2: Search bar
                        DrawSearchBar();
                        GUILayout.Space(rowGap);

                        // Row 3: Unified sharp-corner frame: Filter Tabs + List + Preview Bar (zero gaps)
                        Rect frameRect = EditorGUILayout.BeginVertical(_zeroMarginVerticalStyle);
                        DrawFilterTabs();
                        DrawDefinitionList();
                        DrawPreviewToolbar();
                        EditorGUILayout.EndVertical();

                        if (Event.current != null && Event.current.type == EventType.Repaint)
                        {
                            Color borderColor = EditorGUIUtility.isProSkin ? FrameBorderDark : FrameBorderLight;
                            DrawRectBorder(frameRect, borderColor, 1f);
                        }
                    }
                }
                else if (!CanAutoCalculateDefinitions())
                {
                    EditorGUILayout.HelpBox(
                        L.Get("editor.blend_shape_definitions.help.missing_reference_targets"),
                        MessageType.Warning);
                }
                else
                {
                    EditorGUILayout.HelpBox(
                        L.Get("editor.blend_shape_definitions.help.no_matching_definitions"),
                        MessageType.Info);
                }
            }
            EditorGUI.EndFoldoutHeaderGroup();
        }

        public void Reset()
        {
            activeDefinitionIndices.Clear();
            visibleDefinitionIndices.Clear();
            _indexedScratch.Clear();
            _splitEyeShapeNames.Clear();
            _meshShapeIndexCache.Clear();
            _cachedIndexMesh = null;
            _hasFrozenClip = false;
            definitionsProperty = null;
            _hoveredThumbnailShapeName = null;
            _searchQuery = string.Empty;
            _activeFilter = DefinitionFilter.All;
            _thumbnailPreviewer?.Dispose();
            _thumbnailPreviewer = null;
        }

        private int GetCachedMeshShapeIndex(Mesh mesh, string shapeName)
        {
            if (mesh == null || string.IsNullOrEmpty(shapeName))
            {
                return -1;
            }

            if (_cachedIndexMesh != mesh)
            {
                RebuildMeshShapeIndexCache(mesh);
            }

            if (_meshShapeIndexCache.TryGetValue(shapeName, out int index))
            {
                // Verify in O(1) in case the mesh's blendshapes were modified in-place.
                if (index >= 0 && index < mesh.blendShapeCount &&
                    string.Equals(mesh.GetBlendShapeName(index), shapeName, StringComparison.Ordinal))
                {
                    return index;
                }

                RebuildMeshShapeIndexCache(mesh);
                return _meshShapeIndexCache.TryGetValue(shapeName, out int refreshed) ? refreshed : -1;
            }

            return -1;
        }

        private void RebuildMeshShapeIndexCache(Mesh mesh)
        {
            _cachedIndexMesh = mesh;
            _meshShapeIndexCache.Clear();
            if (mesh == null) return;

            int count = mesh.blendShapeCount;
            for (int i = 0; i < count; i++)
            {
                string name = mesh.GetBlendShapeName(i);
                if (!string.IsNullOrEmpty(name))
                {
                    _meshShapeIndexCache[name] = i;
                }
            }
        }

        internal void TickThumbnailCapture()
        {
            if (!FaceBlendShapeFixEditorSettings.DefinitionThumbnailsEnabled || _thumbnailPreviewer == null)
            {
                return;
            }

            bool showHeatmap = FaceBlendShapeFixEditorSettings.DefinitionThumbnailShowHeatmap;
            if (_thumbnailPreviewer.ProcessPendingCaptures(showHeatmap))
            {
                editor?.Repaint();
            }
        }

        private void SyncThumbnailPreviewer()
        {
            if (!FaceBlendShapeFixEditorSettings.DefinitionThumbnailsEnabled)
            {
                return;
            }

            _thumbnailPreviewer ??= new BlendShapeThumbnailPreviewer();
            _thumbnailPreviewer.FramingMode = (ThumbnailFramingMode)FaceBlendShapeFixEditorSettings.DefinitionThumbnailFramingMode;
            Color bg = EditorGUIUtility.isProSkin ? ListBgDark : ListBgLight;
            _thumbnailPreviewer.SyncContext(editor?.component, editor?.component?.TargetRenderer, bg);
        }

        private void DrawPreviewToolbar()
        {
            EnsureLayoutStyles();
            Color borderColor = EditorGUIUtility.isProSkin ? FrameBorderDark : FrameBorderLight;
            Rect topSepRect = GUILayoutUtility.GetRect(0f, 1f, _zeroMarginVerticalStyle, GUILayout.ExpandWidth(true));
            if (Event.current != null && Event.current.type == EventType.Repaint)
            {
                EditorGUI.DrawRect(topSepRect, borderColor);
            }

            using (new EditorGUILayout.HorizontalScope(_flatToolbarStyle))
            {
                bool enabled = FaceBlendShapeFixEditorSettings.DefinitionThumbnailsEnabled;
                bool newEnabled = GUILayout.Toggle(enabled, ThumbnailToggleLabel, EditorStyles.toolbarButton, GUILayout.ExpandWidth(false));
                if (newEnabled != enabled)
                {
                    FaceBlendShapeFixEditorSettings.DefinitionThumbnailsEnabled = newEnabled;
                    if (!newEnabled)
                    {
                        _thumbnailPreviewer?.Invalidate();
                    }
                    editor?.Repaint();
                }

                if (newEnabled)
                {
                    string[] framingLabels =
                    {
                        L.Get("editor.definition.preview.framing.full_face"),
                        L.Get("editor.definition.preview.framing.zoom_bounds"),
                        L.Get("editor.definition.preview.framing.scene_camera")
                    };

                    int currentMode = FaceBlendShapeFixEditorSettings.DefinitionThumbnailFramingMode;
                    int newMode = EditorGUILayout.Popup(currentMode, framingLabels, EditorStyles.toolbarPopup, GUILayout.Width(96f));
                    if (newMode != currentMode)
                    {
                        FaceBlendShapeFixEditorSettings.DefinitionThumbnailFramingMode = newMode;
                        if (_thumbnailPreviewer != null)
                        {
                            _thumbnailPreviewer.FramingMode = (ThumbnailFramingMode)newMode;
                        }
                        editor?.Repaint();
                    }

                    bool showHeatmap = FaceBlendShapeFixEditorSettings.DefinitionThumbnailShowHeatmap;
                    bool newShowHeatmap = GUILayout.Toggle(showHeatmap, HeatmapToggleLabel, EditorStyles.toolbarButton, GUILayout.ExpandWidth(false));
                    if (newShowHeatmap != showHeatmap)
                    {
                        FaceBlendShapeFixEditorSettings.DefinitionThumbnailShowHeatmap = newShowHeatmap;
                        editor?.Repaint();
                    }

                    GUILayout.FlexibleSpace();

                    if (GUILayout.Button(RefreshThumbnailsLabel, EditorStyles.toolbarButton, GUILayout.ExpandWidth(false)))
                    {
                        _cachedIndexMesh = null;
                        _meshShapeIndexCache.Clear();
                        _thumbnailPreviewer?.Invalidate();
                        editor?.Repaint();
                    }
                }
                else
                {
                    GUILayout.FlexibleSpace();
                }
            }
        }

        private void UpdateActiveIndices(HashSet<string> activeBlendShapes)
        {
            activeDefinitionIndices.Clear();
            BlendShapeDefinition[] defs = editor?.component?.m_BlendShapeDefinitions;
            if (defs == null || defs.Length == 0 || definitionsProperty == null || !definitionsProperty.isArray)
            {
                return;
            }

            int count = Mathf.Min(defs.Length, definitionsProperty.arraySize);
            Mesh mesh = editor?.component?.TargetRenderer?.sharedMesh;
            _indexedScratch.Clear();

            for (int i = 0; i < count; i++)
            {
                BlendShapeDefinition def = defs[i];
                string blendShapeName = def?.m_BlendShapeName;
                if (!string.IsNullOrEmpty(blendShapeName) && activeBlendShapes.Contains(blendShapeName))
                {
                    int meshIdx = GetCachedMeshShapeIndex(mesh, blendShapeName);
                    _indexedScratch.Add((i, meshIdx < 0 ? int.MaxValue : meshIdx));
                }
            }

            _indexedScratch.Sort((a, b) => a.meshIndex != b.meshIndex
                ? a.meshIndex.CompareTo(b.meshIndex)
                : a.arrayIndex.CompareTo(b.arrayIndex));

            for (int i = 0; i < _indexedScratch.Count; i++)
            {
                activeDefinitionIndices.Add(_indexedScratch[i].arrayIndex);
            }
        }

        private void RebuildVisibleIndices()
        {
            visibleDefinitionIndices.Clear();
            _countAll = 0;
            _countEyes = 0;
            _countMouth = 0;
            _countUnset = 0;
            _countProtected = 0;

            BlendShapeDefinition[] defs = editor?.component?.m_BlendShapeDefinitions;
            if (defs == null || defs.Length == 0)
            {
                return;
            }

            bool hasSearch = !string.IsNullOrWhiteSpace(_searchQuery);
            string query = hasSearch ? _searchQuery.Trim() : string.Empty;

            for (int i = 0; i < activeDefinitionIndices.Count; i++)
            {
                int propIndex = activeDefinitionIndices[i];
                if (propIndex < 0 || propIndex >= defs.Length)
                {
                    continue;
                }

                BlendShapeDefinition def = defs[propIndex];
                if (def == null)
                {
                    continue;
                }

                string shapeName = def.m_BlendShapeName ?? string.Empty;
                if (hasSearch && shapeName.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                bool isProtected = def.m_Protected;
                bool hasEyes = !isProtected && (def.m_LeftEyeWeight > 0.0001f || def.m_RightEyeWeight > 0.0001f);
                bool hasMouth = !isProtected && def.m_MouthWeight > 0.0001f;
                bool isUnset = !isProtected && !hasEyes && !hasMouth;

                _countAll++;
                if (hasEyes) _countEyes++;
                if (hasMouth) _countMouth++;
                if (isUnset) _countUnset++;
                if (isProtected) _countProtected++;

                bool matchesFilter = _activeFilter switch
                {
                    DefinitionFilter.Eyes => hasEyes,
                    DefinitionFilter.Mouth => hasMouth,
                    DefinitionFilter.Unset => isUnset,
                    DefinitionFilter.Protected => isProtected,
                    _ => true
                };

                if (matchesFilter)
                {
                    visibleDefinitionIndices.Add(propIndex);
                }
            }
        }

        private void DrawSearchBar()
        {
            EnsureLayoutStyles();
            Rect rowRect = GUILayoutUtility.GetRect(0f, EditorGUIUtility.singleLineHeight, _zeroMarginVerticalStyle, GUILayout.ExpandWidth(true));
            bool hasQuery = !string.IsNullOrEmpty(_searchQuery);
            const float clearWidth = 20f;
            const float clearGap = 2f;

            Rect fieldRect = hasQuery
                ? new Rect(rowRect.x, rowRect.y, Mathf.Max(40f, rowRect.width - clearWidth - clearGap), rowRect.height)
                : rowRect;

            EditorGUI.BeginChangeCheck();
            string nextQuery = EditorGUI.TextField(fieldRect, _searchQuery, EditorStyles.toolbarSearchField);
            if (EditorGUI.EndChangeCheck())
            {
                _searchQuery = nextQuery;
                RebuildVisibleIndices();
            }

            if (hasQuery)
            {
                Rect clearRect = new Rect(fieldRect.xMax + clearGap, rowRect.y, clearWidth, rowRect.height);
                if (GUI.Button(clearRect, "✕", EditorStyles.miniButton))
                {
                    _searchQuery = string.Empty;
                    GUI.FocusControl(null);
                    RebuildVisibleIndices();
                }
            }
        }

        private void DrawFilterTabs()
        {
            EnsureLayoutStyles();

            string[] filterLabels =
            {
                $"{L.Get("editor.definition.filter.all")} ({_countAll})",
                $"{L.Get("editor.definition.filter.eyes")} ({_countEyes})",
                $"{L.Get("editor.definition.filter.mouth")} ({_countMouth})",
                $"{L.Get("editor.definition.filter.unset")} ({_countUnset})",
                $"{L.Get("editor.definition.filter.protected")} ({_countProtected})"
            };

            const float tabHeight = 20f;
            Rect rowRect = GUILayoutUtility.GetRect(0f, tabHeight, _zeroMarginVerticalStyle, GUILayout.ExpandWidth(true));
            bool isPro = EditorGUIUtility.isProSkin;
            Color activeBg = isPro ? FilterTabActiveDark : FilterTabActiveLight;
            Color inactiveBg = isPro ? FilterTabInactiveDark : FilterTabInactiveLight;
            Color sepColor = isPro ? FrameBorderDark : FrameBorderLight;

            int count = filterLabels.Length;
            float tabWidth = rowRect.width / count;
            int currentFilter = (int)_activeFilter;

            for (int i = 0; i < count; i++)
            {
                float x0 = Mathf.Round(rowRect.x + i * tabWidth);
                float x1 = i == count - 1 ? rowRect.xMax : Mathf.Round(rowRect.x + (i + 1) * tabWidth);
                Rect tabRect = new Rect(x0, rowRect.y, x1 - x0, rowRect.height);

                if (Event.current != null && Event.current.type == EventType.Repaint)
                {
                    EditorGUI.DrawRect(tabRect, i == currentFilter ? activeBg : inactiveBg);
                    if (i > 0)
                    {
                        EditorGUI.DrawRect(new Rect(tabRect.x, tabRect.y, 1f, tabRect.height), sepColor);
                    }
                }

                if (GUI.Button(tabRect, filterLabels[i], _filterTabLabelStyle) && i != currentFilter)
                {
                    _activeFilter = (DefinitionFilter)i;
                    RebuildVisibleIndices();
                }
            }

            // Bottom separator between filter tabs and list body
            Rect bottomSepRect = GUILayoutUtility.GetRect(0f, 1f, _zeroMarginVerticalStyle, GUILayout.ExpandWidth(true));
            if (Event.current != null && Event.current.type == EventType.Repaint)
            {
                EditorGUI.DrawRect(bottomSepRect, sepColor);
            }
        }

        private void DrawDefinitionList()
        {
            EnsureLayoutStyles();
            bool isPro = EditorGUIUtility.isProSkin;
            Color bgColor = isPro ? ListBgDark : ListBgLight;
            Color dividerColor = isPro ? DividerColorDark : DividerColorLight;

            if (visibleDefinitionIndices.Count == 0)
            {
                Rect emptyBodyRect = EditorGUILayout.BeginVertical(_listBodyStyle);
                if (Event.current != null && Event.current.type == EventType.Repaint)
                {
                    EditorGUI.DrawRect(emptyBodyRect, bgColor);
                }
                EnsureThumbnailStyles();
                Rect emptyRect = EditorGUILayout.GetControlRect(false, 36f);
                GUI.Label(emptyRect, L.Get("editor.definition.filter.no_results"), _placeholderStyle);
                EditorGUILayout.EndVertical();
                return;
            }

            BlendShapeDefinition[] defs = editor?.component?.m_BlendShapeDefinitions;
            if (defs == null)
            {
                return;
            }

            // Compute exact per-element heights in O(N) using the C# array (zero SerializedProperty overhead).
            _visibleElementHeights.Clear();
            float totalHeight = 0f;
            for (int i = 0; i < visibleDefinitionIndices.Count; i++)
            {
                int propIndex = visibleDefinitionIndices[i];
                BlendShapeDefinition def = (propIndex >= 0 && propIndex < defs.Length) ? defs[propIndex] : null;
                float h = GetElementHeight(def);
                _visibleElementHeights.Add(h);
                totalHeight += h;
                if (i > 0) totalHeight += 1f; // 1px divider
            }

            bool scrollEnabled = FaceBlendShapeFixEditorSettings.DefinitionScrollEnabled;
            float maxScrollHeight = FaceBlendShapeFixEditorSettings.DefinitionScrollHeight;
            bool useScrollView = scrollEnabled && totalHeight > maxScrollHeight;

            // When scrolling, use zero outer padding so the scrollbar sits flush against the right frame border;
            // inner row padding keeps elements comfortably separated from the scrollbar.
            Rect bodyRect = EditorGUILayout.BeginVertical(useScrollView ? _zeroMarginVerticalStyle : _listBodyStyle);
            if (Event.current != null && Event.current.type == EventType.Repaint)
            {
                EditorGUI.DrawRect(bodyRect, bgColor);
            }

            Event evt = Event.current;
            bool isLayout = evt != null && evt.type == EventType.Layout;
            bool isEditingControl = GUIUtility.hotControl != 0 || EditorGUIUtility.editingTextField;

            // Check outer Inspector visibility before entering the inner scroll view so an off-screen
            // inner scroll view doesn't unnecessarily draw rows or enqueue thumbnail captures.
            bool outerVisible = true;
            if (!isEditingControl && useScrollView && !isLayout && TryGetVisibleRect(out Rect outerClip))
            {
                const float outerBuffer = 120f;
                if (bodyRect.height > 0f &&
                    (bodyRect.yMax < outerClip.yMin - outerBuffer || bodyRect.yMin > outerClip.yMax + outerBuffer))
                {
                    outerVisible = false;
                }
            }
            else if (isEditingControl && _hasFrozenClip)
            {
                outerVisible = _frozenOuterVisible;
            }

            // Capture outer labelWidth before entering ScrollViewScope so the inner scrollbar
            // never causes a 1-frame prefix label width twitch when expanding the foldout.
            float outerLabelWidth = EditorGUIUtility.labelWidth;

            if (useScrollView)
            {
                using (var scroll = new EditorGUILayout.ScrollViewScope(
                    _scrollPosition,
                    GUILayout.Height(maxScrollHeight),
                    GUILayout.ExpandWidth(true)))
                {
                    bool scrollMoved = !Mathf.Approximately(scroll.scrollPosition.y, _lastScrollPosition.y);
                    _scrollPosition = scroll.scrollPosition;
                    float prevInnerLabelWidth = EditorGUIUtility.labelWidth;
                    EditorGUIUtility.labelWidth = outerLabelWidth;
                    try
                    {
                        DrawDefinitionListRows(
                            totalHeight,
                            useScrollView,
                            maxScrollHeight,
                            outerVisible,
                            isLayout,
                            isEditingControl && !scrollMoved,
                            dividerColor);
                    }
                    finally
                    {
                        EditorGUIUtility.labelWidth = prevInnerLabelWidth;
                    }
                    if (!isLayout)
                    {
                        _lastScrollPosition = _scrollPosition;
                    }
                }
            }
            else
            {
                DrawDefinitionListRows(
                    totalHeight,
                    useScrollView,
                    maxScrollHeight,
                    outerVisible,
                    isLayout,
                    isEditingControl,
                    dividerColor);
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawDefinitionListRows(
            float totalHeight,
            bool useScrollView,
            float maxScrollHeight,
            bool outerVisible,
            bool isLayout,
            bool isEditingControl,
            Color dividerColor)
        {
            // Reserve total height in a single GUILayout call so Layout pass skips all elements completely.
            Rect contentAreaRect = GUILayoutUtility.GetRect(0f, totalHeight, _zeroMarginVerticalStyle, GUILayout.ExpandWidth(true));
            if (isLayout)
            {
                return;
            }

            float clipMinY = float.NegativeInfinity;
            float clipMaxY = float.PositiveInfinity;
            const float cullBuffer = 120f;

            // Freeze the exact clip window while any IMGUI control is active (MouseDown -> MouseUp)
            // so the number of rendered rows — and thus all control IDs below this list — stay identical!
            if (isEditingControl && _hasFrozenClip)
            {
                clipMinY = _frozenClipMinY;
                clipMaxY = _frozenClipMaxY;
            }
            else
            {
                if (useScrollView)
                {
                    clipMinY = contentAreaRect.y + _scrollPosition.y - cullBuffer;
                    clipMaxY = contentAreaRect.y + _scrollPosition.y + maxScrollHeight + cullBuffer;
                }
                else if (TryGetVisibleRect(out Rect clipRect))
                {
                    clipMinY = clipRect.yMin - cullBuffer;
                    clipMaxY = clipRect.yMax + cullBuffer;
                }

                _frozenClipMinY = clipMinY;
                _frozenClipMaxY = clipMaxY;
                _frozenOuterVisible = outerVisible;
                _hasFrozenClip = true;
            }

            if (!outerVisible)
            {
                return;
            }

            Event evt = Event.current;
            float padX = useScrollView ? 4f : 0f;
            float rowX = contentAreaRect.x + padX;
            float rowW = Mathf.Max(40f, contentAreaRect.width - padX * 2f);
            float cursorY = contentAreaRect.y;
            int propArraySize = definitionsProperty != null ? definitionsProperty.arraySize : 0;

            for (int i = 0; i < visibleDefinitionIndices.Count; i++)
            {
                if (i > 0)
                {
                    if (cursorY >= clipMinY && cursorY <= clipMaxY && evt != null && evt.type == EventType.Repaint)
                    {
                        EditorGUI.DrawRect(new Rect(rowX, cursorY, rowW, 1f), dividerColor);
                    }
                    cursorY += 1f;
                }

                float h = _visibleElementHeights[i];
                float elementEndY = cursorY + h;

                if (elementEndY >= clipMinY && cursorY <= clipMaxY)
                {
                    int propIndex = visibleDefinitionIndices[i];
                    if (propIndex >= 0 && propIndex < propArraySize)
                    {
                        SerializedProperty definitionProp = definitionsProperty.GetArrayElementAtIndex(propIndex);
                        if (definitionProp != null)
                        {
                            Rect elementRect = new Rect(rowX, cursorY, rowW, h);
                            DrawActiveDefinition(elementRect, definitionProp);
                        }
                    }
                }

                cursorY = elementEndY;
            }
        }

        private static void EnsureLayoutStyles()
        {
            if (_zeroMarginVerticalStyle == null)
            {
                _zeroMarginVerticalStyle = new GUIStyle
                {
                    margin = new RectOffset(0, 0, 0, 0),
                    padding = new RectOffset(0, 0, 0, 0)
                };
            }

            if (_listBodyStyle == null)
            {
                _listBodyStyle = new GUIStyle
                {
                    margin = new RectOffset(0, 0, 0, 0),
                    padding = new RectOffset(4, 4, 2, 2)
                };
            }

            if (_flatToolbarStyle == null)
            {
                _flatToolbarStyle = new GUIStyle(EditorStyles.toolbar)
                {
                    margin = new RectOffset(0, 0, 0, 0)
                };
            }

            if (_filterTabLabelStyle == null)
            {
                _filterTabLabelStyle = new GUIStyle(EditorStyles.miniLabel)
                {
                    alignment = TextAnchor.MiddleCenter,
                    margin = new RectOffset(0, 0, 0, 0),
                    padding = new RectOffset(2, 2, 0, 0)
                };
            }
        }

        private bool HasValidTargetRenderer()
        {
            // Do not use `editor?.component?.TargetRenderer?.sharedMesh`
            // Prevent renderer fake null
            var renderer = editor?.component?.TargetRenderer;
            return renderer != null && renderer.sharedMesh != null;
        }

        private bool IsEyeSplit(string shapeName, float leftWeight, float rightWeight, bool isProtected)
        {
            if (isProtected)
            {
                return false;
            }

            if (!Mathf.Approximately(leftWeight, rightWeight))
            {
                return true;
            }

            return !string.IsNullOrEmpty(shapeName) && _splitEyeShapeNames.Contains(shapeName);
        }

        private float GetElementHeight(BlendShapeDefinition def)
        {
            int lineCount = def != null && IsEyeSplit(def.m_BlendShapeName, def.m_LeftEyeWeight, def.m_RightEyeWeight, def.m_Protected)
                ? 5
                : 4;
            float linesHeight = lineCount * EditorGUIUtility.singleLineHeight +
                                (lineCount + 1) * EditorGUIUtility.standardVerticalSpacing +
                                4f;

            if (FaceBlendShapeFixEditorSettings.DefinitionThumbnailsEnabled)
            {
                return Mathf.Max(linesHeight, ThumbnailSize + 6f);
            }

            return linesHeight;
        }

        private void DrawActiveDefinition(Rect rect, SerializedProperty definitionProp)
        {
            SerializedProperty nameProp = definitionProp.FindPropertyRelative(nameof(BlendShapeDefinition.m_BlendShapeName));
            SerializedProperty leftProp = definitionProp.FindPropertyRelative(nameof(BlendShapeDefinition.m_LeftEyeWeight));
            SerializedProperty rightProp = definitionProp.FindPropertyRelative(nameof(BlendShapeDefinition.m_RightEyeWeight));
            SerializedProperty mouthProp = definitionProp.FindPropertyRelative(nameof(BlendShapeDefinition.m_MouthWeight));
            SerializedProperty protectedProp = definitionProp.FindPropertyRelative(nameof(BlendShapeDefinition.m_Protected));

            string shapeName = nameProp?.stringValue;
            bool isProtected = protectedProp != null && protectedProp.boolValue;
            Rect contentRect = rect;

            bool showThumbnail = FaceBlendShapeFixEditorSettings.DefinitionThumbnailsEnabled && _thumbnailPreviewer != null;
            float thumbOffset = 0f;
            if (showThumbnail)
            {
                float thumbY = rect.y + (rect.height - ThumbnailSize) * 0.5f;
                Rect thumbRect = new Rect(rect.x + 2f, thumbY, ThumbnailSize, ThumbnailSize);
                DrawThumbnail(thumbRect, shapeName);

                thumbOffset = ThumbnailSize + ThumbnailSpacing + 2f;
                contentRect = new Rect(rect.x + thumbOffset, rect.y, Mathf.Max(80f, rect.width - thumbOffset), rect.height);
            }

            float prevLabelWidth = EditorGUIUtility.labelWidth;
            if (showThumbnail)
            {
                // Keep the slider's left edge fixed at `rect.x + prevLabelWidth`:
                // thumbnail occupies the left part of the prefix label column.
                EditorGUIUtility.labelWidth = Mathf.Max(68f, prevLabelWidth - thumbOffset);
            }

            try
            {
                Rect lineRect = new Rect(contentRect.x, contentRect.y + EditorGUIUtility.standardVerticalSpacing, contentRect.width, EditorGUIUtility.singleLineHeight);
                DrawTitleWithWeightBadge(lineRect, shapeName);

                using (new EditorGUI.DisabledScope(isProtected))
                {
                    DrawEyeWeightSliders(ref lineRect, shapeName, leftProp, rightProp, isProtected);
                    DrawMouthWeightSlider(ref lineRect, mouthProp, isProtected);
                }

                DrawProtectedToggle(ref lineRect, shapeName, protectedProp, leftProp, rightProp, mouthProp);
            }
            finally
            {
                EditorGUIUtility.labelWidth = prevLabelWidth;
            }
        }

        private void DrawEyeWeightSliders(
            ref Rect lineRect,
            string shapeName,
            SerializedProperty leftProp,
            SerializedProperty rightProp,
            bool isProtected)
        {
            if (leftProp == null || rightProp == null)
            {
                return;
            }

            float leftVal = isProtected ? 0f : leftProp.floatValue;
            float rightVal = isProtected ? 0f : rightProp.floatValue;
            bool isSplit = IsEyeSplit(shapeName, leftVal, rightVal, isProtected);

            lineRect.y += EditorGUIUtility.singleLineHeight + EditorGUIUtility.standardVerticalSpacing;

            Rect buttonRect = new Rect(lineRect.x, lineRect.y, LinkButtonWidth, lineRect.height);
            Rect sliderRowRect = new Rect(
                buttonRect.xMax + LinkButtonGap,
                lineRect.y,
                Mathf.Max(40f, lineRect.width - LinkButtonWidth - LinkButtonGap),
                lineRect.height);

            float prevLabelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = Mathf.Max(46f, prevLabelWidth - LinkButtonWidth - LinkButtonGap);

            try
            {
                if (!isSplit)
                {
                    if (GUI.Button(buttonRect, LinkedIcon, EditorStyles.iconButton) && !string.IsNullOrEmpty(shapeName))
                    {
                        _splitEyeShapeNames.Add(shapeName);
                    }

                    GUIContent eyeLabel = EditorGUI.BeginProperty(sliderRowRect, new GUIContent(L.Get("editor.definition.eye_weight")), leftProp);
                    EditorGUI.BeginChangeCheck();
                    float unified = EditorGUI.Slider(sliderRowRect, eyeLabel, leftVal, 0f, 1f);
                    if (EditorGUI.EndChangeCheck() && !isProtected)
                    {
                        leftProp.floatValue = unified;
                        rightProp.floatValue = unified;
                    }
                    EditorGUI.EndProperty();
                }
                else
                {
                    if (GUI.Button(buttonRect, UnlinkedIcon, EditorStyles.iconButton))
                    {
                        if (!string.IsNullOrEmpty(shapeName))
                        {
                            _splitEyeShapeNames.Remove(shapeName);
                        }
                        float avg = (leftProp.floatValue + rightProp.floatValue) * 0.5f;
                        leftProp.floatValue = avg;
                        rightProp.floatValue = avg;
                    }

                    EditorGUI.Slider(sliderRowRect, leftProp, 0f, 1f, L.Get("editor.definition.left_eye_weight"));

                    lineRect.y += EditorGUIUtility.singleLineHeight + EditorGUIUtility.standardVerticalSpacing;
                    Rect rightSliderRowRect = new Rect(sliderRowRect.x, lineRect.y, sliderRowRect.width, lineRect.height);
                    EditorGUI.Slider(rightSliderRowRect, rightProp, 0f, 1f, L.Get("editor.definition.right_eye_weight"));
                }
            }
            finally
            {
                EditorGUIUtility.labelWidth = prevLabelWidth;
            }
        }

        private static void DrawMouthWeightSlider(ref Rect lineRect, SerializedProperty mouthProp, bool isProtected)
        {
            if (mouthProp == null)
            {
                return;
            }

            lineRect.y += EditorGUIUtility.singleLineHeight + EditorGUIUtility.standardVerticalSpacing;
            Rect sliderRowRect = new Rect(
                lineRect.x + LinkButtonWidth + LinkButtonGap,
                lineRect.y,
                Mathf.Max(40f, lineRect.width - LinkButtonWidth - LinkButtonGap),
                lineRect.height);

            float prevLabelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = Mathf.Max(46f, prevLabelWidth - LinkButtonWidth - LinkButtonGap);

            try
            {
                if (isProtected)
                {
                    EditorGUI.Slider(sliderRowRect, L.Get("editor.definition.mouth_weight"), 0f, 0f, 1f);
                }
                else
                {
                    EditorGUI.Slider(sliderRowRect, mouthProp, 0f, 1f, L.Get("editor.definition.mouth_weight"));
                }
            }
            finally
            {
                EditorGUIUtility.labelWidth = prevLabelWidth;
            }
        }

        private void DrawTitleWithWeightBadge(Rect lineRect, string shapeName)
        {
            string displayName = shapeName ?? L.Get("editor.unnamed");

            if (TryGetRendererBlendShapeWeight(shapeName, out float currentWeight))
            {
                EnsureThumbnailStyles();
                string badgeText = $"{currentWeight:0.#}%";
                Vector2 badgeSize = _badgeStyle.CalcSize(new GUIContent(badgeText));
                float badgeW = Mathf.Min(lineRect.width * 0.4f, badgeSize.x + 10f);
                float badgeH = Mathf.Min(lineRect.height, badgeSize.y + 2f);
                float badgeY = lineRect.y + (lineRect.height - badgeH) * 0.5f;

                Rect badgeRect = new Rect(lineRect.xMax - badgeW, badgeY, badgeW, badgeH);
                Rect labelRect = new Rect(lineRect.x, lineRect.y, Mathf.Max(0f, badgeRect.x - lineRect.x - 4f), lineRect.height);

                EditorGUI.LabelField(labelRect, displayName, EditorStyles.miniBoldLabel);

                bool isPro = EditorGUIUtility.isProSkin;
                EditorGUI.DrawRect(badgeRect, isPro ? WeightBadgeBgDark : WeightBadgeBgLight);
                GUI.Label(badgeRect, badgeText, _badgeStyle);
            }
            else
            {
                EditorGUI.LabelField(lineRect, displayName, EditorStyles.miniBoldLabel);
            }
        }

        private bool TryGetRendererBlendShapeWeight(string shapeName, out float weight)
        {
            weight = 0f;
            if (string.IsNullOrEmpty(shapeName)) return false;

            SkinnedMeshRenderer smr = editor?.component?.TargetRenderer;
            Mesh mesh = smr != null ? smr.sharedMesh : null;
            if (smr == null || mesh == null) return false;

            int index = GetCachedMeshShapeIndex(mesh, shapeName);
            if (index < 0) return false;

            weight = smr.GetBlendShapeWeight(index);
            return true;
        }

        private void DrawThumbnail(Rect thumbRect, string shapeName)
        {
            Event evt = Event.current;
            EventType evtType = evt != null ? evt.type : EventType.Repaint;
            bool isHovered = evt != null && thumbRect.Contains(evt.mousePosition);

            if (evtType == EventType.MouseMove)
            {
                bool wasHovered = string.Equals(_hoveredThumbnailShapeName, shapeName, System.StringComparison.Ordinal);
                if (isHovered && !wasHovered)
                {
                    _hoveredThumbnailShapeName = shapeName;
                    editor?.Repaint();
                }
                else if (!isHovered && wasHovered)
                {
                    _hoveredThumbnailShapeName = null;
                    editor?.Repaint();
                }
                return;
            }

            bool showHeatmap = FaceBlendShapeFixEditorSettings.DefinitionThumbnailShowHeatmap;
            if (_thumbnailPreviewer.TryGetThumbnail(shapeName, showHeatmap, out var entry) && entry != null)
            {
                if (evtType == EventType.Repaint)
                {
                    Texture displayTex = (showHeatmap && entry.HeatmapTexture != null)
                        ? entry.HeatmapTexture
                        : entry.ShapeTexture;

                    if (displayTex != null)
                    {
                        Color prevColor = GUI.color;
                        if (!entry.HasDeformation)
                        {
                            GUI.color = new Color(0.65f, 0.65f, 0.65f, 1f);
                        }
                        GUI.DrawTexture(thumbRect, displayTex, ScaleMode.ScaleToFit, false);
                        GUI.color = prevColor;
                    }

                    if (isHovered)
                    {
                        DrawRectBorder(thumbRect, ThumbnailHoverBorderColor, 1.5f);
                    }
                }
                else if (evtType == EventType.MouseDown && evt.button == 0 && isHovered)
                {
                    SkinnedMeshRenderer smr = editor?.component?.TargetRenderer;
                    float currentWeight = (smr != null && entry.ShapeIndex >= 0) ? smr.GetBlendShapeWeight(entry.ShapeIndex) : 0f;
                    PopupWindow.Show(thumbRect, new BlendShapeThumbnailPopup(_thumbnailPreviewer, entry, currentWeight));
                    evt.Use();
                }

                EditorGUIUtility.AddCursorRect(thumbRect, MouseCursor.Link);
            }
            else if (evtType == EventType.Repaint)
            {
                EnsureThumbnailStyles();
                GUI.Label(thumbRect, "...", _placeholderStyle);
                if (isHovered)
                {
                    DrawRectBorder(thumbRect, ThumbnailHoverBorderColor, 1.5f);
                }
            }
        }

        internal static void DrawRectBorder(Rect rect, Color color, float thickness)
        {
            EditorGUI.DrawRect(new Rect(rect.x, rect.y, rect.width, thickness), color);
            EditorGUI.DrawRect(new Rect(rect.x, rect.yMax - thickness, rect.width, thickness), color);
            EditorGUI.DrawRect(new Rect(rect.x, rect.y, thickness, rect.height), color);
            EditorGUI.DrawRect(new Rect(rect.xMax - thickness, rect.y, thickness, rect.height), color);
        }

        private static void EnsureThumbnailStyles()
        {
            if (_badgeStyle == null)
            {
                _badgeStyle = new GUIStyle(EditorStyles.miniLabel)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = 10,
                    fontStyle = FontStyle.Normal,
                    padding = new RectOffset(4, 4, 0, 0),
                    normal = { textColor = EditorGUIUtility.isProSkin ? new Color(0.82f, 0.82f, 0.82f, 1f) : new Color(0.25f, 0.25f, 0.25f, 1f) }
                };
            }

            if (_placeholderStyle == null)
            {
                _placeholderStyle = new GUIStyle(EditorStyles.centeredGreyMiniLabel)
                {
                    alignment = TextAnchor.MiddleCenter
                };
            }
        }

        private void DrawProtectedToggle(
            ref Rect lineRect,
            string blendShapeName,
            SerializedProperty protectedProp,
            SerializedProperty leftProp,
            SerializedProperty rightProp,
            SerializedProperty mouthProp)
        {
            if (protectedProp == null)
            {
                return;
            }

            lineRect.y += EditorGUIUtility.singleLineHeight + EditorGUIUtility.standardVerticalSpacing;
            Rect toggleRect = new Rect(
                lineRect.x + LinkButtonWidth + LinkButtonGap,
                lineRect.y,
                Mathf.Max(40f, lineRect.width - LinkButtonWidth - LinkButtonGap),
                lineRect.height);

            float prevLabelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = Mathf.Max(46f, prevLabelWidth - LinkButtonWidth - LinkButtonGap);

            try
            {
                GUIContent protectedLabel = EditorGUI.BeginProperty(toggleRect, new GUIContent(L.Get("editor.protected")), protectedProp);
                EditorGUI.BeginChangeCheck();
                bool nextProtected = EditorGUI.Toggle(toggleRect, protectedLabel, protectedProp.boolValue);
                if (EditorGUI.EndChangeCheck())
                {
                    protectedProp.boolValue = nextProtected;
                    if (nextProtected && !string.IsNullOrEmpty(blendShapeName))
                    {
                        _splitEyeShapeNames.Remove(blendShapeName);
                    }
                }
                EditorGUI.EndProperty();
            }
            finally
            {
                EditorGUIUtility.labelWidth = prevLabelWidth;
            }
        }
        
        private void DrawDefinitionBulkButtons()
        {
            if (definitionsProperty == null || activeDefinitionIndices.Count == 0)
            {
                return;
            }

            EnsureLayoutStyles();
            Rect rowRect = GUILayoutUtility.GetRect(0f, EditorGUIUtility.singleLineHeight, _zeroMarginVerticalStyle, GUILayout.ExpandWidth(true));
            GUIContent[] contents =
            {
                SetAllZeroContent,
                SetAllOneContent,
                SetNonZeroOneContent,
                AutoCalculateContent
            };
            GUIStyle[] styles =
            {
                EditorStyles.miniButtonLeft,
                EditorStyles.miniButtonMid,
                EditorStyles.miniButtonMid,
                EditorStyles.miniButtonRight
            };

            const float padding = 10f;
            const float minWidth = 56f;
            float[] desiredWidths = new float[contents.Length];
            float minTotal = 0f;
            for (int i = 0; i < contents.Length; i++)
            {
                Vector2 size = styles[i].CalcSize(contents[i]);
                desiredWidths[i] = Mathf.Max(minWidth, size.x + padding);
                minTotal += desiredWidths[i];
            }

            float scale = minTotal > 0f ? rowRect.width / minTotal : 1f;
            float cursor = rowRect.x;
            float height = rowRect.height;

            Rect NextRect(int index)
            {
                float width = index == contents.Length - 1
                    ? Mathf.Max(0f, rowRect.xMax - cursor)
                    : Mathf.Round(Mathf.Max(minWidth, desiredWidths[index] * scale));

                var rect = new Rect(cursor, rowRect.y, width, height);
                cursor = rect.xMax;
                return rect;
            }

            Rect setZeroRect = NextRect(0);
            Rect setOneRect = NextRect(1);
            Rect setNonZeroOneRect = NextRect(2);
            Rect autoCalcRect = NextRect(3);

            // Keep bulk buttons present (disabled) on 0 search results so the search field below keeps its control ID.
            using (new EditorGUI.DisabledScope(visibleDefinitionIndices.Count == 0))
            {
                if (GUI.Button(setZeroRect, SetAllZeroContent, styles[0]))
                {
                    ApplyDefinitionWeights(_ => 0f);
                }

                if (GUI.Button(setOneRect, SetAllOneContent, styles[1]))
                {
                    ApplyDefinitionWeights(_ => 1f);
                }

                if (GUI.Button(setNonZeroOneRect, SetNonZeroOneContent, styles[2]))
                {
                    ApplyDefinitionWeights(value => Mathf.Approximately(value, 0f) ? 0f : 1f);
                }

                using (new EditorGUI.DisabledScope(!_canAutoCalculateCached))
                {
                    if (GUI.Button(autoCalcRect, AutoCalculateContent, styles[3]))
                    {
                        AutoCalculateDefinitions();
                    }
                }
            }
        }

        private bool CanAutoCalculateDefinitions()
        {
            FaceBlendShapeFixComponent component = editor?.component;
            SkinnedMeshRenderer smr = component?.TargetRenderer;
            Mesh mesh = smr?.sharedMesh;
            if (smr == null || mesh == null)
            {
                return false;
            }

            List<int> eyeReferences = BlendShapeDataUtil.GetBlendShapeIndices(
                mesh,
                BlendShapeDataUtil.GetBlendShapesFromType(component?.m_TargetShapes, ShapeType.BothEyes));
            List<int> mouthReferences = BlendShapeDataUtil.GetBlendShapeIndices(
                mesh,
                BlendShapeDataUtil.GetBlendShapesFromType(component?.m_TargetShapes, ShapeType.Mouth));

            return eyeReferences.Count > 0 && mouthReferences.Count > 0;
        }

        private void AutoCalculateDefinitions()
        {
            if (definitionsProperty == null || visibleDefinitionIndices.Count == 0)
            {
                return;
            }

            FaceBlendShapeFixComponent component = editor?.component;
            SkinnedMeshRenderer smr = component?.TargetRenderer;
            Mesh mesh = smr?.sharedMesh;
            if (smr == null || mesh == null)
            {
                return;
            }

            List<int> eyeReferences = BlendShapeDataUtil.GetBlendShapeIndices(
                mesh,
                BlendShapeDataUtil.GetBlendShapesFromType(component?.m_TargetShapes, ShapeType.BothEyes));
            List<int> mouthReferences = BlendShapeDataUtil.GetBlendShapeIndices(
                mesh,
                BlendShapeDataUtil.GetBlendShapesFromType(component?.m_TargetShapes, ShapeType.Mouth));
            if (eyeReferences.Count == 0 || mouthReferences.Count == 0)
            {
                return;
            }

            SerializedObject serializedObject = definitionsProperty.serializedObject;
            if (serializedObject == null)
            {
                return;
            }

            int undoGroup = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Auto Calculate BlendShape Definitions");
            Undo.RecordObject(serializedObject.targetObject, "Auto Calculate BlendShape Definitions");
            var analysisCache = new BlendShapeDataUtil.BlendShapeAnalysisCache(mesh);
            foreach (int index in visibleDefinitionIndices)
            {
                SerializedProperty element = definitionsProperty.GetArrayElementAtIndex(index);
                if (element == null || IsElementProtected(element))
                {
                    continue;
                }

                string blendName = element.FindPropertyRelative(nameof(BlendShapeDefinition.m_BlendShapeName))?.stringValue;
                if (string.IsNullOrEmpty(blendName))
                {
                    continue;
                }

                int shapeIndex = mesh.GetBlendShapeIndex(blendName);
                if (shapeIndex < 0)
                {
                    continue;
                }

                BlendShapeDefinition calculated = BlendShapeDataUtil.CreateDefinition(
                    analysisCache,
                    smr,
                    shapeIndex,
                    eyeReferences,
                    mouthReferences,
                    BlendShapeDataUtil.BlendShapeComparisonMode.Max);
                if (calculated == null)
                {
                    continue;
                }

                ApplyCalculatedDefinition(element, calculated);
            }

            serializedObject.ApplyModifiedProperties();
            Undo.CollapseUndoOperations(undoGroup);
        }

        private void ApplyDefinitionWeights(System.Func<float, float> weightFunc)
        {
            if (definitionsProperty == null || weightFunc == null || visibleDefinitionIndices.Count == 0)
            {
                return;
            }

            SerializedObject serializedObject = definitionsProperty.serializedObject;
            if (serializedObject == null)
            {
                return;
            }

            int undoGroup = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Adjust BlendShape Definitions");
            Undo.RecordObject(serializedObject.targetObject, "Adjust BlendShape Definitions");
            foreach (int index in visibleDefinitionIndices)
            {
                SerializedProperty element = definitionsProperty.GetArrayElementAtIndex(index);
                if (IsElementProtected(element))
                {
                    continue;
                }
                ApplyDefinitionWeightToElement(element, weightFunc);
            }

            serializedObject.ApplyModifiedProperties();
            Undo.CollapseUndoOperations(undoGroup);
        }

        private static bool IsElementProtected(SerializedProperty element)
        {
            return element != null &&
                   (element.FindPropertyRelative(nameof(BlendShapeDefinition.m_Protected))?.boolValue ?? false);
        }

        private static void ApplyDefinitionWeightToElement(SerializedProperty element, System.Func<float, float> weightFunc)
        {
            if (element == null)
            {
                return;
            }

            SerializedProperty leftProp = element.FindPropertyRelative(nameof(BlendShapeDefinition.m_LeftEyeWeight));
            SerializedProperty rightProp = element.FindPropertyRelative(nameof(BlendShapeDefinition.m_RightEyeWeight));
            SerializedProperty mouthProp = element.FindPropertyRelative(nameof(BlendShapeDefinition.m_MouthWeight));

            if (leftProp != null)
            {
                leftProp.floatValue = weightFunc(leftProp.floatValue);
            }

            if (rightProp != null)
            {
                rightProp.floatValue = weightFunc(rightProp.floatValue);
            }

            if (mouthProp != null)
            {
                mouthProp.floatValue = weightFunc(mouthProp.floatValue);
            }
        }

        private static void ApplyCalculatedDefinition(SerializedProperty element, BlendShapeDefinition calculated)
        {
            if (element == null || calculated == null)
            {
                return;
            }

            SerializedProperty leftProp = element.FindPropertyRelative(nameof(BlendShapeDefinition.m_LeftEyeWeight));
            SerializedProperty rightProp = element.FindPropertyRelative(nameof(BlendShapeDefinition.m_RightEyeWeight));
            SerializedProperty mouthProp = element.FindPropertyRelative(nameof(BlendShapeDefinition.m_MouthWeight));

            if (leftProp != null)
            {
                leftProp.floatValue = calculated.m_LeftEyeWeight;
            }

            if (rightProp != null)
            {
                rightProp.floatValue = calculated.m_RightEyeWeight;
            }

            if (mouthProp != null)
            {
                mouthProp.floatValue = calculated.m_MouthWeight;
            }
        }

        private sealed class BlendShapeThumbnailPopup : PopupWindowContent
        {
            private readonly BlendShapeThumbnailPreviewer _previewer;
            private readonly BlendShapeThumbnailPreviewer.ThumbnailEntry _entry;
            private readonly int _expectedGeneration;
            private readonly float _rendererWeight;
            private readonly float _minWeight;
            private readonly float _maxWeight;
            private readonly float _captureWeight;

            private float _previewWeight;
            private float _yaw;
            private float _pitch;
            private float _zoom = 1f;
            private bool _showHeatmap;
            private bool _isDragging;
            private bool _dirty = true;
            private Texture _highResTexture;

            public BlendShapeThumbnailPopup(
                BlendShapeThumbnailPreviewer previewer,
                BlendShapeThumbnailPreviewer.ThumbnailEntry entry,
                float rendererWeight)
            {
                _previewer = previewer;
                _entry = entry;
                _expectedGeneration = previewer != null ? previewer.Generation : -1;
                _rendererWeight = rendererWeight;
                _captureWeight = entry != null && !Mathf.Approximately(entry.CaptureMaxWeight, 0f)
                    ? entry.CaptureMaxWeight
                    : 100f;
                _minWeight = Mathf.Min(0f, _captureWeight, rendererWeight);
                _maxWeight = Mathf.Max(0f, _captureWeight, rendererWeight);
                if (Mathf.Approximately(_minWeight, _maxWeight))
                {
                    _maxWeight = 100f;
                }
                _previewWeight = _captureWeight;
                _showHeatmap = FaceBlendShapeFixEditorSettings.DefinitionThumbnailShowHeatmap;
            }

            public override Vector2 GetWindowSize()
            {
                return new Vector2(316f, 386f);
            }

            public override void OnClose()
            {
                BlendShapeThumbnailPreviewer.DestroyTexture(ref _highResTexture);
            }

            public override void OnGUI(Rect rect)
            {
                if (_entry == null ||
                    _previewer == null ||
                    _previewer.IsDisposed ||
                    _previewer.Generation != _expectedGeneration)
                {
                    editorWindow?.Close();
                    return;
                }

                GUILayout.BeginArea(new Rect(8f, 8f, rect.width - 16f, rect.height - 16f));

                // Title & quick view toggles (auto-sized to fit localized text)
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUIContent heatmapContent = new GUIContent(L.Get("editor.definition.preview.heatmap"));
                    GUIContent resetViewContent = new GUIContent(L.Get("editor.definition.preview.popup.reset_view"));
                    float heatmapWidth = EditorStyles.miniButton.CalcSize(heatmapContent).x + 8f;
                    float resetViewWidth = EditorStyles.miniButton.CalcSize(resetViewContent).x + 8f;

                    GUILayout.Label(
                        _entry.BlendShapeName ?? string.Empty,
                        EditorStyles.boldLabel,
                        GUILayout.ExpandWidth(true),
                        GUILayout.MinWidth(40f));

                    bool newHeatmap = GUILayout.Toggle(
                        _showHeatmap,
                        heatmapContent,
                        EditorStyles.miniButton,
                        GUILayout.Width(heatmapWidth));
                    if (newHeatmap != _showHeatmap)
                    {
                        _showHeatmap = newHeatmap;
                        _dirty = true;
                    }

                    if (GUILayout.Button(
                        resetViewContent,
                        EditorStyles.miniButton,
                        GUILayout.Width(resetViewWidth)))
                    {
                        _yaw = 0f;
                        _pitch = 0f;
                        _zoom = 1f;
                        _dirty = true;
                    }
                }

                GUILayout.Space(4f);

                // High-res interactive 3D preview area
                Rect imgRect = GUILayoutUtility.GetRect(300f, 300f, GUILayout.ExpandWidth(false), GUILayout.ExpandHeight(false));
                HandleOrbitAndZoom(imgRect);

                if (_dirty || _highResTexture == null)
                {
                    RebuildHighResTexture();
                }

                if (_highResTexture != null)
                {
                    GUI.DrawTexture(imgRect, _highResTexture, ScaleMode.ScaleToFit, false);
                }

                GUILayout.Space(6f);

                // Live deformation weight slider
                float prevLabelWidth = EditorGUIUtility.labelWidth;
                EditorGUIUtility.labelWidth = 46f;
                float newWeight = EditorGUILayout.Slider(
                    L.Get("editor.definition.preview.popup.weight"),
                    _previewWeight,
                    _minWeight,
                    _maxWeight);
                EditorGUIUtility.labelWidth = prevLabelWidth;

                if (!Mathf.Approximately(newWeight, _previewWeight))
                {
                    _previewWeight = newWeight;
                    _dirty = true;
                }

                // Quick weight buttons
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("0%", EditorStyles.miniButton))
                    {
                        _previewWeight = 0f;
                        _dirty = true;
                    }

                    string currentLabel = L.GetFormat("editor.definition.preview.popup.current_weight", _rendererWeight);
                    if (GUILayout.Button(currentLabel, EditorStyles.miniButton))
                    {
                        _previewWeight = Mathf.Clamp(_rendererWeight, _minWeight, _maxWeight);
                        _dirty = true;
                    }

                    if (GUILayout.Button($"{_captureWeight:0}%", EditorStyles.miniButton))
                    {
                        _previewWeight = _captureWeight;
                        _dirty = true;
                    }
                }

                GUILayout.EndArea();

                if (_dirty)
                {
                    editorWindow?.Repaint();
                }
            }

            private void HandleOrbitAndZoom(Rect imgRect)
            {
                Event evt = Event.current;
                if (evt == null) return;

                int controlId = GUIUtility.GetControlID(FocusType.Passive);
                EditorGUIUtility.AddCursorRect(imgRect, MouseCursor.Orbit);

                switch (evt.type)
                {
                    case EventType.MouseDown:
                        if (evt.button == 0 && imgRect.Contains(evt.mousePosition))
                        {
                            if (evt.clickCount == 2)
                            {
                                _yaw = 0f;
                                _pitch = 0f;
                                _zoom = 1f;
                                _dirty = true;
                            }
                            else
                            {
                                _isDragging = true;
                                GUIUtility.hotControl = controlId;
                            }
                            evt.Use();
                        }
                        break;

                    case EventType.MouseDrag:
                        if (_isDragging && GUIUtility.hotControl == controlId)
                        {
                            _yaw = Mathf.Clamp(_yaw - evt.delta.x * 0.6f, -85f, 85f);
                            _pitch = Mathf.Clamp(_pitch + evt.delta.y * 0.6f, -60f, 60f);
                            _dirty = true;
                            evt.Use();
                        }
                        break;

                    case EventType.MouseUp:
                        if (_isDragging && GUIUtility.hotControl == controlId)
                        {
                            _isDragging = false;
                            GUIUtility.hotControl = 0;
                            evt.Use();
                        }
                        break;

                    case EventType.ScrollWheel:
                        if (imgRect.Contains(evt.mousePosition))
                        {
                            float factor = evt.delta.y > 0f ? 0.9f : 1.1f;
                            _zoom = Mathf.Clamp(_zoom * factor, 0.45f, 2.5f);
                            _dirty = true;
                            evt.Use();
                        }
                        break;
                }
            }

            private void RebuildHighResTexture()
            {
                Color popupBg = EditorGUIUtility.isProSkin ? PopupBgDark : PopupBgLight;
                _previewer.RenderInteractivePreview(
                    _entry,
                    _previewWeight,
                    _yaw,
                    _pitch,
                    _zoom,
                    _showHeatmap,
                    popupBg,
                    ref _highResTexture);

                _dirty = false;
            }
        }
    }
}
