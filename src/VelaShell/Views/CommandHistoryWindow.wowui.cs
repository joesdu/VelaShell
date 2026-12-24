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
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>
/// 命令历史窗口: 搜索、筛选全局命令历史, 复制一条或插入到当前终端(不回车), 清空全部(先确认)。
/// </summary>
public partial class CommandHistoryWindow
{
    internal sealed record HistoryRowItem(string Key, CommandHistoryRowViewModel Row, bool IsSelected);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private CommandHistoryViewModel? _viewModel;
    private NodeId _scopeHost = NodeId.None;
    private ArcSelect<int>? _scopeSelect;

    /// <summary>构造无参命令历史窗口。</summary>
    public CommandHistoryWindow()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造命令历史窗口。</summary>
    public CommandHistoryWindow(CommandHistoryViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的命令历史视图模型。</summary>
    public CommandHistoryViewModel? ViewModel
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
            SyncScopeSelect();
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as CommandHistoryViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开命令历史窗口。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        return VelaWindowHost.OpenToolWindow(
            this,
            Strings.Get("Cmd_CommandHistory"),
            width: 980,
            height: 600,
            minWidth: 720f,
            minHeight: 360f,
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

    private static string TitleText => LocalizedStrings.Instance["Cmd_CommandHistory"];
    private static string SearchPlaceholder => LocalizedStrings.Instance["CommandHistory_SearchPlaceholder"];
    private static string ScopeAllLabel => LocalizedStrings.Instance["CommandHistory_ScopeAll"];
    private static string ScopeCurrentLabel => LocalizedStrings.Instance["CommandHistory_ScopeCurrent"];
    private static string OnlyFailedLabel => LocalizedStrings.Instance["CommandHistory_OnlyFailed"];
    private static string ColTimeText => LocalizedStrings.Instance["CommandHistory_ColumnTime"];
    private static string ColHostText => LocalizedStrings.Instance["CommandHistory_ColumnHost"];
    private static string ColDirText => LocalizedStrings.Instance["CommandHistory_ColumnDirectory"];
    private static string ColCommandText => LocalizedStrings.Instance["CommandHistory_ColumnCommand"];
    private static string ColExitText => LocalizedStrings.Instance["CommandHistory_ColumnExit"];
    private static string ColDurationText => LocalizedStrings.Instance["CommandHistory_ColumnDuration"];
    private static string ClearAllLabel => LocalizedStrings.Instance["CommandHistory_ClearAll"];
    private static string CopyLabel => LocalizedStrings.Instance["CommandHistory_Copy"];
    private static string InsertLabel => LocalizedStrings.Instance["CommandHistory_Insert"];

    private static ColorRgba DangerColor => VelaUiHost.ThemeState.Tokens.Value.Error;
    private static ColorRgba SecondaryTextColor => VelaUiHost.ThemeState.Tokens.Value.TextSecondary;
    private static ColorRgba AccentForegroundColor => VelaUiHost.ThemeState.Tokens.Value.AccentForeground;

    private string SearchText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.SearchText ?? string.Empty;
        }
    }

    private int ScopeIndex
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.ScopeIndex ?? 0;
        }
    }

    private bool OnlyFailed
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.OnlyFailed == true;
        }
    }

    private bool IsEmpty
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.IsEmpty ?? true;
        }
    }

    private string EmptyText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.EmptyText ?? LocalizedStrings.Instance["CommandHistory_Empty"];
        }
    }

    private string StatusText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.StatusText ?? string.Empty;
        }
    }

    private bool HasSelection
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.HasSelection == true;
        }
    }

    private bool HasAnyHistory
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.HasAnyHistory == true;
        }
    }

    private IReadOnlyList<HistoryRowItem> RowItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Rows: { Count: > 0 } rows })
            {
                return [];
            }
            CommandHistoryRowViewModel? selected = _viewModel.SelectedRow;
            var result = new HistoryRowItem[rows.Count];
            for (int i = 0; i < rows.Count; i++)
            {
                CommandHistoryRowViewModel row = rows[i];
                result[i] = new HistoryRowItem($"{row.Entry.SubmittedAt.UtcTicks}:{i}", row, ReferenceEquals(row, selected));
            }
            return result;
        }
    }

    private void HandleSearchChanged(string value)
    {
        if (_viewModel is not null)
        {
            _viewModel.SearchText = value ?? string.Empty;
        }
    }

    private void HandleSearchSubmit(string _)
    {
        if (_viewModel is not { Rows.Count: > 0 } vm)
        {
            return;
        }
        vm.SelectedRow ??= vm.Rows[0];
        vm.InsertSelected();
    }

    private void HandleScopeSelected(int index)
    {
        if (_viewModel is not null)
        {
            _viewModel.ScopeIndex = index;
        }
    }

    private void HandleOnlyFailedChanged(bool value)
    {
        if (_viewModel is not null)
        {
            _viewModel.OnlyFailed = value;
        }
    }

    private void SelectRow(CommandHistoryRowViewModel row)
    {
        if (_viewModel is not null)
        {
            _viewModel.SelectedRow = row;
            BumpRevision();
        }
    }

    private void InsertRow(CommandHistoryRowViewModel row)
    {
        if (_viewModel is not null)
        {
            _viewModel.SelectedRow = row;
            _viewModel.InsertSelected();
        }
    }

    private void HandleInsert()
    {
        if (HasSelection)
        {
            _viewModel?.InsertSelected();
        }
    }

    private void HandleCopy()
    {
        if (HasSelection)
        {
            FireAndForget.Run(CopySelectedAsync);
        }
    }

    private async Task CopySelectedAsync()
    {
        if (_viewModel is not { SelectedRow: { } row } viewModel)
        {
            return;
        }
        await VelaUiHost.Clipboard.SetTextAsync(row.Command);
        viewModel.NoteCopied();
    }

    private void HandleClearAll()
    {
        if (!HasAnyHistory)
        {
            return;
        }
        FireAndForget.Run(async () =>
        {
            if (_viewModel is not { } viewModel)
            {
                return;
            }
            bool confirmed = await MessageDialog.ConfirmAsync(
                Strings.Get("CommandHistory_ClearTitle"),
                Strings.Get("CommandHistory_ClearMessage"),
                confirmText: Strings.Get("CommandHistory_ClearAll"),
                cancelText: Strings.Get("Cancel"),
                kind: MessageDialogKind.Warning,
                danger: true,
                owner: WindowSession);
            if (confirmed)
            {
                await viewModel.ClearAllAsync();
            }
        });
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            RequestClose();
            return;
        }
        if (evt.KeyCode == (ushort)VirtualKey.Enter && evt.Modifiers == KeyModifiers.None && _viewModel is { Rows.Count: > 0 } enterVm)
        {
            evt.StopPropagation();
            enterVm.SelectedRow ??= enterVm.Rows[0];
            enterVm.InsertSelected();
            return;
        }
        if (evt.KeyCode == (ushort)VirtualKey.Down && evt.Modifiers == KeyModifiers.None && _viewModel is { Rows.Count: > 0 } downVm)
        {
            evt.StopPropagation();
            MoveSelection(downVm, 1);
            return;
        }
        if (evt.KeyCode == (ushort)VirtualKey.Up && evt.Modifiers == KeyModifiers.None && _viewModel is { Rows.Count: > 0 } upVm)
        {
            evt.StopPropagation();
            MoveSelection(upVm, -1);
        }
    }

    private void MoveSelection(CommandHistoryViewModel vm, int delta)
    {
        int currentIndex = -1;
        if (vm.SelectedRow is { } current)
        {
            for (int i = 0; i < vm.Rows.Count; i++)
            {
                if (ReferenceEquals(vm.Rows[i], current))
                {
                    currentIndex = i;
                    break;
                }
            }
        }
        int nextIndex = currentIndex < 0
            ? (delta > 0 ? 0 : vm.Rows.Count - 1)
            : Math.Clamp(currentIndex + delta, 0, vm.Rows.Count - 1);
        vm.SelectedRow = vm.Rows[nextIndex];
        BumpRevision();
    }

    private void SyncScopeSelect()
    {
        if (_scopeSelect is not null)
        {
            _scopeSelect.Value = _viewModel?.ScopeIndex ?? 0;
        }
    }

    private static IReadOnlyList<ArcSelectOption<int>> BuildScopeOptions() =>
    [
        new(0, ScopeAllLabel),
        new(1, ScopeCurrentLabel),
    ];

    private void HandleClosed()
    {
        if (_viewModel is { } vm)
        {
            vm.PropertyChanged -= OnViewModelPropertyChanged;
            vm.Dispose();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(() =>
        {
            SyncScopeSelect();
            BumpRevision();
        });

    private void BumpRevision() => _vmRevision.Value = _vmRevision.Peek() + 1;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (!_scopeHost.IsNone)
        {
            _scopeSelect = new ArcSelect<int>
            {
                Size = ArcControlSize.Small,
                Options = BuildScopeOptions(),
                Value = ScopeIndex,
                OnChange = HandleScopeSelected
            };
            MountChild(_scopeSelect, ctx.Arena, _scopeHost);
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
