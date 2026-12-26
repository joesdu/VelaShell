using ReactiveUI.Primitives;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using VelaShell.Controls.Themes;
using VelaShell.Core.Archives;
using VelaShell.Core.Resources;
using VelaShell.Core.Sftp;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Emulation;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>进程内跨栏本地拖拽载荷。</summary>
internal sealed record LocalDragPayload(IReadOnlyList<string> LocalPaths);

/// <summary>本地文件面板视图，含面包屑、上下文菜单、矩形框选、键入定位与跨面板拖放。</summary>
public partial class LocalFilePaneView
{
    private const double RowHeightPx = 28d;

    private readonly ArcScopedState<int> _rev = new(0);
    private readonly ArcScopedState<bool> _contextMenuOpen = new(false);
    private readonly ArcScopedState<float> _contextMenuX = new(0f);
    private readonly ArcScopedState<float> _contextMenuY = new(0f);
    private readonly ArcScopedState<IReadOnlyList<ArcMenuItem>> _contextMenuItems = new(Array.Empty<ArcMenuItem>());

    private LocalFilePaneViewModel? _observedVm;
    private IReadOnlyList<LocalFileEntry>? _cachedEntries;
    private NodeId _rootNode = NodeId.None;
    private NodeId _listNode = NodeId.None;
    private NodeId _marqueeNode = NodeId.None;
    private NodeId _filterWrapNode = NodeId.None;
    private double _scrollOffsetY;
    private int _selectionAnchorIndex = -1;
    private MarqueeSelection? _marquee;
    private TypeAheadSelection? _typeAhead;

    /// <summary>初始化本地文件面板视图。</summary>
    public LocalFilePaneView() { }

    /// <summary>使用指定的本地文件栏视图模型初始化视图。</summary>
    public LocalFilePaneView(LocalFilePaneViewModel viewModel) => ViewModel = viewModel;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public LocalFilePaneViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal bool IsDirectoryLoading { get { _ = _rev.Value; return ViewModel?.IsDirectoryLoading == true; } }
    internal bool IsFilterOpen { get { _ = _rev.Value; return ViewModel?.IsFilterOpen == true; } }
    internal string FilterText { get { _ = _rev.Value; return ViewModel?.FilterText ?? string.Empty; } }
    internal bool CanGoBack { get { _ = _rev.Value; return ViewModel?.CanGoBack == true; } }
    internal bool CanGoForward { get { _ = _rev.Value; return ViewModel?.CanGoForward == true; } }
    internal string NameSortGlyph { get { _ = _rev.Value; return ViewModel?.NameSortGlyph ?? string.Empty; } }
    internal string SizeSortGlyph { get { _ = _rev.Value; return ViewModel?.SizeSortGlyph ?? string.Empty; } }
    internal string ModifiedSortGlyph { get { _ = _rev.Value; return ViewModel?.ModifiedSortGlyph ?? string.Empty; } }
    internal string? ErrorMessage { get { _ = _rev.Value; return ViewModel?.ErrorMessage; } }
    internal bool IsArchiveBusy { get { _ = _rev.Value; return ViewModel?.IsArchiveBusy == true; } }
    internal string ArchiveBusyText { get { _ = _rev.Value; return ViewModel?.ArchiveBusyText ?? string.Empty; } }

    internal bool ContextMenuOpen => _contextMenuOpen.Value;
    internal float ContextMenuX => _contextMenuX.Value;
    internal float ContextMenuY => _contextMenuY.Value;
    internal IReadOnlyList<ArcMenuItem> ContextMenuItems => _contextMenuItems.Value;

    internal static string FilterPlaceholder => LocalizedStrings.Instance["Sftp_FilterPlaceholder"];
    internal static string FilterToggleTip => LocalizedStrings.Instance["Sftp_FilterToggle"];
    internal static string BackTip => LocalizedStrings.Instance["Sftp_BackLocalPane"];
    internal static string ForwardTip => LocalizedStrings.Instance["Sftp_ForwardLocalPane"];
    internal static string GoUpTip => LocalizedStrings.Instance["Sftp_GoUpLocalPane"];
    internal static string RefreshTip => LocalizedStrings.Instance["Sftp_RefreshLocalPane"];
    internal static string FileNameHeader => LocalizedStrings.Instance["FileName"];
    internal static string SizeHeader => LocalizedStrings.Instance["Size"];
    internal static string ModifiedHeader => LocalizedStrings.Instance["Modified"];
    internal static string CancelText => LocalizedStrings.Instance["Cancel"];

    private VelaThemeState PaneTheme => MountedArena is { } arena && VelaThemeState.TryGet(arena) is { } state
        ? state : VelaUiHost.ThemeState;

    internal static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    internal static ColorRgba TertiaryColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;
    internal static ColorRgba FolderIconColor => VelaUiHost.ThemeState.Tokens.Value.FileFolderIcon;

    internal IReadOnlyList<LocalFileEntry> Entries
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel?.Entries is not { } list)
            {
                return Array.Empty<LocalFileEntry>();
            }
            return _cachedEntries ??= list.ToArray();
        }
    }

    internal IReadOnlyList<ArcSelectOption<int>> RootOptions
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel?.Roots is not { } roots || roots.Count == 0)
            {
                return Array.Empty<ArcSelectOption<int>>();
            }
            var options = new ArcSelectOption<int>[roots.Count];
            for (int i = 0; i < roots.Count; i++)
            {
                options[i] = new ArcSelectOption<int>(i, roots[i].DisplayName, Disabled: !roots[i].IsAccessible);
            }
            return options;
        }
    }

    internal int SelectedRootIndex
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel is not { SelectedRoot: { } selected } vm)
            {
                return -1;
            }
            for (int i = 0; i < vm.Roots.Count; i++)
            {
                if (ReferenceEquals(vm.Roots[i], selected))
                {
                    return i;
                }
            }
            return -1;
        }
    }

    internal bool IsEntrySelected(LocalFileEntry entry)
    {
        _ = _rev.Value;
        return ViewModel?.SelectedEntries.Contains(entry) == true;
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
        _contextMenuOpen.Attach(ref disposables);
        _contextMenuX.Attach(ref disposables);
        _contextMenuY.Attach(ref disposables);
        _contextMenuItems.Attach(ref disposables);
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
                itemCount: () => ViewModel?.Entries.Count ?? 0,
                rowHeight: () => RowHeightPx,
                scrollOffsetY: () => _scrollOffsetY,
                applySelection: ApplyMarqueeSelection,
                canStart: e => !MarqueeSelection.IsDndSurface(MountedArena, e.Target),
                setScrollOffsetY: SetListScrollOffsetY,
                maxScrollOffsetY: () => Math.Max(0d, ((ViewModel?.Entries.Count ?? 0) * RowHeightPx) - GetListViewportHeight()));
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
                    var names = new string?[vm.Entries.Count];
                    for (int i = 0; i < vm.Entries.Count; i++)
                    {
                        LocalFileEntry entry = vm.Entries[i];
                        names[i] = entry.IsParentEntry ? null : entry.Name;
                    }
                    return names;
                },
                currentIndexProvider: GetFirstSelectedIndex,
                revealIndex: SelectAndRevealIndex);
            disposables.Add(_typeAhead);
        }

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

    private void BindViewModel(LocalFilePaneViewModel? next)
    {
        if (ReferenceEquals(_observedVm, next))
        {
            return;
        }
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged -= OnVmPropertyChanged;
            _observedVm.Entries.CollectionChanged -= OnCollectionChanged;
            _observedVm.SelectedEntries.CollectionChanged -= OnCollectionChanged;
            _observedVm.Roots.CollectionChanged -= OnCollectionChanged;
        }
        _observedVm = next;
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged += OnVmPropertyChanged;
            _observedVm.Entries.CollectionChanged += OnCollectionChanged;
            _observedVm.SelectedEntries.CollectionChanged += OnCollectionChanged;
            _observedVm.Roots.CollectionChanged += OnCollectionChanged;

            _observedVm.ConfirmDelete = ConfirmAsync;
            _observedVm.PromptForText = PromptForTextAsync;
            _observedVm.OpenLocalFile = OpenLocalFileAsync;
            _observedVm.OpenLocalPath = OpenLocalPathAsync;
            _observedVm.ConfirmReplaceArchive = ConfirmReplaceArchiveAsync;
            _observedVm.PromptCompress = PromptCompressAsync;
            _observedVm.PromptArchivePassword = PromptArchivePasswordAsync;
            _observedVm.ResolveArchiveConflict = ResolveArchiveConflictAsync;
            _observedVm.ShowArchiveToolMissing = ShowArchiveToolMissingAsync;
        }
        _selectionAnchorIndex = -1;
        _cachedEntries = null;
        _typeAhead?.Reset();
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LocalFilePaneViewModel.CurrentPath))
        {
            _typeAhead?.Reset();
            VelaUiDispatcher.Post(() => SetListScrollOffsetY(0d));
        }
        BumpRevision();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (ReferenceEquals(sender, _observedVm?.Entries))
        {
            _cachedEntries = null;
        }
        BumpRevision();
    }
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void FocusList() => ListBoxFocus.FocusSelectedOrFirstRow(
        MountedArena,
        VelaUiHost.MainContext?.Focus,
        _listNode,
        GetFirstSelectedIndex());

    private double GetListViewportHeight()
    {
        if (MountedArena is { } arena && !_listNode.IsNone && arena.IsAlive(_listNode))
        {
            return arena.GetBoxModel(_listNode).BorderBox.Height;
        }
        return 300d;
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
        if (ViewModel is not { } vm || vm.SelectedEntries.Count == 0)
        {
            return -1;
        }
        LocalFileEntry first = vm.SelectedEntries[0];
        for (int i = 0; i < vm.Entries.Count; i++)
        {
            if (ReferenceEquals(vm.Entries[i], first))
            {
                return i;
            }
        }
        return -1;
    }

    private void SelectAndRevealIndex(int index)
    {
        if (ViewModel is not { } vm || index < 0 || index >= vm.Entries.Count)
        {
            return;
        }
        LocalFileEntry entry = vm.Entries[index];
        DragSelectionResolver.SynchronizeSelection(vm.SelectedEntries, [entry]);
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
        var target = new List<LocalFileEntry>();
        if (additive)
        {
            foreach (LocalFileEntry existing in vm.SelectedEntries)
            {
                if (!existing.IsParentEntry)
                {
                    target.Add(existing);
                }
            }
        }
        foreach (int idx in indices)
        {
            if (idx >= 0 && idx < vm.Entries.Count && !vm.Entries[idx].IsParentEntry)
            {
                LocalFileEntry entry = vm.Entries[idx];
                if (!target.Contains(entry))
                {
                    target.Add(entry);
                }
            }
        }
        DragSelectionResolver.SynchronizeSelection(vm.SelectedEntries, target);
        BumpRevision();
    }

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
            vm.BeginPathEdit();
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
            case FilePaneKeyAction.Rename when vm.SelectedEntries is [{ IsParentEntry: false } entry]:
                vm.RenameCommand.Execute(entry).Subscribe(_ => { }, _ => { });
                e.PreventDefault();
                e.StopPropagation();
                return;
            case FilePaneKeyAction.Delete:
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
            if (key == TerminalKey.Enter && vm.SelectedEntries is [{ IsDirectory: true } folder])
            {
                e.PreventDefault();
                e.StopPropagation();
                vm.ActivateCommand.Execute(folder).Subscribe(_ => { }, _ => { });
                return;
            }
            if (key == TerminalKey.Up && vm.Entries.Count > 0)
            {
                int next = Math.Max(0, GetFirstSelectedIndex() - 1);
                SelectAndRevealIndex(next);
                e.PreventDefault();
                e.StopPropagation();
                return;
            }
            if (key == TerminalKey.Down && vm.Entries.Count > 0)
            {
                int current = GetFirstSelectedIndex();
                int next = current < 0 ? 0 : Math.Min(vm.Entries.Count - 1, current + 1);
                SelectAndRevealIndex(next);
                e.PreventDefault();
                e.StopPropagation();
            }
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
            VelaUiDispatcher.Post(FocusFilterInput);
        }
    }

    private void FocusFilterInput()
    {
        if (MountedArena is not { } arena || _filterWrapNode.IsNone || !arena.IsAlive(_filterWrapNode))
        {
            return;
        }
        NodeId inputNode = FindDescendantInput(arena, _filterWrapNode);
        if (!inputNode.IsNone)
        {
            VelaUiHost.MainContext?.Focus.Focus(inputNode);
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

    private void HandleRootSelectChange(int index)
    {
        if (ViewModel is not { } vm || index < 0 || index >= vm.Roots.Count)
        {
            return;
        }
        LocalRootEntry root = vm.Roots[index];
        if (!root.IsAccessible || ReferenceEquals(root, vm.SelectedRoot))
        {
            return;
        }
        vm.SwitchRootCommand.Execute(root).Subscribe(_ => { }, _ => { });
    }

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
    private void HandleSortClick(string col) => ViewModel?.SortCommand.Execute(col).Subscribe(_ => { }, _ => { });
    private void HandleCancelArchiveClick() => ViewModel?.CancelArchiveCommand.Execute().Subscribe(_ => { }, _ => { });

    // ── 行选择、双击与右键菜单 ────────────────────────────────────────────────

    private void HandleListPointerDown(RoutedEvent e)
    {
        if (e.PointerButton == 2 && ViewModel is { } vm)
        {
            OpenContextMenu(vm, e.PointerX, e.PointerY);
            e.StopPropagation();
        }
    }

    private void HandleRowPointerDown(LocalFileEntry entry, RoutedEvent e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        int idx = vm.Entries.IndexOf(entry);
        if (e.PointerButton == 2)
        {
            if (!entry.IsParentEntry && !vm.SelectedEntries.Contains(entry))
            {
                DragSelectionResolver.SynchronizeSelection(vm.SelectedEntries, [entry]);
                _selectionAnchorIndex = idx;
                BumpRevision();
            }
            OpenContextMenu(vm, e.PointerX, e.PointerY);
            e.StopPropagation();
            return;
        }

        if (e.PointerButton != 0)
        {
            return;
        }

        if (e.Modifiers.HasFlag(KeyModifiers.Control))
        {
            if (vm.SelectedEntries.Contains(entry))
            {
                vm.SelectedEntries.Remove(entry);
            }
            else
            {
                vm.SelectedEntries.Add(entry);
            }
            _selectionAnchorIndex = idx;
        }
        else if (e.Modifiers.HasFlag(KeyModifiers.Shift) && _selectionAnchorIndex >= 0 && idx >= 0)
        {
            int start = Math.Min(_selectionAnchorIndex, idx);
            int end = Math.Max(_selectionAnchorIndex, idx);
            var range = new List<LocalFileEntry>(end - start + 1);
            for (int i = start; i <= end; i++)
            {
                if (!vm.Entries[i].IsParentEntry)
                {
                    range.Add(vm.Entries[i]);
                }
            }
            DragSelectionResolver.SynchronizeSelection(vm.SelectedEntries, range);
        }
        else if (!vm.SelectedEntries.Contains(entry))
        {
            DragSelectionResolver.SynchronizeSelection(vm.SelectedEntries, [entry]);
            _selectionAnchorIndex = idx;
        }
        BumpRevision();
    }

    private void HandleRowDoubleClick(LocalFileEntry entry, RoutedEvent e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        e.StopPropagation();
        if (entry.IsDirectory)
        {
            vm.ActivateCommand.Execute(entry).Subscribe(_ => { }, _ => { });
            return;
        }
        vm.OpenItemCommand.Execute(entry).Subscribe(_ => { }, _ => { });
    }

    private void HandleContextMenuOpenChange(bool open) => _contextMenuOpen.Value = open;

    private void OpenContextMenu(LocalFilePaneViewModel vm, float x, float y)
    {
        vm.RefreshArchiveMenu();
        var items = new List<ArcMenuItem>
        {
            new("refresh", LocalizedStrings.Instance["Refresh"], ArcIconName.RefreshCw, OnSelect: () => vm.RefreshCommand.Execute().Subscribe(_ => { }, _ => { })),
            ArcMenuItem.Separator("sep-1"),
            new("open", LocalizedStrings.Instance["Sftp_Open"], ArcIconName.FileText, OnSelect: () => vm.OpenItemCommand.Execute().Subscribe(_ => { }, _ => { })),
            new("open-dir", LocalizedStrings.Instance["Local_OpenContainingDirectory"], ArcIconName.FolderOpen, OnSelect: () => vm.OpenContainingDirectoryCommand.Execute().Subscribe(_ => { }, _ => { })),
            new("upload", LocalizedStrings.Instance["Upload"], ArcIconName.Upload, OnSelect: () => vm.UploadSelectedCommand.Execute().Subscribe(_ => { }, _ => { })),
        };

        if (vm.IsCompressMenuVisible)
        {
            items.Add(ArcMenuItem.Separator("sep-archive"));
            bool canCompress = vm.CanCompressSelection;
            var compressItems = new List<ArcMenuItem>(5)
            {
                new("zip", LocalizedStrings.Instance["Sftp_CompressZip"], ArcIconName.Archive, Disabled: !canCompress, OnSelect: () => vm.CompressZipCommand.Execute().Subscribe(_ => { }, _ => { })),
                new("tar", LocalizedStrings.Instance["Sftp_CompressTar"], ArcIconName.Archive, Disabled: !canCompress, OnSelect: () => vm.CompressTarCommand.Execute().Subscribe(_ => { }, _ => { })),
                new("targz", LocalizedStrings.Instance["Sftp_CompressTarGz"], ArcIconName.Archive, Disabled: !canCompress, OnSelect: () => vm.CompressTarGzCommand.Execute().Subscribe(_ => { }, _ => { })),
                new("tarzst", LocalizedStrings.Instance["Sftp_CompressTarZst"], ArcIconName.Archive, Disabled: !canCompress, OnSelect: () => vm.CompressTarZstCommand.Execute().Subscribe(_ => { }, _ => { })),
            };
            if (vm.CanCompressRar)
            {
                compressItems.Add(new("rar", LocalizedStrings.Instance["Local_CompressRar"], ArcIconName.Archive, Disabled: !canCompress, OnSelect: () => vm.CompressRarCommand.Execute().Subscribe(_ => { }, _ => { })));
            }
            items.Add(ArcMenuItem.Submenu("compress-to", LocalizedStrings.Instance["Sftp_CompressTo"], compressItems, icon: ArcIconName.Archive, disabled: !canCompress));
        }

        if (vm.CanExtractSelection)
        {
            items.Add(new("ext-here", LocalizedStrings.Instance["Sftp_ExtractHere"], ArcIconName.FolderOpen, OnSelect: () => vm.ExtractHereCommand.Execute().Subscribe(_ => { }, _ => { })));
            items.Add(new("ext-named", LocalizedStrings.Instance["Sftp_ExtractToNamedFolder"], ArcIconName.Folder, OnSelect: () => vm.ExtractToNamedFolderCommand.Execute().Subscribe(_ => { }, _ => { })));
            items.Add(new("ext-to", LocalizedStrings.Instance["Sftp_ExtractTo"], ArcIconName.FolderOpen, OnSelect: () => vm.ExtractToCommand.Execute().Subscribe(_ => { }, _ => { })));
        }

        if (vm.CanOpenLocalTerminalHere)
        {
            items.Add(ArcMenuItem.Separator("sep-term"));
            var shellChildren = new List<ArcMenuItem>(vm.LocalShellMenuEntries.Count);
            int shellIdx = 0;
            foreach (LocalShellMenuEntry shellEntry in vm.LocalShellMenuEntries)
            {
                LocalShellMenuEntry captured = shellEntry;
                string label = string.IsNullOrEmpty(captured.Item.DefaultTag)
                    ? captured.Item.Name
                    : $"{captured.Item.Name} ({captured.Item.DefaultTag})";
                shellChildren.Add(new(
                    $"term-{shellIdx++}",
                    label,
                    OnSelect: () =>
                    {
                        if (captured.Command.CanExecute(captured.Item.Shell))
                        {
                            captured.Command.Execute(captured.Item.Shell);
                        }
                    }));
            }
            items.Add(ArcMenuItem.Submenu("open-term-here", LocalizedStrings.Instance["Local_OpenTerminalHere"], shellChildren, icon: ArcIconName.Terminal));
        }

        items.Add(ArcMenuItem.Separator("sep-edit"));
        items.Add(new("rename", LocalizedStrings.Instance["Rename"], ArcIconName.Pencil, OnSelect: () => vm.RenameCommand.Execute().Subscribe(_ => { }, _ => { })));
        items.Add(ArcMenuItem.Separator("sep-new"));
        items.Add(new("new-dir", LocalizedStrings.Instance["NewFolder"], ArcIconName.Folder, OnSelect: () => vm.NewFolderCommand.Execute().Subscribe(_ => { }, _ => { })));
        items.Add(new("new-file", LocalizedStrings.Instance["NewFile"], ArcIconName.FilePlus, OnSelect: () => vm.NewFileCommand.Execute().Subscribe(_ => { }, _ => { })));
        items.Add(ArcMenuItem.Separator("sep-del"));
        items.Add(new("delete", LocalizedStrings.Instance["Delete"], ArcIconName.Trash2, Danger: true, OnSelect: () => vm.DeleteSelectedCommand.Execute().Subscribe(_ => { }, _ => { })));

        _contextMenuItems.Value = items;
        _contextMenuX.Value = x;
        _contextMenuY.Value = y;
        _contextMenuOpen.Value = true;
    }

    // ── 跨面板拖放（本地 → 远端 & 远端 → 本地） ───────────────────────────────

    private void HandleRowDragStart(LocalFileEntry entry, RoutedEvent e)
    {
        if (entry.IsParentEntry || ViewModel is not { } vm || e.DataTransfer is not { } dt)
        {
            e.PreventDefault();
            return;
        }
        IReadOnlyList<LocalFileEntry> selected = vm.SelectedEntries.Contains(entry)
            ? vm.SelectedEntries.Where(x => !x.IsParentEntry).ToArray()
            : [entry];
        string[] paths = [.. selected.Select(item => item.FullPath)];
        dt.AllowedEffects = DragDropEffect.Copy;
        dt.LocalPayload = new LocalDragPayload(paths);
        dt.SetData(DragDataTransfer.TextPlainFormat, DragDropFormats.LocalPaths + string.Join("\n", paths));
        dt.DragPreviewText = paths.Length == 1 ? entry.Name : $"{entry.Name} (+{paths.Length - 1})";
    }

    private static void HandleLocalDragOver(RoutedEvent e)
    {
        if (e.DataTransfer is not { } dt)
        {
            return;
        }
        bool isRemote = dt.LocalPayload is RemoteDragPayload
            || (dt.TryGetData(DragDataTransfer.TextPlainFormat, out string text)
                && text.StartsWith(DragDropFormats.RemotePaths, StringComparison.Ordinal));
        if (isRemote)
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

    private void HandleLocalDrop(RoutedEvent e)
    {
        if (ViewModel is not { } vm || e.DataTransfer is not { } dt)
        {
            return;
        }
        if (dt.LocalPayload is RemoteDragPayload remotePayload && remotePayload.Entries.Count > 0)
        {
            e.PreventDefault();
            e.StopPropagation();
            FireAndForget.Run(async () =>
            {
                try
                {
                    await remotePayload.Source.DownloadRemoteEntriesAsync(remotePayload.Entries, vm.CurrentPath);
                    await vm.RefreshAsync();
                }
                catch (FileNotFoundException)
                {
                    remotePayload.Source.RefreshCommand.Execute().Subscribe(_ => { }, _ => { });
                }
            });
        }
    }

    // ── VM 对话框与系统调用委托 ───────────────────────────────────────────────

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
        string title = Strings.Format("Local_ArchiveToolMissingTitle", tool);
        if (installCommand is null)
        {
            await MessageDialog.ShowMessageAsync(
                title,
                Strings.Format("Local_ArchiveToolMissingBodyGeneric", tool),
                MessageDialogKind.Warning,
                owner: VelaUiHost.MainSession);
            return;
        }
        bool copy = await MessageDialog.ConfirmAsync(
            title,
            Strings.Format("Local_ArchiveToolMissingBody", tool, installCommand),
            confirmText: Strings.Get("Sftp_CopyInstallCommand"),
            cancelText: Strings.Get("Close"),
            kind: MessageDialogKind.Warning,
            owner: VelaUiHost.MainSession);
        if (copy && VelaUiHost.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(installCommand);
        }
    }

    private static Task<string?> PromptForTextAsync(string title, string initialValue) =>
        MessageDialog.PromptAsync(title, initialValue, owner: VelaUiHost.MainSession);

    private static Task OpenLocalFileAsync(string localPath)
    {
        TryLaunchLocalPath(localPath);
        return Task.CompletedTask;
    }

    private static async Task OpenLocalPathAsync(string localPath)
    {
        if (!File.Exists(localPath) && !Directory.Exists(localPath))
        {
            throw new FileNotFoundException(localPath, localPath);
        }
        if (await FileManagerReveal.TryRevealAsync(localPath))
        {
            return;
        }
        string directory = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(localPath)) ?? localPath;
        if (!TryLaunchLocalPath(directory))
        {
            throw new IOException(directory);
        }
    }

    private static bool TryLaunchLocalPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
