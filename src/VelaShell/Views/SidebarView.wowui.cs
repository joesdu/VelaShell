using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>侧边栏视图:承载会话树、快捷命令、最近连接、折叠 40px 图标细条与底部通知/插件/设置入口。</summary>
public partial class SidebarView
{
    private const float CollapsedSectionHeight = 36f;
    private const float SplitterHeight = 5f;
    private const float MinTreeHeight = 80f;
    private const float MinimumExpandedHeight = 100f;
    private const float MaximumRememberedHeight = 1200f;
    private NodeId _sectionsNode = NodeId.None;
    private float _dragStartY;
    private float _dragStartHeight;
    private bool _resizingRecent;

    internal readonly record struct RecentRow(string Key, RecentConnectionItemViewModel Item);

    private readonly ArcScopedState<int> _rev = new(0);
    private readonly ArcScopedState<bool> _railSessionsOpen = new(false);
    private SidebarViewModel? _observed;
    private SessionTreeViewModel? _observedTree;

    /// <summary>用户请求打开“新建连接”配置弹窗时触发。</summary>
    public event EventHandler? OpenConnectionProfileRequested;

    /// <summary>由底部栏齿轮按钮触发,用于打开设置窗口。</summary>
    public event EventHandler? SettingsRequested;

    /// <summary>由底部栏插件按钮触发,用于打开插件管理窗口。</summary>
    public event EventHandler? PluginsRequested;

    /// <summary>用户双击最近连接以重新连接时触发。</summary>
    public event EventHandler<RecentConnectionEntry>? RecentConnectRequested;

    /// <summary>用户在资源管理器「更多」菜单中选择「从其他工具导入会话」时触发。</summary>
    public event EventHandler? ImportSessionsRequested;

    /// <summary>用户从资源管理器「更多」菜单打开同步输入频道管理窗口时触发。</summary>
    public event EventHandler? ChannelManagerRequested;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public SidebarViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    /// <summary>设置折叠态细条贴哪一边(左/右)。</summary>
    public void SetRailEdge(bool right) => RailOnRight = right;

    internal bool IsCollapsed { get { _ = _rev.Value; return ViewModel?.IsCollapsed == true; } }
    internal bool IsRailSessionsOpen => _railSessionsOpen.Value;
    internal SessionTreeViewModel? SessionTree { get { _ = _rev.Value; return ViewModel?.SessionTree; } }
    internal QuickCommandRunnerViewModel? QuickCommands { get { _ = _rev.Value; return ViewModel?.QuickCommands; } }
    internal bool IsTreeLoading { get { _ = _rev.Value; return ViewModel?.SessionTree?.IsLoading == true; } }
    internal bool IsQuickCommandsVisible { get { _ = _rev.Value; return ViewModel is { IsQuickCommandsVisible: true, QuickCommands: not null }; } }
    internal bool QuickCommandsExpanded { get { _ = _rev.Value; return ViewModel?.QuickCommandsExpanded == true; } }
    internal bool RecentConnectionsExpanded { get { _ = _rev.Value; return ViewModel?.RecentConnectionsExpanded ?? true; } }
    internal bool HasActiveIdentity { get { _ = _rev.Value; return ViewModel?.HasActiveIdentity == true; } }
    internal string ActiveIdentity { get { _ = _rev.Value; return ViewModel?.ActiveIdentity ?? string.Empty; } }
    internal bool HasUnreadNotifications { get { _ = _rev.Value; return ViewModel?.HasUnreadNotifications == true; } }

    internal float QuickCommandsHeightPx => QuickCommandsExpanded
        ? SectionHeight(ViewModel?.QuickCommandsHeight, 160f) : CollapsedSectionHeight;
    internal float RecentConnectionsHeightPx => RecentConnectionsExpanded
        ? SectionHeight(ViewModel?.RecentConnectionsHeight, 180f) : CollapsedSectionHeight;

    private static float SectionHeight(double? saved, float fallback) =>
        saved is double h && double.IsFinite(h)
            ? (float)Math.Clamp(h, MinimumExpandedHeight, MaximumRememberedHeight) : fallback;

    private void StartResize(RoutedEvent e, bool recent)
    {
        if (e.PointerButton != 0 || MountedArena is not { } arena) return;
        _resizingRecent = recent;
        _dragStartY = e.PointerY;
        _dragStartHeight = recent ? RecentConnectionsHeightPx : QuickCommandsHeightPx;
        arena.SetPointerCapture(e.CurrentTarget, e.PointerId);
        e.StopPropagation();
    }

    private void ResizeSection(RoutedEvent e)
    {
        if (MountedArena is not { } arena || !arena.HasPointerCapture(e.CurrentTarget, e.PointerId)
            || ViewModel is not { } vm || !arena.IsAlive(_sectionsNode)) return;
        float available = arena.GetBoxModel(_sectionsNode).BorderBox.Height - MinTreeHeight - SplitterHeight;
        if (!_resizingRecent)
        {
            available -= RecentConnectionsHeightPx + (RecentConnectionsExpanded ? SplitterHeight : 0f);
        }
        else if (IsQuickCommandsVisible)
        {
            available -= QuickCommandsHeightPx + (QuickCommandsExpanded ? SplitterHeight : 0f);
        }
        float max = Math.Clamp(available, MinimumExpandedHeight, MaximumRememberedHeight);
        float height = Math.Clamp(_dragStartHeight + _dragStartY - e.PointerY, MinimumExpandedHeight, max);
        if (_resizingRecent) vm.RecentConnectionsHeight = height;
        else vm.QuickCommandsHeight = height;
        e.StopPropagation();
    }

    private void EndResize(RoutedEvent e) => MountedArena?.ReleasePointerCapture(e.CurrentTarget, e.PointerId);

    internal OverlayPlacement RailTooltipPlacement => RailOnRight ? OverlayPlacement.Left : OverlayPlacement.Right;
    internal static string ExplorerTitle => LocalizedStrings.Instance["Sidebar_Explorer"];
    internal static string ToggleSectionTip => LocalizedStrings.Instance["Sidebar_ToggleSection"];
    internal static string SessionsTip => LocalizedStrings.Instance["Sessions"];
    internal static string MoreTip => LocalizedStrings.Instance["Sidebar_More"];
    internal static string ToggleSidebarTip => LocalizedStrings.Instance["Cmd_ToggleSidebar"];
    internal static string LoadingSessionsText => LocalizedStrings.Instance["Tree_LoadingSessions"];
    internal static string QuickCommandsTitle => LocalizedStrings.Instance["QuickCommands"];
    internal static string RecentConnectionsTitle => LocalizedStrings.Instance["RecentConnections"];
    internal static string ClearRecentTip => LocalizedStrings.Instance["Sidebar_ClearRecent"];
    internal static string RefreshRecentTip => LocalizedStrings.Instance["Sidebar_RefreshRecent"];
    internal static string NotificationsTip => LocalizedStrings.Instance["Notifications"];
    internal static string PluginsTip => LocalizedStrings.Instance["Plugins"];
    internal static string SettingsTip => LocalizedStrings.Instance["Settings"];

    private VelaThemeState ChromeTheme => MountedArena is { } arena && VelaThemeState.TryGet(arena) is { } state
        ? state : VelaUiHost.ThemeState;
    internal ColorRgba AccentColor => ChromeTheme.Tokens.Value.Accent;
    internal ColorRgba TertiaryColor => ChromeTheme.Tokens.Value.TextTertiary;

    // ArcInput.Small 只缩小外框。两个搜索框的编辑节点都跟随侧栏的次级字号。
    internal static void BindSearchTextStyle(NodeArena arena, ArcInput input, ref DisposableBag disposables)
    {
        disposables.Add(new ReactiveEffect(() =>
        {
            VelaThemeState state = VelaThemeState.TryGet(arena) ?? VelaUiHost.ThemeState;
            VelaThemeTokens tokens = state.Tokens.Value;
            StyleResolver.SetInlineStyle(arena, input.InputNode, new StyleDeclaration
            {
                FontFamily = state.UiFontFamily.Value,
                FontSize = state.FontSize10,
                Color = input.IsShowingPlaceholder ? tokens.TextMuted : tokens.TextPrimary
            });
        }, ReactiveScheduler.Current));
    }

    internal IReadOnlyList<RecentRow> RecentItems
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel?.RecentConnections.Connections is not { Count: > 0 } conns)
            {
                return [];
            }
            var list = new List<RecentRow>(conns.Count);
            for (int i = 0; i < conns.Count; i++)
            {
                RecentConnectionItemViewModel item = conns[i];
                list.Add(new RecentRow($"rc-{RuntimeHelpers.GetHashCode(item)}-{i}", item));
            }
            return list;
        }
    }

    internal IReadOnlyList<ArcMenuItem> MoreMenuItems
    {
        get
        {
            _ = _rev.Value;
            SessionTreeViewModel? tree = ViewModel?.SessionTree;
            return
            [
                new ArcMenuItem("sb-newgrp", LocalizedStrings.Instance["Tree_NewRootGroup"], ArcIconName.FolderOpen, OnSelect: CreateRootGroup),
                ArcMenuItem.Separator("sb-sep1"),
                new ArcMenuItem("sb-importfile", LocalizedStrings.Instance["Tree_ImportFile"], ArcIconName.Upload, OnSelect: () => Execute(tree?.ImportFileCommand, null)),
                new ArcMenuItem("sb-exportall", LocalizedStrings.Instance["Tree_ExportAll"], ArcIconName.Download, OnSelect: () => Execute(tree?.ExportAllCommand, null)),
                new ArcMenuItem("sb-csvtpl", LocalizedStrings.Instance["Tree_SaveCsvTemplate"], ArcIconName.FileSpreadsheet, OnSelect: () => Execute(tree?.SaveCsvTemplateCommand, null)),
                new ArcMenuItem("sb-importext", LocalizedStrings.Instance["XImport_MenuItemAll"], ArcIconName.Archive, OnSelect: () => ImportSessionsRequested?.Invoke(this, EventArgs.Empty)),
                ArcMenuItem.Separator("sb-sep2"),
                new ArcMenuItem("sb-sort", LocalizedStrings.Instance["Tree_SortGroupsByName"], ArcIconName.ArrowDownWideNarrow, OnSelect: () => Execute(tree?.SortGroupsByNameCommand, null)),
                new ArcMenuItem("sb-colall", LocalizedStrings.Instance["Tree_CollapseAll"], ArcIconName.ChevronsDownUp, OnSelect: () => Execute(tree?.CollapseAllCommand, null)),
                new ArcMenuItem("sb-expall", LocalizedStrings.Instance["Tree_ExpandAll"], ArcIconName.ChevronsUpDown, OnSelect: () => Execute(tree?.ExpandAllCommand, null)),
                ArcMenuItem.Separator("sb-sep3"),
                new ArcMenuItem("sb-channels", LocalizedStrings.Instance["ChannelManager_Title"], ArcIconName.Link2, OnSelect: () => ChannelManagerRequested?.Invoke(this, EventArgs.Empty)),
            ];
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
        _railSessionsOpen.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() =>
        {
            BindViewModel(ViewModel);
        }, scheduler));
        disposables.Add(new ActionDisposable(() => BindViewModel(null)));
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }

    private void BindViewModel(SidebarViewModel? next)
    {
        if (ReferenceEquals(_observed, next))
        {
            return;
        }
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnVmPropertyChanged;
            if (_observed.RecentConnections.Connections is INotifyCollectionChanged oldRc) oldRc.CollectionChanged -= OnCollectionChanged;
        }
        _observed = next;
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnVmPropertyChanged;
            if (_observed.RecentConnections.Connections is INotifyCollectionChanged newRc) newRc.CollectionChanged += OnCollectionChanged;
        }
        HookSessionTree(_observed?.SessionTree);
        BumpRevision();
    }

    private void HookSessionTree(SessionTreeViewModel? next)
    {
        if (ReferenceEquals(_observedTree, next))
        {
            return;
        }
        if (_observedTree is not null)
        {
            _observedTree.PropertyChanged -= OnVmPropertyChanged;
            _observedTree.ConnectRequested -= OnTreeConnectRequested;
        }
        _observedTree = next;
        if (_observedTree is not null)
        {
            _observedTree.PropertyChanged += OnVmPropertyChanged;
            _observedTree.ConnectRequested += OnTreeConnectRequested;
        }
    }

    private void OnTreeConnectRequested(SessionProfile _) =>
        VelaUiDispatcher.Post(() => _railSessionsOpen.Value = false);

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SidebarViewModel.SessionTree))
        {
            HookSessionTree(_observed?.SessionTree);
        }
        BumpRevision();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => BumpRevision();
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void CollapseSidebar() { if (ViewModel is { } vm) vm.IsCollapsed = true; }
    private void ExpandSidebar() { if (ViewModel is { } vm) { vm.IsCollapsed = false; _railSessionsOpen.Value = false; } }
    private void SetRailSessionsOpen(bool open) => _railSessionsOpen.Value = open;
    private void RequestNewConnection() => OpenConnectionProfileRequested?.Invoke(this, EventArgs.Empty);
    private void RequestSettings() => SettingsRequested?.Invoke(this, EventArgs.Empty);
    private void RequestPlugins() => PluginsRequested?.Invoke(this, EventArgs.Empty);
    private void ToggleNotifications() => Execute(ViewModel?.NotificationsCommand, null);
    private void ToggleQuickCommands() { if (ViewModel is { } vm) vm.QuickCommandsExpanded = !vm.QuickCommandsExpanded; }
    private void ToggleRecentConnections() { if (ViewModel is { } vm) vm.RecentConnectionsExpanded = !vm.RecentConnectionsExpanded; }
    private void RefreshRecentConnections() => Execute(ViewModel?.RecentConnections.RefreshCommand, null);
    private void ConnectRecent(RecentConnectionItemViewModel item) => RecentConnectRequested?.Invoke(this, item.Entry);

    private void CreateRootGroup() => FireAndForget.Run(async () =>
    {
        if (ViewModel?.SessionTree is not { } tree)
        {
            return;
        }
        string? name = await MessageDialog.PromptAsync(Strings.Get("Tree_GroupNamePrompt"), string.Empty, owner: VelaUiHost.MainSession);
        if (!string.IsNullOrWhiteSpace(name))
        {
            await tree.CreateGroupAsync(name);
        }
    });

    private void ClearRecentConnections() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        bool confirmed = await MessageDialog.ConfirmAsync(
            Strings.Get("Sidebar_ClearRecent"),
            Strings.Get("Sidebar_ClearRecentConfirm"),
            danger: true,
            owner: VelaUiHost.MainSession);
        if (confirmed)
        {
            Execute(vm.RecentConnections.ClearCommand, null);
        }
    });

    private static void Execute(ICommand? command, object? parameter)
    {
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }
}
