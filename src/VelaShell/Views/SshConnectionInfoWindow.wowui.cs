using System.ComponentModel;
using System.Globalization;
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
/// SSH 连接信息窗口(会话标签右键 → 连接信息), 非模态、每个标签至多一扇;
/// 数据与排版全在 <see cref="SshConnectionInfoViewModel" />。
/// </summary>
public partial class SshConnectionInfoWindow
{
    internal sealed record FieldItem(string Key, string Label, string Value);
    internal sealed record SectionItem(string Key, string Title, IReadOnlyList<FieldItem> Fields);
    internal sealed record ChannelItem(string Key, string Id, string Type, string Phase, string Age, string Sent, string Received);
    internal sealed record HopItem(string Key, string IndexText, string Target, string Summary, bool IsDown);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private SshConnectionInfoViewModel? _viewModel;
    private ArcTooltip? _copyTooltip;
    private ArcTooltip? _refreshTooltip;

    internal ArcTooltip? CopyTooltipForTest => _copyTooltip;
    internal ArcTooltip? RefreshTooltipForTest => _refreshTooltip;

    /// <summary>构造无参 SSH 连接信息窗口。</summary>
    public SshConnectionInfoWindow()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造 SSH 连接信息窗口。</summary>
    public SshConnectionInfoWindow(SshConnectionInfoViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的连接信息视图模型。</summary>
    public SshConnectionInfoViewModel? ViewModel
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
                _viewModel.CopyToClipboard = null;
            }
            _viewModel = value;
            if (_viewModel is not null)
            {
                _viewModel.CopyToClipboard = CopyAsync;
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            }
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as SshConnectionInfoViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开当前连接信息窗口。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        return VelaWindowHost.OpenToolWindow(
            this,
            Strings.Get("SshInfo_Title"),
            width: 760,
            height: 680,
            minWidth: 560f,
            minHeight: 420f,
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

    private static string TitleText => LocalizedStrings.Instance["SshInfo_Title"];
    private static string MaximizeTipText => LocalizedStrings.Instance["Recorder_MaximizeTip"];
    private static string ResizeTipText => LocalizedStrings.Instance["Recorder_ResizeTip"];
    private static string CopyTipText => LocalizedStrings.Instance["SshInfo_Copy"];
    private static string RefreshTipText => LocalizedStrings.Instance["SshInfo_Refresh"];
    private static string UnavailableText => LocalizedStrings.Instance["SshInfo_Unavailable"];
    private static string ColTypeText => LocalizedStrings.Instance["SshInfo_ColType"];
    private static string ColStateText => LocalizedStrings.Instance["SshInfo_ColState"];
    private static string ColAgeText => LocalizedStrings.Instance["SshInfo_ColAge"];
    private static string ColSentText => LocalizedStrings.Instance["SshInfo_Sent"];
    private static string ColReceivedText => LocalizedStrings.Instance["SshInfo_Received"];
    private static string NoChannelsText => LocalizedStrings.Instance["SshInfo_NoChannels"];
    private static string RouteTitleText => LocalizedStrings.Instance["SshInfo_SecRoute"];
    private static string HopDownText => LocalizedStrings.Instance["SshInfo_HopDown"];

    private static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    private static ColorRgba MutedColor => VelaUiHost.ThemeState.Tokens.Value.TextMuted;

    private string SessionNameText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.SessionName ?? string.Empty;
        }
    }

    private string SubtitleText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.Subtitle ?? string.Empty;
        }
    }

    private string ChannelsTitleText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.ChannelsTitle ?? string.Empty;
        }
    }

    private bool HasDetails
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.HasDetails == true;
        }
    }

    private bool IsUnavailable
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.IsUnavailable ?? true;
        }
    }

    private bool HasNoChannels
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.HasNoChannels ?? true;
        }
    }

    private bool HasRoute
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.HasRoute == true;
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

    private IReadOnlyList<SectionItem> SectionItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Sections: { Count: > 0 } sections })
            {
                return [];
            }
            var result = new SectionItem[sections.Count];
            for (int i = 0; i < sections.Count; i++)
            {
                ConnectionInfoSection sec = sections[i];
                var fields = new FieldItem[sec.Fields.Count];
                for (int j = 0; j < sec.Fields.Count; j++)
                {
                    ConnectionInfoField f = sec.Fields[j];
                    fields[j] = new FieldItem($"{i}:{j}:{f.Label}", f.Label, f.Value);
                }
                result[i] = new SectionItem($"{i}:{sec.Title}", sec.Title, fields);
            }
            return result;
        }
    }

    private IReadOnlyList<ChannelItem> ChannelItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Channels: { Count: > 0 } channels })
            {
                return [];
            }
            var result = new ChannelItem[channels.Count];
            for (int i = 0; i < channels.Count; i++)
            {
                ConnectionInfoChannelRow ch = channels[i];
                result[i] = new ChannelItem($"{i}:{ch.Id}", ch.Id, ch.Type, ch.Phase, ch.Age, ch.Sent, ch.Received);
            }
            return result;
        }
    }

    private IReadOnlyList<HopItem> RouteItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Route: { Count: > 0 } route })
            {
                return [];
            }
            var result = new HopItem[route.Count];
            for (int i = 0; i < route.Count; i++)
            {
                ConnectionInfoHopRow hop = route[i];
                result[i] = new HopItem(
                    $"{i}:{hop.Index}",
                    hop.Index.ToString(CultureInfo.InvariantCulture),
                    hop.Target,
                    hop.Summary,
                    hop.IsDown);
            }
            return result;
        }
    }

    private static Task<bool> CopyAsync(string text) =>
        VelaUiHost.Clipboard.SetTextAsync(text).AsTask();

    private void HandleCopy()
    {
        if (HasDetails)
        {
            ExecuteCommand(_viewModel?.CopyCommand);
        }
    }

    private void HandleRefresh() => ExecuteCommand(_viewModel?.RefreshCommand);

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
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.CopyToClipboard = null;
        }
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
