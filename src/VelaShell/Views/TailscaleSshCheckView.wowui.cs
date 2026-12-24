using System.ComponentModel;
using System.Windows.Input;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>Tailscale SSH 认证跳的非模态等待窗; 浏览器打开与剪贴板写入统一走 <see cref="VelaUiHost" />。</summary>
public partial class TailscaleSshCheckView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);
    private TailscaleSshCheckViewModel? _viewModel;
    private WowUIDesktopSession? _hookedSession;

    /// <summary>初始化无参等待窗。</summary>
    public TailscaleSshCheckView()
    {
        Closed += HandleToolWindowClosed;
    }

    /// <summary>使用指定视图模型初始化等待窗。</summary>
    public TailscaleSshCheckView(TailscaleSshCheckViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>关联的 Tailscale SSH 认证视图模型。</summary>
    public TailscaleSshCheckViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value))
            {
                return;
            }
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            }
            _viewModel = value;
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            }
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as TailscaleSshCheckViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开当前等待窗。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        WowUIDesktopSession? session = VelaWindowHost.OpenToolWindow(
            this,
            Strings.Get("Ssh_TailscaleCheckTitle"),
            width: 520,
            height: 360,
            minWidth: 420f,
            minHeight: 260f,
            owner: owner);
        AttachSessionHooks(session);
        return session;
    }

    /// <summary><see cref="Open" /> 的兼容别名。</summary>
    public WowUIDesktopSession? Show(WowUIDesktopSession? owner = null) => Open(owner);

    /// <summary>激活并还原窗口。</summary>
    public void Activate()
    {
        if (WindowSession is not { IsClosed: false } session)
        {
            return;
        }
        if (session.Window.WindowState == WindowVisualState.Minimized)
        {
            session.Window.Restore();
        }
        session.Window.PostWakeUp();
        session.Pipeline.RequestFrame();
    }

    /// <summary>请求关闭等待窗。</summary>
    public void Close() => RequestClose();

    internal static Task<bool> OpenBrowserAsync(Uri uri) =>
        Task.FromResult(VelaUiHost.TryOpenExternalUrl(uri.AbsoluteUri));

    internal static Task CopyLinkAsync(string text) =>
        VelaUiHost.Clipboard.SetTextAsync(text).AsTask();

    private static string TitleText => LocalizedStrings.Instance["Ssh_TailscaleCheckTitle"];
    private static string WaitingText => LocalizedStrings.Instance["Ssh_TailscaleCheckWaiting"];
    private static string DeviceWarningText => LocalizedStrings.Instance["Ssh_TailscaleCheckDeviceWarning"];
    private static string OpenBrowserLabel => LocalizedStrings.Instance["Ssh_TailscaleCheckOpenBrowser"];
    private static string CopyLinkLabel => LocalizedStrings.Instance["Ssh_TailscaleCheckCopyLink"];
    private static string CancelLabel => LocalizedStrings.Instance["Cancel"];

    private string TargetText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.Target ?? string.Empty;
        }
    }

    private string DeadlineText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.DeadlineText ?? string.Empty;
        }
    }

    private string VerificationUrlText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.VerificationUri?.AbsoluteUri ?? string.Empty;
        }
    }

    private string ErrorMessageText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.ErrorMessage ?? string.Empty;
        }
    }

    private bool IsCompleted
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.IsCompleted ?? true;
        }
    }

    private void HandleOpenBrowser() => ExecuteCommand(_viewModel?.OpenBrowserCommand);

    private void HandleCopyLink() => ExecuteCommand(_viewModel?.CopyLinkCommand);

    private void RequestCancel()
    {
        if (_viewModel is { IsCompleted: false } vm)
        {
            ExecuteCommand(vm.CancelCommand);
        }
        RequestClose();
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            RequestCancel();
        }
    }

    private void AttachSessionHooks(WowUIDesktopSession? session)
    {
        if (ReferenceEquals(_hookedSession, session))
        {
            return;
        }
        if (_hookedSession is not null)
        {
            _hookedSession.Closing -= OnSessionClosing;
        }
        _hookedSession = session;
        if (_hookedSession is not null)
        {
            _hookedSession.Closing += OnSessionClosing;
        }
    }

    private void OnSessionClosing(WindowClosingEventArgs args)
    {
        if (args.Reason == WindowCloseReason.User && _viewModel is { IsCompleted: false } vm)
        {
            ExecuteCommand(vm.CancelCommand);
        }
    }

    private void HandleToolWindowClosed()
    {
        AttachSessionHooks(null);
        if (_viewModel is { IsCompleted: false } vm)
        {
            ExecuteCommand(vm.CancelCommand);
        }
        _viewModel?.Complete();
        ViewModel = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void BumpRevision() => _vmRevision.Value = _vmRevision.Peek() + 1;

    private static void ExecuteCommand(ICommand? command, object? parameter = null)
    {
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    /// <inheritdoc />
    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }
}
