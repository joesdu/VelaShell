using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>隧道(端口转发)浮动面板视图:支持表头拖动、服务器选择、隧道列表启停编辑删除及表单新建/修改。</summary>
public partial class TunnelPanelView
{
    internal readonly record struct TunnelConnEntry(string Key, TunnelConnectionRow Row);

    private readonly ArcScopedState<int> _rev = new(0);
    private readonly Func<string, Task<bool>> _confirmDelete;
    private NodeId _rootNode = NodeId.None;
    private int _dragPointerId;
    private TunnelPanelViewModel? _observed;
    private bool _dragging;
    private float _dragStartX;
    private float _dragStartY;
    private double _dragOriginOffsetX;
    private double _dragOriginOffsetY;

    /// <summary>初始化隧道面板视图。</summary>
    public TunnelPanelView()
    {
        _confirmDelete = ConfirmDeleteAsync;
    }

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public TunnelPanelViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal float OffsetX { get { _ = _rev.Value; return (float)(ViewModel?.PanelOffsetX ?? 0d); } }
    internal float OffsetY { get { _ = _rev.Value; return (float)(ViewModel?.PanelOffsetY ?? 0d); } }
    internal int TunnelCount { get { _ = _rev.Value; return ViewModel?.Tunnels.Count ?? 0; } }
    internal string? SelectedServerId { get { _ = _rev.Value; return ViewModel?.SelectedServer is { } server ? server.Id.ToString("N") : null; } }
    internal bool IsServerConnected { get { _ = _rev.Value; return ViewModel?.IsServerConnected == true; } }
    internal string ServerStatusText { get { _ = _rev.Value; return ViewModel?.ServerStatusText ?? string.Empty; } }
    internal string FormTitle { get { _ = _rev.Value; return ViewModel?.FormTitle ?? string.Empty; } }
    internal string NewTunnelName { get { _ = _rev.Value; return ViewModel?.NewTunnelName ?? string.Empty; } }
    internal int NewTunnelTypeIndex { get { _ = _rev.Value; return ViewModel?.NewTunnelTypeIndex ?? 0; } }
    internal bool IsLocalPortVisible { get { _ = _rev.Value; return ViewModel?.IsLocalPortVisible == true; } }
    internal bool IsLocalPortEditable { get { _ = _rev.Value; return ViewModel?.IsLocalPortEditable == true; } }
    internal bool IsRemoteTargetVisible { get { _ = _rev.Value; return ViewModel?.IsRemoteTargetVisible == true; } }
    internal bool IsRemoteHostEditable { get { _ = _rev.Value; return ViewModel?.IsRemoteHostEditable == true; } }
    internal bool IsRemoteEndpointEditable { get { _ = _rev.Value; return ViewModel?.IsRemoteEndpointEditable == true; } }
    internal string RemoteHostLabel { get { _ = _rev.Value; return ViewModel?.RemoteHostLabel ?? string.Empty; } }
    internal string NewRemoteHost { get { _ = _rev.Value; return ViewModel?.NewRemoteHost ?? string.Empty; } }
    internal string LocalPortText { get { _ = _rev.Value; return (ViewModel?.NewLocalPort ?? 0).ToString(CultureInfo.InvariantCulture); } }
    internal string RemotePortText { get { _ = _rev.Value; return (ViewModel?.NewRemotePort ?? 0).ToString(CultureInfo.InvariantCulture); } }
    internal string RateLimitText { get { _ = _rev.Value; return (ViewModel?.NewRateLimitKiB ?? 0).ToString(CultureInfo.InvariantCulture); } }
    internal bool ForwardToServerLoopback { get { _ = _rev.Value; return ViewModel?.ForwardToServerLoopback == true; } }
    internal string LoopbackOptionText { get { _ = _rev.Value; return ViewModel?.LoopbackOptionText ?? string.Empty; } }
    internal bool IsUnixSocketOptionVisible { get { _ = _rev.Value; return ViewModel?.IsUnixSocketOptionVisible == true; } }
    internal bool NewUseUnixSocket { get { _ = _rev.Value; return ViewModel?.NewUseUnixSocket == true; } }
    internal bool IsUnixSocketFormVisible { get { _ = _rev.Value; return ViewModel?.IsUnixSocketFormVisible == true; } }
    internal string LocalSocketLabel { get { _ = _rev.Value; return ViewModel?.LocalSocketLabel ?? string.Empty; } }
    internal string NewLocalSocketPath { get { _ = _rev.Value; return ViewModel?.NewLocalSocketPath ?? string.Empty; } }
    internal static string LocalSocketPlaceholder => TunnelPanelViewModel.LocalSocketPlaceholder;
    internal bool HasLocalSocketPathError { get { _ = _rev.Value; return ViewModel?.HasLocalSocketPathError == true; } }
    internal string LocalSocketPathError { get { _ = _rev.Value; return ViewModel?.LocalSocketPathError ?? string.Empty; } }
    internal string RemoteSocketLabel { get { _ = _rev.Value; return ViewModel?.RemoteSocketLabel ?? string.Empty; } }
    internal string NewRemoteSocketPath { get { _ = _rev.Value; return ViewModel?.NewRemoteSocketPath ?? string.Empty; } }
    internal bool HasRemoteSocketPathError { get { _ = _rev.Value; return ViewModel?.HasRemoteSocketPathError == true; } }
    internal string RemoteSocketPathError { get { _ = _rev.Value; return ViewModel?.RemoteSocketPathError ?? string.Empty; } }
    internal bool IsPermitRemoteOpenVisible { get { _ = _rev.Value; return ViewModel?.IsPermitRemoteOpenVisible == true; } }
    internal string NewPermitRemoteOpen { get { _ = _rev.Value; return ViewModel?.NewPermitRemoteOpen ?? string.Empty; } }
    internal bool HasPermitRemoteOpenError { get { _ = _rev.Value; return ViewModel?.HasPermitRemoteOpenError == true; } }
    internal string PermitRemoteOpenError { get { _ = _rev.Value; return ViewModel?.PermitRemoteOpenError ?? string.Empty; } }
    internal bool NewAutoReconnect { get { _ = _rev.Value; return ViewModel?.NewAutoReconnect == true; } }
    internal bool NewAutoStart { get { _ = _rev.Value; return ViewModel?.NewAutoStart == true; } }
    internal string ErrorMessage { get { _ = _rev.Value; return ViewModel?.ErrorMessage ?? string.Empty; } }
    internal string SubmitButtonText { get { _ = _rev.Value; return ViewModel?.SubmitButtonText ?? string.Empty; } }

    internal static string TitleText => LocalizedStrings.Instance["Tunnel_Title"];
    internal static string HelpTip => LocalizedStrings.Instance["Tunnel_HelpButtonTooltip"];
    internal static string CloseTip => LocalizedStrings.Instance["Tunnel_ClosePanel"];
    internal static string ServerLabel => LocalizedStrings.Instance["Tunnel_ServerLabel"];
    internal static string SelectServerPlaceholder => LocalizedStrings.Instance["Tunnel_SelectServerPlaceholder"];
    internal static string EmptyHint => LocalizedStrings.Instance["Tunnel_EmptyHint"];
    internal static string AutoBadgeText => LocalizedStrings.Instance["Tunnel_AutoBadge"];
    internal static string AutoStartBadgeText => LocalizedStrings.Instance["Tunnel_AutoStartBadge"];
    internal static string StopTip => LocalizedStrings.Instance["Tunnel_StopTip"];
    internal static string StartTip => LocalizedStrings.Instance["Tunnel_StartTip"];
    internal static string DeleteTip => LocalizedStrings.Instance["Tunnel_DeleteTip"];
    internal static string AliasLabel => LocalizedStrings.Instance["Tunnel_AliasLabel"];
    internal static string AliasPlaceholder => LocalizedStrings.Instance["Tunnel_AliasPlaceholder"];
    internal static string TypeLabel => LocalizedStrings.Instance["Tunnel_TypeLabel"];
    internal static string LocalPortLabel => LocalizedStrings.Instance["LocalPort"];
    internal static string PortLabel => LocalizedStrings.Instance["Port"];
    internal static string UnixSocketOptionText => LocalizedStrings.Instance["Tunnel_UnixSocketOption"];
    internal static string UnixSocketTip => LocalizedStrings.Instance["Tunnel_UnixSocketTip"];
    internal static string PermitRemoteOpenLabel => LocalizedStrings.Instance["Tunnel_PermitRemoteOpenLabel"];
    internal static string PermitRemoteOpenHint => LocalizedStrings.Instance["Tunnel_PermitRemoteOpenHint"];
    internal static string RateLimitLabel => LocalizedStrings.Instance["Tunnel_RateLimitLabel"];
    internal static string RateLimitTip => LocalizedStrings.Instance["Tunnel_RateLimitTip"];
    internal static string AutoReconnectLabel => LocalizedStrings.Instance["Tunnel_AutoReconnect"];
    internal static string AutoReconnectTip => LocalizedStrings.Instance["Tunnel_AutoReconnectTip"];
    internal static string AutoStartLabel => LocalizedStrings.Instance["Tunnel_AutoStart"];
    internal static string AutoStartTip => LocalizedStrings.Instance["Tunnel_AutoStartTip"];
    internal static string CancelText => LocalizedStrings.Instance["Cancel"];

    internal string SelectedTunnelTypeTip => NewTunnelTypeIndex switch
    {
        1 => LocalizedStrings.Instance["Tunnel_RemoteForwardTip"],
        2 => LocalizedStrings.Instance["Tunnel_DynamicSocksTip"],
        3 => LocalizedStrings.Instance["Tunnel_RemoteDynamicSocksTip"],
        _ => LocalizedStrings.Instance["Tunnel_LocalForwardTip"],
    };

    internal static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    internal static ColorRgba SecondaryColor => VelaUiHost.ThemeState.Tokens.Value.TextSecondary;
    internal static ColorRgba TertiaryColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;
    internal static ColorRgba ConnectedColor => VelaUiHost.ThemeState.Tokens.Value.StatusConnected;
    internal static ColorRgba ErrorColor => VelaUiHost.ThemeState.Tokens.Value.Error;

    internal IReadOnlyList<TunnelItemViewModel> Tunnels
    {
        get
        {
            _ = _rev.Value;
            return ViewModel?.Tunnels is { } tunnels ? [.. tunnels] : [];
        }
    }

    internal IReadOnlyList<ArcSelectOption<string>> ServerOptions
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel is not { Servers.Count: > 0 } vm)
            {
                return [];
            }
            var options = new List<ArcSelectOption<string>>(vm.Servers.Count);
            foreach (SessionProfile server in vm.Servers)
            {
                options.Add(new ArcSelectOption<string>(server.Id.ToString("N"), $"{server.Name} ({server.Username}@{server.Host})"));
            }
            return options;
        }
    }

    internal static IReadOnlyList<ArcSelectOption<int>> TunnelTypeOptions =>
    [
        new ArcSelectOption<int>(0, LocalizedStrings.Instance["LocalForward"]),
        new ArcSelectOption<int>(1, LocalizedStrings.Instance["RemoteForward"]),
        new ArcSelectOption<int>(2, LocalizedStrings.Instance["Tunnel_DynamicSocks"]),
        new ArcSelectOption<int>(3, LocalizedStrings.Instance["Tunnel_RemoteDynamicSocks"]),
    ];

    internal static IReadOnlyList<TunnelConnEntry> GetConnections(TunnelItemViewModel item)
    {
        var list = new List<TunnelConnEntry>(item.ConnectionRows.Count);
        for (int i = 0; i < item.ConnectionRows.Count; i++)
        {
            list.Add(new TunnelConnEntry($"conn-{item.Id}-{i}", item.ConnectionRows[i]));
        }
        return list;
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() =>
        {
            BindViewModel(ViewModel);
        }, scheduler));
        disposables.Add(new ActionDisposable(() => BindViewModel(null)));
        NodeArena arena = ctx.Arena;
        BindConfigThemeIfPresent(arena, rootNode, ref disposables);
        if (!_rootNode.IsNone && arena.IsAlive(_rootNode))
        {
            arena.AddEventListener(_rootNode, EventKind.LostPointerCapture, HandleDragLostCapture);
            disposables.Add(new ActionDisposable(() =>
                arena.RemoveEventListener(_rootNode, EventKind.LostPointerCapture, HandleDragLostCapture)));
        }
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

    private void BindViewModel(TunnelPanelViewModel? next)
    {
        if (ReferenceEquals(_observed, next))
        {
            return;
        }
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnVmPropertyChanged;
            if (_observed.Tunnels is INotifyCollectionChanged oldT) oldT.CollectionChanged -= OnCollectionChanged;
            if (_observed.Servers is INotifyCollectionChanged oldS) oldS.CollectionChanged -= OnCollectionChanged;
            if (ReferenceEquals(_observed.ConfirmDelete, _confirmDelete))
            {
                _observed.ConfirmDelete = null;
            }
        }
        _observed = next;
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnVmPropertyChanged;
            if (_observed.Tunnels is INotifyCollectionChanged newT) newT.CollectionChanged += OnCollectionChanged;
            if (_observed.Servers is INotifyCollectionChanged newS) newS.CollectionChanged += OnCollectionChanged;
            _observed.ConfirmDelete = _confirmDelete;
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => BumpRevision();
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void HandleDragStart(RoutedEvent e)
    {
        if (e.PointerButton != 0 || ViewModel is not { } vm)
        {
            return;
        }
        if (MountedArena is { } hitArena && IsInsideButton(hitArena, e.Target))
        {
            return;
        }
        _dragging = true;
        _dragPointerId = e.PointerId;
        if (MountedArena is { } captureArena && !_rootNode.IsNone && captureArena.IsAlive(_rootNode))
        {
            captureArena.SetPointerCapture(_rootNode, e.PointerId);
        }
        _dragStartX = e.PointerX;
        _dragStartY = e.PointerY;
        _dragOriginOffsetX = vm.PanelOffsetX;
        _dragOriginOffsetY = vm.PanelOffsetY;
    }

    private void HandleDragMove(RoutedEvent e)
    {
        if (!_dragging || e.PointerId != _dragPointerId || ViewModel is not { } vm)
        {
            return;
        }
        vm.PanelOffsetX = _dragOriginOffsetX + (e.PointerX - _dragStartX);
        vm.PanelOffsetY = _dragOriginOffsetY + (e.PointerY - _dragStartY);
    }

    private void HandleDragEnd(RoutedEvent e)
    {
        if (!_dragging || e.PointerId != _dragPointerId)
        {
            return;
        }
        EndDrag(e.PointerId, persist: true);
    }

    private void HandleDragCancel(RoutedEvent _) => EndDrag(_dragPointerId, persist: false);

    private void HandleDragLostCapture(RoutedEvent _)
    {
        if (_dragging)
        {
            EndDrag(_dragPointerId, persist: false);
        }
    }

    private void EndDrag(int pointerId, bool persist)
    {
        _dragging = false;
        _dragPointerId = 0;
        if (MountedArena is { } arena && !_rootNode.IsNone && arena.IsAlive(_rootNode)
            && arena.HasPointerCapture(_rootNode, pointerId))
        {
            arena.ReleasePointerCapture(_rootNode, pointerId);
        }
        if (persist)
        {
            ViewModel?.PersistPanelPosition();
        }
    }

    private static bool IsInsideButton(NodeArena arena, NodeId target)
    {
        NodeId cur = target;
        while (!cur.IsNone && arena.IsAlive(cur))
        {
            if (arena.GetTag(cur) == ElementTag.Button)
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }

    private static void OpenHelpDialog() => FireAndForget.Run(async () =>
    {
        var dialog = new TunnelHelpDialog();
        _ = await VelaWindowHost.ShowModalAsync(
            dialog,
            Strings.Get("TunnelHelp_Title"),
            width: 560,
            height: 480,
            owner: VelaUiHost.MainSession);
    });

    private Task<bool> ConfirmDeleteAsync(string message) =>
        MessageDialog.ConfirmAsync(
            Strings.ConfirmDeleteTitle,
            message,
            Strings.Delete,
            Strings.Cancel,
            MessageDialogKind.Warning,
            danger: true,
            owner: VelaUiHost.MainSession);

    private void ClosePanel() => Execute(ViewModel?.CloseCommand, null);
    private void ResetForm() => Execute(ViewModel?.ResetFormCommand, null);
    private void CreateTunnel() => Execute(ViewModel?.CreateTunnelCommand, null);
    private void EditTunnel(Guid id) => Execute(ViewModel?.EditTunnelCommand, id);
    private void StartTunnel(Guid id) => Execute(ViewModel?.StartTunnelCommand, id);
    private void StopTunnel(Guid id) => Execute(ViewModel?.StopTunnelCommand, id);
    private void DeleteTunnel(Guid id) => Execute(ViewModel?.DeleteTunnelCommand, id);

    private void ToggleConnections(TunnelItemViewModel item)
    {
        Execute(item.ToggleConnectionsCommand, null);
        BumpRevision();
    }

    private void HandleServerChanged(string? id)
    {
        if (ViewModel is { } vm && Guid.TryParse(id, out Guid guid))
        {
            vm.SelectedServer = vm.Servers.FirstOrDefault(s => s.Id == guid);
        }
    }

    private void HandleNameChange(string val) { if (ViewModel is { } vm) vm.NewTunnelName = val; }
    private void HandleTypeChanged(int idx) { if (ViewModel is { } vm) vm.NewTunnelTypeIndex = idx; }
    private void HandleRemoteHostChange(string val) { if (ViewModel is { } vm) vm.NewRemoteHost = val; }
    private void HandleLocalSocketChange(string val) { if (ViewModel is { } vm) vm.NewLocalSocketPath = val; }
    private void HandleRemoteSocketChange(string val) { if (ViewModel is { } vm) vm.NewRemoteSocketPath = val; }
    private void HandlePermitChange(string val) { if (ViewModel is { } vm) vm.NewPermitRemoteOpen = val; }
    private void HandleLoopbackChange(bool val) { if (ViewModel is { } vm) vm.ForwardToServerLoopback = val; }
    private void HandleUseUnixSocketChange(bool val) { if (ViewModel is { } vm) vm.NewUseUnixSocket = val; }
    private void HandleAutoReconnectChange(bool val) { if (ViewModel is { } vm) vm.NewAutoReconnect = val; }
    private void HandleAutoStartChange(bool val) { if (ViewModel is { } vm) vm.NewAutoStart = val; }

    private void HandleLocalPortChange(string val)
    {
        if (ViewModel is { } vm && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port))
        {
            vm.NewLocalPort = Math.Clamp(port, 1, 65535);
        }
    }

    private void HandleRemotePortChange(string val)
    {
        if (ViewModel is { } vm && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port))
        {
            vm.NewRemotePort = Math.Clamp(port, 1, 65535);
        }
    }

    private void HandleRateLimitChange(string val)
    {
        if (ViewModel is { } vm && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int limit))
        {
            vm.NewRateLimitKiB = Math.Clamp(limit, 0, 1048576);
        }
    }

    private static void Execute(ICommand? command, object? parameter)
    {
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }
}
