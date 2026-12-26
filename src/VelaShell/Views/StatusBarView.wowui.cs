using System.Collections.Specialized;
using System.ComponentModel;
using System.Text;
using System.Windows.Input;
using VelaShell.Controls.Themes;
using VelaShell.Localization;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>状态栏视图(24px):展示连接状态、延迟/丢包、运行时长、后台活动、资源监视、终端尺寸/编码与反馈入口。</summary>
public partial class StatusBarView
{
    private const string IssuesUrl = "https://github.com/joesdu/VelaShell/issues";

    internal readonly record struct BackgroundActivityRow(string Key, BackgroundActivityItem Item);

    private readonly ArcScopedState<int> _rev = new(0);
    private StatusBarViewModel? _observed;
    private ICommand? _monitorCommand;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public StatusBarViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal bool IsConnected { get { _ = _rev.Value; return ViewModel?.IsConnected == true; } }
    internal bool IsMasterPasswordEnabled { get { _ = _rev.Value; return ViewModel?.IsMasterPasswordEnabled == true; } }
    internal bool IsMasterPasswordLocked { get { _ = _rev.Value; return ViewModel?.IsMasterPasswordLocked == true; } }
    internal string MasterPasswordTooltip { get { _ = _rev.Value; return ViewModel?.MasterPasswordTooltip ?? string.Empty; } }
    internal string ConnectionInfo { get { _ = _rev.Value; return ViewModel?.ConnectionInfo ?? string.Empty; } }
    internal string Latency { get { _ = _rev.Value; return ViewModel?.Latency ?? string.Empty; } }
    internal string PacketLoss { get { _ = _rev.Value; return ViewModel?.PacketLoss ?? string.Empty; } }
    internal string Uptime { get { _ = _rev.Value; return ViewModel?.Uptime ?? string.Empty; } }
    internal string UptimeDisplay => string.IsNullOrEmpty(Uptime) ? string.Empty : $"↑ {Uptime}";
    internal string StatusText { get { _ = _rev.Value; return ViewModel?.StatusText ?? string.Empty; } }
    internal bool HasBackgroundActivity { get { _ = _rev.Value; return ViewModel?.HasBackgroundActivity == true; } }
    internal bool IsBackgroundIndeterminate { get { _ = _rev.Value; return ViewModel?.IsBackgroundIndeterminate ?? true; } }
    internal double BackgroundProgress { get { _ = _rev.Value; return ViewModel?.BackgroundProgress ?? 0d; } }
    internal string BackgroundSummary { get { _ = _rev.Value; return ViewModel?.BackgroundSummary ?? string.Empty; } }
    internal string MetricsTooltip { get { _ = _rev.Value; return ViewModel?.MetricsTooltip ?? string.Empty; } }
    internal string TerminalType { get { _ = _rev.Value; return ViewModel?.TerminalType ?? string.Empty; } }
    internal string WindowSize { get { _ = _rev.Value; return ViewModel?.WindowSize ?? string.Empty; } }
    internal string EncodingText { get { _ = _rev.Value; return ViewModel?.Encoding ?? string.Empty; } }
    internal bool HasSelection { get { _ = _rev.Value; return ViewModel?.HasSelection == true; } }
    internal string SelectionLabel { get { _ = _rev.Value; return ViewModel?.SelectionLabel ?? string.Empty; } }

    internal static string LatencyLabel => $"{LocalizedStrings.Instance["Latency"]}:";
    internal static string PacketLossLabel => $"{LocalizedStrings.Instance["PacketLoss"]}:";
    internal static string BackgroundTasksTitle => LocalizedStrings.Instance["BackgroundTasks"];
    internal static string ChangeEncodingTip => LocalizedStrings.Instance["Status_ChangeEncoding"];
    internal static string IssuesLinkText => LocalizedStrings.Instance["StatusBar_IssuesLink"];
    internal static string IssuesLinkTip => LocalizedStrings.Instance["StatusBar_IssuesLinkTip"];

    private VelaThemeState ChromeTheme => MountedArena is { } arena && VelaThemeState.TryGet(arena) is { } state
        ? state : VelaUiHost.ThemeState;
    private string UiFont => ChromeTheme.UiFontFamily.Value;
    private string MonoFont => ChromeTheme.UiMonoFontFamily.Value;
    private float StatusSize => ChromeTheme.FontSize10;
    private float BodySize => ChromeTheme.FontSize11;
    private string BackgroundTooltip { get { _ = _rev.Value; return ViewModel?.BackgroundTooltip ?? string.Empty; } }
    private bool CanOpenMonitor { get { _ = _rev.Value; return ViewModel?.OpenResourceMonitorCommand?.CanExecute(null) == true; } }
    internal ColorRgba ConnectedColor => ChromeTheme.Tokens.Value.StatusConnected;
    internal ColorRgba WarningColor => ChromeTheme.Tokens.Value.Warning;
    internal ColorRgba MutedColor => ChromeTheme.Tokens.Value.TextMuted;
    internal ColorRgba AccentColor => ChromeTheme.Tokens.Value.Accent;
    private ColorRgba SecondaryColor => ChromeTheme.Tokens.Value.TextSecondary;
    private ColorRgba TertiaryColor => ChromeTheme.Tokens.Value.TextTertiary;

    internal float BackgroundPopoverHeightPx
    {
        get
        {
            _ = _rev.Value;
            int count = ViewModel?.BackgroundActivities.Count ?? 0;
            return Math.Clamp(58f + (count * 38f), 96f, 320f);
        }
    }

    internal IReadOnlyList<BackgroundActivityRow> BackgroundActivityRows
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel is not { BackgroundActivities.Count: > 0 } vm)
            {
                return [];
            }
            var list = new List<BackgroundActivityRow>(vm.BackgroundActivities.Count);
            for (int i = 0; i < vm.BackgroundActivities.Count; i++)
            {
                BackgroundActivityItem item = vm.BackgroundActivities[i];
                list.Add(new BackgroundActivityRow($"bg-{i}-{item.Title}", item));
            }
            return list;
        }
    }

    internal string BackgroundActivitiesSummary
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel is not { BackgroundActivities.Count: > 0 } vm)
            {
                return string.Empty;
            }
            var sb = new StringBuilder();
            for (int i = 0; i < vm.BackgroundActivities.Count; i++)
            {
                BackgroundActivityItem item = vm.BackgroundActivities[i];
                if (i > 0)
                {
                    sb.Append('\n');
                }
                sb.Append(item.Title);
                if (item.HasProgress && !string.IsNullOrEmpty(item.Progress))
                {
                    sb.Append(" (").Append(item.Progress).Append(')');
                }
                if (item.HasDetail && !string.IsNullOrEmpty(item.Detail))
                {
                    sb.Append(" — ").Append(item.Detail);
                }
            }
            return sb.ToString();
        }
    }

    internal IReadOnlyList<ArcMenuItem> EncodingMenuItems
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel is not { AvailableEncodings.Count: > 0 } vm)
            {
                return [];
            }
            var list = new List<ArcMenuItem>(vm.AvailableEncodings.Count);
            foreach (string enc in vm.AvailableEncodings)
            {
                string captured = enc;
                bool active = string.Equals(enc, vm.Encoding, StringComparison.OrdinalIgnoreCase);
                list.Add(new ArcMenuItem(
                    Key: $"enc-{captured}",
                    Label: captured,
                    Icon: active ? ArcIconName.Check : ArcIconName.None,
                    OnSelect: () => ChangeEncoding(captured)));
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

    private void BindViewModel(StatusBarViewModel? next)
    {
        if (ReferenceEquals(_observed, next))
        {
            return;
        }
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnVmPropertyChanged;
            if (_observed.BackgroundActivities is INotifyCollectionChanged oldBg)
            {
                oldBg.CollectionChanged -= OnCollectionChanged;
            }
        }
        _observed = next;
        BindMonitorCommand(next?.OpenResourceMonitorCommand);
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnVmPropertyChanged;
            if (_observed.BackgroundActivities is INotifyCollectionChanged newBg)
            {
                newBg.CollectionChanged += OnCollectionChanged;
            }
        }
        BumpRevision();
    }

    private void BindMonitorCommand(ICommand? command)
    {
        _monitorCommand?.CanExecuteChanged -= OnMonitorCanExecuteChanged;
        _monitorCommand = command;
        command?.CanExecuteChanged += OnMonitorCanExecuteChanged;
    }

    private void OnMonitorCanExecuteChanged(object? sender, EventArgs e) => BumpRevision();

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StatusBarViewModel.OpenResourceMonitorCommand))
        {
            BindMonitorCommand(_observed?.OpenResourceMonitorCommand);
        }
        BumpRevision();
    }
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => BumpRevision();
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void InvokeMasterPassword()
    {
        if (ViewModel?.MasterPasswordCommand is ICommand cmd && cmd.CanExecute(null))
        {
            cmd.Execute(null);
        }
    }

    private void OpenResourceMonitor()
    {
        if (ViewModel?.OpenResourceMonitorCommand is ICommand cmd && cmd.CanExecute(null))
        {
            cmd.Execute(null);
        }
    }

    private void ChangeEncoding(string encoding)
    {
        if (ViewModel?.ChangeEncodingCommand is ICommand cmd && cmd.CanExecute(encoding))
        {
            cmd.Execute(encoding);
        }
    }

    private static void OpenIssues() => _ = VelaUiHost.TryOpenExternalUrl(IssuesUrl);
}
