using System.ComponentModel;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Style;
using SyncInputChannel = VelaShell.Services.SyncInputChannel;

namespace VelaShell.Views;

/// <summary>同步输入频道的独立管理窗口。窗口只负责交互，成员索引和批量操作由视图模型处理。</summary>
public partial class ChannelManagerWindow
{
    internal sealed record MatrixRowItem(string Key, ChannelManagerRow Row, float IndentPx);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly ArcScopedState<bool> _showSearch = new(false);
    private readonly List<ChannelManagerRow> _subscribedRows = [];
    private ChannelManagerViewModel? _viewModel;
    private NodeId _moveToHost = NodeId.None;
    private ArcSelect<int>? _moveToSelect;

    /// <summary>构造无参频道管理窗口。</summary>
    public ChannelManagerWindow()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造频道管理窗口。</summary>
    public ChannelManagerWindow(ChannelManagerViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的频道管理视图模型。</summary>
    public ChannelManagerViewModel? ViewModel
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
            SyncMoveSelect();
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as ChannelManagerViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开频道管理窗口。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        return VelaWindowHost.OpenToolWindow(
            this,
            Strings.Get("ChannelManager_Title"),
            width: 740,
            height: 700,
            minWidth: 470f,
            minHeight: 300f,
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

    private static string TitleText => LocalizedStrings.Instance["ChannelManager_Title"];
    private static string HeadingText => LocalizedStrings.Instance["ChannelManager_Heading"];
    private static string MatrixHintText => LocalizedStrings.Instance["ChannelManager_MatrixHint"];
    private static string SearchPlaceholder => LocalizedStrings.Instance["ChannelManager_Search"];
    private static string ColSelectionText => LocalizedStrings.Instance["ChannelManager_ColumnSelection"];
    private static string ColTerminalText => LocalizedStrings.Instance["ChannelManager_ColumnTerminal"];
    private static string ColStatusText => LocalizedStrings.Instance["ChannelManager_ColumnStatus"];
    private static string EmptyText => LocalizedStrings.Instance["ChannelManager_Empty"];
    private static string PauseLabel => LocalizedStrings.Instance["ChannelManager_PauseSelected"];
    private static string ResumeLabel => LocalizedStrings.Instance["ChannelManager_ResumeSelected"];
    private static string LeaveLabel => LocalizedStrings.Instance["ChannelManager_LeaveSelected"];

    private static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    private static ColorRgba MutedColor => VelaUiHost.ThemeState.Tokens.Value.TextMuted;
    private static ColorRgba PrimaryTextColor => VelaUiHost.ThemeState.Tokens.Value.TextPrimary;
    private static ColorRgba ColorA => SyncInputChannels.ColorA;
    private static ColorRgba ColorB => SyncInputChannels.ColorB;
    private static ColorRgba ColorC => SyncInputChannels.ColorC;
    private static ColorRgba ColorD => SyncInputChannels.ColorD;
    private static ColorRgba ColorE => SyncInputChannels.ColorE;
    private static ColorRgba ColorF => SyncInputChannels.ColorF;

    private bool ShowSearch => _showSearch.Value;
    private string SearchText { get { _ = _vmRevision.Value; return _viewModel?.SearchText ?? string.Empty; } }
    private bool IsAllFilter { get { _ = _vmRevision.Value; return _viewModel?.IsAllFilter ?? true; } }
    private bool IsNotJoinedFilter { get { _ = _vmRevision.Value; return _viewModel?.IsNotJoinedFilter == true; } }
    private bool IsAFilter { get { _ = _vmRevision.Value; return _viewModel?.IsAFilter == true; } }
    private bool IsBFilter { get { _ = _vmRevision.Value; return _viewModel?.IsBFilter == true; } }
    private bool IsCFilter { get { _ = _vmRevision.Value; return _viewModel?.IsCFilter == true; } }
    private bool IsDFilter { get { _ = _vmRevision.Value; return _viewModel?.IsDFilter == true; } }
    private bool IsEFilter { get { _ = _vmRevision.Value; return _viewModel?.IsEFilter == true; } }
    private bool IsFFilter { get { _ = _vmRevision.Value; return _viewModel?.IsFFilter == true; } }
    private string FilterAllText { get { _ = _vmRevision.Value; return _viewModel?.FilterAllText ?? LocalizedStrings.Instance["ChannelManager_All"]; } }
    private string FilterNotJoinedText { get { _ = _vmRevision.Value; return _viewModel?.FilterNotJoinedText ?? LocalizedStrings.Instance["ChannelManager_NotJoinedFilter"]; } }
    private string FilterAText { get { _ = _vmRevision.Value; return _viewModel?.FilterAText ?? "A"; } }
    private string FilterBText { get { _ = _vmRevision.Value; return _viewModel?.FilterBText ?? "B"; } }
    private string FilterCText { get { _ = _vmRevision.Value; return _viewModel?.FilterCText ?? "C"; } }
    private string FilterDText { get { _ = _vmRevision.Value; return _viewModel?.FilterDText ?? "D"; } }
    private string FilterEText { get { _ = _vmRevision.Value; return _viewModel?.FilterEText ?? "E"; } }
    private string FilterFText { get { _ = _vmRevision.Value; return _viewModel?.FilterFText ?? "F"; } }
    private bool IsEmpty { get { _ = _vmRevision.Value; return _viewModel?.IsEmpty ?? true; } }
    private string SelectedText { get { _ = _vmRevision.Value; return _viewModel?.SelectedText ?? string.Empty; } }
    private bool CanMove { get { _ = _vmRevision.Value; return _viewModel?.CanMove == true; } }
    private bool CanPause { get { _ = _vmRevision.Value; return _viewModel?.CanPause == true; } }
    private bool CanResume { get { _ = _vmRevision.Value; return _viewModel?.CanResume == true; } }
    private bool CanLeave { get { _ = _vmRevision.Value; return _viewModel?.CanLeave == true; } }

    private IReadOnlyList<MatrixRowItem> RowItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Rows: { Count: > 0 } rows })
            {
                return [];
            }
            var items = new MatrixRowItem[rows.Count];
            for (int i = 0; i < rows.Count; i++)
            {
                ChannelManagerRow row = rows[i];
                items[i] = new MatrixRowItem($"{row.RadioGroup}:{i}", row, ResolveIndentLeft(row.Indent));
            }
            return items;
        }
    }

    private static float ResolveIndentLeft(object? indent) => indent switch
    {
        EdgeInsets insets => insets.Left,
        float f => f,
        double d => (float)d,
        int i => i,
        _ => 0f
    };

    private void ToggleSearch()
    {
        bool next = !_showSearch.Peek();
        _showSearch.Value = next;
        if (!next && _viewModel is not null)
        {
            _viewModel.SearchText = string.Empty;
        }
    }

    private void SetFilter(int index)
    {
        if (_viewModel is not null)
        {
            _viewModel.FilterIndex = index;
        }
    }

    private void HandleSearchChanged(string value)
    {
        if (_viewModel is not null)
        {
            _viewModel.SearchText = value ?? string.Empty;
        }
    }

    private void HandleToggleSelection(ChannelManagerRow row) => _viewModel?.ToggleSelection(row);
    private void HandleToggleExpand(ChannelManagerRow row) => _viewModel?.ToggleExpanded(row);
    private void HandleMoveChannel(SyncInputChannel channel, ChannelManagerRow row)
    {
        if (row.CanMove)
        {
            _viewModel?.Move(channel, row);
        }
    }

    private void HandlePause()
    {
        if (CanPause)
        {
            _viewModel?.SetPaused(true);
        }
    }

    private void HandleResume()
    {
        if (CanResume)
        {
            _viewModel?.SetPaused(false);
        }
    }

    private void HandleLeave()
    {
        if (CanLeave)
        {
            _viewModel?.Leave();
        }
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.F && (evt.Modifiers & KeyModifiers.Control) != 0)
        {
            evt.StopPropagation();
            _showSearch.Value = true;
            return;
        }
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            if (_showSearch.Peek())
            {
                if (_viewModel is not null)
                {
                    _viewModel.SearchText = string.Empty;
                }
                _showSearch.Value = false;
            }
            else
            {
                RequestClose();
            }
        }
    }

    private void HandleClosed()
    {
        ChannelManagerViewModel? vm = _viewModel;
        DetachViewModel();
        vm?.Dispose();
    }

    private void AttachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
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
    }

    private void ResubscribeRows()
    {
        ClearRowSubscriptions();
        if (_viewModel is null)
        {
            return;
        }
        foreach (ChannelManagerRow row in _viewModel.Rows)
        {
            row.PropertyChanged += OnRowPropertyChanged;
            _subscribedRows.Add(row);
        }
    }

    private void ClearRowSubscriptions()
    {
        foreach (ChannelManagerRow row in _subscribedRows)
        {
            row.PropertyChanged -= OnRowPropertyChanged;
        }
        _subscribedRows.Clear();
    }

    private void SyncMoveSelect()
    {
        if (_moveToSelect is null)
        {
            return;
        }
        _moveToSelect.Disabled = !CanMove;
        _moveToSelect.Value = 0;
    }

    private static IReadOnlyList<ArcSelectOption<int>> BuildMoveOptions() =>
    [
        new(0, LocalizedStrings.Instance["ChannelManager_MoveTo"]),
        new(1, LocalizedStrings.Instance["ChannelManager_ChannelA"]),
        new(2, LocalizedStrings.Instance["ChannelManager_ChannelB"]),
        new(3, LocalizedStrings.Instance["ChannelManager_ChannelC"]),
        new(4, LocalizedStrings.Instance["ChannelManager_ChannelD"]),
        new(5, LocalizedStrings.Instance["ChannelManager_ChannelE"]),
        new(6, LocalizedStrings.Instance["ChannelManager_ChannelF"]),
    ];

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(() =>
        {
            if (e.PropertyName is nameof(ChannelManagerViewModel.Rows) or null)
            {
                ResubscribeRows();
            }
            SyncMoveSelect();
            BumpRevision();
        });

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void BumpRevision() => _vmRevision.Value = _vmRevision.Peek() + 1;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        _showSearch.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (!_moveToHost.IsNone)
        {
            _moveToSelect = new ArcSelect<int>
            {
                Size = ArcControlSize.Small,
                Options = BuildMoveOptions(),
                Value = 0,
                Disabled = !CanMove,
                OnChange = idx =>
                {
                    if (idx > 0 && idx <= 6 && _viewModel is { } vm)
                    {
                        vm.Move((SyncInputChannel)(idx - 1));
                    }
                    if (_moveToSelect is not null)
                    {
                        _moveToSelect.Value = 0;
                    }
                }
            };
            MountChild(_moveToSelect, ctx.Arena, _moveToHost);
        }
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
