using System.Text;
using WowUI.ArcDesign;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

public partial class ChatPanelView
{
    private const int UsageHoverOpenDelayMs = 240;
    private const int UsageHoverCloseDelayMs = 160;
    private const float UsageHoverWidthPx = 300f;
    private const float ContextPopupDefaultWidthPx = 460f;
    private const float ContextPopupMinWidthPx = 260f;
    private const float ContextPopupMaxWidthPx = 560f;
    private const float UsageOverlayMarginPx = 8f;
    private const float UsageOverlayGapPx = 6f;

    private NodeId _usageButton;
    private readonly ArcScopedState<bool> _contextPopupOpen = new(false);
    private OverlayEntry? _usageHoverOverlay;
    private UsageDetailView? _usageHoverView;
    private OverlayEntry? _contextPopupOverlay;
    private ContextDetailView? _contextPopupView;
    private Timer? _usageHoverTimer;
    private int _usageHoverToken;
    private bool _usagePointerInside;
    private bool _usageHoverCardInside;
    private bool _ignoreNextUsageClick;

    public bool IsUsageHoverOpen => _usageHoverOverlay is { IsOpen: true };
    public bool IsContextPopupOpen => _contextPopupOpen.Value;
    internal UsageDetailView? ActiveUsageHoverView => _usageHoverView;
    internal ContextDetailView? ActiveContextPopupView => _contextPopupView;

    private void BindUsageOverlays(ref DisposableBag disposables)
    {
        disposables.Add(new ReactiveEffect(() =>
        {
            _ = _revision.Value;
            RefreshOpenUsageOverlays();
        }, ReactiveScheduler.Current));
        disposables.Add(new ActionDisposable(CloseUsageOverlays));
    }

    private void RefreshOpenUsageOverlays()
    {
        if (_detached) return;
        bool hasUsage = ShowUsageButton;
        if (_usageHoverOverlay is { IsOpen: true } && _usageHoverView is { } hoverView)
        {
            if (!hasUsage || _contextPopupOverlay is { IsOpen: true })
            {
                DismissUsageHover();
            }
            else
            {
                UsageFigures f = CurrentUsageFigures();
                hoverView.Update(f, BuildUsagePlainText(f));
            }
        }
        if (_contextPopupOverlay is { IsOpen: true } && _contextPopupView is { } detailView)
        {
            detailView.Update(CurrentUsageFigures());
        }
    }

    private void HandleUsagePointerEnter(RoutedEvent _)
    {
        _usagePointerInside = true;
        if (_contextPopupOverlay is { IsOpen: true } || !ShowUsageButton) return;
        if (_usageHoverOverlay is { IsOpen: true })
        {
            CancelUsageHoverTimer();
            return;
        }
        ScheduleUsageHover(UsageHoverOpenDelayMs, ShowUsageHoverImmediate);
    }

    private void HandleUsagePointerMove(RoutedEvent _)
    {
        if (_usagePointerInside && _usageHoverOverlay is null && _contextPopupOverlay is null && _usageHoverTimer is null && ShowUsageButton)
        {
            ScheduleUsageHover(UsageHoverOpenDelayMs, ShowUsageHoverImmediate);
        }
    }

    private void HandleUsagePointerLeave(RoutedEvent _)
    {
        _usagePointerInside = false;
        _ignoreNextUsageClick = false;
        ScheduleUsageHoverClose();
    }

    private void HandleUsageClick()
    {
        if (_ignoreNextUsageClick)
        {
            _ignoreNextUsageClick = false;
            return;
        }
        ToggleContextPopup();
    }

    internal void ShowUsageHoverImmediate()
    {
        CancelUsageHoverTimer();
        if (_detached || _contextPopupOverlay is { IsOpen: true } || _usageHoverOverlay is { IsOpen: true } || !ShowUsageButton)
        {
            return;
        }
        if (MountedArena is not { } arena || PortalOverlayManager.TryGetForArena(arena) is not { } overlays)
        {
            return;
        }

        LayoutRect viewport = ResolveViewportRect(default);
        float viewportW = viewport.Width > 0 ? viewport.Width : 800f;
        float viewportH = viewport.Height > 0 ? viewport.Height : 720f;
        LayoutRect anchor = ResolveUsageAnchorRect(arena, viewportW, viewportH);
        float width = MathF.Min(UsageHoverWidthPx, MathF.Max(220f, viewportW - (UsageOverlayMarginPx * 2f)));
        float anchorRight = anchor.X + anchor.Width;
        float insetRight = Math.Clamp(
            viewportW - anchorRight,
            UsageOverlayMarginPx,
            MathF.Max(UsageOverlayMarginPx, viewportW - width - UsageOverlayMarginPx));
        bool above = anchor.Y > 180f || anchor.Y >= viewportH - (anchor.Y + anchor.Height);
        float insetBottom = MathF.Max(UsageOverlayMarginPx, viewportH - anchor.Y + UsageOverlayGapPx);
        float insetTop = MathF.Max(UsageOverlayMarginPx, anchor.Y + anchor.Height + UsageOverlayGapPx);
        float maxHeight = above
            ? MathF.Max(140f, anchor.Y - UsageOverlayGapPx - UsageOverlayMarginPx)
            : MathF.Max(140f, viewportH - insetTop - UsageOverlayMarginPx);

        UsageFigures figures = CurrentUsageFigures();
        string plain = BuildUsagePlainText(figures);
        string? fontFamily = ResolveCurrentFontFamily(arena);

        _usageHoverOverlay = overlays.Open(new OverlayOptions
        {
            Kind = OverlayKind.Tooltip,
            DebugName = "ai-usage-hover",
            Width = width,
            DismissOnClickOutside = false,
            DismissOnEscape = true,
            RestoreFocusOnClose = false,
            OnClosed = (_, _) =>
            {
                _usageHoverOverlay = null;
                _usageHoverView = null;
                _usageHoverCardInside = false;
            }
        }, (ref ComponentMountContext ctx, NodeId host, NodeId before, ref DisposableBag bag) =>
        {
            ref var layout = ref LayoutStyleTable.Edit(arena, host);
            layout.InsetLeft = LayoutLength.Auto;
            layout.InsetRight = LayoutLength.Px(insetRight);
            if (above)
            {
                layout.InsetTop = LayoutLength.Auto;
                layout.InsetBottom = LayoutLength.Px(insetBottom);
            }
            else
            {
                layout.InsetBottom = LayoutLength.Auto;
                layout.InsetTop = LayoutLength.Px(insetTop);
            }
            layout.MaxHeight = LayoutLength.Px(maxHeight);
            layout.OverflowY = OverflowMode.Scroll;

            arena.AddEventListener(host, EventKind.PointerEnter, _ =>
            {
                _usageHoverCardInside = true;
                CancelUsageHoverTimer();
            });
            arena.AddEventListener(host, EventKind.PointerLeave, _ =>
            {
                _usageHoverCardInside = false;
                ScheduleUsageHoverClose();
            });

            var view = new UsageDetailView(_loc, _context.Theme, fontFamily);
            view.Update(figures, plain);
            _usageHoverView = view;
            ctx.MountChild(view, host, ref bag);
        });
    }

    public void ToggleContextPopup()
    {
        DismissUsageHover();
        if (_contextPopupOverlay is { IsOpen: true } open)
        {
            open.Close(OverlayDismissReason.Programmatic);
            return;
        }
        if (MountedArena is not { } arena || PortalOverlayManager.TryGetForArena(arena) is not { } overlays)
        {
            _ = OpenContextDetailAsync();
            return;
        }

        LayoutRect viewport = ResolveViewportRect(default);
        float viewportW = viewport.Width > 0 ? viewport.Width : 800f;
        float viewportH = viewport.Height > 0 ? viewport.Height : 720f;
        LayoutRect anchor = ResolveUsageAnchorRect(arena, viewportW, viewportH);
        float panelW = !RootNode.IsNone && arena.IsAlive(RootNode)
            ? arena.GetBoxModel(RootNode).BorderBox.Width
            : ContextPopupDefaultWidthPx;
        float desired = Math.Clamp(MathF.Max(ContextPopupDefaultWidthPx, panelW - 16f), ContextPopupMinWidthPx, ContextPopupMaxWidthPx);
        float width = Math.Clamp(desired, ContextPopupMinWidthPx, MathF.Max(ContextPopupMinWidthPx, viewportW - (UsageOverlayMarginPx * 2f)));
        float anchorRight = anchor.X + anchor.Width;
        float insetRight = Math.Clamp(
            viewportW - anchorRight,
            UsageOverlayMarginPx,
            MathF.Max(UsageOverlayMarginPx, viewportW - width - UsageOverlayMarginPx));
        float insetBottom = Math.Clamp(
            viewportH - anchor.Y + UsageOverlayGapPx,
            UsageOverlayMarginPx,
            MathF.Max(UsageOverlayMarginPx, viewportH - 140f));
        float maxHeight = MathF.Min(640f, MathF.Max(120f, viewportH - insetBottom - UsageOverlayMarginPx));

        UsageFigures figures = CurrentUsageFigures();
        string? fontFamily = ResolveCurrentFontFamily(arena);

        _contextPopupOverlay = overlays.Open(new OverlayOptions
        {
            Kind = OverlayKind.Popover,
            DebugName = "ai-context-detail-popover",
            Width = width,
            DismissOnClickOutside = true,
            DismissOnEscape = true,
            RestoreFocusOnClose = true,
            OnClosed = (_, reason) =>
            {
                if (reason == OverlayDismissReason.ClickOutside && _usagePointerInside)
                {
                    _ignoreNextUsageClick = true;
                }
                _contextPopupOverlay = null;
                _contextPopupView = null;
                if (!_detached)
                {
                    _contextPopupOpen.Value = false;
                }
            }
        }, (ref ComponentMountContext ctx, NodeId host, NodeId before, ref DisposableBag bag) =>
        {
            ref var layout = ref LayoutStyleTable.Edit(arena, host);
            layout.InsetLeft = LayoutLength.Auto;
            layout.InsetTop = LayoutLength.Auto;
            layout.InsetRight = LayoutLength.Px(insetRight);
            layout.InsetBottom = LayoutLength.Px(insetBottom);
            layout.MaxHeight = LayoutLength.Px(maxHeight);

            var view = new ContextDetailView(_loc, _context.Theme, isPopup: true, popupMaxHeightPx: maxHeight, fontFamily: fontFamily);
            view.Update(figures);
            _contextPopupView = view;
            ctx.MountChild(view, host, ref bag);
        });
        _contextPopupOpen.Value = _contextPopupOverlay is { IsOpen: true };
    }

    internal void DismissUsageHover()
    {
        CancelUsageHoverTimer();
        _usageHoverCardInside = false;
        _usageHoverOverlay?.Close(OverlayDismissReason.Programmatic);
    }

    internal void CloseUsageOverlays()
    {
        DismissUsageHover();
        _usagePointerInside = false;
        _ignoreNextUsageClick = false;
        _contextPopupOverlay?.Close(OverlayDismissReason.Programmatic);
    }

    private void ScheduleUsageHoverClose()
    {
        CancelUsageHoverTimer();
        if (_usageHoverOverlay is not { IsOpen: true }) return;
        ScheduleUsageHover(UsageHoverCloseDelayMs, () =>
        {
            if (!_usagePointerInside && !_usageHoverCardInside)
            {
                DismissUsageHover();
            }
        });
    }

    private void ScheduleUsageHover(int delayMs, Action callback)
    {
        CancelUsageHoverTimer();
        int token = ++_usageHoverToken;
        _usageHoverTimer = new Timer(_ =>
        {
            UiThreadDispatcher.Post(() =>
            {
                if (_detached || token != _usageHoverToken) return;
                CancelUsageHoverTimer();
                callback();
            });
        }, null, delayMs, Timeout.Infinite);
    }

    private void CancelUsageHoverTimer()
    {
        ++_usageHoverToken;
        _usageHoverTimer?.Dispose();
        _usageHoverTimer = null;
    }

    private LayoutRect ResolveUsageAnchorRect(NodeArena arena, float viewportW, float viewportH)
    {
        if (!_usageButton.IsNone && arena.IsAlive(_usageButton))
        {
            LayoutRect box = arena.GetBoxModel(_usageButton).BorderBox;
            if (box.Width > 0f && box.Height > 0f)
            {
                return box;
            }
        }
        return new LayoutRect(MathF.Max(0f, viewportW - 140f), MathF.Max(0f, viewportH - 34f), 128f, 22f);
    }

    private string? ResolveCurrentFontFamily(NodeArena arena)
    {
        if (!RootNode.IsNone && arena.IsAlive(RootNode))
        {
            string? family = StyleResolver.GetComputedStyle(arena, RootNode).FontFamily;
            if (!string.IsNullOrWhiteSpace(family))
            {
                return family;
            }
        }
        return null;
    }

    internal string BuildUsagePlainText(UsageFigures f)
    {
        var u = new ContextUsage(f);
        var detail = new StringBuilder();
        if (u.Window > 0 && (f.Streaming || u.Used > 0))
        {
            detail.AppendLine(_loc.F("UsageContextLine", $"{u.Used:N0}", $"{u.Window:N0}", u.Percent));
            if (f.Streaming) detail.AppendLine(_loc["UsageContextStreaming"]);
        }
        if (!f.Streaming && f.LastCacheRead > 0 && f.LastInput > 0)
        {
            int hit = (int)Math.Min(100, Math.Round(f.LastCacheRead * 100.0 / f.LastInput));
            detail.AppendLine(_loc.F("UsageCacheLine", $"{f.LastCacheRead:N0}", $"{f.LastInput:N0}", hit));
        }
        detail.AppendLine(_loc.F("UsageTotalsLine", $"{f.TotalInput:N0}", $"{f.TotalOutput:N0}"));
        if (f.TotalCacheRead > 0 || f.TotalCacheWrite > 0)
        {
            detail.AppendLine(_loc.F("UsageCacheTotalsLine", $"{f.TotalCacheRead:N0}", $"{f.TotalCacheWrite:N0}"));
        }
        if (f.TotalReasoning > 0)
        {
            detail.AppendLine(_loc.F("UsageReasoningLine", $"{f.TotalReasoning:N0}"));
        }
        if (f.Dropped > 0)
        {
            detail.AppendLine(_loc.F("UsageTrimmedLine", f.Dropped));
        }
        if (f.Cost is { } cost)
        {
            detail.AppendLine(_loc.F("UsageCostLine", cost.ToString("0.####")));
        }
        if (f.MaxOutput > 0 || f.Window > 0)
        {
            detail.Append(_loc.F("UsageLimitsLine", $"{f.MaxOutput:N0}", f.Window > 0 ? $"{f.Window:N0}" : "—"));
            if (f.WindowWarning.Length > 0) detail.AppendLine().Append(f.WindowWarning);
        }
        if (f.Streaming) detail.AppendLine().Append(_loc["UsageStreamingEstimate"]);
        return detail.ToString().TrimEnd();
    }
}
