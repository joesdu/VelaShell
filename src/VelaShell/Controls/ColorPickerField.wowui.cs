using VelaShell.Controls.Controls;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Themes;
using WowUI.ArcDesign;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Controls;

/// <summary>
/// 颜色选择字段：外观形同输入框的色块按钮，点击弹出锚定取色浮层，包含
/// <see cref="ColorSpectrumPad" />、<see cref="HueStrip" />、新旧对比色块、
/// 十六进制输入框（<c>#RRGGBB</c>）、预设 / 主题色板以及可选一键清除按钮。
/// </summary>
public partial class ColorPickerField
{
    private static readonly ushort ClsPopover = CssAtomRegistry.Intern("vela-color-popover");
    private static readonly ushort ClsCompareRow = CssAtomRegistry.Intern("vela-color-compare-row");
    private static readonly ushort ClsCompare = CssAtomRegistry.Intern("vela-color-compare");
    private static readonly ushort ClsCompareHalf = CssAtomRegistry.Intern("vela-color-compare-half");
    private static readonly ushort ClsHexInput = CssAtomRegistry.Intern("vela-color-hex-input");
    private static readonly ushort ClsSwatchSection = CssAtomRegistry.Intern("vela-color-swatch-section");
    private static readonly ushort ClsSwatchTitle = CssAtomRegistry.Intern("vela-color-swatch-title");
    private static readonly ushort ClsSwatchGrid = CssAtomRegistry.Intern("vela-color-swatch-grid");
    private static readonly ushort ClsSwatchBtn = CssAtomRegistry.Intern("vela-color-swatch-btn");
    private static readonly ushort ClsSwatchCurrent = CssAtomRegistry.Intern("vela-color-swatch-current");
    private static readonly ushort ClsClearBtn = CssAtomRegistry.Intern("vela-color-clear-btn");

    private static readonly Hsv NeutralStart = new(210d, 0.6d, 0.9d);

    private readonly ArcScopedState<bool> _open = new(false);
    private NodeId _triggerNode = NodeId.None;
    private NodeId _ownedPortalRoot = NodeId.None;
    private PortalOverlayManager? _overlayManager;
    private PortalOverlayManager? _activeOverlays;
    private OverlayEntry? _openEntry;
    private NodeId _popoverNode = NodeId.None;
    private bool _closingInternally;
    private bool _syncing;
    private Hsv _hsv = NeutralStart;

    // 浮层打开时的活引用（关闭即清空）。
    private ColorSpectrumPad? _pad;
    private HueStrip? _hueBar;
    private NodeId _previewChipNode = NodeId.None;
    private NodeId _hexInputNode = NodeId.None;
    private bool _hexInputFocused;
    private readonly List<(NodeId Node, ColorRgba Color)> _swatchButtons = [];

    /// <summary>可选外部覆盖层管理器；未指定或属于其他窗口 Arena 时在组件内部创建隔离 Portal。</summary>
    public PortalOverlayManager? OverlayManager
    {
        get => _overlayManager;
        set
        {
            if (ReferenceEquals(_overlayManager, value)) return;
            _overlayManager = value;
            if (MountedArena is { } arena)
            {
                PortalOverlayManager? resolved = ResolveOverlayManagerForArena(arena, value);
                if (resolved is not null && !ReferenceEquals(_activeOverlays, resolved))
                {
                    CloseOverlayCore();
                    _activeOverlays = resolved;
                    if (!_ownedPortalRoot.IsNone && arena.IsAlive(_ownedPortalRoot))
                    {
                        arena.DestroySubtree(_ownedPortalRoot);
                        _ownedPortalRoot = NodeId.None;
                    }
                }
            }
        }
    }

    private static PortalOverlayManager? ResolveOverlayManagerForArena(NodeArena arena, PortalOverlayManager? candidate)
    {
        if (candidate is not null && ReferenceEquals(candidate.Arena, arena))
        {
            return candidate;
        }
        if (PortalOverlayManager.TryGetForArena(arena) is { } ambient && ReferenceEquals(ambient.Arena, arena))
        {
            return ambient;
        }
        if (VelaUiHost.TryGetContext(arena)?.Overlays is { } windowOverlays && ReferenceEquals(windowOverlays.Arena, arena))
        {
            return windowOverlays;
        }
        return null;
    }

    /// <summary>可选显式视口矩形，用于浮层自动翻转 / 防出界定位。</summary>
    public LayoutRect ViewportRect { get; set; }

    /// <summary>值变更事件（提交颜色或清除时触发）。</summary>
    public event EventHandler<string?>? ValueChanged;

    /// <summary>浮层当前是否处于展开状态。</summary>
    public bool IsOpen => _open.Value;

    /// <summary>当前 <see cref="Value" /> 是否为可解析的十六进制颜色。</summary>
    public bool HasValidColor => ColorHex.TryParseHex(Value, out _);

    private ColorRgba DisplayChipBackground =>
        ColorHex.TryParseHex(Value, out ColorRgba parsed) ? parsed : VelaShellDesignTokens.Transparent;

    private string DisplayLabel =>
        ColorHex.TryParseHex(Value, out _)
            ? Value!.Trim().ToUpperInvariant()
            : EmptyText ?? string.Empty;

    /// <summary>打开取色浮层。</summary>
    public void Open() => SetOpen(true);

    /// <summary>关闭取色浮层。</summary>
    public void Close() => SetOpen(false);

    /// <summary>切换取色浮层开关。</summary>
    public void Toggle() => SetOpen(!IsOpen);

    private void SetOpen(bool open)
    {
        _open.Value = open;
        SyncOverlay();
    }

    private void HandleTriggerClick() => Toggle();

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _open.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        if (ResolveOverlayManagerForArena(arena, _overlayManager) is { } externalOverlays)
        {
            _activeOverlays = externalOverlays;
        }
        else
        {
            _ownedPortalRoot = arena.CreateNode(ElementTag.Portal, "vela-color-picker-portal");
            arena.AppendChild(rootNode, _ownedPortalRoot);
            _activeOverlays = new PortalOverlayManager(arena, _ownedPortalRoot);
        }

        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() =>
        {
            _ = _open.Value;
            if (arena.IsAlive(rootNode))
            {
                SyncOverlay();
            }
        }, scheduler));

        disposables.Add(new ReactiveEffect(() =>
        {
            string tip = LocalizedStrings.Instance["ColorPicker_Tip"];
            if (!_triggerNode.IsNone && arena.IsAlive(_triggerNode))
            {
                SemanticsTree.SetSemantics(
                    arena,
                    _triggerNode,
                    role: SemanticsRole.Button,
                    name: AriaLabel ?? tip,
                    value: DisplayLabel,
                    helpText: tip);
            }
        }, scheduler));

        disposables.Add(new ActionDisposable(() =>
        {
            CloseOverlayCore();
            _activeOverlays = null;
            _ownedPortalRoot = NodeId.None;
        }));

        BindConfigThemeIfPresent(arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);

        if (!_popoverNode.IsNone && arena.IsAlive(_popoverNode))
        {
            ApplyExtendedLayoutTree(arena, _popoverNode, in token);
            StyleResolver.ResolveTree(arena, _popoverNode);
        }
    }

    private void SyncOverlay()
    {
        if (IsOpen)
        {
            OpenOverlayCore();
        }
        else
        {
            CloseOverlayCore();
        }
    }

    private void OpenOverlayCore()
    {
        if (_openEntry is { IsOpen: true }
            || MountedArena is not { } arena
            || _activeOverlays is null
            || !ReferenceEquals(_activeOverlays.Arena, arena)
            || _triggerNode.IsNone
            || !arena.IsAlive(_triggerNode))
        {
            return;
        }

        IReadOnlyList<ColorRgba> swatches = ResolveSwatches(out string? swatchTitle);
        ColorRgba? original = ColorHex.TryParseHex(Value, out ColorRgba parsed) ? parsed : null;
        _hsv = original is { } start
            ? Hsv.From(start)
            : swatches.Count > 0 ? Hsv.From(swatches[0]) : NeutralStart;

        ResolvedTheme theme = CurrentTheme;
        ArcGlobalToken token = ResolveArcToken(in theme, Config, out _);
        ushort scopeId = StyleKey.ScopeId;
        float estHeight = 250f + (swatches.Count > 0 ? 64f : 0f) + (ClearText is not null ? 38f : 0f);

        _openEntry = _activeOverlays.OpenAnchored(
            kind: OverlayKind.Popover,
            anchorNode: _triggerNode,
            viewportRect: ResolveViewportRect(ViewportRect),
            popupWidth: 260f,
            popupHeight: estHeight,
            placement: OverlayPlacement.BottomLeft,
            offset: 6f,
            viewportPadding: 8f,
            autoFlip: true,
            autoShift: true,
            dismissOnClickOutside: true,
            dismissOnEscape: true,
            restoreFocusOnClose: true,
            renderContent: (ref ComponentMountContext c, NodeId host, NodeId before, ref DisposableBag d) =>
            {
                BuildPopoverContent(arena, ref c, host, before, ref d, scopeId, in token, original, swatches, swatchTitle);
            },
            onClosed: (entry, reason) =>
            {
                if (ReferenceEquals(_openEntry, entry))
                {
                    _openEntry = null;
                    ClearPopoverRefs();
                }
                if (!_closingInternally
                    && reason != OverlayDismissReason.Programmatic
                    && reason != OverlayDismissReason.OverlayLayerDisposed)
                {
                    _open.Value = false;
                }
            });
    }

    private void BuildPopoverContent(
        NodeArena arena,
        ref ComponentMountContext c,
        NodeId host,
        NodeId before,
        ref DisposableBag d,
        ushort scopeId,
        in ArcGlobalToken token,
        ColorRgba? original,
        IReadOnlyList<ColorRgba> swatches,
        string? swatchTitle)
    {
        NodeId card = c.CreateElement(ElementTag.Div, "vela-color-popover");
        StyleResolver.SetNodeScope(arena, card, scopeId);
        arena.ToggleClass(card, ClsPopover, true);
        c.AttachChild(host, card, before);
        _popoverNode = card;

        d.Add(new ActionDisposable(ClearPopoverRefs));

        // 1) 饱和度 / 明度面板（必须绑定当前窗口自身的 RenderFramePipeline，禁止跨窗口写主窗口 Pipeline）
        RenderFramePipeline? activePipeline = NodeImageBinding.TryGetPipeline(arena);
        var pad = new ColorSpectrumPad
        {
            Width = ColorSpectrumPad.DefaultWidth,
            Height = ColorSpectrumPad.DefaultHeight,
            Hue = _hsv.Hue,
            Saturation = _hsv.Saturation,
            Value = _hsv.Value,
            Pipeline = activePipeline,
        };
        c.MountChild(pad, card, ref d);
        _pad = pad;

        // 2) 色相条
        var hueBar = new HueStrip
        {
            Width = HueStrip.DefaultWidth,
            Height = HueStrip.DefaultHeight,
            Hue = _hsv.Hue,
            Pipeline = activePipeline,
        };
        c.MountChild(hueBar, card, ref d);
        _hueBar = hueBar;

        pad.ValueChanged += OnPadValueChanged;
        pad.Committed += OnEditorCommitted;
        hueBar.HueChanged += OnHueValueChanged;
        hueBar.Committed += OnEditorCommitted;
        d.Add(new ActionDisposable(() =>
        {
            pad.ValueChanged -= OnPadValueChanged;
            pad.Committed -= OnEditorCommitted;
            hueBar.HueChanged -= OnHueValueChanged;
            hueBar.Committed -= OnEditorCommitted;
        }));

        // 3) 新旧对比 + 十六进制输入框
        NodeId compareRow = c.CreateElement(ElementTag.Div, "vela-color-compare-row");
        StyleResolver.SetNodeScope(arena, compareRow, scopeId);
        arena.ToggleClass(compareRow, ClsCompareRow, true);
        arena.AppendChild(card, compareRow);

        NodeId compare = c.CreateElement(ElementTag.Div, "vela-color-compare");
        StyleResolver.SetNodeScope(arena, compare, scopeId);
        arena.ToggleClass(compare, ClsCompare, true);
        arena.AppendChild(compareRow, compare);

        NodeId origChip = c.CreateElement(ElementTag.Div, "vela-color-original");
        StyleResolver.SetNodeScope(arena, origChip, scopeId);
        arena.ToggleClass(origChip, ClsCompareHalf, true);
        StyleResolver.SetInlineStyle(arena, origChip, new StyleDeclaration
        {
            Background = original ?? VelaShellDesignTokens.Transparent,
        });
        arena.AppendChild(compare, origChip);

        NodeId previewChip = c.CreateElement(ElementTag.Div, "vela-color-preview");
        StyleResolver.SetNodeScope(arena, previewChip, scopeId);
        arena.ToggleClass(previewChip, ClsCompareHalf, true);
        arena.AppendChild(compare, previewChip);
        _previewChipNode = previewChip;

        NodeId hexInput = c.CreateElement(ElementTag.Input, "vela-color-hex-input");
        StyleResolver.SetNodeScope(arena, hexInput, scopeId);
        arena.ToggleClass(hexInput, ClsHexInput, true);
        arena.SetTabIndex(hexInput, 0);
        arena.AppendChild(compareRow, hexInput);
        _hexInputNode = hexInput;

        void OnHexFocus(RoutedEvent _) => _hexInputFocused = true;
        void OnHexBlur(RoutedEvent _)
        {
            _hexInputFocused = false;
            CommitHexText();
        }
        void OnHexKeyDown(RoutedEvent evt)
        {
            if ((VirtualKey)evt.KeyCode == VirtualKey.Enter)
            {
                CommitHexText();
                evt.PreventDefault();
                evt.StopPropagation();
            }
        }
        void OnHexTextInput(RoutedEvent evt)
        {
            if (!arena.IsAlive(hexInput)) return;
            string current = arena.GetText(hexInput) ?? string.Empty;
            string next = evt.IsIncrementalTextInput ? current + (evt.Text ?? string.Empty) : (evt.Text ?? string.Empty);
            if (next.Length > 9) next = next[..9];
            arena.SetText(hexInput, next);
        }

        arena.AddEventListener(hexInput, EventKind.Focus, OnHexFocus);
        arena.AddEventListener(hexInput, EventKind.Blur, OnHexBlur);
        arena.AddEventListener(hexInput, EventKind.KeyDown, OnHexKeyDown);
        arena.AddEventListener(hexInput, EventKind.TextInput, OnHexTextInput);
        d.Add(new ActionDisposable(() =>
        {
            if (!arena.IsAlive(hexInput)) return;
            arena.RemoveEventListener(hexInput, EventKind.Focus, OnHexFocus);
            arena.RemoveEventListener(hexInput, EventKind.Blur, OnHexBlur);
            arena.RemoveEventListener(hexInput, EventKind.KeyDown, OnHexKeyDown);
            arena.RemoveEventListener(hexInput, EventKind.TextInput, OnHexTextInput);
        }));

        // 4) 色板
        _swatchButtons.Clear();
        if (swatches.Count > 0)
        {
            NodeId section = c.CreateElement(ElementTag.Div, "vela-color-swatch-section");
            StyleResolver.SetNodeScope(arena, section, scopeId);
            arena.ToggleClass(section, ClsSwatchSection, true);
            arena.AppendChild(card, section);

            if (!string.IsNullOrEmpty(swatchTitle))
            {
                NodeId titleNode = c.CreateText(section, swatchTitle, "vela-color-swatch-title");
                StyleResolver.SetNodeScope(arena, titleNode, scopeId);
                arena.ToggleClass(titleNode, ClsSwatchTitle, true);
            }

            NodeId grid = c.CreateElement(ElementTag.Div, "vela-color-swatch-grid");
            StyleResolver.SetNodeScope(arena, grid, scopeId);
            arena.ToggleClass(grid, ClsSwatchGrid, true);
            arena.AppendChild(section, grid);

            for (int i = 0; i < swatches.Count; i++)
            {
                ColorRgba swatchColor = swatches[i];
                string hex = ColorHex.ToHex(swatchColor);
                NodeId btn = c.CreateElement(ElementTag.Button, $"vela-color-swatch-{i}");
                StyleResolver.SetNodeScope(arena, btn, scopeId);
                arena.ToggleClass(btn, ClsSwatchBtn, true);
                arena.SetTabIndex(btn, 0);
                StyleResolver.SetInlineStyle(arena, btn, new StyleDeclaration { Background = swatchColor });
                SemanticsTree.SetSemantics(arena, btn, role: SemanticsRole.Button, name: hex, helpText: hex);
                arena.AppendChild(grid, btn);

                void OnSwatchClick(RoutedEvent evt)
                {
                    evt.StopPropagation();
                    ApplyColor(swatchColor);
                }
                arena.AddEventListener(btn, EventKind.Click, OnSwatchClick);
                d.Add(new ActionDisposable(() =>
                {
                    if (arena.IsAlive(btn))
                    {
                        arena.RemoveEventListener(btn, EventKind.Click, OnSwatchClick);
                    }
                }));

                _swatchButtons.Add((btn, swatchColor));
            }
        }

        // 5) 可选清除按钮
        if (ClearText is { } clearLabel)
        {
            NodeId clearBtn = c.CreateElement(ElementTag.Button, "vela-color-clear-btn");
            StyleResolver.SetNodeScope(arena, clearBtn, scopeId);
            arena.ToggleClass(clearBtn, ClsClearBtn, true);
            arena.SetTabIndex(clearBtn, 0);
            c.CreateText(clearBtn, clearLabel, "vela-color-clear-text");
            arena.AppendChild(card, clearBtn);

            void OnClearClick(RoutedEvent evt)
            {
                evt.StopPropagation();
                UpdateValue(string.Empty);
                Close();
            }
            arena.AddEventListener(clearBtn, EventKind.Click, OnClearClick);
            d.Add(new ActionDisposable(() =>
            {
                if (arena.IsAlive(clearBtn))
                {
                    arena.RemoveEventListener(clearBtn, EventKind.Click, OnClearClick);
                }
            }));
        }

        ShowPreview();
        MarkCurrentSwatch();

        ApplyExtendedLayoutTree(arena, card, in token);
        StyleResolver.ResolveTree(arena, card);
    }

    private void CloseOverlayCore()
    {
        if (_openEntry is { IsOpen: true } entry && _activeOverlays is not null)
        {
            _closingInternally = true;
            try
            {
                _activeOverlays.Close(entry, OverlayDismissReason.Programmatic);
            }
            finally
            {
                _closingInternally = false;
            }
        }
        _openEntry = null;
        ClearPopoverRefs();
    }

    private void ClearPopoverRefs()
    {
        _popoverNode = NodeId.None;
        _pad = null;
        _hueBar = null;
        _previewChipNode = NodeId.None;
        _hexInputNode = NodeId.None;
        _hexInputFocused = false;
        _swatchButtons.Clear();
    }

    private void OnPadValueChanged(object? sender, EventArgs e)
    {
        if (_syncing || _pad is null) return;
        _hsv = _hsv with { Saturation = _pad.Saturation, Value = _pad.Value };
        ShowPreview();
    }

    private void OnHueValueChanged(object? sender, EventArgs e)
    {
        if (_syncing || _hueBar is null) return;
        _hsv = _hsv with { Hue = _hueBar.Hue };
        _syncing = true;
        try
        {
            _pad?.Hue = _hueBar.Hue;
        }
        finally
        {
            _syncing = false;
        }
        ShowPreview();
    }

    private void OnEditorCommitted(object? sender, EventArgs e) => Commit();

    private void CommitHexText()
    {
        if (MountedArena is not { } arena || _hexInputNode.IsNone || !arena.IsAlive(_hexInputNode))
        {
            return;
        }
        string? raw = arena.GetText(_hexInputNode);
        if (ColorHex.TryParseHex(raw, out ColorRgba parsed))
        {
            ApplyColor(parsed);
        }
        else
        {
            arena.SetText(_hexInputNode, ColorHex.ToHex(_hsv.ToColor()));
        }
    }

    private void ApplyColor(ColorRgba color)
    {
        Hsv next = Hsv.From(color);
        if (next.Saturation <= 0d || next.Value <= 0d)
        {
            next = next with { Hue = _hsv.Hue };
        }
        _hsv = next;
        SyncEditors();
        Commit();
    }

    private void Commit()
    {
        string hex = ColorHex.ToHex(_hsv.ToColor());
        if (!string.Equals(Value?.Trim(), hex, StringComparison.OrdinalIgnoreCase))
        {
            UpdateValue(hex);
        }
        ShowPreview();
        MarkCurrentSwatch();
    }

    private void UpdateValue(string? next)
    {
        Value = next;
        OnValueChanged?.Invoke(next);
        ValueChanged?.Invoke(this, next);
    }

    private void SyncEditors()
    {
        _syncing = true;
        try
        {
            _hueBar?.Hue = _hsv.Hue;
            if (_pad is not null)
            {
                _pad.Hue = _hsv.Hue;
                _pad.Saturation = _hsv.Saturation;
                _pad.Value = _hsv.Value;
            }
        }
        finally
        {
            _syncing = false;
        }
        ShowPreview();
    }

    private void ShowPreview()
    {
        if (MountedArena is not { } arena) return;
        ColorRgba color = _hsv.ToColor();
        if (!_previewChipNode.IsNone && arena.IsAlive(_previewChipNode))
        {
            StyleResolver.SetInlineStyle(arena, _previewChipNode, new StyleDeclaration { Background = color });
        }
        if (!_hexInputFocused && !_hexInputNode.IsNone && arena.IsAlive(_hexInputNode))
        {
            arena.SetText(_hexInputNode, ColorHex.ToHex(color));
        }
    }

    private IReadOnlyList<ColorRgba> ResolveSwatches(out string? title)
    {
        List<ColorRgba> colors = [];
        if (Swatches is not null)
        {
            foreach (string hex in Swatches)
            {
                if (ColorHex.TryParseHex(hex, out ColorRgba parsed))
                {
                    colors.Add(parsed);
                }
            }
        }
        if (colors.Count > 0)
        {
            title = SwatchesTitle;
            return colors;
        }
        title = Strings.Get("ColorPicker_ThemePalette");
        return ConnectionAccent.PaletteColors();
    }

    private void MarkCurrentSwatch()
    {
        if (MountedArena is not { } arena) return;
        ColorRgba current = _hsv.ToColor();
        for (int i = 0; i < _swatchButtons.Count; i++)
        {
            (NodeId node, ColorRgba swatch) = _swatchButtons[i];
            if (!arena.IsAlive(node)) continue;
            bool isCurrent = swatch.R == current.R && swatch.G == current.G && swatch.B == current.B;
            arena.ToggleClass(node, ClsSwatchCurrent, isCurrent);
        }
    }

    private readonly record struct Hsv(double Hue, double Saturation, double Value)
    {
        public static Hsv From(ColorRgba color)
        {
            (double h, double s, double v) = ColorHex.RgbToHsv(color);
            return new Hsv(h, s, v);
        }

        public ColorRgba ToColor() => ColorHex.HsvToRgb(Hue, Saturation, Value);
    }
}
