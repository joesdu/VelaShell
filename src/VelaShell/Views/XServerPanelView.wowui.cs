using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>标题栏 X Server 按钮的浮层:连着的 X 程序清单、断开、解除卡住与停止服务。</summary>
public partial class XServerPanelView
{
    internal readonly record struct ClientRow(string Key, XServerClientItemViewModel Client);

    private readonly ArcScopedState<int> _rev = new(0);
    private readonly Func<string, Task<bool>> _confirmDisconnect;
    private XServerToggleViewModel? _observed;

    /// <summary>初始化 X Server 面板视图。</summary>
    public XServerPanelView()
    {
        _confirmDisconnect = ConfirmDisconnectAsync;
    }

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public XServerToggleViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal string DisplayAddress { get { _ = _rev.Value; return ViewModel?.Display ?? string.Empty; } }
    internal bool HasClients { get { _ = _rev.Value; return ViewModel?.HasClients == true; } }
    internal int ClientCount { get { _ = _rev.Value; return ViewModel?.Clients.Count ?? 0; } }

    internal static string PanelTitle => LocalizedStrings.Instance["XServer_PanelTitle"];
    internal static string CloseTip => LocalizedStrings.Instance["Tunnel_ClosePanel"];
    internal static string EmptyText => LocalizedStrings.Instance["XServer_PanelEmpty"];
    internal static string GrabbingText => LocalizedStrings.Instance["XServer_PanelGrabbing"];
    internal static string GrabbingTip => LocalizedStrings.Instance["XServer_PanelGrabbingTip"];
    internal static string DisconnectTip => LocalizedStrings.Instance["XServer_PanelDisconnectTip"];
    internal static string TrustedText => LocalizedStrings.Instance["XServer_PanelTrusted"];
    internal static string TrustedTip => LocalizedStrings.Instance["XServer_PanelTrustedTip"];
    internal static string UntrustedText => LocalizedStrings.Instance["XServer_PanelUntrusted"];
    internal static string UntrustedTip => LocalizedStrings.Instance["XServer_PanelUntrustedTip"];
    internal static string RetainedText => LocalizedStrings.Instance["XServer_PanelRetained"];
    internal static string BreakGrabsText => LocalizedStrings.Instance["XServer_PanelBreakGrabs"];
    internal static string BreakGrabsTip => LocalizedStrings.Instance["XServer_PanelBreakGrabsTip"];
    internal static string StopServerText => LocalizedStrings.Instance["XServer_PanelStop"];

    internal static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    internal static ColorRgba TertiaryColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;
    internal static ColorRgba ErrorColor => VelaUiHost.ThemeState.Tokens.Value.Error;

    internal IReadOnlyList<ClientRow> ClientRows
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel is not { Clients.Count: > 0 } vm)
            {
                return [];
            }
            var list = new List<ClientRow>(vm.Clients.Count);
            for (int i = 0; i < vm.Clients.Count; i++)
            {
                XServerClientItemViewModel client = vm.Clients[i];
                list.Add(new ClientRow($"xs-{RuntimeHelpers.GetHashCode(client)}-{i}", client));
            }
            return list;
        }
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

    private void BindViewModel(XServerToggleViewModel? next)
    {
        if (ReferenceEquals(_observed, next))
        {
            return;
        }
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnVmPropertyChanged;
            if (_observed.Clients is INotifyCollectionChanged oldCol) oldCol.CollectionChanged -= OnCollectionChanged;
            if (ReferenceEquals(_observed.ConfirmDisconnectAsync, _confirmDisconnect))
            {
                _observed.ConfirmDisconnectAsync = null;
            }
        }
        _observed = next;
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnVmPropertyChanged;
            if (_observed.Clients is INotifyCollectionChanged newCol) newCol.CollectionChanged += OnCollectionChanged;
            _observed.ConfirmDisconnectAsync = _confirmDisconnect;
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => BumpRevision();
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private Task<bool> ConfirmDisconnectAsync(string name) =>
        MessageDialog.ConfirmAsync(
            Strings.Get("XServer_DisconnectConfirmTitle"),
            Strings.Format("XServer_DisconnectConfirmMessage", name),
            Strings.Get("XServer_Disconnect"),
            Strings.Cancel,
            MessageDialogKind.Warning,
            danger: true,
            owner: VelaUiHost.MainSession);

    private void ClosePanel() => Execute(ViewModel?.ClosePanelCommand, null);
    private void DisconnectClient(XServerClientItemViewModel client) => Execute(ViewModel?.DisconnectCommand, client);
    private void BreakGrabs() => Execute(ViewModel?.BreakGrabsCommand, null);
    private void StopServer() => Execute(ViewModel?.StopCommand, null);

    private static void Execute(ICommand? command, object? parameter)
    {
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }
}
