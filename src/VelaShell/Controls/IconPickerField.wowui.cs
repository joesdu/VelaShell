using VelaShell.Controls.Controls;
using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Themes;
using WowUI.ArcDesign;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Controls;

/// <summary>
/// 标签页图标选择字段：按钮预览当前 <see cref="LucideIcon" />（单色字形或 <see cref="VelaTabLogos" /> 多色 logo）
/// 与图标名称，点击弹出锚定浮层，在单色字形区、多色品牌 logo 区以及「跟随协议」之间一键选择。
/// </summary>
public partial class IconPickerField
{
    private static readonly ushort ClsPopover = CssAtomRegistry.Intern("vela-icon-popover");
    private static readonly ushort ClsGrid = CssAtomRegistry.Intern("vela-icon-grid");
    private static readonly ushort ClsDivider = CssAtomRegistry.Intern("vela-icon-divider");
    private static readonly ushort ClsCell = CssAtomRegistry.Intern("vela-icon-cell");
    private static readonly ushort ClsCellCurrent = CssAtomRegistry.Intern("vela-icon-cell-current");
    private static readonly ushort ClsDefaultBtn = CssAtomRegistry.Intern("vela-icon-default-btn");

    private readonly ArcScopedState<bool> _open = new(false);
    private NodeId _triggerNode = NodeId.None;
    private NodeId _ownedPortalRoot = NodeId.None;
    private PortalOverlayManager? _overlayManager;
    private PortalOverlayManager? _activeOverlays;
    private OverlayEntry? _openEntry;
    private NodeId _popoverNode = NodeId.None;
    private bool _closingInternally;

    /// <summary>可选外部覆盖层管理器；未指定或属于其他窗口 Arena 时优先接入窗口顶层 Portal。</summary>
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

    /// <summary>值变更事件（点选图标格或点击重置按钮时触发）。</summary>
    public event EventHandler<string?>? ValueChanged;

    /// <summary>图标浮层当前是否展开。</summary>
    public bool IsOpen => _open.Value;

    /// <summary>当前是否选中了有效的自定义图标。</summary>
    public bool HasChosenIcon => SessionTabIcons.Find(Value) is not null;

    /// <summary>字段上显示的文本（测试用）。</summary>
    internal string? ValueTextForTest => DisplayLabel;

    private string? DisplayIconKey
    {
        get
        {
            SessionTabIconChoice? chosen = SessionTabIcons.Find(Value);
            return chosen is not null ? SessionTabIcons.ResourceKey(chosen.Id) : DefaultIconKey;
        }
    }

    private ColorRgba? DisplayIconForeground
    {
        get
        {
            VelaThemeTokens tokens = VelaShellDesignTokens.ResolveTokens(MountedArena);
            return HasChosenIcon ? tokens.TextPrimary : tokens.TextMuted;
        }
    }

    private string DisplayLabel
    {
        get
        {
            SessionTabIconChoice? chosen = SessionTabIcons.Find(Value);
            return chosen is not null ? LocalizedStrings.Instance[chosen.NameKey] : (EmptyText ?? string.Empty);
        }
    }

    /// <summary>打开图标浮层。</summary>
    public void Open() => SetOpen(true);

    /// <summary>关闭图标浮层。</summary>
    public void Close() => SetOpen(false);

    /// <summary>切换图标浮层开关。</summary>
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
            _ownedPortalRoot = arena.CreateNode(ElementTag.Portal, "vela-icon-picker-portal");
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
            string name = LocalizedStrings.Instance["Profile_TabIcon"];
            string tip = LocalizedStrings.Instance["IconPicker_Tip"];
            if (!_triggerNode.IsNone && arena.IsAlive(_triggerNode))
            {
                SemanticsTree.SetSemantics(
                    arena,
                    _triggerNode,
                    role: SemanticsRole.Button,
                    name: AriaLabel ?? name,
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
            || _triggerNode.IsNone)
        {
            return;
        }

        ResolvedTheme theme = CurrentTheme;
        ArcGlobalToken token = ResolveArcToken(in theme, Config, out _);
        ushort scopeId = StyleKey.ScopeId;
        LayoutRect viewport = ResolveViewportRect(ViewportRect);
        float popupHeight = ComputePopoverHeight(in viewport);

        _openEntry = _activeOverlays.OpenAnchored(
            kind: OverlayKind.Popover,
            anchorNode: _triggerNode,
            viewportRect: viewport,
            popupWidth: 248f,
            popupHeight: popupHeight,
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
                BuildPopoverContent(arena, ref c, host, before, ref d, scopeId, in token);
            },
            onClosed: (entry, reason) =>
            {
                if (ReferenceEquals(_openEntry, entry))
                {
                    _openEntry = null;
                    _popoverNode = NodeId.None;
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
        in ArcGlobalToken token)
    {
        NodeId card = c.CreateElement(ElementTag.Div, "vela-icon-popover");
        StyleResolver.SetNodeScope(arena, card, scopeId);
        arena.ToggleClass(card, ClsPopover, true);
        c.AttachChild(host, card, before);
        _popoverNode = card;

        d.Add(new ActionDisposable(() => _popoverNode = NodeId.None));

        SessionTabIconChoice? chosen = SessionTabIcons.Find(Value);

        NodeId iconGrid = c.CreateElement(ElementTag.Div, "vela-icon-grid-mono");
        StyleResolver.SetNodeScope(arena, iconGrid, scopeId);
        arena.ToggleClass(iconGrid, ClsGrid, true);
        arena.AppendChild(card, iconGrid);

        NodeId divider = c.CreateElement(ElementTag.Div, "vela-icon-divider");
        StyleResolver.SetNodeScope(arena, divider, scopeId);
        arena.ToggleClass(divider, ClsDivider, true);
        arena.AppendChild(card, divider);

        NodeId logoGrid = c.CreateElement(ElementTag.Div, "vela-icon-grid-logo");
        StyleResolver.SetNodeScope(arena, logoGrid, scopeId);
        arena.ToggleClass(logoGrid, ClsGrid, true);
        arena.AppendChild(card, logoGrid);

        foreach (SessionTabIconChoice choice in SessionTabIcons.All)
        {
            string? key = SessionTabIcons.ResourceKey(choice.Id);
            bool isCurrent = chosen is not null && string.Equals(chosen.Id, choice.Id, StringComparison.Ordinal);
            NodeId grid = choice.IsLogo ? logoGrid : iconGrid;

            NodeId cell = c.CreateElement(ElementTag.Button, $"vela-icon-cell-{choice.Id}");
            StyleResolver.SetNodeScope(arena, cell, scopeId);
            arena.ToggleClass(cell, ClsCell, true);
            if (isCurrent)
            {
                arena.ToggleClass(cell, ClsCellCurrent, true);
            }
            arena.SetTabIndex(cell, 0);
            arena.AppendChild(grid, cell);

            string label = Strings.Get(choice.NameKey);
            SemanticsTree.SetSemantics(arena, cell, role: SemanticsRole.Button, name: label, helpText: label);

            var icon = new LucideIcon
            {
                IconKey = key,
                Size = 15d,
            };
            c.MountChild(icon, cell, ref d);

            string capturedId = choice.Id;
            void OnCellClick(RoutedEvent evt)
            {
                evt.StopPropagation();
                SelectValue(capturedId);
            }
            arena.AddEventListener(cell, EventKind.Click, OnCellClick);
            d.Add(new ActionDisposable(() =>
            {
                if (arena.IsAlive(cell))
                {
                    arena.RemoveEventListener(cell, EventKind.Click, OnCellClick);
                }
            }));
        }

        // 底部「跟随协议」重置按钮
        NodeId defaultBtn = c.CreateElement(ElementTag.Button, "vela-icon-default-btn");
        StyleResolver.SetNodeScope(arena, defaultBtn, scopeId);
        arena.ToggleClass(defaultBtn, ClsDefaultBtn, true);
        bool canReset = chosen is not null;
        arena.SetStateFlag(defaultBtn, ElementStateFlags.Disabled, !canReset);
        arena.SetTabIndex(defaultBtn, canReset ? 0 : -1);
        c.CreateText(defaultBtn, EmptyText ?? string.Empty, "vela-icon-default-text");
        arena.AppendChild(card, defaultBtn);

        void OnDefaultClick(RoutedEvent evt)
        {
            evt.StopPropagation();
            if (canReset)
            {
                SelectValue(null);
            }
        }
        arena.AddEventListener(defaultBtn, EventKind.Click, OnDefaultClick);
        d.Add(new ActionDisposable(() =>
        {
            if (arena.IsAlive(defaultBtn))
            {
                arena.RemoveEventListener(defaultBtn, EventKind.Click, OnDefaultClick);
            }
        }));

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
        _popoverNode = NodeId.None;
    }

    private static float ComputePopoverHeight(in LayoutRect viewport)
    {
        const float popupWidth = 248f;
        const float cardPadding = 12f;
        const float cardBorder = 1f;
        const float cardGap = 10f;
        const float cellSize = 28f;
        const float gridGap = 4f;
        const float dividerHeight = 1f;
        const float resetButtonHeight = 28f;

        float innerWidth = popupWidth - ((cardPadding + cardBorder) * 2f);
        int columns = Math.Max(1, (int)MathF.Floor((innerWidth + gridGap) / (cellSize + gridGap)));

        int monoCount = 0;
        int logoCount = 0;
        foreach (SessionTabIconChoice choice in SessionTabIcons.All)
        {
            if (choice.IsLogo) logoCount++;
            else monoCount++;
        }

        int monoRows = (monoCount + columns - 1) / columns;
        int logoRows = (logoCount + columns - 1) / columns;
        float monoHeight = monoRows > 0 ? (monoRows * cellSize) + ((monoRows - 1) * gridGap) : 0f;
        float logoHeight = logoRows > 0 ? (logoRows * cellSize) + ((logoRows - 1) * gridGap) : 0f;

        float naturalHeight = ((cardPadding + cardBorder) * 2f)
            + monoHeight
            + cardGap + dividerHeight + cardGap
            + logoHeight
            + cardGap + resetButtonHeight;

        if (viewport.Height > 196f)
        {
            return MathF.Min(naturalHeight, viewport.Height - 16f);
        }
        return naturalHeight;
    }

    private void SelectValue(string? id)
    {
        Value = id;
        OnValueChanged?.Invoke(id);
        ValueChanged?.Invoke(this, id);
        Close();
    }
}
