using System.Collections.Specialized;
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

/// <summary>
/// 会话健康巡检的结果窗口: 非模态、全程至多一扇; 数据与巡检逻辑全在 <see cref="SessionHealthCheckViewModel" />。
/// </summary>
public partial class SessionHealthCheckWindow
{
    internal sealed record HealthRowItem(
        string Key,
        SessionHealthRowViewModel Row,
        string StatusText,
        ArcStatus StatusTone,
        string Name,
        string Target,
        string Step,
        string Detail,
        string ElapsedText,
        bool CanDiagnose);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly List<SessionHealthRowViewModel> _subscribedRows = [];
    private SessionHealthCheckViewModel? _viewModel;

    /// <summary>构造无参会话健康巡检窗口。</summary>
    public SessionHealthCheckWindow()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造会话健康巡检窗口。</summary>
    public SessionHealthCheckWindow(SessionHealthCheckViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的巡检视图模型。</summary>
    public SessionHealthCheckViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value))
            {
                return;
            }
            DetachViewModel();
            _viewModel = value;
            AttachViewModel();
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as SessionHealthCheckViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开巡检窗口。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        return VelaWindowHost.OpenToolWindow(
            this,
            Strings.Get("Health_Title"),
            width: 900,
            height: 520,
            minWidth: 640f,
            minHeight: 320f,
            owner: owner);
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

    /// <summary>请求关闭窗口。</summary>
    public void Close() => RequestClose();

    private static string TitleText => LocalizedStrings.Instance["Health_Title"];
    private static string MaximizeTipText => LocalizedStrings.Instance["Recorder_MaximizeTip"];
    private static string ResizeTipText => LocalizedStrings.Instance["Recorder_ResizeTip"];
    private static string StopTipText => LocalizedStrings.Instance["Health_Stop"];
    private static string RerunTipText => LocalizedStrings.Instance["Health_Rerun"];
    private static string CopyTipText => LocalizedStrings.Instance["Health_Copy"];
    private static string ColStatusText => LocalizedStrings.Instance["Health_ColStatus"];
    private static string ColNameText => LocalizedStrings.Instance["Health_ColName"];
    private static string ColTargetText => LocalizedStrings.Instance["Health_ColTarget"];
    private static string ColStepText => LocalizedStrings.Instance["Health_ColStep"];
    private static string ColDetailText => LocalizedStrings.Instance["Health_ColDetail"];
    private static string ColElapsedText => LocalizedStrings.Instance["Health_ColElapsed"];
    private static string DiagnoseTipText => LocalizedStrings.Instance["Health_OpenDiagnostics"];
    private static string EditProfileTipText => LocalizedStrings.Instance["Health_EditProfile"];
    private static string NoProblemsText => LocalizedStrings.Instance["Health_NoProblems"];

    private static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    private static ColorRgba MutedColor => VelaUiHost.ThemeState.Tokens.Value.TextMuted;
    private static ColorRgba TertiaryColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;

    private bool HasRows
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.HasRows == true;
        }
    }

    private string ProblemsOnlyText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.ProblemsOnlyText ?? string.Empty;
        }
    }

    private string VerifyLoginTooltip
    {
        get
        {
            _ = _vmRevision.Value;
            string head = _viewModel?.VerifyLoginText ?? string.Empty;
            string tip = LocalizedStrings.Instance["Health_VerifyLoginTip"];
            return string.IsNullOrEmpty(head) ? tip : $"{head} — {tip}";
        }
    }

    private string SummaryText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.Summary ?? string.Empty;
        }
    }

    private string HintText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.Hint ?? string.Empty;
        }
    }

    private bool ShowProblemsOnly
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.ShowProblemsOnly == true;
        }
    }

    private bool VerifyLogin
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.VerifyLogin == true;
        }
    }

    private bool IsRunning
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.IsRunning == true;
        }
    }

    private bool IsCopied
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.Copied == true;
        }
    }

    private bool ShowNoProblems
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.ShowNoProblems == true;
        }
    }

    private IReadOnlyList<HealthRowItem> RowItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { VisibleRows: { Count: > 0 } rows })
            {
                return [];
            }
            var result = new HealthRowItem[rows.Count];
            for (int i = 0; i < rows.Count; i++)
            {
                SessionHealthRowViewModel r = rows[i];
                ArcStatus tone = r.IsHealthy ? ArcStatus.Success
                    : r.IsWarning ? ArcStatus.Warning
                    : r.IsFailed ? ArcStatus.Danger
                    : r.IsChecking ? ArcStatus.Info
                    : ArcStatus.Default;
                result[i] = new HealthRowItem(
                    $"{r.Profile.Id}:{i}",
                    r,
                    r.StatusText,
                    tone,
                    r.Name,
                    r.Target,
                    r.Step ?? string.Empty,
                    r.Detail ?? string.Empty,
                    r.ElapsedText,
                    r.CanDiagnose);
            }
            return result;
        }
    }

    private static Task<bool> CopyAsync(string text) =>
        VelaUiHost.Clipboard.SetTextAsync(text).AsTask();

    private void HandleToggleProblemsOnly() => ExecuteCommand(_viewModel?.ToggleProblemsOnlyCommand);
    private void HandleToggleVerifyLogin() => ExecuteCommand(_viewModel?.ToggleVerifyLoginCommand);
    private void HandleStop()
    {
        if (IsRunning)
        {
            ExecuteCommand(_viewModel?.StopCommand);
        }
    }

    private void HandleRerun()
    {
        if (!IsRunning)
        {
            ExecuteCommand(_viewModel?.RerunCommand);
        }
    }

    private void HandleCopy()
    {
        if (HasRows)
        {
            ExecuteCommand(_viewModel?.CopyCommand);
        }
    }
    private void HandleDiagnose(SessionHealthRowViewModel row) => ExecuteCommand(_viewModel?.DiagnoseCommand, row);
    private void HandleEdit(SessionHealthRowViewModel row) => ExecuteCommand(_viewModel?.EditCommand, row);

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            RequestClose();
        }
    }

    private void HandleClosed()
    {
        _viewModel?.Close();
        DetachViewModel();
    }

    private void AttachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.CopyToClipboard = CopyAsync;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.VisibleRows.CollectionChanged += OnRowsCollectionChanged;
        ResubscribeRows();
    }

    private void DetachViewModel()
    {
        ClearRowSubscriptions();
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.VisibleRows.CollectionChanged -= OnRowsCollectionChanged;
        _viewModel.CopyToClipboard = null;
    }

    private void ResubscribeRows()
    {
        ClearRowSubscriptions();
        if (_viewModel is null)
        {
            return;
        }
        foreach (SessionHealthRowViewModel row in _viewModel.VisibleRows)
        {
            row.PropertyChanged += OnRowPropertyChanged;
            _subscribedRows.Add(row);
        }
    }

    private void ClearRowSubscriptions()
    {
        foreach (SessionHealthRowViewModel row in _subscribedRows)
        {
            row.PropertyChanged -= OnRowPropertyChanged;
        }
        _subscribedRows.Clear();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void OnRowsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        VelaUiDispatcher.Post(() =>
        {
            ResubscribeRows();
            BumpRevision();
        });

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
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
