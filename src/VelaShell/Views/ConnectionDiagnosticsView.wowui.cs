using System.Windows.Input;
using ReactiveUI.Primitives;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>连接诊断中心对话框：打开时自动执行连通性检测并支持导出诊断报告、查看/复制协议轨迹与算法修复。</summary>
public partial class ConnectionDiagnosticsView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly List<IDisposable> _stepSubs = [];

    /// <summary>以模态窗口展示连接诊断中心。</summary>
    public static Task ShowAsync(
        ConnectionDiagnosticsViewModel viewModel,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var dialog = new ConnectionDiagnosticsView { ViewModel = viewModel };
        return VelaWindowHost.ShowModalAsync(
            dialog,
            LocalizedStrings.Instance["Diag_Title"],
            width: 768,
            height: 488,
            minWidth: 640f,
            minHeight: 400f,
            owner: owner);
    }

    private string TargetSummary { get { _ = _vmRevision.Value; return ViewModel?.TargetSummary ?? string.Empty; } }
    private bool CanExport { get { _ = _vmRevision.Value; return ViewModel?.CanExport == true; } }
    private bool IsBusy { get { _ = _vmRevision.Value; return ViewModel?.IsBusy == true; } }
    private bool ShowsPacketTrace { get { _ = _vmRevision.Value; return ViewModel?.ShowsPacketTrace == true; } }
    private bool HasPacketTrace { get { _ = _vmRevision.Value; return ViewModel?.HasPacketTrace == true; } }
    private bool ShowsNoPacketTrace { get { _ = _vmRevision.Value; return ViewModel?.ShowsNoPacketTrace == true; } }
    private string PacketTraceDroppedText { get { _ = _vmRevision.Value; return ViewModel?.PacketTraceDroppedText ?? string.Empty; } }
    private bool AllPassed { get { _ = _vmRevision.Value; return ViewModel?.AllPassed == true; } }
    private bool HasIssue { get { _ = _vmRevision.Value; return ViewModel?.HasIssue == true; } }
    private string IssueBannerTitle { get { _ = _vmRevision.Value; return Loc("Diag_IssueFound") + (ViewModel?.IssueTitle ?? string.Empty); } }
    private string IssueDescription { get { _ = _vmRevision.Value; return ViewModel?.IssueDescription ?? string.Empty; } }
    private bool HasAlgorithmRemedy { get { _ = _vmRevision.Value; return ViewModel?.HasAlgorithmRemedy == true; } }
    private string AlgorithmRemedyTip { get { _ = _vmRevision.Value; return ViewModel?.AlgorithmRemedyTip ?? string.Empty; } }
    private bool HasAlgorithmRemedyError { get { _ = _vmRevision.Value; return ViewModel?.HasAlgorithmRemedyError == true; } }
    private string AlgorithmRemedyError { get { _ = _vmRevision.Value; return ViewModel?.AlgorithmRemedyError ?? string.Empty; } }
    private string PacketTraceTabTitle { get { _ = _vmRevision.Value; return ViewModel?.PacketTraceTabTitle ?? Loc("Diag_TabResults"); } }

    private static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    private static ColorRgba MutedColor => VelaUiHost.ThemeState.Tokens.Value.TextMuted;
    private static ColorRgba SuccessColor => VelaUiHost.ThemeState.Tokens.Value.StatusConnected;
    private static ColorRgba WarningColor => VelaUiHost.ThemeState.Tokens.Value.Warning;

    private IReadOnlyList<StepSnapshot> Steps
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm)
            {
                return [];
            }
            var list = new StepSnapshot[vm.Steps.Count];
            for (int i = 0; i < vm.Steps.Count; i++)
            {
                DiagnosticStepItemViewModel s = vm.Steps[i];
                list[i] = new StepSnapshot(
                    s.Index,
                    s.DisplayName,
                    s.StatusText,
                    s.Detail ?? string.Empty,
                    s.HasDetail,
                    s.IsSuccess,
                    s.IsWarning,
                    s.IsFailed,
                    s.IsMuted,
                    s.IsRunning);
            }
            return list;
        }
    }

    private IReadOnlyList<SuggestionSnapshot> Suggestions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm || vm.Suggestions.Count == 0)
            {
                return [];
            }
            var list = new SuggestionSnapshot[vm.Suggestions.Count];
            for (int i = 0; i < vm.Suggestions.Count; i++)
            {
                list[i] = new SuggestionSnapshot(i, vm.Suggestions[i]);
            }
            return list;
        }
    }

    private IReadOnlyList<TraceRowSnapshot> TraceRows
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm || vm.PacketTrace.Count == 0)
            {
                return [];
            }
            var list = new TraceRowSnapshot[vm.PacketTrace.Count];
            for (int i = 0; i < vm.PacketTrace.Count; i++)
            {
                PacketTraceRowViewModel r = vm.PacketTrace[i];
                list[i] = new TraceRowSnapshot(
                    i,
                    r.HasHopHeader,
                    r.HopHeader ?? string.Empty,
                    r.Time,
                    r.Direction,
                    r.IsSent,
                    r.Message,
                    r.Length,
                    r.Sequence,
                    r.Channel);
            }
            return list;
        }
    }

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        if (ViewModel is { } vm)
        {
            disposables.Add(DialogReactiveHelper.Observe(vm, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.Steps, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.Suggestions, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.PacketTrace, _vmRevision));
            AttachStepListeners(vm);
            vm.Steps.CollectionChanged += (_, _) => AttachStepListeners(vm);
            disposables.Add(new ActionDisposable(ClearStepListeners));
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        if (ViewModel is { } vm)
        {
            vm.CopyToClipboard = text =>
            {
                VelaUiHost.Clipboard.SetText(text);
                return Task.CompletedTask;
            };
            vm.AllowAlgorithmsConfirmer = (title, body, action) =>
                MessageDialog.ConfirmAsync(title, body, action, kind: MessageDialogKind.Warning, owner: DialogSession);
            vm.RunCommand.Execute().Subscribe();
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

    private void AttachStepListeners(ConnectionDiagnosticsViewModel vm)
    {
        ClearStepListeners();
        foreach (DiagnosticStepItemViewModel step in vm.Steps)
        {
            _stepSubs.Add(DialogReactiveHelper.Observe(step, _vmRevision));
        }
    }

    private void ClearStepListeners()
    {
        foreach (IDisposable sub in _stepSubs)
        {
            sub.Dispose();
        }
        _stepSubs.Clear();
    }

    private void HandleRightTabChange(int index)
    {
        if (ViewModel is { } vm)
        {
            vm.ShowsPacketTrace = index == 1;
            vm.ShowsResults = index == 0;
        }
    }

    private void HandleRerun()
    {
        if (!IsBusy && ViewModel is { } vm && ((ICommand)vm.RunCommand).CanExecute(null))
        {
            vm.RunCommand.Execute().Subscribe();
        }
    }

    private void HandleCopyTrace()
    {
        if (HasPacketTrace && ViewModel is { } vm && ((ICommand)vm.CopyPacketTraceCommand).CanExecute(null))
        {
            vm.CopyPacketTraceCommand.Execute().Subscribe();
        }
    }

    private void HandleAllowAlgorithms()
    {
        if (ViewModel is { } vm && ((ICommand)vm.AllowAlgorithmsCommand).CanExecute(null))
        {
            vm.AllowAlgorithmsCommand.Execute().Subscribe();
        }
    }

    private void HandleExportReport() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { CanExport: true } vm)
        {
            return;
        }
        string? initialDir = await DialogFilePicker.GetDownloadsDirectoryAsync();
        FileDialogFilter[] filters = [new FileDialogFilter(Loc("Main_FileTypeText"), ["txt"])];
        string? path = await DialogFilePicker.PickSaveFileAsync(
            Loc("Diag_ExportReport"),
            suggestedFileName: vm.SuggestedReportFileName,
            defaultExtension: "txt",
            initialDirectory: initialDir,
            filters: filters,
            owner: DialogSession);
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        try
        {
            await File.WriteAllTextAsync(path, vm.BuildReportText());
        }
        catch (Exception ex)
        {
            await MessageDialog.ShowMessageAsync(Loc("Main_ExportFailed"), ex.Message, MessageDialogKind.Error, owner: DialogSession);
        }
    });

    private void HandleClose() => Close(true);

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleClose();
        }
    }

    private readonly record struct StepSnapshot(
        int Index,
        string DisplayName,
        string StatusText,
        string Detail,
        bool HasDetail,
        bool IsSuccess,
        bool IsWarning,
        bool IsFailed,
        bool IsMuted,
        bool IsRunning);

    private readonly record struct SuggestionSnapshot(int Index, string Text);

    private readonly record struct TraceRowSnapshot(
        int Key,
        bool HasHopHeader,
        string HopHeader,
        string Time,
        string Direction,
        bool IsSent,
        string Message,
        string Length,
        string Sequence,
        string Channel);
}
