using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;
using L = Triturbo.FaceBlendShapeFix.Localization;

namespace Triturbo.FaceBlendShapeFix.Inspector
{
    internal sealed class TargetShapeDropdown : EditorWindow
    {
        private const float MinWidth = 260f;
        private const float MaxWidth = 380f;
        private const float MinHeight = 160f;
        private const float MaxHeight = 460f;
        private const float SearchPaddingX = 8f;
        private const float SearchPaddingY = 6f;
        private const float SearchHeight = 20f;
        private const float TitleBarHeight = 25f;
        private const float RowHeight = 20f;
        private const float FooterHeight = 26f;
        private const float SeparatorHeight = 1f;

        private SearchField _searchField;
        private readonly List<DisplayRow> _displayRows = new List<DisplayRow>();

        private List<Option> _options = new List<Option>();
        private List<Option> _ndmfOptions = new List<Option>();
        private HashSet<string> _existingNames = new HashSet<string>(StringComparer.Ordinal);
        private HashSet<string> _availableOptionNames = new HashSet<string>(StringComparer.Ordinal);
        private Action<string> _onSelect;
        private bool _allowCustomInput;

        private string _searchText = string.Empty;
        private bool _inNdmfSubmenu;
        private Vector2 _scrollPosition;
        private int _selectedIndex = -1;
        private bool _needsFocus;
        private bool _scrollToSelected;
        private Vector2 _windowSize;

        private static GUIStyle _backgroundStyle;
        private static GUIStyle _headerStyle;
        private static GUIStyle _itemStyle;
        private static GUIStyle _disabledItemStyle;
        private static GUIStyle _separatorStyle;
        private static Texture _backArrowIcon;
        private static Texture _submenuArrowIcon;
        private static GUIStyle _badgeStyle;
        private static GUIStyle _badgeSelectedStyle;
        private static GUIStyle _mutedCenteredStyle;
        private static GUIStyle _footerHintStyle;
        private static GUIStyle _footerActionStyle;
        private static GUIStyle _footerActionSelectedStyle;
        private static bool _cachedProSkin;
        private static GUISkin _cachedSkin;

        public static void Show(
            Rect activatorRect,
            IEnumerable<Option> options,
            Action<string> onSelect,
            bool allowCustomInput = false,
            IEnumerable<string> existingNames = null,
            IEnumerable<Option> ndmfOptions = null)
        {
            var window = CreateInstance<TargetShapeDropdown>();
            window.Initialize(activatorRect.width, options, onSelect, allowCustomInput, existingNames, ndmfOptions);
            Rect screenRect = GUIUtility.GUIToScreenRect(activatorRect);
            if (window._windowSize.x > screenRect.width)
            {
                screenRect.x = screenRect.xMax - window._windowSize.x;
                screenRect.width = window._windowSize.x;
            }
            window.ShowAsDropDown(screenRect, window._windowSize);
        }

        private void OnEnable()
        {
            _searchField ??= new SearchField();
        }

        private void Initialize(
            float activatorWidth,
            IEnumerable<Option> options,
            Action<string> onSelect,
            bool allowCustomInput,
            IEnumerable<string> existingNames,
            IEnumerable<Option> ndmfOptions)
        {
            wantsMouseMove = true;
            _options = options?.ToList() ?? new List<Option>();
            _ndmfOptions = ndmfOptions?.ToList() ?? new List<Option>();
            _onSelect = onSelect;
            _allowCustomInput = allowCustomInput;
            _existingNames = existingNames != null
                ? new HashSet<string>(existingNames.Where(n => !string.IsNullOrEmpty(n)), StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            _availableOptionNames = new HashSet<string>(
                _options.Concat(_ndmfOptions).Select(o => o.BlendShapeName).Where(n => !string.IsNullOrEmpty(n)),
                StringComparer.Ordinal);

            _needsFocus = true;
            _inNdmfSubmenu = false;
            _searchText = string.Empty;
            _windowSize = ComputeWindowSize(activatorWidth);

            RebuildDisplayRows();
        }

        private Vector2 ComputeWindowSize(float activatorWidth)
        {
            float width = Mathf.Clamp(activatorWidth, MinWidth, MaxWidth);
            float topHeight = SearchPaddingY * 2f + SearchHeight + TitleBarHeight + SeparatorHeight;
            int initialRowCount = _options.Count + (_ndmfOptions.Count > 0 ? 1 : 0);
            float listContentHeight = initialRowCount > 0
                ? initialRowCount * RowHeight + 6f
                : RowHeight * 2f;
            float height = Mathf.Clamp(topHeight + listContentHeight, MinHeight, MaxHeight);
            return new Vector2(width, height);
        }

        private string TrimmedSearch => string.IsNullOrEmpty(_searchText) ? string.Empty : _searchText.Trim();
        private bool IsSearching => !string.IsNullOrEmpty(TrimmedSearch);

        private bool ShouldShowFooter()
        {
            if (!_allowCustomInput)
            {
                return false;
            }

            string trimmed = TrimmedSearch;
            return !string.IsNullOrEmpty(trimmed) && !_availableOptionNames.Contains(trimmed);
        }

        private bool CanUseCustomInput(out string customName)
        {
            customName = TrimmedSearch;
            if (!_allowCustomInput || string.IsNullOrEmpty(customName))
            {
                return false;
            }

            if (_existingNames.Contains(customName) || _availableOptionNames.Contains(customName))
            {
                return false;
            }

            return true;
        }

        private int CustomActionRowIndex => _displayRows.Count;

        private void RebuildDisplayRows()
        {
            _displayRows.Clear();
            string trimmed = TrimmedSearch;

            if (!string.IsNullOrEmpty(trimmed))
            {
                string[] tokens = trimmed.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                int exactMatchIndex = -1;

                AddFilteredOptions(_options, isFromNdmf: false, tokens, trimmed, ref exactMatchIndex);
                AddFilteredOptions(_ndmfOptions, isFromNdmf: true, tokens, trimmed, ref exactMatchIndex);

                if (exactMatchIndex >= 0 && _displayRows[exactMatchIndex].Selectable)
                {
                    _selectedIndex = exactMatchIndex;
                }
                else
                {
                    _selectedIndex = FindFirstSelectableIndex();
                }
            }
            else if (_inNdmfSubmenu && _ndmfOptions.Count > 0)
            {
                for (int i = 0; i < _ndmfOptions.Count; i++)
                {
                    _displayRows.Add(DisplayRow.FromOption(_ndmfOptions[i], isFromNdmf: true));
                }

                _selectedIndex = FindFirstSelectableIndex();
            }
            else
            {
                _inNdmfSubmenu = false;
                if (_ndmfOptions.Count > 0)
                {
                    _displayRows.Add(DisplayRow.NdmfSubmenu(
                        L.GetFormat("editor.dropdown.ndmf_submenu", _ndmfOptions.Count),
                        drawSeparatorBelow: _options.Count > 0));
                }

                for (int i = 0; i < _options.Count; i++)
                {
                    _displayRows.Add(DisplayRow.FromOption(_options[i], isFromNdmf: false));
                }

                _selectedIndex = FindFirstSelectableIndex();
            }

            _scrollPosition = Vector2.zero;
            _scrollToSelected = _selectedIndex >= 0 && _selectedIndex < _displayRows.Count;
        }

        private void AddFilteredOptions(
            List<Option> source,
            bool isFromNdmf,
            string[] tokens,
            string trimmed,
            ref int exactMatchIndex)
        {
            for (int i = 0; i < source.Count; i++)
            {
                Option option = source[i];
                if (!MatchesTokens(option, tokens))
                {
                    continue;
                }

                if (exactMatchIndex < 0 &&
                    string.Equals(option.BlendShapeName, trimmed, StringComparison.Ordinal))
                {
                    exactMatchIndex = _displayRows.Count;
                }

                _displayRows.Add(DisplayRow.FromOption(option, isFromNdmf));
            }
        }

        private static bool MatchesTokens(Option option, string[] tokens)
        {
            for (int i = 0; i < tokens.Length; i++)
            {
                string token = tokens[i];
                bool matchesDisplay = option.DisplayName.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
                bool matchesName = option.BlendShapeName.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
                if (!matchesDisplay && !matchesName)
                {
                    return false;
                }
            }

            return true;
        }

        private int FindFirstSelectableIndex()
        {
            for (int i = 0; i < _displayRows.Count; i++)
            {
                if (_displayRows[i].Selectable)
                {
                    return i;
                }
            }

            return CanUseCustomInput(out _) ? CustomActionRowIndex : -1;
        }

        private void MoveSelection(int delta)
        {
            bool hasCustom = CanUseCustomInput(out _);
            int totalSlots = _displayRows.Count + (hasCustom ? 1 : 0);
            if (totalSlots == 0)
            {
                _selectedIndex = -1;
                return;
            }

            int start = _selectedIndex;
            if (start < 0 || start >= totalSlots)
            {
                start = delta > 0 ? -1 : totalSlots;
            }

            int step = delta > 0 ? 1 : -1;
            int remaining = Math.Abs(delta);
            int current = start;

            while (remaining > 0)
            {
                int next = current + step;
                bool moved = false;
                while (next >= 0 && next < totalSlots)
                {
                    if (IsSlotSelectable(next, hasCustom))
                    {
                        current = next;
                        moved = true;
                        break;
                    }
                    next += step;
                }

                if (!moved)
                {
                    break;
                }

                remaining--;
            }

            if (current >= 0 && current < totalSlots && IsSlotSelectable(current, hasCustom))
            {
                _selectedIndex = current;
                _scrollToSelected = _selectedIndex < _displayRows.Count;
            }
        }

        private bool IsSlotSelectable(int slot, bool hasCustom)
        {
            if (slot >= 0 && slot < _displayRows.Count)
            {
                return _displayRows[slot].Selectable;
            }

            return hasCustom && slot == CustomActionRowIndex;
        }

        private void ConfirmSelection()
        {
            if (_selectedIndex >= 0 && _selectedIndex < _displayRows.Count)
            {
                DisplayRow row = _displayRows[_selectedIndex];
                if (row.IsNdmfSubmenu)
                {
                    EnterNdmfSubmenu();
                    return;
                }

                if (row.Selectable)
                {
                    SelectAndClose(row.Option.BlendShapeName);
                }
                return;
            }

            if (CanUseCustomInput(out string customName) && _selectedIndex == CustomActionRowIndex)
            {
                SelectAndClose(customName);
            }
        }

        private void EnterNdmfSubmenu()
        {
            if (_ndmfOptions.Count == 0)
            {
                return;
            }

            _inNdmfSubmenu = true;
            RebuildDisplayRows();
            Repaint();
        }

        private void ExitNdmfSubmenu()
        {
            if (!_inNdmfSubmenu)
            {
                return;
            }

            _inNdmfSubmenu = false;
            RebuildDisplayRows();
            Repaint();
        }

        private void SelectAndClose(string blendShapeName)
        {
            if (string.IsNullOrEmpty(blendShapeName))
            {
                return;
            }

            Close();
            _onSelect?.Invoke(blendShapeName);
        }

        private void OnGUI()
        {
            EnsureStyles();
            HandleKeyboardEvents();

            Rect fullRect = new Rect(0f, 0f, position.width, position.height);
            GUI.Label(fullRect, GUIContent.none, _backgroundStyle);

            // Search bar
            Rect searchRect = new Rect(
                SearchPaddingX,
                SearchPaddingY,
                Mathf.Max(0f, fullRect.width - SearchPaddingX * 2f),
                SearchHeight);

            if (_needsFocus && Event.current.type == EventType.Repaint)
            {
                _searchField.SetFocus();
                _needsFocus = false;
            }

            EditorGUI.BeginChangeCheck();
            string nextSearch = _searchField.OnGUI(searchRect, _searchText);
            if (EditorGUI.EndChangeCheck())
            {
                _searchText = nextSearch ?? string.Empty;
                RebuildDisplayRows();
            }

            // Title / breadcrumb header bar (native DD HeaderStyle)
            float titleTop = SearchPaddingY * 2f + SearchHeight;
            Rect titleRect = new Rect(1f, titleTop, Mathf.Max(0f, fullRect.width - 2f), TitleBarHeight);
            DrawTitleBar(titleRect);

            float listTop = titleRect.yMax;
            bool showFooter = ShouldShowFooter();
            float footerTotalHeight = showFooter ? FooterHeight + SeparatorHeight : 0f;
            float listHeight = Mathf.Max(0f, fullRect.yMax - listTop - footerTotalHeight - 1f);
            Rect listRect = new Rect(1f, listTop, Mathf.Max(0f, fullRect.width - 2f), listHeight);
            DrawOptionsList(listRect);

            if (showFooter)
            {
                float footerSepY = listRect.yMax;
                DrawSeparator(new Rect(1f, footerSepY, Mathf.Max(0f, fullRect.width - 2f), SeparatorHeight));
                Rect footerRect = new Rect(1f, footerSepY + SeparatorHeight, Mathf.Max(0f, fullRect.width - 2f), FooterHeight);
                DrawFooter(footerRect);
            }

            if (Event.current.type == EventType.MouseMove)
            {
                Repaint();
            }
        }

        private void DrawTitleBar(Rect titleRect)
        {
            bool showBack = !IsSearching && _inNdmfSubmenu;
            Event evt = Event.current;

            if (showBack)
            {
                bool isHovered = titleRect.Contains(evt.mousePosition);
                if (evt.type == EventType.Repaint)
                {
                    _headerStyle.Draw(titleRect, new GUIContent(L.Get("editor.dropdown.ndmf_title")), isHovered, false, false, false);

                    if (_backArrowIcon != null)
                    {
                        const float iconSize = 16f;
                        Rect arrowRect = new Rect(
                            Mathf.Round(titleRect.x + 6f),
                            Mathf.Round(titleRect.y + (titleRect.height - iconSize) * 0.5f),
                            iconSize,
                            iconSize);
                        GUI.DrawTexture(arrowRect, _backArrowIcon, ScaleMode.ScaleToFit, true);
                    }
                }

                if (evt.type == EventType.MouseDown && evt.button == 0 && isHovered)
                {
                    evt.Use();
                    ExitNdmfSubmenu();
                }
            }
            else
            {
                string title = IsSearching
                    ? L.Get("editor.dropdown.search_title")
                    : L.Get("editor.dropdown.root_title");
                if (evt.type == EventType.Repaint)
                {
                    _headerStyle.Draw(titleRect, new GUIContent(title), false, false, false, false);
                }
            }
        }

        private void HandleKeyboardEvents()
        {
            Event evt = Event.current;
            if (evt.type != EventType.KeyDown)
            {
                return;
            }

            switch (evt.keyCode)
            {
                case KeyCode.Escape:
                    Close();
                    evt.Use();
                    break;
                case KeyCode.DownArrow:
                    MoveSelection(1);
                    evt.Use();
                    Repaint();
                    break;
                case KeyCode.UpArrow:
                    MoveSelection(-1);
                    evt.Use();
                    Repaint();
                    break;
                case KeyCode.PageDown:
                    MoveSelection(10);
                    evt.Use();
                    Repaint();
                    break;
                case KeyCode.PageUp:
                    MoveSelection(-10);
                    evt.Use();
                    Repaint();
                    break;
                case KeyCode.RightArrow:
                    if (!IsSearching && !_inNdmfSubmenu &&
                        _selectedIndex >= 0 && _selectedIndex < _displayRows.Count &&
                        _displayRows[_selectedIndex].IsNdmfSubmenu)
                    {
                        EnterNdmfSubmenu();
                        evt.Use();
                    }
                    break;
                case KeyCode.LeftArrow:
                case KeyCode.Backspace:
                    if (!IsSearching && _inNdmfSubmenu)
                    {
                        ExitNdmfSubmenu();
                        evt.Use();
                    }
                    break;
                case KeyCode.Return:
                case KeyCode.KeypadEnter:
                    ConfirmSelection();
                    evt.Use();
                    break;
            }
        }

        private void DrawOptionsList(Rect listRect)
        {
            if (_displayRows.Count == 0)
            {
                GUI.Label(listRect, L.Get("editor.dropdown.no_matches"), _mutedCenteredStyle);
                return;
            }

            float contentHeight = _displayRows.Count * RowHeight;
            bool hasScrollbar = contentHeight > listRect.height;
            float contentWidth = listRect.width - (hasScrollbar ? GUI.skin.verticalScrollbar.fixedWidth : 0f);
            Rect viewRect = new Rect(0f, 0f, Mathf.Max(0f, contentWidth), contentHeight);

            if (_scrollToSelected && _selectedIndex >= 0 && _selectedIndex < _displayRows.Count)
            {
                float itemTop = _selectedIndex * RowHeight;
                float itemBottom = itemTop + RowHeight;
                if (itemTop < _scrollPosition.y)
                {
                    _scrollPosition.y = itemTop;
                }
                else if (itemBottom > _scrollPosition.y + listRect.height)
                {
                    _scrollPosition.y = itemBottom - listRect.height;
                }
                _scrollToSelected = false;
            }

            Event evt = Event.current;
            bool pointerInList = listRect.Contains(evt.mousePosition);

            _scrollPosition = GUI.BeginScrollView(listRect, _scrollPosition, viewRect);

            int firstVisible = Mathf.Max(0, Mathf.FloorToInt(_scrollPosition.y / RowHeight));
            int lastVisible = Mathf.Min(_displayRows.Count - 1, Mathf.CeilToInt((_scrollPosition.y + listRect.height) / RowHeight));

            for (int i = firstVisible; i <= lastVisible; i++)
            {
                DisplayRow row = _displayRows[i];
                Rect rowRect = new Rect(0f, i * RowHeight, viewRect.width, RowHeight);

                bool isHovered = pointerInList && rowRect.Contains(evt.mousePosition);
                if (isHovered && evt.type == EventType.MouseMove && row.Selectable)
                {
                    _selectedIndex = i;
                }

                bool isSelected = i == _selectedIndex && row.Selectable;
                if (evt.type == EventType.Repaint)
                {
                    if (row.IsNdmfSubmenu)
                    {
                        DrawSubmenuRow(rowRect, row, isSelected);
                    }
                    else
                    {
                        DrawOptionRow(rowRect, row, isSelected);
                    }

                    if (row.DrawSeparatorBelow)
                    {
                        DrawSeparator(new Rect(rowRect.x + 6f, rowRect.yMax - SeparatorHeight, rowRect.width - 12f, SeparatorHeight));
                    }
                }

                if (row.Selectable && evt.type == EventType.MouseDown && evt.button == 0 && isHovered)
                {
                    evt.Use();
                    if (row.IsNdmfSubmenu)
                    {
                        EnterNdmfSubmenu();
                    }
                    else
                    {
                        SelectAndClose(row.Option.BlendShapeName);
                    }
                    break;
                }
            }

            GUI.EndScrollView();
        }

        private static void DrawSubmenuRow(Rect rowRect, DisplayRow row, bool isSelected)
        {
            const float iconSize = 16f;
            _itemStyle.Draw(rowRect, new GUIContent(row.Label), isSelected, false, isSelected, true);

            if (_submenuArrowIcon != null)
            {
                Rect arrowRect = new Rect(
                    Mathf.Round(rowRect.xMax - iconSize - 4f),
                    Mathf.Round(rowRect.y + (rowRect.height - iconSize) * 0.5f) - 2f,
                    iconSize,
                    iconSize);
                GUI.DrawTexture(arrowRect, _submenuArrowIcon, ScaleMode.ScaleToFit, true);
            }
        }

        private void DrawOptionRow(Rect rowRect, DisplayRow row, bool isSelected)
        {
            Option option = row.Option;
            bool showNdmfBadge = IsSearching && row.IsFromNdmf;
            GUIStyle style = option.Enabled ? _itemStyle : _disabledItemStyle;

            if (showNdmfBadge)
            {
                const float badgeWidth = 44f;
                const float badgeRightMargin = 6f;
                style.Draw(rowRect, GUIContent.none, isSelected, false, isSelected, true);

                Rect textRect = new Rect(
                    rowRect.x,
                    rowRect.y,
                    Mathf.Max(0f, rowRect.width - badgeWidth - badgeRightMargin),
                    rowRect.height);
                style.Draw(textRect, new GUIContent(option.DisplayName), isSelected, false, isSelected, true);

                Rect badgeRect = new Rect(rowRect.xMax - badgeWidth - badgeRightMargin, rowRect.y, badgeWidth, rowRect.height);
                GUI.Label(badgeRect, "NDMF", isSelected ? _badgeSelectedStyle : _badgeStyle);
            }
            else
            {
                style.Draw(rowRect, new GUIContent(option.DisplayName), isSelected, false, isSelected, true);
            }
        }

        private void DrawFooter(Rect footerRect)
        {
            Event evt = Event.current;
            string trimmed = TrimmedSearch;

            if (_existingNames.Contains(trimmed))
            {
                GUI.Label(footerRect, L.GetFormat("editor.dropdown.already_added", trimmed), _footerHintStyle);
                return;
            }

            bool isHovered = footerRect.Contains(evt.mousePosition);
            if (isHovered && evt.type == EventType.MouseMove)
            {
                _selectedIndex = CustomActionRowIndex;
            }

            bool isSelected = _selectedIndex == CustomActionRowIndex;
            if (evt.type == EventType.Repaint)
            {
                Color bg = isSelected
                    ? GetSelectionColor()
                    : isHovered
                        ? GetHoverColor()
                        : GetFooterBackgroundColor();
                EditorGUI.DrawRect(footerRect, bg);
            }

            string actionLabel = "+ " + L.GetFormat("editor.dropdown.use_custom", trimmed);
            Rect labelRect = new Rect(footerRect.x + 10f, footerRect.y, footerRect.width - 18f, footerRect.height);
            GUI.Label(labelRect, actionLabel, isSelected ? _footerActionSelectedStyle : _footerActionStyle);

            if (evt.type == EventType.MouseDown && evt.button == 0 && isHovered)
            {
                evt.Use();
                SelectAndClose(trimmed);
            }
        }

        private static void DrawSeparator(Rect rect)
        {
            if (Event.current.type != EventType.Repaint)
            {
                return;
            }

            if (_separatorStyle != null)
            {
                _separatorStyle.Draw(rect, GUIContent.none, false, false, false, false);
            }
            else
            {
                Color color = EditorGUIUtility.isProSkin
                    ? new Color(0.14f, 0.14f, 0.14f, 1f)
                    : new Color(0.6f, 0.6f, 0.6f, 1f);
                EditorGUI.DrawRect(rect, color);
            }
        }

        private static Color GetSelectionColor()
        {
            return EditorGUIUtility.isProSkin
                ? new Color(0.17f, 0.36f, 0.53f, 1f)
                : new Color(0.23f, 0.45f, 0.69f, 1f);
        }

        private static Color GetHoverColor()
        {
            return EditorGUIUtility.isProSkin
                ? new Color(0.27f, 0.27f, 0.27f, 1f)
                : new Color(0.84f, 0.84f, 0.84f, 1f);
        }

        private static Color GetFooterBackgroundColor()
        {
            return EditorGUIUtility.isProSkin
                ? new Color(0.19f, 0.19f, 0.19f, 1f)
                : new Color(0.82f, 0.82f, 0.82f, 1f);
        }

        private static void EnsureStyles()
        {
            if (_itemStyle != null && _cachedProSkin == EditorGUIUtility.isProSkin && _cachedSkin == GUI.skin)
            {
                return;
            }

            _cachedProSkin = EditorGUIUtility.isProSkin;
            _cachedSkin = GUI.skin;

            _backgroundStyle = GUI.skin.FindStyle("DD Background") ?? GUIStyle.none;
            _headerStyle = GUI.skin.FindStyle("DD HeaderStyle") ?? new GUIStyle(EditorStyles.boldLabel)
            {
                alignment = TextAnchor.MiddleCenter
            };

            GUIStyle baseItemStyle = GUI.skin.FindStyle("DD ItemStyle") ?? EditorStyles.label;
            _itemStyle = new GUIStyle(baseItemStyle)
            {
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                padding = new RectOffset(14, 18, 0, 0)
            };

            _disabledItemStyle = new GUIStyle(_itemStyle);
            _disabledItemStyle.normal.textColor = EditorGUIUtility.isProSkin
                ? new Color(0.55f, 0.55f, 0.55f, 1f)
                : new Color(0.45f, 0.45f, 0.45f, 1f);

            _separatorStyle = GUI.skin.FindStyle("DefaultLineSeparator");
            _backArrowIcon = EditorGUIUtility.IconContent("ArrowNavigationLeft").image;
            _submenuArrowIcon = EditorGUIUtility.IconContent("ArrowNavigationRight").image;

            _badgeStyle = new GUIStyle(EditorStyles.miniLabel)
            {
                alignment = TextAnchor.MiddleRight,
                padding = new RectOffset(0, 0, 0, 0)
            };
            _badgeStyle.normal.textColor = EditorGUIUtility.isProSkin
                ? new Color(0.6f, 0.72f, 0.85f, 1f)
                : new Color(0.2f, 0.4f, 0.65f, 1f);

            _badgeSelectedStyle = new GUIStyle(_badgeStyle);
            _badgeSelectedStyle.normal.textColor = new Color(0.88f, 0.94f, 1f, 1f);

            _mutedCenteredStyle = new GUIStyle(EditorStyles.centeredGreyMiniLabel)
            {
                alignment = TextAnchor.MiddleCenter,
                wordWrap = true
            };

            _footerHintStyle = new GUIStyle(EditorStyles.miniLabel)
            {
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                padding = new RectOffset(10, 10, 0, 0)
            };
            _footerHintStyle.normal.textColor = EditorGUIUtility.isProSkin
                ? new Color(0.6f, 0.6f, 0.6f, 1f)
                : new Color(0.4f, 0.4f, 0.4f, 1f);

            _footerActionStyle = new GUIStyle(EditorStyles.boldLabel)
            {
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                padding = new RectOffset(0, 0, 0, 0)
            };

            _footerActionSelectedStyle = new GUIStyle(_footerActionStyle);
            _footerActionSelectedStyle.normal.textColor = Color.white;
        }

        private readonly struct DisplayRow
        {
            public bool IsNdmfSubmenu { get; }
            public bool IsFromNdmf { get; }
            public bool DrawSeparatorBelow { get; }
            public string Label { get; }
            public Option Option { get; }
            public bool Selectable => IsNdmfSubmenu || Option.Enabled;

            private DisplayRow(bool isNdmfSubmenu, bool isFromNdmf, bool drawSeparatorBelow, string label, Option option)
            {
                IsNdmfSubmenu = isNdmfSubmenu;
                IsFromNdmf = isFromNdmf;
                DrawSeparatorBelow = drawSeparatorBelow;
                Label = label;
                Option = option;
            }

            public static DisplayRow NdmfSubmenu(string label, bool drawSeparatorBelow) =>
                new DisplayRow(true, true, drawSeparatorBelow, label, default);

            public static DisplayRow FromOption(Option option, bool isFromNdmf) =>
                new DisplayRow(false, isFromNdmf, false, option.DisplayName, option);
        }

        internal readonly struct Option
        {
            public string BlendShapeName { get; }
            public string DisplayName { get; }
            public bool Enabled { get; }

            public Option(string blendShapeName, string displayName, bool enabled = true)
            {
                BlendShapeName = blendShapeName;
                DisplayName = string.IsNullOrEmpty(displayName) ? blendShapeName : displayName;
                Enabled = enabled;
            }
        }
    }
}
