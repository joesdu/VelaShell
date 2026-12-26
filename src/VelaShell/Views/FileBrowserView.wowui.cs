using ReactiveUI.Primitives;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VelaShell.Controls.Themes;
using VelaShell.Core.Archives;
using VelaShell.Core.Data;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Core.Sftp;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Emulation;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>进程内跨栏远端拖拽载荷。</summary>
internal sealed record RemoteDragPayload(FileBrowserViewModel Source, IReadOnlyList<RemoteFileInfoViewModel> Entries);

/// <summary>远程文件浏览器视图：文件列表、可拖拽列、拖放上传，以及操作系统选择器/对话框集成。</summary>
public partial class FileBrowserView
{
    private static readonly ILogger UploadLog = AppLog.For("UploadPicker");
    private static readonly List<RemoteSearchWindow> OpenSearchWindows = [];

    private static readonly string[] ResizableColumns =
    [
        "name",
        "size",
        "permissions",
        "owner",
        "group",
        "type",
    ];

    private const double SplitterWidth = 6d;
    private const double HorizontalPadding = 34d;
    private const double RowHeightPx = 28d;
    private const double DoubleClickMaxMs = 400d;

    private readonly ArcScopedState<int> _rev = new(0);
    private readonly ArcScopedState<bool> _headerMenuOpen = new(false);
    private readonly ArcScopedState<float> _headerMenuX = new(0f);
    private readonly ArcScopedState<float> _headerMenuY = new(0f);
    private readonly ArcScopedState<IReadOnlyList<ArcMenuItem>> _headerMenuItems = new(Array.Empty<ArcMenuItem>());
    private readonly ArcScopedState<bool> _listMenuOpen = new(false);
    private readonly ArcScopedState<float> _listMenuX = new(0f);
    private readonly ArcScopedState<float> _listMenuY = new(0f);
    private readonly ArcScopedState<IReadOnlyList<ArcMenuItem>> _listMenuItems = new(Array.Empty<ArcMenuItem>());

    private FileBrowserViewModel? _observedVm;
    private IReadOnlyList<RemoteFileInfoViewModel>? _cachedFiles;
    private IReadOnlyList<BreadcrumbSegment>? _cachedBreadcrumbs;
    private NodeId _rootNode = NodeId.None;
    private NodeId _listNode = NodeId.None;
    private NodeId _marqueeNode = NodeId.None;
    private NodeId _pathEditWrapNode = NodeId.None;
    private NodeId _filterWrapNode = NodeId.None;

    private double _scrollOffsetY;
    private int _selectionAnchorIndex = -1;
    private MarqueeSelection? _marquee;
    private TypeAheadSelection? _typeAhead;

    // 列宽拖拽与双击自适应状态
    private string? _activeSplitter;
    private int _splitterPointerId;
    private float _splitterDragStartX;
    private readonly Dictionary<string, double> _startWidths = [];
    private string? _lastSplitterTag;
    private long _lastSplitterClickTs;

    /// <summary>初始化远程文件浏览器视图。</summary>
    public FileBrowserView() { }

    /// <summary>使用指定的视图模型初始化远程文件浏览器视图。</summary>
    public FileBrowserView(FileBrowserViewModel viewModel) => ViewModel = viewModel;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public FileBrowserViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal bool IsVisible { get { _ = _rev.Value; return ViewModel?.IsVisible != false; } }
    internal string? ServerDisplayName { get { _ = _rev.Value; return ViewModel?.ServerDisplayName; } }
    internal ColorRgba ServerAccentColor { get { _ = _rev.Value; return ViewModel?.AccentBrush ?? VelaUiHost.ThemeState.Tokens.Value.Accent; } }
    internal bool IsPathEditing { get { _ = _rev.Value; return ViewModel?.IsPathEditing == true; } }
    internal string PathEditText { get { _ = _rev.Value; return ViewModel?.PathEditText ?? string.Empty; } }
    internal bool IsDirectoryLoading { get { _ = _rev.Value; return ViewModel?.IsDirectoryLoading == true; } }
    internal string? FreeSpaceText { get { _ = _rev.Value; return ViewModel?.FreeSpaceText; } }
    internal bool FollowTerminal { get { _ = _rev.Value; return ViewModel?.FollowTerminal == true; } }
    internal bool IsFilterOpen { get { _ = _rev.Value; return ViewModel?.IsFilterOpen == true; } }
    internal string FilterText { get { _ = _rev.Value; return ViewModel?.FilterText ?? string.Empty; } }
    internal bool CanSearchRemote { get { _ = _rev.Value; return ViewModel?.CanSearchRemote == true; } }
    internal bool ShowHiddenFiles { get { _ = _rev.Value; return ViewModel?.ShowHiddenFiles == true; } }
    internal bool CanGoBack { get { _ = _rev.Value; return ViewModel?.CanGoBack == true; } }
    internal bool CanGoForward { get { _ = _rev.Value; return ViewModel?.CanGoForward == true; } }
    internal bool IsDragEnabled { get { _ = _rev.Value; return ViewModel?.IsDragEnabled == true; } }
    internal string? ErrorMessage { get { _ = _rev.Value; return ViewModel?.ErrorMessage; } }
    internal bool IsLoading { get { _ = _rev.Value; return ViewModel?.IsLoading == true; } }
    internal string BusyText { get { _ = _rev.Value; return ViewModel?.BusyText ?? string.Empty; } }
    internal bool IsDeleteProgressVisible { get { _ = _rev.Value; return ViewModel?.IsDeleteProgressVisible == true; } }
    internal bool IsDeleteProgressIndeterminate { get { _ = _rev.Value; return ViewModel?.IsDeleteProgressIndeterminate == true; } }
    internal double DeleteProgressPercent { get { _ = _rev.Value; return ViewModel?.DeleteProgressPercent ?? 0d; } }

    internal bool ShowSizeColumn { get { _ = _rev.Value; return ViewModel?.ShowSizeColumn != false; } }
    internal bool ShowPermissionsColumn { get { _ = _rev.Value; return ViewModel?.ShowPermissionsColumn != false; } }
    internal bool ShowOwnerColumn { get { _ = _rev.Value; return ViewModel?.ShowOwnerColumn == true; } }
    internal bool ShowGroupColumn { get { _ = _rev.Value; return ViewModel?.ShowGroupColumn == true; } }
    internal bool ShowTypeColumn { get { _ = _rev.Value; return ViewModel?.ShowTypeColumn == true; } }
    internal bool ShowModifiedColumn { get { _ = _rev.Value; return ViewModel?.ShowModifiedColumn != false; } }

    internal float NameColWidthPx { get { _ = _rev.Value; return (float)Math.Max(180d, ViewModel?.NameColumnWidth ?? 240d); } }
    internal float SizeColWidthPx { get { _ = _rev.Value; return (float)Math.Max(60d, ViewModel?.SizeColumnWidth ?? 90d); } }
    internal float PermissionsColWidthPx { get { _ = _rev.Value; return (float)Math.Max(70d, ViewModel?.PermissionsColumnWidth ?? 100d); } }
    internal float OwnerColWidthPx { get { _ = _rev.Value; return (float)Math.Max(60d, ViewModel?.OwnerColumnWidth ?? 90d); } }
    internal float GroupColWidthPx { get { _ = _rev.Value; return (float)Math.Max(60d, ViewModel?.GroupColumnWidth ?? 90d); } }
    internal float TypeColWidthPx { get { _ = _rev.Value; return (float)Math.Max(60d, ViewModel?.TypeColumnWidth ?? 100d); } }

    internal string NameSortGlyph { get { _ = _rev.Value; return ViewModel?.NameSortGlyph ?? string.Empty; } }
    internal string SizeSortGlyph { get { _ = _rev.Value; return ViewModel?.SizeSortGlyph ?? string.Empty; } }
    internal string PermissionsSortGlyph { get { _ = _rev.Value; return ViewModel?.PermissionsSortGlyph ?? string.Empty; } }
    internal string OwnerSortGlyph { get { _ = _rev.Value; return ViewModel?.OwnerSortGlyph ?? string.Empty; } }
    internal string GroupSortGlyph { get { _ = _rev.Value; return ViewModel?.GroupSortGlyph ?? string.Empty; } }
    internal string TypeSortGlyph { get { _ = _rev.Value; return ViewModel?.TypeSortGlyph ?? string.Empty; } }
    internal string ModifiedSortGlyph { get { _ = _rev.Value; return ViewModel?.ModifiedSortGlyph ?? string.Empty; } }

    internal bool HeaderMenuOpen => _headerMenuOpen.Value;
    internal float HeaderMenuX => _headerMenuX.Value;
    internal float HeaderMenuY => _headerMenuY.Value;
    internal IReadOnlyList<ArcMenuItem> HeaderContextMenuItems => _headerMenuItems.Value;

    internal bool ListMenuOpen => _listMenuOpen.Value;
    internal float ListMenuX => _listMenuX.Value;
    internal float ListMenuY => _listMenuY.Value;
    internal IReadOnlyList<ArcMenuItem> ListContextMenuItems => _listMenuItems.Value;

    internal static string EditPathTip => LocalizedStrings.Instance["Sftp_EditPath"];
    internal static string CopyCurrentPathTip => LocalizedStrings.Instance["CopyCurrentFolderPath"];
    internal static string PathInputHint => LocalizedStrings.Instance["Sftp_PathInputHint"];
    internal static string UploadText => LocalizedStrings.Instance["Upload"];
    internal static string FollowTerminalTip => LocalizedStrings.Instance["Sftp_FollowTerminal"];
    internal static string FilterPlaceholder => LocalizedStrings.Instance["Sftp_FilterPlaceholder"];
    internal static string FilterToggleTip => LocalizedStrings.Instance["Sftp_FilterToggle"];
    internal static string RemoteSearchTip => LocalizedStrings.Instance["Sftp_SearchOpen"];
    internal static string TransferHistoryTip => LocalizedStrings.Instance["TransferHistory"];
    internal static string NewFolderTip => LocalizedStrings.Instance["NewFolder"];
    internal static string ShowHiddenFilesTip => LocalizedStrings.Instance["ShowHiddenFiles"];
    internal static string BackTip => LocalizedStrings.Instance["Sftp_BackRemotePane"];
    internal static string ForwardTip => LocalizedStrings.Instance["Sftp_ForwardRemotePane"];
    internal static string GoUpTip => LocalizedStrings.Instance["Sftp_GoUpRemotePane"];
    internal static string RefreshTip => LocalizedStrings.Instance["Sftp_RefreshRemotePane"];
    internal static string CloseTip => LocalizedStrings.Instance["Close"];
    internal static string CancelText => LocalizedStrings.Instance["Cancel"];

    internal static string FileNameHeader => LocalizedStrings.Instance["FileName"];
    internal static string SizeHeader => LocalizedStrings.Instance["Size"];
    internal static string PermissionsHeader => LocalizedStrings.Instance["Permissions"];
    internal static string OwnerHeader => LocalizedStrings.Instance["PermissionOwner"];
    internal static string GroupHeader => LocalizedStrings.Instance["PermissionGroup"];
    internal static string TypeHeader => LocalizedStrings.Instance["FileType"];
    internal static string ModifiedHeader => LocalizedStrings.Instance["Modified"];

    private VelaThemeState PaneTheme => MountedArena is { } arena && VelaThemeState.TryGet(arena) is { } state
        ? state : VelaUiHost.ThemeState;

    internal static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    internal static ColorRgba TertiaryColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;

    internal IReadOnlyList<BreadcrumbSegment> Breadcrumbs
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel?.Breadcrumbs is not { } list)
            {
                return Array.Empty<BreadcrumbSegment>();
            }
            return _cachedBreadcrumbs ??= list.ToArray();
        }
    }

    internal IReadOnlyList<RemoteFileInfoViewModel> Files
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel?.Files is not { } list)
            {
                return Array.Empty<RemoteFileInfoViewModel>();
            }
            return _cachedFiles ??= list.ToArray();
        }
    }

    internal bool IsFileSelected(RemoteFileInfoViewModel file)
    {
        _ = _rev.Value;
        return ViewModel?.SelectedFiles.Contains(file) == true;
    }

    internal static string GetFileIconKey(RemoteFileInfoViewModel file)
    {
        if (file.IsParentEntry)
        {
            return "Icon.corner-left-up";
        }
        if (file.IsDirectoryLink)
        {
            return "Icon.folder-symlink";
        }
        if (file.IsFileLink)
        {
            return "Icon.file-symlink";
        }
        return file.ShowsFolderIcon ? "Icon.folder" : "Icon.file";
    }

    internal static ColorRgba GetFileIconColor(RemoteFileInfoViewModel file)
    {
        var tokens = VelaUiHost.ThemeState.Tokens.Value;
        return (file.ShowsFolderIcon || file.IsDirectoryLink) ? tokens.FileFolderIcon : tokens.TextTertiary;
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
        _headerMenuOpen.Attach(ref disposables);
        _headerMenuX.Attach(ref disposables);
        _headerMenuY.Attach(ref disposables);
        _headerMenuItems.Attach(ref disposables);
        _listMenuOpen.Attach(ref disposables);
        _listMenuX.Attach(ref disposables);
        _listMenuY.Attach(ref disposables);
        _listMenuItems.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() => BindViewModel(ViewModel), scheduler));
        disposables.Add(new ActionDisposable(() => BindViewModel(null)));

        if (!_listNode.IsNone && !_marqueeNode.IsNone)
        {
            _marquee = MarqueeSelection.Attach(
                ctx.Arena,
                _listNode,
                _marqueeNode,
                itemCount: () => ViewModel?.Files.Count ?? 0,
                rowHeight: () => RowHeightPx,
                scrollOffsetY: () => _scrollOffsetY,
                applySelection: ApplyMarqueeSelection,
                canStart: e => ViewModel is not { IsDragEnabled: true }
                    || !MarqueeSelection.IsDndSurface(MountedArena, e.Target),
                setScrollOffsetY: SetListScrollOffsetY,
                maxScrollOffsetY: () => Math.Max(0d, ((ViewModel?.Files.Count ?? 0) * RowHeightPx) - GetListViewportHeight()));
            disposables.Add(_marquee);
        }

        if (!_rootNode.IsNone)
        {
            _typeAhead = TypeAheadSelection.Attach(
                ctx.Arena,
                _rootNode,
                namesProvider: () =>
                {
                    if (ViewModel is not { } vm)
                    {
                        return Array.Empty<string?>();
                    }
                    var names = new string?[vm.Files.Count];
                    for (int i = 0; i < vm.Files.Count; i++)
                    {
                        RemoteFileInfoViewModel file = vm.Files[i];
                        names[i] = file.IsParentEntry ? null : file.Name;
                    }
                    return names;
                },
                currentIndexProvider: GetFirstSelectedIndex,
                revealIndex: SelectAndRevealIndex);
            disposables.Add(_typeAhead);
        }

        NodeArena arena = ctx.Arena;
        BindConfigThemeIfPresent(arena, rootNode, ref disposables);
        if (!_rootNode.IsNone && arena.IsAlive(_rootNode))
        {
            arena.AddEventListener(_rootNode, EventKind.LostPointerCapture, HandleColumnSplitterLostCapture);
            disposables.Add(new ActionDisposable(() =>
                arena.RemoveEventListener(_rootNode, EventKind.LostPointerCapture, HandleColumnSplitterLostCapture)));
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

    private void BindViewModel(FileBrowserViewModel? next)
    {
        if (ReferenceEquals(_observedVm, next))
        {
            return;
        }
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged -= OnVmPropertyChanged;
            _observedVm.Files.CollectionChanged -= OnCollectionChanged;
            _observedVm.SelectedFiles.CollectionChanged -= OnCollectionChanged;
            if (_observedVm.Breadcrumbs is INotifyCollectionChanged oldBreadcrumbs)
            {
                oldBreadcrumbs.CollectionChanged -= OnCollectionChanged;
            }
            _observedVm.DirectoryChanged -= OnDirectoryChanged;
            _observedVm.PathEditActivated -= OnPathEditActivated;
            _observedVm.RevealRequested -= OnRevealRequested;
        }
        _observedVm = next;
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged += OnVmPropertyChanged;
            _observedVm.Files.CollectionChanged += OnCollectionChanged;
            _observedVm.SelectedFiles.CollectionChanged += OnCollectionChanged;
            if (_observedVm.Breadcrumbs is INotifyCollectionChanged newBreadcrumbs)
            {
                newBreadcrumbs.CollectionChanged += OnCollectionChanged;
            }
            _observedVm.DirectoryChanged += OnDirectoryChanged;
            _observedVm.PathEditActivated += OnPathEditActivated;
            _observedVm.RevealRequested += OnRevealRequested;

            FileBrowserViewModel vm = _observedVm;
            vm.ShowRemoteSearch = root => ShowRemoteSearchAsync(vm, root);
            vm.PickUploadSelection = PickLocalPathsAsync;
            vm.PickSavePathForDownload = PickSavePathAsync;
            vm.PickFolderForDownload = PickDownloadFolderAsync;
            vm.PromptForText = PromptForTextAsync;
            vm.CopyToClipboard = CopyToClipboardAsync;
            vm.ShowFileProperties = ShowFilePropertiesAsync;
            vm.ConfirmDelete = ConfirmAsync;
            vm.ConfirmLowSpace = ConfirmLowSpaceAsync;
            vm.OpenLocalFile = OpenLocalFileAsync;
            vm.OpenInBuiltInEditor = OpenInBuiltInEditorAsync;
            vm.PromptConfigureEditor = PromptConfigureEditorAsync;
            vm.ConfirmOverwrite = ConfirmOverwriteAsync;
            vm.ConfirmRemoteOverwrite = ConfirmRemoteOverwriteAsync;
            vm.ConfirmReplaceArchive = ConfirmReplaceArchiveAsync;
            vm.PromptCompress = PromptCompressAsync;
            vm.PromptArchivePassword = PromptArchivePasswordAsync;
            vm.ResolveArchiveConflict = ResolveArchiveConflictAsync;
            vm.ShowArchiveToolMissing = ShowArchiveToolMissingAsync;

            FilePaneLayoutMemory.RestoreColumns(() => ViewModel, vm);
        }
        _selectionAnchorIndex = -1;
        _cachedFiles = null;
        _cachedBreadcrumbs = null;
        _typeAhead?.Reset();
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FileBrowserViewModel.Files))
        {
            _cachedFiles = null;
        }
        else if (e.PropertyName is nameof(FileBrowserViewModel.Breadcrumbs))
        {
            _cachedBreadcrumbs = null;
        }
        BumpRevision();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (ReferenceEquals(sender, _observedVm?.Files))
        {
            _cachedFiles = null;
        }
        else if (ReferenceEquals(sender, _observedVm?.Breadcrumbs))
        {
            _cachedBreadcrumbs = null;
        }
        BumpRevision();
    }
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void OnDirectoryChanged(object? sender, EventArgs e)
    {
        _typeAhead?.Reset();
        VelaUiDispatcher.Post(() => SetListScrollOffsetY(0d));
    }

    private void OnPathEditActivated(object? sender, EventArgs e)
    {
        BumpRevision();
        VelaUiDispatcher.Post(() => FocusDescendantInput(_pathEditWrapNode));
    }

    private void OnRevealRequested(object? sender, RemoteFileInfoViewModel row)
    {
        if (!ReferenceEquals(sender, _observedVm) || ViewModel is not { } vm)
        {
            return;
        }
        int idx = vm.Files.IndexOf(row);
        if (idx >= 0)
        {
            EnsureIndexVisible(idx);
        }
    }

    private void FocusList() => ListBoxFocus.FocusSelectedOrFirstRow(
        MountedArena,
        VelaUiHost.MainContext?.Focus,
        _listNode,
        GetFirstSelectedIndex());

    private void FocusDescendantInput(NodeId container)
    {
        if (MountedArena is not { } arena || container.IsNone || !arena.IsAlive(container))
        {
            return;
        }
        NodeId input = FindDescendantInput(arena, container);
        if (!input.IsNone)
        {
            VelaUiHost.MainContext?.Focus.Focus(input);
        }
    }

    private static NodeId FindDescendantInput(NodeArena arena, NodeId root)
    {
        if (arena.GetTag(root) == ElementTag.Input)
        {
            return root;
        }
        NodeId child = arena.GetTopology(root).FirstChild;
        while (!child.IsNone && arena.IsAlive(child))
        {
            NodeId found = FindDescendantInput(arena, child);
            if (!found.IsNone)
            {
                return found;
            }
            child = arena.GetTopology(child).NextSibling;
        }
        return NodeId.None;
    }

    private double GetListViewportHeight()
    {
        if (MountedArena is { } arena && !_listNode.IsNone && arena.IsAlive(_listNode))
        {
            return arena.GetBoxModel(_listNode).BorderBox.Height;
        }
        return 300d;
    }

    private double GetRootWidth()
    {
        if (MountedArena is { } arena && !_rootNode.IsNone && arena.IsAlive(_rootNode))
        {
            return arena.GetBoxModel(_rootNode).BorderBox.Width;
        }
        return 900d;
    }

    private void SetListScrollOffsetY(double y)
    {
        _scrollOffsetY = Math.Max(0d, y);
        if (MountedArena is { } arena && !_listNode.IsNone && arena.IsAlive(_listNode))
        {
            arena.SetScrollOffset(_listNode, 0f, (float)_scrollOffsetY);
        }
    }

    private void HandleListScroll(RoutedEvent _)
    {
        if (MountedArena is { } arena && !_listNode.IsNone && arena.IsAlive(_listNode))
        {
            _scrollOffsetY = arena.GetScrollOffset(_listNode).Y;
        }
    }

    private int GetFirstSelectedIndex()
    {
        if (ViewModel is not { } vm || vm.SelectedFiles.Count == 0)
        {
            return -1;
        }
        RemoteFileInfoViewModel first = vm.SelectedFiles[0];
        for (int i = 0; i < vm.Files.Count; i++)
        {
            if (ReferenceEquals(vm.Files[i], first))
            {
                return i;
            }
        }
        return -1;
    }

    private void SelectAndRevealIndex(int index)
    {
        if (ViewModel is not { } vm || index < 0 || index >= vm.Files.Count)
        {
            return;
        }
        RemoteFileInfoViewModel file = vm.Files[index];
        DragSelectionResolver.SynchronizeSelection(vm.SelectedFiles, [file]);
        _selectionAnchorIndex = index;
        EnsureIndexVisible(index);
        BumpRevision();
    }

    private void EnsureIndexVisible(int index)
    {
        double top = index * RowHeightPx;
        double bottom = top + RowHeightPx;
        double viewportHeight = GetListViewportHeight();
        if (top < _scrollOffsetY)
        {
            SetListScrollOffsetY(top);
        }
        else if (bottom > _scrollOffsetY + viewportHeight)
        {
            SetListScrollOffsetY(Math.Max(0d, bottom - viewportHeight));
        }
    }

    private void ApplyMarqueeSelection(IReadOnlyList<int> indices, bool additive)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        var target = new List<RemoteFileInfoViewModel>();
        if (additive)
        {
            foreach (RemoteFileInfoViewModel existing in vm.SelectedFiles)
            {
                if (!existing.IsParentEntry)
                {
                    target.Add(existing);
                }
            }
        }
        foreach (int idx in indices)
        {
            if (idx >= 0 && idx < vm.Files.Count && !vm.Files[idx].IsParentEntry)
            {
                RemoteFileInfoViewModel file = vm.Files[idx];
                if (!target.Contains(file))
                {
                    target.Add(file);
                }
            }
        }
        DragSelectionResolver.SynchronizeSelection(vm.SelectedFiles, target);
        BumpRevision();
    }

    // ── 路径编辑、过滤与工具栏按钮 ────────────────────────────────────────────

    private void HandlePathAreaPointerDown(RoutedEvent e)
    {
        if (ViewModel is { } vm && e.PointerButton == 0 && !IsInsideButton(e.Target))
        {
            vm.BeginPathEditCommand.Execute().Subscribe(_ => { }, _ => { });
            e.StopPropagation();
        }
    }

    private bool IsInsideButton(NodeId target)
    {
        if (MountedArena is not { } arena || target.IsNone || !arena.IsAlive(target))
        {
            return false;
        }
        NodeId cur = target;
        while (!cur.IsNone && arena.IsAlive(cur))
        {
            if (arena.GetTag(cur) == ElementTag.Button)
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }

    private void HandleNavigateTo(string path) => ViewModel?.NavigateToCommand.Execute(path).Subscribe(_ => { }, _ => { });
    private void HandleBeginPathEditClick() => ViewModel?.BeginPathEditCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleCopyCurrentPathClick() => ViewModel?.CopyCurrentPathCommand.Execute().Subscribe(_ => { }, _ => { });

    private void HandlePathEditChange(string value)
    {
        if (ViewModel is { } vm)
        {
            vm.PathEditText = value;
        }
    }

    private void HandlePathEditSubmit(string value)
    {
        if (ViewModel is { } vm)
        {
            vm.PathEditText = value;
            vm.CommitPathEditCommand.Execute().Subscribe(_ => { }, _ => { });
        }
    }

    private void HandlePathEditKeyDown(RoutedEvent e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        if (e.KeyCode == (uint)VirtualKey.Escape)
        {
            vm.CancelPathEditCommand.Execute().Subscribe(_ => { }, _ => { });
            e.PreventDefault();
            e.StopPropagation();
            FocusList();
        }
    }

    private void HandlePathEditBlur(RoutedEvent _)
    {
        if (ViewModel is { IsPathEditing: true } vm)
        {
            vm.CancelPathEditCommand.Execute().Subscribe(_ => { }, _ => { });
        }
    }

    private void HandleUploadClick() => ViewModel?.UploadCommand.Execute().Subscribe(_ => { }, _ => { });

    private void HandleToggleFollowTerminal()
    {
        if (ViewModel is { } vm)
        {
            vm.FollowTerminal = !vm.FollowTerminal;
        }
    }

    private void HandleFilterToggleClick()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        vm.IsFilterOpen = !vm.IsFilterOpen;
        if (vm.IsFilterOpen)
        {
            VelaUiDispatcher.Post(() => FocusDescendantInput(_filterWrapNode));
        }
    }

    private void HandleFilterChange(string value)
    {
        if (ViewModel is { } vm)
        {
            vm.FilterText = value;
        }
    }

    private void HandleFilterSubmit(string _) => FocusList();

    private void HandleFilterKeyDown(RoutedEvent e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        if (e.KeyCode == (uint)VirtualKey.Escape)
        {
            vm.IsFilterOpen = false;
            e.PreventDefault();
            e.StopPropagation();
            FocusList();
        }
    }

    private void HandleOpenRemoteSearchClick() => ViewModel?.OpenRemoteSearchCommand.Execute(null).Subscribe(_ => { }, _ => { });
    private void HandleShowTransfersClick() => ViewModel?.ShowTransfersCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleNewFolderClick() => ViewModel?.NewFolderCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleToggleHiddenFilesClick() => ViewModel?.ToggleHiddenFilesCommand.Execute().Subscribe(_ => { }, _ => { });

    private void HandleGoBackClick()
    {
        if (ViewModel is { } vm)
        {
            FilePaneKeys.Run(vm.GoBackCommand);
        }
    }

    private void HandleGoForwardClick()
    {
        if (ViewModel is { } vm)
        {
            FilePaneKeys.Run(vm.GoForwardCommand);
        }
    }

    private void HandleGoUpClick() => ViewModel?.GoUpCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleRefreshClick() => ViewModel?.RefreshCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleClosePaneClick() => ViewModel?.ToggleVisibilityCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleSortClick(string col) => ViewModel?.SortCommand.Execute(col).Subscribe(_ => { }, _ => { });
    private void HandleCancelDeleteClick() => ViewModel?.CancelDeleteCommand.Execute().Subscribe(_ => { }, _ => { });

    // ── 键盘与快捷键 ──────────────────────────────────────────────────────────

    private void HandlePaneKeyDown(RoutedEvent e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        TerminalKey key = TerminalKeyExtensions.FromKeyCode(e.KeyCode);
        if (key == TerminalKey.L && e.Modifiers.HasFlag(KeyModifiers.Control))
        {
            vm.BeginPathEditCommand.Execute().Subscribe(_ => { }, _ => { });
            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        switch (FilePaneKeys.Classify(e, MountedArena, _listNode))
        {
            case FilePaneKeyAction.Refresh:
                vm.RefreshCommand.Execute().Subscribe(_ => { }, _ => { });
                e.PreventDefault();
                e.StopPropagation();
                return;
            case FilePaneKeyAction.Rename when !vm.IsLoading && vm.SelectedFiles is [{ IsParentEntry: false } file]:
                vm.RenameCommand.Execute(file).Subscribe(_ => { }, _ => { });
                e.PreventDefault();
                e.StopPropagation();
                return;
            case FilePaneKeyAction.Delete when !vm.IsLoading:
                vm.DeleteSelectedCommand.Execute().Subscribe(_ => { }, _ => { });
                e.PreventDefault();
                e.StopPropagation();
                return;
            case FilePaneKeyAction.Back:
                FilePaneKeys.Run(vm.GoBackCommand);
                e.PreventDefault();
                e.StopPropagation();
                return;
            case FilePaneKeyAction.Forward:
                FilePaneKeys.Run(vm.GoForwardCommand);
                e.PreventDefault();
                e.StopPropagation();
                return;
        }

        if (e.Modifiers == KeyModifiers.None && !FilePaneKeys.IsInTextInput(MountedArena, e.Target))
        {
            if (key == TerminalKey.Enter && vm.SelectedFiles is [{ IsDirectory: true } folder])
            {
                vm.ActivateCommand.Execute(folder).Subscribe(_ => { }, _ => { });
                e.PreventDefault();
                e.StopPropagation();
                return;
            }
            if (key == TerminalKey.Up && vm.Files.Count > 0)
            {
                SelectAndRevealIndex(Math.Max(0, GetFirstSelectedIndex() - 1));
                e.PreventDefault();
                e.StopPropagation();
                return;
            }
            if (key == TerminalKey.Down && vm.Files.Count > 0)
            {
                int current = GetFirstSelectedIndex();
                SelectAndRevealIndex(current < 0 ? 0 : Math.Min(vm.Files.Count - 1, current + 1));
                e.PreventDefault();
                e.StopPropagation();
            }
        }
    }

    // ── 列宽拖拽与表头显隐菜单 ───────────────────────────────────────────────

    private void HandleHeaderMenuOpenChange(bool open) => _headerMenuOpen.Value = open;

    private void HandleHeaderPointerDown(RoutedEvent e)
    {
        if (e.PointerButton != 2 || ViewModel is not { } vm)
        {
            return;
        }
        string check = "✓ ";
        string empty = "   ";
        _headerMenuItems.Value =
        [
            new("col-size", $"{(vm.ShowSizeColumn ? check : empty)}{Strings.Size}", OnSelect: () => vm.ShowSizeColumn = !vm.ShowSizeColumn),
            new("col-perm", $"{(vm.ShowPermissionsColumn ? check : empty)}{Strings.Permissions}", OnSelect: () => vm.ShowPermissionsColumn = !vm.ShowPermissionsColumn),
            new("col-owner", $"{(vm.ShowOwnerColumn ? check : empty)}{Strings.PermissionOwner}", OnSelect: () => vm.ShowOwnerColumn = !vm.ShowOwnerColumn),
            new("col-group", $"{(vm.ShowGroupColumn ? check : empty)}{Strings.PermissionGroup}", OnSelect: () => vm.ShowGroupColumn = !vm.ShowGroupColumn),
            new("col-type", $"{(vm.ShowTypeColumn ? check : empty)}{Strings.FileType}", OnSelect: () => vm.ShowTypeColumn = !vm.ShowTypeColumn),
            new("col-mod", $"{(vm.ShowModifiedColumn ? check : empty)}{Strings.Modified}", OnSelect: () => vm.ShowModifiedColumn = !vm.ShowModifiedColumn),
        ];
        _headerMenuX.Value = e.PointerX;
        _headerMenuY.Value = e.PointerY;
        _headerMenuOpen.Value = true;
        e.StopPropagation();
    }

    private void HandleSplitterPointerDown(string tag, RoutedEvent e)
    {
        if (e.PointerButton != 0 || ViewModel is not { } vm)
        {
            return;
        }
        long now = Stopwatch.GetTimestamp();
        bool isDoubleClick = _lastSplitterTag == tag
            && _lastSplitterClickTs != 0
            && Stopwatch.GetElapsedTime(_lastSplitterClickTs, now).TotalMilliseconds <= DoubleClickMaxMs;
        _lastSplitterTag = tag;
        _lastSplitterClickTs = now;

        if (isDoubleClick)
        {
            _lastSplitterClickTs = 0;
            AutoFitColumn(vm, tag);
            FilePaneLayoutMemory.SaveColumns(vm);
            e.StopPropagation();
            return;
        }

        _activeSplitter = tag;
        _splitterPointerId = e.PointerId;
        _splitterDragStartX = e.PointerX;
        _startWidths.Clear();
        foreach (string column in ResizableColumns)
        {
            _startWidths[column] = vm.GetColumnWidth(column);
        }
        if (MountedArena is { } arena && !_rootNode.IsNone && arena.IsAlive(_rootNode))
        {
            arena.SetPointerCapture(_rootNode, e.PointerId);
        }
        e.StopPropagation();
    }

    private void HandleColumnSplitterPointerMove(RoutedEvent e)
    {
        if (_activeSplitter is null
            || e.PointerId != _splitterPointerId
            || ViewModel is not { } vm
            || !_startWidths.TryGetValue(_activeSplitter, out double startWidth))
        {
            return;
        }
        double delta = e.PointerX - _splitterDragStartX;
        vm.SetColumnWidth(
            _activeSplitter,
            ClampColumnWidth(
                startWidth + delta,
                FileBrowserViewModel.MinWidthFor(_activeSplitter),
                GetMaxWidth(vm, _activeSplitter)));
    }

    private void HandleColumnSplitterPointerUp(RoutedEvent e)
    {
        if (_activeSplitter is null || e.PointerId != _splitterPointerId)
        {
            return;
        }
        EndColumnSplitter(e.PointerId);
    }

    private void HandleColumnSplitterLostCapture(RoutedEvent _)
    {
        if (_activeSplitter is not null)
        {
            EndColumnSplitter(_splitterPointerId);
        }
    }

    private void EndColumnSplitter(int pointerId)
    {
        string? active = _activeSplitter;
        _activeSplitter = null;
        _splitterPointerId = 0;
        if (MountedArena is { } arena && !_rootNode.IsNone && arena.IsAlive(_rootNode)
            && arena.HasPointerCapture(_rootNode, pointerId))
        {
            arena.ReleasePointerCapture(_rootNode, pointerId);
        }
        if (active is not null && ViewModel is { } vm)
        {
            FilePaneLayoutMemory.SaveColumns(vm);
        }
    }

    private void AutoFitColumn(FileBrowserViewModel vm, string tag)
    {
        (string Header, Func<RemoteFileInfoViewModel, string> Cell, double Padding, double Max) spec = tag switch
        {
            "size" => (Strings.Size, f => f.FormattedSize, 16d, 260d),
            "permissions" => (Strings.Permissions, f => f.Permissions, 16d, 300d),
            "owner" => (Strings.PermissionOwner, f => f.Owner, 16d, 300d),
            "group" => (Strings.PermissionGroup, f => f.Group, 16d, 300d),
            "type" => (Strings.FileType, f => f.FileTypeDisplay, 16d, 300d),
            _ => (Strings.FileName, f => f.DisplayName, 40d, 760d),
        };
        double charWidth = 7.2d;
        double headerWidth = EstimateTextWidth(spec.Header, 6.6d);
        double rowsWidth = 0d;
        foreach (RemoteFileInfoViewModel file in vm.Files)
        {
            double w = EstimateTextWidth(spec.Cell(file), charWidth);
            if (w > rowsWidth)
            {
                rowsWidth = w;
            }
        }
        double estimated = Math.Clamp(Math.Max(headerWidth, rowsWidth) + spec.Padding, FileBrowserViewModel.MinWidthFor(tag), spec.Max);
        vm.SetColumnWidth(tag, ClampColumnWidth(estimated, FileBrowserViewModel.MinWidthFor(tag), GetMaxWidth(vm, tag)));
    }

    private static double EstimateTextWidth(string text, double asciiCharWidth)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0d;
        }
        double total = 0d;
        foreach (char ch in text)
        {
            total += ch > 0x7F ? asciiCharWidth * 1.85d : asciiCharWidth;
        }
        return Math.Ceiling(total);
    }

    private double GetMaxWidth(FileBrowserViewModel vm, string columnKey)
    {
        string[] visible = [.. ResizableColumns.Where(vm.IsColumnVisible)];
        double others = visible.Where(c => c != columnKey).Sum(vm.GetColumnWidth);
        double splitters = visible.Length * SplitterWidth;
        double reserved = vm.IsColumnVisible("modified") ? FileBrowserViewModel.MinModifiedWidth : 0d;
        return Math.Max(
            FileBrowserViewModel.MinWidthFor(columnKey),
            GetRootWidth() - others - splitters - reserved - HorizontalPadding);
    }

    private static double ClampColumnWidth(double value, double min, double max) =>
        max < min ? min : Math.Clamp(value, min, max);

    // ── 行选择、双击与右键菜单 ────────────────────────────────────────────────

    private void HandleListMenuOpenChange(bool open) => _listMenuOpen.Value = open;

    private void HandleListPointerDown(RoutedEvent e)
    {
        if (e.PointerButton == 2 && ViewModel is { } vm)
        {
            vm.ContextTarget = null;
            OpenBackgroundContextMenu(vm, e.PointerX, e.PointerY);
            e.StopPropagation();
        }
    }

    private void HandleRowPointerDown(RemoteFileInfoViewModel file, RoutedEvent e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        int idx = vm.Files.IndexOf(file);
        if (e.PointerButton == 2)
        {
            if (!file.IsParentEntry && !vm.SelectedFiles.Contains(file))
            {
                DragSelectionResolver.SynchronizeSelection(vm.SelectedFiles, [file]);
                _selectionAnchorIndex = idx;
                BumpRevision();
            }
            vm.ContextTarget = file.IsParentEntry ? null : file;
            if (file.IsParentEntry)
            {
                OpenBackgroundContextMenu(vm, e.PointerX, e.PointerY);
            }
            else
            {
                OpenRowContextMenu(vm, file, e.PointerX, e.PointerY);
            }
            e.StopPropagation();
            return;
        }

        if (e.PointerButton != 0)
        {
            return;
        }

        if (e.Modifiers.HasFlag(KeyModifiers.Control))
        {
            if (vm.SelectedFiles.Contains(file))
            {
                vm.SelectedFiles.Remove(file);
            }
            else
            {
                vm.SelectedFiles.Add(file);
            }
            _selectionAnchorIndex = idx;
        }
        else if (e.Modifiers.HasFlag(KeyModifiers.Shift) && _selectionAnchorIndex >= 0 && idx >= 0)
        {
            int start = Math.Min(_selectionAnchorIndex, idx);
            int end = Math.Max(_selectionAnchorIndex, idx);
            var range = new List<RemoteFileInfoViewModel>(end - start + 1);
            for (int i = start; i <= end; i++)
            {
                if (!vm.Files[i].IsParentEntry)
                {
                    range.Add(vm.Files[i]);
                }
            }
            DragSelectionResolver.SynchronizeSelection(vm.SelectedFiles, range);
        }
        else if (!vm.SelectedFiles.Contains(file))
        {
            DragSelectionResolver.SynchronizeSelection(vm.SelectedFiles, [file]);
            _selectionAnchorIndex = idx;
        }
        BumpRevision();
    }

    private void HandleRowDoubleClick(RemoteFileInfoViewModel file, RoutedEvent e)
    {
        if (ViewModel is { } vm)
        {
            e.StopPropagation();
            vm.ActivateCommand.Execute(file).Subscribe(_ => { }, _ => { });
        }
    }

    private void OpenBackgroundContextMenu(FileBrowserViewModel vm, float x, float y)
    {
        var items = new List<ArcMenuItem>();
        AppendProtocolActions(items, vm);
        items.Add(new("refresh", LocalizedStrings.Instance["Refresh"], ArcIconName.RefreshCw, OnSelect: () => vm.RefreshCommand.Execute().Subscribe(_ => { }, _ => { })));
        if (vm.CanSearchRemote)
        {
            items.Add(new("search", LocalizedStrings.Instance["Sftp_SearchOpen"], ArcIconName.Search, OnSelect: () => vm.OpenRemoteSearchCommand.Execute(null).Subscribe(_ => { }, _ => { })));
        }
        if (vm.CanOpenTerminalHere)
        {
            items.Add(new("term", LocalizedStrings.Instance["Sftp_OpenTerminalHere"], ArcIconName.Terminal, OnSelect: () => vm.OpenTerminalHereCommand.Execute(null).Subscribe(_ => { }, _ => { })));
        }
        items.Add(ArcMenuItem.Separator("sep-1"));
        items.Add(new("upload", LocalizedStrings.Instance["UploadHere"], ArcIconName.Upload, OnSelect: () => vm.UploadCommand.Execute().Subscribe(_ => { }, _ => { })));
        items.Add(new("new-dir", LocalizedStrings.Instance["NewFolder"], ArcIconName.Folder, OnSelect: () => vm.NewFolderCommand.Execute().Subscribe(_ => { }, _ => { })));
        items.Add(new("new-file", LocalizedStrings.Instance["NewFile"], ArcIconName.FilePlus, OnSelect: () => vm.NewFileCommand.Execute().Subscribe(_ => { }, _ => { })));
        items.Add(new("new-sym", LocalizedStrings.Instance["Sftp_NewSymlink"], ArcIconName.Link2, OnSelect: () => vm.NewSymbolicLinkCommand.Execute(null).Subscribe(_ => { }, _ => { })));
        items.Add(ArcMenuItem.Separator("sep-2"));
        items.Add(new("copy-cur", LocalizedStrings.Instance["CopyCurrentFolderPath"], ArcIconName.Copy, OnSelect: () => vm.CopyCurrentPathCommand.Execute().Subscribe(_ => { }, _ => { })));

        _listMenuItems.Value = items;
        _listMenuX.Value = x;
        _listMenuY.Value = y;
        _listMenuOpen.Value = true;
    }

    private void OpenRowContextMenu(FileBrowserViewModel vm, RemoteFileInfoViewModel row, float x, float y)
    {
        var items = new List<ArcMenuItem>
        {
            new("refresh", LocalizedStrings.Instance["Refresh"], ArcIconName.RefreshCw, OnSelect: () => vm.RefreshCommand.Execute().Subscribe(_ => { }, _ => { })),
        };
        if (row.IsDirectory && !row.IsParentEntry && vm.CanSearchRemote)
        {
            items.Add(new("search-here", LocalizedStrings.Instance["Sftp_SearchHere"], ArcIconName.Search, OnSelect: () => vm.OpenRemoteSearchCommand.Execute(row.FullPath).Subscribe(_ => { }, _ => { })));
        }
        if (row.IsDirectory && !row.IsParentEntry && vm.CanOpenTerminalHere)
        {
            items.Add(new("term-here", LocalizedStrings.Instance["Sftp_OpenTerminalHere"], ArcIconName.Terminal, OnSelect: () => vm.OpenTerminalHereCommand.Execute(row.FullPath).Subscribe(_ => { }, _ => { })));
        }
        if (row.IsRegularFile)
        {
            items.Add(ArcMenuItem.Separator("sep-open"));
            items.Add(new("open", LocalizedStrings.Instance["Sftp_Open"], ArcIconName.FileText, OnSelect: () => vm.OpenItemCommand.Execute(row).Subscribe(_ => { }, _ => { })));
            items.Add(new("open-ext", LocalizedStrings.Instance["Sftp_OpenWithDefaultEditor"], ArcIconName.ExternalLink, OnSelect: () => vm.OpenWithDefaultEditorCommand.Execute(row).Subscribe(_ => { }, _ => { })));
        }
        items.Add(ArcMenuItem.Separator("sep-xfer"));
        items.Add(new("download", LocalizedStrings.Instance["Download"], ArcIconName.Download, OnSelect: () => vm.DownloadSelectedCommand.Execute().Subscribe(_ => { }, _ => { })));
        if (row.IsRegularFile && vm.SelectedFiles.Count == 1)
        {
            items.Add(new("download-as", LocalizedStrings.Instance["DownloadAs"], ArcIconName.Download, OnSelect: () => vm.DownloadItemCommand.Execute(row).Subscribe(_ => { }, _ => { })));
        }
        items.Add(new("upload", LocalizedStrings.Instance["UploadHere"], ArcIconName.Upload, OnSelect: () => vm.UploadCommand.Execute().Subscribe(_ => { }, _ => { })));

        if (!row.IsParentEntry)
        {
            items.Add(ArcMenuItem.Separator("sep-edit"));
            items.Add(new("rename", LocalizedStrings.Instance["Rename"], ArcIconName.Pencil, OnSelect: () => vm.RenameCommand.Execute(row).Subscribe(_ => { }, _ => { })));
            items.Add(new("move", LocalizedStrings.Instance["MoveTo"], ArcIconName.FolderOpen, OnSelect: () => vm.MoveCommand.Execute(row).Subscribe(_ => { }, _ => { })));
            items.Add(new("copy-to", LocalizedStrings.Instance["CopyTo"], ArcIconName.Copy, OnSelect: () => vm.CopyToCommand.Execute(row).Subscribe(_ => { }, _ => { })));

            if (vm is { CanUseArchive: true, CompressZipCommand: { } zip, CompressTarCommand: { } tar,
                CompressTarGzCommand: { } tarGz, CompressTarZstCommand: { } tarZst })
            {
                items.Add(ArcMenuItem.Separator("sep-arc"));
                IReadOnlyList<ArcMenuItem> compressItems =
                [
                    new("zip", LocalizedStrings.Instance["Sftp_CompressZip"], ArcIconName.Archive, OnSelect: () => zip.Execute(row).Subscribe(_ => { }, _ => { })),
                    new("tar", LocalizedStrings.Instance["Sftp_CompressTar"], ArcIconName.Archive, OnSelect: () => tar.Execute(row).Subscribe(_ => { }, _ => { })),
                    new("targz", LocalizedStrings.Instance["Sftp_CompressTarGz"], ArcIconName.Archive, OnSelect: () => tarGz.Execute(row).Subscribe(_ => { }, _ => { })),
                    new("tarzst", LocalizedStrings.Instance["Sftp_CompressTarZst"], ArcIconName.Archive, OnSelect: () => tarZst.Execute(row).Subscribe(_ => { }, _ => { })),
                ];
                items.Add(ArcMenuItem.Submenu("compress-to", LocalizedStrings.Instance["Sftp_CompressTo"], compressItems, icon: ArcIconName.Archive));
                if (row.IsArchive && vm is { ExtractHereCommand: { } here, ExtractToNamedFolderCommand: { } folder, ExtractToCommand: { } extract })
                {
                    items.Add(new("ext-here", LocalizedStrings.Instance["Sftp_ExtractHere"], ArcIconName.FolderOpen, OnSelect: () => here.Execute(row).Subscribe(_ => { }, _ => { })));
                    items.Add(new("ext-named", LocalizedStrings.Instance["Sftp_ExtractToNamedFolder"], ArcIconName.Folder, OnSelect: () => folder.Execute(row).Subscribe(_ => { }, _ => { })));
                    items.Add(new("ext-to", LocalizedStrings.Instance["Sftp_ExtractTo"], ArcIconName.FolderOpen, OnSelect: () => extract.Execute(row).Subscribe(_ => { }, _ => { })));
                }
            }

            items.Add(ArcMenuItem.Separator("sep-copy"));
            items.Add(new("copy-name", LocalizedStrings.Instance["CopyFileName"], ArcIconName.Copy, OnSelect: () => vm.CopyNameCommand.Execute(row).Subscribe(_ => { }, _ => { })));
            items.Add(new("copy-path", LocalizedStrings.Instance["CopyFilePath"], ArcIconName.Copy, OnSelect: () => vm.CopyPathCommand.Execute(row).Subscribe(_ => { }, _ => { })));
        }

        AppendProtocolActions(items, vm);

        items.Add(ArcMenuItem.Separator("sep-new"));
        items.Add(new("new-dir", LocalizedStrings.Instance["NewFolder"], ArcIconName.Folder, OnSelect: () => vm.NewFolderCommand.Execute().Subscribe(_ => { }, _ => { })));
        items.Add(new("new-file", LocalizedStrings.Instance["NewFile"], ArcIconName.FilePlus, OnSelect: () => vm.NewFileCommand.Execute().Subscribe(_ => { }, _ => { })));
        items.Add(new("new-sym", LocalizedStrings.Instance["Sftp_NewSymlink"], ArcIconName.Link2, OnSelect: () => vm.NewSymbolicLinkCommand.Execute(row).Subscribe(_ => { }, _ => { })));
        items.Add(ArcMenuItem.Separator("sep-del"));
        items.Add(new("delete", LocalizedStrings.Instance["Delete"], ArcIconName.Trash2, Danger: true, OnSelect: () => vm.DeleteSelectedCommand.Execute().Subscribe(_ => { }, _ => { })));

        if (!row.IsParentEntry)
        {
            items.Add(ArcMenuItem.Separator("sep-props"));
            items.Add(new("props", LocalizedStrings.Instance["Properties"], ArcIconName.Info, OnSelect: () => vm.PropertiesCommand.Execute(row).Subscribe(_ => { }, _ => { })));
        }

        _listMenuItems.Value = items;
        _listMenuX.Value = x;
        _listMenuY.Value = y;
        _listMenuOpen.Value = true;
    }

    private static void AppendProtocolActions(List<ArcMenuItem> items, FileBrowserViewModel vm)
    {
        if (!vm.HasProtocolActions || vm.ProtocolActions.Count == 0)
        {
            return;
        }
        if (items.Count > 0)
        {
            items.Add(ArcMenuItem.Separator("sep-proto-top"));
        }
        var protoChildren = new List<ArcMenuItem>(vm.ProtocolActions.Count);
        int i = 0;
        foreach (ProtocolActionViewModel action in vm.ProtocolActions)
        {
            ProtocolActionViewModel captured = action;
            protoChildren.Add(new(
                $"proto-{i++}",
                captured.Title,
                OnSelect: () => vm.InvokeProtocolActionCommand.Execute(captured).Subscribe(_ => { }, _ => { })));
        }
        items.Add(ArcMenuItem.Submenu("proto-actions", vm.ProtocolActionsHeader, protoChildren, icon: ArcIconName.Database));
        items.Add(ArcMenuItem.Separator("sep-proto-bottom"));
    }

    // ── 拖放（跨栏本地/远端 & OS 外部文件） ─────────────────────────────────

    private void HandleRowDragStart(RemoteFileInfoViewModel file, RoutedEvent e)
    {
        if (ViewModel is not { IsDragEnabled: true } vm || file.IsParentEntry || e.DataTransfer is not { } dt)
        {
            e.PreventDefault();
            return;
        }
        RemoteFileInfoViewModel[] entries = vm.SelectedFiles.Contains(file)
            ? vm.SelectedFiles.Where(item => !item.IsParentEntry).ToArray()
            : [file];
        dt.AllowedEffects = DragDropEffect.Copy;
        dt.LocalPayload = new RemoteDragPayload(vm, entries);
        dt.SetData(DragDataTransfer.TextPlainFormat, DragDropFormats.RemotePaths + string.Join("\n", entries.Select(item => item.FullPath)));
        dt.DragPreviewText = entries.Length == 1 ? file.Name : $"{file.Name} (+{entries.Length - 1})";
    }

    private void HandleFileListDragOver(RoutedEvent e)
    {
        if (ViewModel is not { } vm || e.DataTransfer is not { } dt)
        {
            return;
        }
        if (dt.LocalPayload is RemoteDragPayload remote)
        {
            bool acceptPeer = vm.AcceptsStreamedUploads && ReferenceEquals(remote.Source, vm.DualPeer);
            if (acceptPeer)
            {
                dt.DropEffect = DragDropEffect.Copy;
                e.PreventDefault();
                e.StopPropagation();
            }
            else
            {
                dt.DropEffect = DragDropEffect.None;
            }
            return;
        }

        bool hasOsFiles = dt.HasFiles;
        bool isLocalCrossPane = dt.LocalPayload is LocalDragPayload
            || (dt.TryGetData(DragDataTransfer.TextPlainFormat, out string text)
                && text.StartsWith(DragDropFormats.LocalPaths, StringComparison.Ordinal));
        if (hasOsFiles || isLocalCrossPane)
        {
            dt.DropEffect = DragDropEffect.Copy;
            e.PreventDefault();
            e.StopPropagation();
        }
        else
        {
            dt.DropEffect = DragDropEffect.None;
        }
    }

    private void HandleFileListDrop(RoutedEvent e)
    {
        if (ViewModel is not { } vm || e.DataTransfer is not { } dt)
        {
            return;
        }
        if (dt.LocalPayload is RemoteDragPayload remote)
        {
            e.PreventDefault();
            e.StopPropagation();
            if (vm.AcceptsStreamedUploads && ReferenceEquals(remote.Source, vm.DualPeer))
            {
                FireAndForget.Run(() => vm.ReceiveFromPeerAsync(remote.Entries));
            }
            return;
        }

        IReadOnlyList<string> paths = [];
        if (dt.HasFiles)
        {
            paths = [.. dt.Files.Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        else if (dt.LocalPayload is LocalDragPayload localPayload)
        {
            paths = localPayload.LocalPaths;
        }
        else if (dt.TryGetData(DragDataTransfer.TextPlainFormat, out string text)
            && text.StartsWith(DragDropFormats.LocalPaths, StringComparison.Ordinal))
        {
            paths = text[DragDropFormats.LocalPaths.Length..].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        if (paths.Count == 0)
        {
            return;
        }
        e.PreventDefault();
        e.StopPropagation();
        FireAndForget.Run(() => vm.UploadLocalPathsAsync(paths));
    }

    // ── VM 对话框、文件选择器与内置编辑器委托 ─────────────────────────────────

    private static Task OpenLocalFileAsync(string localPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
        }
        catch
        {
            // 打开本地文件失败不阻断列表交互。
        }
        return Task.CompletedTask;
    }

    private async Task<UploadSelectionResult?> PickLocalPathsAsync(string destination)
    {
        if (ViewModel is not { } vm)
        {
            return null;
        }
        IServiceProvider? services = VelaUiHost.Services;
        Guid? profileId = null;
        if (vm.QueueOrigin is { } origin && services?.GetService<ISessionRepository>() is { } repository)
        {
            try
            {
                SessionProfile? found = await repository.GetSessionAsync(origin.ProfileId);
                if (found is not null)
                {
                    profileId = origin.ProfileId;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                UploadLog.LogWarning("Look up connection for upload mappings failed: {Error}", ex.Message);
            }
        }
        UploadSelectionResult? result = await LocalPathPickerDialog.PickAsync(
            vm.TransferOptions,
            new UploadPickerContext(profileId, destination, vm.ServerDisplayName),
            vm.UploadDirectoryService,
            vm.SessionId,
            vm.NavigateForUploadMappingAsync,
            owner: VelaUiHost.MainSession);
        await PruneUploadMappingsAsync(services);
        return result;
    }

    private static async Task PruneUploadMappingsAsync(IServiceProvider? services)
    {
        if (services?.GetService<ISessionRepository>() is not { } repository
            || services.GetService<UploadPickerStateStore>() is not { } store)
        {
            return;
        }
        try
        {
            List<SessionProfile> sessions = await repository.GetAllSessionsAsync();
            await store.PruneProfilesAsync(sessions.Select(session => session.Id).ToHashSet());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UploadLog.LogWarning("Prune upload mappings failed: {Error}", ex.Message);
        }
    }

    private string? ResolveDefaultDownloadDirectory()
    {
        if (ViewModel is not { } vm)
        {
            return StorageDefaults.HomeDirectory();
        }
        string resolved = UserPathResolver.ResolveOrDownloads(vm.TransferOptions.LocalDownloadDirectory);
        return StorageDefaults.ExistingDirectory(resolved) ?? StorageDefaults.HomeDirectory();
    }

    private async Task<string?> PickDownloadFolderAsync()
    {
        if (VelaUiHost.FileDialogs is not { } dialogs)
        {
            return null;
        }
        var options = new OpenFolderDialogOptions
        {
            Title = Strings.SelectDownloadFolder,
            InitialDirectory = ResolveDefaultDownloadDirectory(),
            AllowMultiple = false,
        };
        IReadOnlyList<string> folders = await dialogs.ShowOpenFolderDialogAsync(options);
        return folders.Count > 0 ? folders[0] : null;
    }

    private async Task<string?> PickSavePathAsync(string suggestedName)
    {
        if (VelaUiHost.FileDialogs is not { } dialogs)
        {
            return null;
        }
        var options = new SaveFileDialogOptions
        {
            Title = Strings.SaveToLocal,
            InitialDirectory = ResolveDefaultDownloadDirectory(),
            SuggestedFileName = suggestedName,
        };
        SelectedFileInfo? selected = await dialogs.ShowSaveFileDialogAsync(options);
        return selected?.Path;
    }

    private static Task<FileConflictResolution> ConfirmOverwriteAsync(string localPath) =>
        AskConflictAsync(Strings.Format("Sftp_LocalOverwriteBody", localPath));

    private static Task<FileConflictResolution> ConfirmRemoteOverwriteAsync(string remotePath) =>
        AskConflictAsync(Strings.Format("Sftp_RemoteOverwriteBody", remotePath));

    private static async Task<FileConflictResolution> AskConflictAsync(string body)
    {
        int choice = await MessageDialog.ChooseAsync(
            Strings.Get("Sftp_FileExistsTitle"),
            body,
            [
                Strings.Get("Sftp_ConflictOverwrite"),
                Strings.Get("Sftp_ConflictOverwriteAll"),
                Strings.Get("Sftp_ConflictSkip"),
                Strings.Get("Sftp_ConflictSkipAll"),
            ],
            primaryIndex: 0,
            cancelResult: 2,
            kind: MessageDialogKind.Warning,
            owner: VelaUiHost.MainSession);
        return choice switch
        {
            0 => FileConflictResolution.Overwrite,
            1 => FileConflictResolution.OverwriteAll,
            3 => FileConflictResolution.SkipAll,
            _ => FileConflictResolution.Skip,
        };
    }

    private static Task<string?> PromptForTextAsync(string title, string initialValue) =>
        MessageDialog.PromptAsync(title, initialValue, owner: VelaUiHost.MainSession);

    private static Task<bool> ConfirmLowSpaceAsync(string message) =>
        MessageDialog.ConfirmAsync(
            Strings.Get("FileBrowser_LowSpaceTitle"),
            message,
            confirmText: Strings.Get("FileBrowser_UploadAnyway"),
            kind: MessageDialogKind.Warning,
            owner: VelaUiHost.MainSession);

    private static Task<bool> ConfirmAsync(string message) =>
        MessageDialog.ConfirmAsync(
            Strings.ConfirmDeleteTitle,
            message,
            confirmText: Strings.Delete,
            kind: MessageDialogKind.Warning,
            danger: true,
            owner: VelaUiHost.MainSession);

    private static Task<bool> ConfirmReplaceArchiveAsync(string message) =>
        MessageDialog.ConfirmAsync(
            Strings.Get("Sftp_FileExistsTitle"),
            message,
            confirmText: Strings.Get("Sftp_ConflictOverwrite"),
            kind: MessageDialogKind.Warning,
            owner: VelaUiHost.MainSession);

    private static Task<ArchiveCompressAnswer?> PromptCompressAsync(ArchiveCompressPrompt prompt) =>
        ArchiveDialogs.PromptCompressAsync(prompt, VelaUiHost.MainSession);

    private static Task<string?> PromptArchivePasswordAsync(ArchivePasswordPrompt prompt) =>
        ArchiveDialogs.PromptPasswordAsync(prompt, VelaUiHost.MainSession);

    private static Task<ArchiveConflictChoice> ResolveArchiveConflictAsync(ArchiveConflict conflict) =>
        ArchiveDialogs.PromptConflictAsync(conflict, VelaUiHost.MainSession);

    private static async Task ShowArchiveToolMissingAsync(string tool, string? installCommand)
    {
        string title = Strings.Format("Sftp_ArchiveToolMissingTitle", tool);
        if (installCommand is null)
        {
            await MessageDialog.ShowMessageAsync(
                title,
                Strings.Format("Sftp_ArchiveToolMissingBodyGeneric", tool),
                MessageDialogKind.Warning,
                owner: VelaUiHost.MainSession);
            return;
        }
        bool copy = await MessageDialog.ConfirmAsync(
            title,
            Strings.Format("Sftp_ArchiveToolMissingBody", tool, installCommand),
            confirmText: Strings.Get("Sftp_CopyInstallCommand"),
            cancelText: Strings.Get("Close"),
            kind: MessageDialogKind.Warning,
            owner: VelaUiHost.MainSession);
        if (copy)
        {
            await CopyToClipboardAsync(installCommand);
        }
    }

    private static async Task CopyToClipboardAsync(string text)
    {
        if (VelaUiHost.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private static async Task PromptConfigureEditorAsync()
    {
        bool openSettings = await MessageDialog.ConfirmAsync(
            Strings.Get("Sftp_NoEditorTitle"),
            Strings.Get("Sftp_NoEditorBody"),
            confirmText: Strings.Get("Sftp_OpenSettings"),
            kind: MessageDialogKind.Info,
            owner: VelaUiHost.MainSession);
        if (!openSettings)
        {
            return;
        }
        if (VelaUiHost.Services?.GetService<SettingsViewModel>() is { } settingsVm)
        {
            settingsVm.SelectSection(SettingsSectionKey.Transfer);
        }
        VelaUiHost.MainViewModel?.OpenSettingsCommand.Execute().Subscribe(_ => { }, _ => { });
    }

    private static Task ShowRemoteSearchAsync(FileBrowserViewModel vm, string? root)
    {
        if (vm.RemoteSearch is not { } service)
        {
            return Task.CompletedTask;
        }
        OpenSearchWindows.RemoveAll(w => !w.IsOpen);
        RemoteSearchWindow? existing = OpenSearchWindows.FirstOrDefault(w => ReferenceEquals(w.ViewModel?.Pane, vm));
        if (existing is not null)
        {
            if (root is not null && existing.ViewModel is { } existingVm)
            {
                existingVm.Root = root;
            }
            existing.Activate();
            return Task.CompletedTask;
        }

        var model = new RemoteSearchViewModel(service, vm);
        if (root is not null)
        {
            model.Root = root;
        }
        var searchWindow = new RemoteSearchWindow(model);
        OpenSearchWindows.Add(searchWindow);
        void OnPaneDetached(object? sender, EventArgs e) => VelaUiDispatcher.Post(searchWindow.Close);
        vm.Detached += OnPaneDetached;
        searchWindow.Closed += () =>
        {
            vm.Detached -= OnPaneDetached;
            OpenSearchWindows.Remove(searchWindow);
        };
        searchWindow.Show(VelaUiHost.MainSession);
        return Task.CompletedTask;
    }

    private static Task OpenInBuiltInEditorAsync(
        RemoteFileInfoViewModel file,
        string localPath,
        Func<Task> uploadAsync)
    {
        Encoding sessionEncoding = VelaUiHost.MainViewModel?.ActiveSessionEncoding ?? Encoding.UTF8;
        var editor = new RemoteFileEditorView(file.Name, file.FullPath, localPath, uploadAsync, sessionEncoding);
        editor.Show(VelaUiHost.MainSession);
        return Task.CompletedTask;
    }

    // ── 文件属性弹窗（基本信息 + 属主/属组 + rwx 权限矩阵 + 八进制同步） ────

    private static async Task<FilePropertiesChange?> ShowFilePropertiesAsync(
        RemoteFileInfoViewModel file,
        RemoteOwnerChoices? ownerChoices)
    {
        var form = new FilePropertiesForm(file, ownerChoices);
        bool confirmed = await MessageDialog.ShowCustomAsync(
            Strings.Properties,
            form,
            confirmText: Strings.OK,
            cancelText: Strings.Cancel,
            kind: MessageDialogKind.Info,
            width: 480,
            height: 490,
            owner: VelaUiHost.MainSession);
        if (!confirmed)
        {
            return null;
        }
        return form.BuildChange();
    }

    private sealed class FilePropertiesForm : ArcComponentBase
    {
        protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ArcConfigProvider? config) { }

        private readonly RemoteFileInfoViewModel _file;
        private readonly RemoteOwnerChoices? _ownerChoices;
        private readonly bool[] _flags = new bool[9];
        private readonly short _initialMode;
        private readonly ArcScopedState<string> _octal = new("000");
        private readonly ArcScopedState<string> _ownerText = new(string.Empty);
        private readonly ArcScopedState<string> _groupText = new(string.Empty);
        private readonly ArcScopedState<int> _rev = new(0);
        private readonly List<NodeId> _labelNodes = [];
        private readonly List<NodeId> _valueNodes = [];
        private NodeId _chmodEchoNode = NodeId.None;
        private bool _syncing;

        public FilePropertiesForm(RemoteFileInfoViewModel file, RemoteOwnerChoices? ownerChoices)
        {
            _file = file;
            _ownerChoices = ownerChoices;
            _ownerText.Value = file.Owner ?? string.Empty;
            _groupText.Value = file.Group ?? string.Empty;

            string perms = file.Permissions ?? string.Empty;
            if (perms.Length == 10)
            {
                for (int i = 0; i < 9; i++)
                {
                    _flags[i] = perms[i + 1] != '-';
                }
            }
            _initialMode = CurrentMode();
            _octal.Value = $"{_initialMode:000}";
        }

        public FilePropertiesChange BuildChange()
        {
            short newMode = CurrentMode();
            string? changedOwner = _ownerChoices is null ? null : DiffText(_ownerText.Peek(), _file.Owner);
            string? changedGroup = _ownerChoices is null ? null : DiffText(_groupText.Peek(), _file.Group);
            return new FilePropertiesChange(
                newMode == _initialMode ? null : newMode,
                changedOwner,
                changedGroup);
        }

        private static string? DiffText(string current, string original)
        {
            string trimmed = current.Trim();
            return trimmed.Length == 0 || string.Equals(trimmed, original, StringComparison.Ordinal) ? null : trimmed;
        }

        private short CurrentMode()
        {
            short mode = 0;
            for (int g = 0; g < 3; g++)
            {
                int digit = (_flags[g * 3] ? 4 : 0)
                    + (_flags[(g * 3) + 1] ? 2 : 0)
                    + (_flags[(g * 3) + 2] ? 1 : 0);
                mode = (short)((mode * 10) + digit);
            }
            return mode;
        }

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            AttachArena(ctx.Arena);
            _octal.Attach(ref disposables);
            _ownerText.Attach(ref disposables);
            _groupText.Attach(ref disposables);
            _rev.Attach(ref disposables);

            NodeArena arena = ctx.Arena;
            NodeId root = arena.CreateNode(ElementTag.Div);
            arena.SetFlexDirection(root, FlexDirection.Column);
            arena.SetGap(root, 12f);

            // 头部：文件名
            NodeId headerText = arena.CreateNode(ElementTag.Text);
            arena.SetText(headerText, _file.Name);
            arena.SetFontSize(headerText, 13f);
            arena.SetFontWeight(headerText, 600);
            arena.AppendChild(root, headerText);
            _valueNodes.Add(headerText);

            // 基本信息行
            string typeText = _file.IsSymbolicLink
                ? Strings.Get("Sftp_SymlinkType")
                : _file.IsDirectory ? Strings.Folder : Strings.File;
            AddInfoRow(arena, root, Strings.FileType, typeText);
            AddInfoRow(arena, root, Strings.FilePath, _file.FullPath);
            if (!string.IsNullOrEmpty(_file.LinkTarget))
            {
                AddInfoRow(arena, root, Strings.Get("Sftp_LinkTarget"), _file.LinkTarget);
            }
            AddInfoRow(arena, root, Strings.Size, _file.FormattedSize);
            AddInfoRow(arena, root, Strings.Modified, _file.FormattedModifiedTime);

            if (_ownerChoices is null)
            {
                AddInfoRow(arena, root, Strings.PermissionOwner, _file.Owner);
                AddInfoRow(arena, root, Strings.PermissionGroup, _file.Group);
            }
            else
            {
                AddEditableRow(arena, root, Strings.PermissionOwner, _ownerText, Strings.Get("Sftp_OwnerPlaceholder"), ref disposables);
                AddEditableRow(arena, root, Strings.PermissionGroup, _groupText, Strings.Get("Sftp_GroupPlaceholder"), ref disposables);
            }

            // 权限矩阵
            string[] colHeaders = [Strings.PermissionRead, Strings.PermissionWrite, Strings.PermissionExecute];
            string[] rowHeaders = [Strings.PermissionOwner, Strings.PermissionGroup, Strings.PermissionOthers];

            NodeId matrix = arena.CreateNode(ElementTag.Div);
            arena.SetFlexDirection(matrix, FlexDirection.Column);
            arena.SetGap(matrix, 6f);
            arena.AppendChild(root, matrix);

            NodeId headRow = arena.CreateNode(ElementTag.Div);
            arena.SetFlexDirection(headRow, FlexDirection.Row);
            arena.SetAlignItems(headRow, AlignItems.Center);
            arena.AppendChild(matrix, headRow);

            NodeId permLbl = arena.CreateNode(ElementTag.Text);
            arena.SetText(permLbl, Strings.Permissions);
            arena.SetWidth(permLbl, LayoutValue.Px(96f));
            arena.SetFontSize(permLbl, 12f);
            arena.AppendChild(headRow, permLbl);
            _labelNodes.Add(permLbl);

            for (int c = 0; c < 3; c++)
            {
                NodeId colLbl = arena.CreateNode(ElementTag.Text);
                arena.SetText(colLbl, colHeaders[c]);
                arena.SetWidth(colLbl, LayoutValue.Px(78f));
                arena.SetFontSize(colLbl, 12f);
                arena.SetFontWeight(colLbl, 500);
                arena.AppendChild(headRow, colLbl);
                _valueNodes.Add(colLbl);
            }

            for (int r = 0; r < 3; r++)
            {
                NodeId row = arena.CreateNode(ElementTag.Div);
                arena.SetFlexDirection(row, FlexDirection.Row);
                arena.SetAlignItems(row, AlignItems.Center);
                arena.AppendChild(matrix, row);

                NodeId rLbl = arena.CreateNode(ElementTag.Text);
                arena.SetText(rLbl, rowHeaders[r]);
                arena.SetWidth(rLbl, LayoutValue.Px(96f));
                arena.SetFontSize(rLbl, 12f);
                arena.AppendChild(row, rLbl);
                _labelNodes.Add(rLbl);

                for (int c = 0; c < 3; c++)
                {
                    int bitIndex = (r * 3) + c;
                    NodeId cell = arena.CreateNode(ElementTag.Div);
                    arena.SetWidth(cell, LayoutValue.Px(78f));
                    arena.AppendChild(row, cell);

                    var cb = new ArcCheckbox
                    {
                        Checked = _flags[bitIndex],
                        OnChange = isChecked =>
                        {
                            _flags[bitIndex] = isChecked;
                            SyncOctalFromFlags();
                        }
                    };
                    cb.Mount(arena, cell);
                    disposables.Add(new ReactiveEffect(() =>
                    {
                        _ = _rev.Value;
                        cb.Checked = _flags[bitIndex];
                    }, ReactiveScheduler.Current));
                }
            }

            // 八进制输入行 + chmod 回显
            NodeId octalRow = arena.CreateNode(ElementTag.Div);
            arena.SetFlexDirection(octalRow, FlexDirection.Row);
            arena.SetAlignItems(octalRow, AlignItems.Center);
            arena.SetGap(octalRow, 10f);
            arena.AppendChild(root, octalRow);

            NodeId octLbl = arena.CreateNode(ElementTag.Text);
            arena.SetText(octLbl, Strings.Get("Sftp_Octal"));
            arena.SetWidth(octLbl, LayoutValue.Px(96f));
            arena.SetFontSize(octLbl, 12f);
            arena.AppendChild(octalRow, octLbl);
            _labelNodes.Add(octLbl);

            NodeId octInputHost = arena.CreateNode(ElementTag.Div);
            arena.SetWidth(octInputHost, LayoutValue.Px(90f));
            arena.AppendChild(octalRow, octInputHost);

            var octalInput = new ArcInput
            {
                Value = _octal.Peek(),
                Size = ArcControlSize.Small,
                OnChange = val =>
                {
                    _octal.Value = val.Length > 3 ? val[..3] : val;
                    SyncFlagsFromOctal(_octal.Peek());
                }
            };
            octalInput.Mount(arena, octInputHost);
            disposables.Add(new ReactiveEffect(() => octalInput.Value = _octal.Value, ReactiveScheduler.Current));

            _chmodEchoNode = arena.CreateNode(ElementTag.Text);
            arena.SetText(_chmodEchoNode, $"chmod {_octal.Peek()}");
            arena.SetFontSize(_chmodEchoNode, 12f);
            arena.AppendChild(octalRow, _chmodEchoNode);

            disposables.Add(new ReactiveEffect(() =>
            {
                string oct = _octal.Value;
                if (arena.IsAlive(_chmodEchoNode))
                {
                    arena.SetText(_chmodEchoNode, $"chmod {oct}");
                }
            }, ReactiveScheduler.Current));

            ApplyTokenColors(arena);
            BindConfigThemeIfPresent(arena, root, ref disposables);
            return root;
        }

        private void AddInfoRow(NodeArena arena, NodeId parent, string label, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }
            NodeId row = arena.CreateNode(ElementTag.Div);
            arena.SetFlexDirection(row, FlexDirection.Row);
            arena.SetAlignItems(row, AlignItems.Center);
            arena.SetGap(row, 8f);
            arena.AppendChild(parent, row);

            NodeId lbl = arena.CreateNode(ElementTag.Text);
            arena.SetText(lbl, label);
            arena.SetWidth(lbl, LayoutValue.Px(96f));
            arena.SetFontSize(lbl, 12f);
            arena.AppendChild(row, lbl);
            _labelNodes.Add(lbl);

            NodeId val = arena.CreateNode(ElementTag.Text);
            arena.SetText(val, value);
            arena.SetFlexGrow(val, 1f);
            arena.SetFontSize(val, 12f);
            arena.AppendChild(row, val);
            _valueNodes.Add(val);
        }

        private void AddEditableRow(
            NodeArena arena,
            NodeId parent,
            string label,
            ArcScopedState<string> state,
            string placeholder,
            ref DisposableBag disposables)
        {
            NodeId row = arena.CreateNode(ElementTag.Div);
            arena.SetFlexDirection(row, FlexDirection.Row);
            arena.SetAlignItems(row, AlignItems.Center);
            arena.SetGap(row, 8f);
            arena.AppendChild(parent, row);

            NodeId lbl = arena.CreateNode(ElementTag.Text);
            arena.SetText(lbl, label);
            arena.SetWidth(lbl, LayoutValue.Px(96f));
            arena.SetFontSize(lbl, 12f);
            arena.AppendChild(row, lbl);
            _labelNodes.Add(lbl);

            NodeId host = arena.CreateNode(ElementTag.Div);
            arena.SetFlexGrow(host, 1f);
            arena.AppendChild(row, host);

            var input = new ArcInput
            {
                Value = state.Peek(),
                Placeholder = placeholder,
                Size = ArcControlSize.Small,
                OnChange = value => state.Value = value,
            };
            input.Mount(arena, host);
            disposables.Add(new ReactiveEffect(() => input.Value = state.Value, ReactiveScheduler.Current));
        }

        private void SyncOctalFromFlags()
        {
            if (_syncing)
            {
                return;
            }
            _syncing = true;
            _octal.Value = $"{CurrentMode():000}";
            _syncing = false;
        }

        private void SyncFlagsFromOctal(string text)
        {
            if (_syncing || text.Length != 3)
            {
                return;
            }
            _syncing = true;
            for (int g = 0; g < 3; g++)
            {
                if (text[g] is < '0' or > '7')
                {
                    continue;
                }
                int digit = text[g] - '0';
                _flags[g * 3] = (digit & 4) != 0;
                _flags[(g * 3) + 1] = (digit & 2) != 0;
                _flags[(g * 3) + 2] = (digit & 1) != 0;
            }
            _rev.Value = _rev.Peek() + 1;
            _syncing = false;
        }

        private void ApplyTokenColors(NodeArena arena)
        {
            var tokens = VelaUiHost.ThemeState.Tokens.Value;
            foreach (NodeId node in _labelNodes)
            {
                if (arena.IsAlive(node))
                {
                    arena.SetTextColor(node, tokens.TextMuted);
                }
            }
            foreach (NodeId node in _valueNodes)
            {
                if (arena.IsAlive(node))
                {
                    arena.SetTextColor(node, tokens.TextPrimary);
                }
            }
            if (!_chmodEchoNode.IsNone && arena.IsAlive(_chmodEchoNode))
            {
                arena.SetTextColor(_chmodEchoNode, tokens.Accent);
            }
        }
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
