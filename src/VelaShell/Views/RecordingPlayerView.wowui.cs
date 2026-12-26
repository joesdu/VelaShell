using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using VelaShell.Controls.Themes;
using VelaShell.Core.Recording;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Rendering;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Desktop;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>
/// 会话录制回放中心: 左侧录制列表, 右侧挂载只读 <see cref="VelaTerminalControl" /> 回放终端及时间轴控制条。
/// </summary>
public partial class RecordingPlayerView
{
    private static readonly byte[] RisResetSequence = [0x1B, (byte)'c'];
    private const int RecentCleanupKeepDays = 7;
    private const float DefaultTimelineTrackPx = 560f;

    internal sealed record RecordingRowItem(string Key, RecordingItemViewModel Item, string MetaLine, bool IsSelected);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly ArcScopedState<bool> _isCleaningUp = new(false);
    private readonly ArcScopedState<float> _timelineTrackLengthPx = new(DefaultTimelineTrackPx);
    private readonly VelaTerminalControl _terminal = new();
    private NodeId _terminalHost = NodeId.None;
    private NodeId _sliderWrapNode = NodeId.None;
    private ArcSlider? _timelineSlider;
    private ArcTooltip? _resizeGripTooltip;
    private INativeDesktopWindow? _observedWindow;
    private RecordingPlayerViewModel? _viewModel;

    internal ArcTooltip? ResizeGripTooltipForTest => _resizeGripTooltip;

    /// <summary>构造无参会话录制回放中心窗口。</summary>
    public RecordingPlayerView()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造会话录制回放中心窗口。</summary>
    public RecordingPlayerView(RecordingPlayerViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的录制回放视图模型。</summary>
    public RecordingPlayerViewModel? ViewModel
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
        set => ViewModel = value as RecordingPlayerViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开会话录制回放中心并挂载终端渲染管线。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        WowUIDesktopSession? session = VelaWindowHost.OpenToolWindow(
            this,
            Strings.Get("Recorder_Title"),
            width: 1208,
            height: 828,
            minWidth: 868f,
            minHeight: 608f,
            owner: owner);
        if (session is not null)
        {
            AttachWindowResize(session.Window);
            _terminal.AttachContext(session.Context, session.Pipeline, session.Dispatcher, session.Platform.Clipboard);
        }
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

    /// <summary>请求关闭窗口。</summary>
    public void Close() => RequestClose();

    private static VelaThemeTokens ThemeTokens => VelaUiHost.ThemeState.Tokens.Value;
    private static ColorRgba AccentColor => ThemeTokens.Accent;
    private static ColorRgba MutedColor => ThemeTokens.TextMuted;

    private static string TitleText => LocalizedStrings.Instance["Recorder_Title"];
    private static string SubtitleText => LocalizedStrings.Instance["Recorder_Subtitle"];
    private static string ListTitleText => LocalizedStrings.Instance["Recorder_ListTitle"];
    private static string EmptyText => LocalizedStrings.Instance["Recorder_Empty"];
    private static string ExportTooltip => $"{LocalizedStrings.Instance["Recorder_Export"]} — {LocalizedStrings.Instance["Recorder_ExportTip"]}";
    private static string RefreshLabel => LocalizedStrings.Instance["Refresh"];
    private static string CleanupTooltip => $"{LocalizedStrings.Instance["Recorder_Cleanup"]} — {LocalizedStrings.Instance["Recorder_CleanupTip"]}";
    private static string SpeedTipText => LocalizedStrings.Instance["Recorder_SpeedTip"];
    private static string MaximizeTipText => LocalizedStrings.Instance["Recorder_MaximizeTip"];
    private static string ResizeTipText => LocalizedStrings.Instance["Recorder_ResizeTip"];
    private static string SkipIdleLabel => LocalizedStrings.Instance["Recorder_SkipIdle"];
    private static string DeleteLabel => LocalizedStrings.Instance["Delete"];

    private bool IsCleaningUp => _isCleaningUp.Value;
    private float TimelineTrackLengthPx => _timelineTrackLengthPx.Value;
    private bool HasRecordings { get { _ = _vmRevision.Value; return _viewModel?.HasRecordings == true; } }
    private bool HasSelection { get { _ = _vmRevision.Value; return _viewModel?.HasSelection == true; } }
    private bool AutoRecordEnabled { get { _ = _vmRevision.Value; return _viewModel?.AutoRecordEnabled == true; } }
    private string AutoRecordText { get { _ = _vmRevision.Value; return _viewModel?.AutoRecordText ?? string.Empty; } }
    private string AutoRecordTooltip => $"{AutoRecordText} — {LocalizedStrings.Instance["Recorder_AutoRecordTip"]}";
    private string PlaybackTitleText { get { _ = _vmRevision.Value; return _viewModel?.PlaybackTitle ?? string.Empty; } }
    private string PositionText { get { _ = _vmRevision.Value; return _viewModel?.PositionText ?? "00:00"; } }
    private string DurationText { get { _ = _vmRevision.Value; return _viewModel?.DurationText ?? "00:00"; } }
    private double PositionMs { get { _ = _vmRevision.Value; return _viewModel?.PositionMs ?? 0d; } }
    private double SliderMaxMs { get { _ = _vmRevision.Value; double max = _viewModel?.DurationMs ?? 0d; return max > 0d ? max : 1d; } }
    private string PlayButtonText { get { _ = _vmRevision.Value; return _viewModel?.PlayButtonText ?? string.Empty; } }
    private string SpeedText { get { _ = _vmRevision.Value; return _viewModel?.SpeedText ?? "1x"; } }
    private bool SkipIdle { get { _ = _vmRevision.Value; return _viewModel?.SkipIdle == true; } }
    private string StatusText { get { _ = _vmRevision.Value; return _viewModel?.Status ?? string.Empty; } }

    private IReadOnlyList<RecordingRowItem> RecordingItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Recordings: { Count: > 0 } recordings })
            {
                return [];
            }
            RecordingItemViewModel? selected = _viewModel.SelectedRecording;
            var items = new RecordingRowItem[recordings.Count];
            for (int i = 0; i < recordings.Count; i++)
            {
                RecordingItemViewModel rec = recordings[i];
                items[i] = new RecordingRowItem(
                    $"{rec.Model.Id}:{i}",
                    rec,
                    $"{rec.StartText} • {rec.DurationText} • {rec.SizeText}",
                    ReferenceEquals(rec, selected));
            }
            return items;
        }
    }

    private void SelectRecording(RecordingItemViewModel item)
    {
        if (_viewModel is not null)
        {
            _viewModel.SelectedRecording = item;
            BumpRevision();
        }
    }

    private void HandleRefresh() => ExecuteCommand(_viewModel?.RefreshCommand);
    private void HandleToggleAutoRecord() => ExecuteCommand(_viewModel?.ToggleAutoRecordCommand);
    private void HandleTogglePlay()
    {
        if (HasSelection)
        {
            ExecuteCommand(_viewModel?.TogglePlayCommand);
        }
    }

    private void HandleDelete(RoutedEvent evt, RecordingItemViewModel item)
    {
        evt.StopPropagation();
        ExecuteCommand(_viewModel?.DeleteCommand, item);
    }

    private void HandleCycleSpeed() => _viewModel?.CycleSpeed();

    private void HandleSkipIdleChanged(bool value)
    {
        _viewModel?.SkipIdle = value;
    }

    private void HandleSeek(double value)
    {
        _viewModel?.PositionMs = value;
    }

    private void HandleExport() => FireAndForget.Run(async () =>
    {
        if (_viewModel is not { HasSelection: true } vm)
        {
            return;
        }
        string? initialDir = await StorageDefaults.DownloadsDirectoryAsync();
        SelectedFileInfo? file = await VelaUiHost.FileDialogs.ShowSaveFileDialogAsync(new SaveFileDialogOptions
        {
            Title = Strings.Get("Recorder_Export"),
            SuggestedFileName = $"velashell-recording-{DateTime.Now:yyyyMMdd-HHmmss}.cast",
            InitialDirectory = initialDir,
            DefaultExtension = "cast",
            OwnerWindowHandle = WindowSession?.Window.NativeWindowHandle ?? 0
        });
        if (file is null || string.IsNullOrWhiteSpace(file.Path))
        {
            return;
        }
        await using var output = new FileStream(
            file.Path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await vm.WriteAsciicastAsync(output);
    });

    private void HandleCleanup() => FireAndForget.Run(async () =>
    {
        if (_viewModel is not { } vm || _isCleaningUp.Peek())
        {
            return;
        }
        RecordingStorageUsage usage;
        try
        {
            usage = await vm.GetStorageUsageAsync();
        }
        catch (Exception ex)
        {
            vm.SetStatus(Strings.Format("Recorder_CleanupFailed", ex.Message));
            return;
        }
        int choice = await MessageDialog.ChooseAsync(
            Strings.Get("Recorder_CleanupTitle"),
            Strings.Format("Recorder_CleanupMessage",
                usage.RecordingCount,
                FormatBytes(usage.LiveBytes),
                FormatBytes(usage.DiskBytes),
                FormatBytes(usage.ReclaimableBytes)),
            [
                Strings.Get("Recorder_CleanupKeepAll"),
                Strings.Get("Recorder_CleanupKeepRecent"),
                Strings.Get("Recorder_CleanupPurgeAll")
            ],
            primaryIndex: 0,
            cancelResult: -1,
            kind: MessageDialogKind.Warning,
            owner: WindowSession);

        int keepDays = choice switch
        {
            0 => int.MaxValue,
            1 => RecentCleanupKeepDays,
            2 => 0,
            _ => -1
        };
        if (keepDays < 0)
        {
            return;
        }
        if (keepDays == 0)
        {
            bool confirmedPurge = await MessageDialog.ConfirmAsync(
                Strings.Get("Recorder_CleanupTitle"),
                Strings.Get("Recorder_CleanupPurgeConfirm"),
                confirmText: Strings.Get("Recorder_CleanupPurgeAll"),
                cancelText: null,
                kind: MessageDialogKind.Warning,
                danger: true,
                owner: WindowSession);
            if (!confirmedPurge)
            {
                return;
            }
        }

        _isCleaningUp.Value = true;
        vm.SetStatus(Strings.Get("Recorder_CleanupBusy"));
        try
        {
            RecordingCleanupResult result = await vm.CleanupAsync(keepDays);
            vm.SetStatus(result.DeferredToRestart
                ? Strings.Format("Recorder_CleanupDoneDeferred", result.RemovedRecordings)
                : Strings.Format("Recorder_CleanupDone", result.RemovedRecordings,
                    FormatBytes(result.DiskBytesBefore - result.DiskBytesAfter)));
        }
        catch (Exception ex)
        {
            vm.SetStatus(Strings.Format("Recorder_CleanupFailed", ex.Message));
        }
        finally
        {
            _isCleaningUp.Value = false;
        }
    });

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB"
    };

    private bool SyncSliderTrackLength()
    {
        if (MountedArena is not { } arena || _sliderWrapNode.IsNone || !arena.IsAlive(_sliderWrapNode))
        {
            return false;
        }
        float measured = arena.GetBoxModel(_sliderWrapNode).BorderBox.Width;
        if (measured < 160f)
        {
            return false;
        }
        float target = MathF.Max(160f, MathF.Floor(measured - 24f));
        if (MathF.Abs(target - _timelineTrackLengthPx.Peek()) >= 4f)
        {
            _timelineTrackLengthPx.Value = target;
            ApplySliderTrackWidth(arena, target);
        }
        return true;
    }

    private void ApplySliderTrackWidth(NodeArena arena, float width)
    {
        if (_timelineSlider is not { } slider)
        {
            return;
        }
        slider.TrackLengthPx = width;
        NodeId sliderRoot = slider.RootNode;
        if (sliderRoot.IsNone || !arena.IsAlive(sliderRoot))
        {
            return;
        }
        // ArcSlider.TrackLengthPx 并非响应式 Signal 参数，更新后需同步 stage 与 rail 的内联宽度。
        NodeId stage = arena.GetTopology(sliderRoot).FirstChild;
        while (!stage.IsNone && arena.IsAlive(stage))
        {
            StyleResolver.SetInlineStyle(arena, stage, new StyleDeclaration { Width = width });
            NodeId rail = arena.GetTopology(stage).FirstChild;
            if (!rail.IsNone && arena.IsAlive(rail))
            {
                StyleResolver.SetInlineStyle(arena, rail, new StyleDeclaration { Width = width });
            }
            stage = arena.GetTopology(stage).NextSibling;
        }
    }

    private void ScheduleInitialSliderSync(int attemptsRemaining = 4)
    {
        VelaUiDispatcher.Post(() =>
        {
            if (MountedArena is not { } arena || _sliderWrapNode.IsNone || !arena.IsAlive(_sliderWrapNode))
            {
                return;
            }
            if (!SyncSliderTrackLength() && attemptsRemaining > 1)
            {
                ScheduleInitialSliderSync(attemptsRemaining - 1);
            }
        });
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            RequestClose();
        }
    }

    private void AttachWindowResize(INativeDesktopWindow? window)
    {
        DetachWindowResize();
        if (window is null)
        {
            return;
        }
        _observedWindow = window;
        window.Resized += OnWindowResized;
        window.WindowStateChanged += OnWindowStateChanged;
    }

    private void DetachWindowResize()
    {
        if (_observedWindow is not null)
        {
            _observedWindow.Resized -= OnWindowResized;
            _observedWindow.WindowStateChanged -= OnWindowStateChanged;
            _observedWindow = null;
        }
    }

    private void OnWindowResized(int _, int __, float ___) => VelaUiDispatcher.Post(BumpRevision);

    private void OnWindowStateChanged(WindowVisualState _) => VelaUiDispatcher.Post(BumpRevision);

    private void HandleClosed()
    {
        DetachWindowResize();
        _viewModel?.StopPlayback();
        _terminal.DetachPipeline();
        DetachViewModel();
    }

    private void AttachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.FeedSink = data => _terminal.Feed(data);
        _viewModel.ResetSink = () => _terminal.Feed(RisResetSequence);
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Recordings.CollectionChanged += OnRecordingsCollectionChanged;
    }

    private void DetachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.FeedSink = null;
        _viewModel.ResetSink = null;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Recordings.CollectionChanged -= OnRecordingsCollectionChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void OnRecordingsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void BumpRevision()
    {
        SyncSliderTrackLength();
        _vmRevision.Value = _vmRevision.Peek() + 1;
    }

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
        _isCleaningUp.Attach(ref disposables);
        _timelineTrackLengthPx.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (!_terminalHost.IsNone)
        {
            MountChild(_terminal, ctx.Arena, _terminalHost);
            if (!_terminal.RootNode.IsNone && ctx.Arena.IsAlive(_terminal.RootNode))
            {
                ctx.Arena.SetBoundaries(_terminal.RootNode, NodeBoundaryFlags.IgnoreHitTest);
            }
            if (VelaUiHost.MainContext is { } mainCtx && VelaUiHost.MainPipeline is { } mainPipe && WindowSession is null)
            {
                _terminal.AttachContext(mainCtx, mainPipe);
            }
        }
        AttachWindowResize(WindowSession?.Window);
        disposables.Add(new ActionDisposable(DetachWindowResize));
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        ScheduleInitialSliderSync();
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
