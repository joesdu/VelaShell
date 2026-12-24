using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using VelaShell.Controls.Themes;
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

/// <summary>目录同步窗口: 支持单向/双向/镜像/时间戳同步、差异预览及「保持最新」监视。</summary>
public partial class DirectorySyncWindow
{
    internal sealed record SyncPreviewItem(string Key, SyncActionItemViewModel Item, string IconKey, ColorRgba IconColor);
    internal sealed record WatchLogItem(string Key, string Line);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private DirectorySyncViewModel? _viewModel;
    private bool _closed;

    /// <summary>构造无参目录同步窗口。</summary>
    public DirectorySyncWindow()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造目录同步窗口。</summary>
    public DirectorySyncWindow(DirectorySyncViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的目录同步视图模型。</summary>
    public DirectorySyncViewModel? ViewModel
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
            if (_viewModel is not null)
            {
                WindowSession?.Window.SetTitle(WindowTitleText);
            }
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as DirectorySyncViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开目录同步窗口。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        string title = _viewModel is not null
            ? Strings.Format("Sync_TitleFormat", _viewModel.ServerName)
            : Strings.Get("Sync_Title");
        return VelaWindowHost.OpenToolWindow(
            this,
            title,
            width: 1080,
            height: 700,
            minWidth: 880f,
            minHeight: 520f,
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

    private static VelaThemeTokens ThemeTokens => VelaUiHost.ThemeState.Tokens.Value;
    private static ColorRgba AccentColor => ThemeTokens.Accent;

    private string WindowTitleText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel is not null
                ? LocalizedStrings.Instance.Format("Sync_TitleFormat", _viewModel.ServerName)
                : LocalizedStrings.Instance["Sync_Title"];
        }
    }

    private static string LocalDirLabel => LocalizedStrings.Instance["Sync_LocalDirectory"];
    private static string RemoteDirLabel => LocalizedStrings.Instance["Sync_RemoteDirectory"];
    private static string BrowseLabel => LocalizedStrings.Instance["Sync_Browse"];
    private static string DirectionLabel => LocalizedStrings.Instance["Sync_Direction"];
    private static string DirToRemoteLabel => LocalizedStrings.Instance["Sync_DirectionToRemote"];
    private static string DirToLocalLabel => LocalizedStrings.Instance["Sync_DirectionToLocal"];
    private static string DirBothLabel => LocalizedStrings.Instance["Sync_DirectionBoth"];
    private static string ModeLabel => LocalizedStrings.Instance["Sync_Mode"];
    private static string ModeSyncLabel => LocalizedStrings.Instance["Sync_ModeSynchronize"];
    private static string ModeSyncTip => LocalizedStrings.Instance["Sync_ModeSynchronizeTip"];
    private static string ModeMirrorLabel => LocalizedStrings.Instance["Sync_ModeMirror"];
    private static string ModeMirrorTip => LocalizedStrings.Instance["Sync_ModeMirrorTip"];
    private static string ModeTimestampsLabel => LocalizedStrings.Instance["Sync_ModeTimestamps"];
    private static string ModeTimestampsTip => LocalizedStrings.Instance["Sync_ModeTimestampsTip"];
    private static string CriteriaLabel => LocalizedStrings.Instance["Sync_Criteria"];
    private static string CriteriaTimeLabel => LocalizedStrings.Instance["Sync_CriteriaTime"];
    private static string CriteriaSizeLabel => LocalizedStrings.Instance["Sync_CriteriaSize"];
    private static string CriteriaChecksumLabel => LocalizedStrings.Instance["Sync_CriteriaChecksum"];
    private static string CriteriaChecksumTip => LocalizedStrings.Instance["Sync_CriteriaChecksumTip"];
    private static string OptionsLabel => LocalizedStrings.Instance["Sync_Options"];
    private static string DeleteExtraneousLabel => LocalizedStrings.Instance["Sync_DeleteExtraneous"];
    private static string DeleteExtraneousTip => LocalizedStrings.Instance["Sync_DeleteExtraneousTip"];
    private static string ExistingOnlyLabel => LocalizedStrings.Instance["Sync_ExistingOnly"];
    private static string ExistingOnlyTip => LocalizedStrings.Instance["Sync_ExistingOnlyTip"];
    private static string FileMaskLabel => LocalizedStrings.Instance["Sync_FileMask"];
    private static string FileMaskPlaceholder => LocalizedStrings.Instance["Sync_FileMaskPlaceholder"];
    private static string FileMaskTip => LocalizedStrings.Instance["Sync_FileMaskTip"];
    private static string ColActionText => LocalizedStrings.Instance["Sync_ColAction"];
    private static string ColPathText => LocalizedStrings.Instance["Sync_ColPath"];
    private static string ColLocalText => LocalizedStrings.Instance["Sync_ColLocal"];
    private static string ColRemoteText => LocalizedStrings.Instance["Sync_ColRemote"];
    private static string WatchLogHeaderText => LocalizedStrings.Instance["Sync_WatchLogHeader"];
    private static string EmptyHintText => LocalizedStrings.Instance["Sync_EmptyHint"];
    private static string CheckAllLabel => LocalizedStrings.Instance["Sync_CheckAll"];
    private static string CheckNoneLabel => LocalizedStrings.Instance["Sync_CheckNone"];
    private static string KeepUpToDateLabel => LocalizedStrings.Instance["Sync_KeepUpToDate"];
    private static string KeepUpToDateTip => LocalizedStrings.Instance["Sync_KeepUpToDateTip"];
    private static string StopWatchingLabel => LocalizedStrings.Instance["Sync_StopWatching"];
    private static string CancelLabel => LocalizedStrings.Instance["Cancel"];
    private static string CompareLabel => LocalizedStrings.Instance["Sync_Compare"];
    private static string StartSyncLabel => LocalizedStrings.Instance["Sync_Start"];

    private string LocalPathText { get { _ = _vmRevision.Value; return _viewModel?.LocalPath ?? string.Empty; } }
    private string RemotePathText { get { _ = _vmRevision.Value; return _viewModel?.RemotePath ?? string.Empty; } }
    private string FileMaskText { get { _ = _vmRevision.Value; return _viewModel?.FileMask ?? string.Empty; } }
    private bool CanEditOptions { get { _ = _vmRevision.Value; return _viewModel?.CanEditOptions == true; } }
    private bool CanChooseMode { get { _ = _vmRevision.Value; return _viewModel?.CanChooseMode == true; } }
    private bool CanChooseCriteria { get { _ = _vmRevision.Value; return _viewModel?.CanChooseCriteria == true; } }
    private bool CanDeleteExtraneous { get { _ = _vmRevision.Value; return _viewModel?.CanDeleteExtraneous == true; } }
    private bool IsDirectionToRemote { get { _ = _vmRevision.Value; return _viewModel?.IsDirectionToRemote == true; } }
    private bool IsDirectionToLocal { get { _ = _vmRevision.Value; return _viewModel?.IsDirectionToLocal == true; } }
    private bool IsDirectionBoth { get { _ = _vmRevision.Value; return _viewModel?.IsDirectionBoth == true; } }
    private bool IsModeSynchronize { get { _ = _vmRevision.Value; return _viewModel?.IsModeSynchronize == true; } }
    private bool IsModeMirror { get { _ = _vmRevision.Value; return _viewModel?.IsModeMirror == true; } }
    private bool IsModeTimestamps { get { _ = _vmRevision.Value; return _viewModel?.IsModeTimestamps == true; } }
    private bool CompareByTime { get { _ = _vmRevision.Value; return _viewModel?.CompareByTime == true; } }
    private bool CompareBySize { get { _ = _vmRevision.Value; return _viewModel?.CompareBySize == true; } }
    private bool CompareByChecksum { get { _ = _vmRevision.Value; return _viewModel?.CompareByChecksum == true; } }
    private bool DeleteExtraneous { get { _ = _vmRevision.Value; return _viewModel?.DeleteExtraneous == true; } }
    private bool ExistingOnly { get { _ = _vmRevision.Value; return _viewModel?.ExistingOnly == true; } }
    private bool ShowWatchLog { get { _ = _vmRevision.Value; return _viewModel?.ShowWatchLog == true; } }
    private bool ShowEmptyHint { get { _ = _vmRevision.Value; return _viewModel?.ShowEmptyHint ?? true; } }
    private bool IsBusy { get { _ = _vmRevision.Value; return _viewModel?.IsBusy == true; } }
    private bool IsWatching { get { _ = _vmRevision.Value; return _viewModel?.IsWatching == true; } }
    private bool HasItems { get { _ = _vmRevision.Value; return _viewModel?.HasItems == true; } }
    private bool CanCompare { get { _ = _vmRevision.Value; return _viewModel?.CanCompare == true; } }
    private bool CanSynchronize { get { _ = _vmRevision.Value; return _viewModel?.CanSynchronize == true; } }
    private string SummaryText { get { _ = _vmRevision.Value; return _viewModel?.SummaryText ?? string.Empty; } }
    private string NoteText { get { _ = _vmRevision.Value; return _viewModel?.NoteText ?? string.Empty; } }
    private string ErrorText { get { _ = _vmRevision.Value; return _viewModel?.ErrorText ?? string.Empty; } }
    private string StatusText { get { _ = _vmRevision.Value; return _viewModel?.StatusText ?? string.Empty; } }
    private bool HasMessages => !string.IsNullOrEmpty(SummaryText) || !string.IsNullOrEmpty(NoteText) || !string.IsNullOrEmpty(ErrorText);

    private IReadOnlyList<SyncPreviewItem> PreviewItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Items: { Count: > 0 } items })
            {
                return [];
            }
            VelaThemeTokens t = ThemeTokens;
            var list = new SyncPreviewItem[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                SyncActionItemViewModel item = items[i];
                string iconKey = item.IsDelete ? "Icon.trash-2"
                    : item.IsTimestamp ? "Icon.timer"
                    : item.IsToLocal ? "Icon.download"
                    : "Icon.upload";
                ColorRgba iconColor = item.IsDelete ? t.Error
                    : item.IsTimestamp ? t.Info
                    : t.Accent;
                list[i] = new SyncPreviewItem($"{item.Path}:{i}", item, iconKey, iconColor);
            }
            return list;
        }
    }

    private IReadOnlyList<WatchLogItem> WatchLogItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { WatchLog: { Count: > 0 } log })
            {
                return [];
            }
            var list = new WatchLogItem[log.Count];
            for (int i = 0; i < log.Count; i++)
            {
                list[i] = new WatchLogItem($"w:{i}", log[i]);
            }
            return list;
        }
    }

    private void HandleLocalPathChanged(string v) { if (_viewModel is not null) _viewModel.LocalPath = v ?? string.Empty; }
    private void HandleRemotePathChanged(string v) { if (_viewModel is not null) _viewModel.RemotePath = v ?? string.Empty; }
    private void HandleFileMaskChanged(string v) { if (_viewModel is not null) _viewModel.FileMask = v ?? string.Empty; }
    private void HandleCompareByTimeChanged(bool v) { if (_viewModel is not null) _viewModel.CompareByTime = v; }
    private void HandleCompareBySizeChanged(bool v) { if (_viewModel is not null) _viewModel.CompareBySize = v; }
    private void HandleCompareByChecksumChanged(bool v) { if (_viewModel is not null) _viewModel.CompareByChecksum = v; }
    private void HandleDeleteExtraneousChanged(bool v) { if (_viewModel is not null) _viewModel.DeleteExtraneous = v; }
    private void HandleExistingOnlyChanged(bool v) { if (_viewModel is not null) _viewModel.ExistingOnly = v; }
    private void HandleRowCheckedChanged(SyncActionItemViewModel item, bool v)
    {
        item.IsChecked = v;
        BumpRevision();
    }

    private void HandleBrowseLocal() => ExecuteCommand(_viewModel?.BrowseLocalCommand);
    private void HandleSetDirection(string dir) { if (CanEditOptions) ExecuteCommand(_viewModel?.SetDirectionCommand, dir); }
    private void HandleSetMode(string mode)
    {
        if (!CanEditOptions)
        {
            return;
        }
        if (!string.Equals(mode, "Synchronize", StringComparison.Ordinal) && !CanChooseMode)
        {
            return;
        }
        ExecuteCommand(_viewModel?.SetModeCommand, mode);
    }

    private void HandleCheckAll() => ExecuteCommand(_viewModel?.CheckAllCommand);
    private void HandleUncheckAll() => ExecuteCommand(_viewModel?.UncheckAllCommand);
    private void HandleToggleWatch() => ExecuteCommand(_viewModel?.ToggleWatchCommand);
    private void HandleCancel() => ExecuteCommand(_viewModel?.CancelCommand);
    private void HandleCompare() => ExecuteCommand(_viewModel?.CompareCommand);
    private void HandleSynchronize()
    {
        if (CanSynchronize)
        {
            ExecuteCommand(_viewModel?.SynchronizeCommand);
        }
    }

    private async Task<string?> PickLocalFolderAsync()
    {
        IReadOnlyList<string> folders = await VelaUiHost.FileDialogs.ShowOpenFolderDialogAsync(new OpenFolderDialogOptions
        {
            Title = Strings.Get("Sync_LocalDirectory"),
            InitialDirectory = StorageDefaults.ExistingDirectory(_viewModel?.LocalPath) ?? StorageDefaults.HomeDirectory(),
            AllowMultiple = false,
            OwnerWindowHandle = WindowSession?.Window.NativeWindowHandle ?? 0
        });
        return folders.Count > 0 ? folders[0] : null;
    }

    private Task<bool> ConfirmAsync(string message) =>
        MessageDialog.ConfirmAsync(
            Strings.Get("Sync_Title"),
            message,
            kind: MessageDialogKind.Warning,
            danger: true,
            owner: WindowSession);

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None && _viewModel is not { IsBusy: true })
        {
            evt.StopPropagation();
            RequestClose();
        }
    }

    private void OnViewModelDisposed(object? sender, EventArgs e)
    {
        if (!_closed)
        {
            VelaUiDispatcher.Post(RequestClose);
        }
    }

    private void HandleClosed()
    {
        _closed = true;
        DirectorySyncViewModel? vm = _viewModel;
        DetachViewModel();
        vm?.Dispose();
    }

    private void AttachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PickLocalFolder = PickLocalFolderAsync;
        _viewModel.ConfirmAsync = ConfirmAsync;
        _viewModel.Disposed += OnViewModelDisposed;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ((INotifyCollectionChanged)_viewModel.Items).CollectionChanged += OnCollectionChanged;
        _viewModel.WatchLog.CollectionChanged += OnCollectionChanged;
    }

    private void DetachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.Disposed -= OnViewModelDisposed;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ((INotifyCollectionChanged)_viewModel.Items).CollectionChanged -= OnCollectionChanged;
        _viewModel.WatchLog.CollectionChanged -= OnCollectionChanged;
        _viewModel.PickLocalFolder = null;
        _viewModel.ConfirmAsync = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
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
