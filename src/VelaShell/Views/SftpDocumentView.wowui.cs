using ReactiveUI.Primitives;
using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>独立的 SFTP 文档视图，采用左右双栏布局（本地 + 远端）。</summary>
public partial class SftpDocumentView
{
    private static readonly List<DirectorySyncWindow> OpenSyncWindows = [];
    private static readonly List<DirectoryBookmarksWindow> OpenBookmarkWindows = [];

    private readonly ArcScopedState<int> _rev = new(0);
    private readonly ArcScopedState<float> _splitRatio = new(0.5f);
    private readonly ArcScopedState<float> _splitContainerSize = new(1000f);
    private NodeId _splitNode = NodeId.None;
    private SftpDocumentViewModel? _observedVm;

    /// <summary>初始化 SFTP 文档视图。</summary>
    public SftpDocumentView() { }

    /// <summary>使用指定的 SFTP 文档视图模型初始化视图。</summary>
    public SftpDocumentView(SftpDocumentViewModel viewModel) => ViewModel = viewModel;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public SftpDocumentViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal float SplitRatio => _splitRatio.Value;
    internal float SplitContainerSizePx => _splitContainerSize.Value;
    internal LocalFilePaneViewModel? LocalFiles { get { _ = _rev.Value; return ViewModel?.LocalFiles; } }
    internal FileBrowserViewModel? RemoteFiles { get { _ = _rev.Value; return ViewModel?.RemoteFiles; } }
    internal string? CompareSummary { get { _ = _rev.Value; return ViewModel?.CompareSummary; } }
    internal string? BookmarkErrorMessage { get { _ = _rev.Value; return ViewModel?.BookmarkErrorMessage; } }

    internal static string CompareText => LocalizedStrings.Instance["Sync_CompareDirectories"];
    internal static string CompareTip => LocalizedStrings.Instance["Sync_CompareDirectoriesTip"];
    internal static string SyncText => LocalizedStrings.Instance["Sync_SynchronizeEllipsis"];
    internal static string SyncTip => LocalizedStrings.Instance["Sync_SynchronizeTip"];
    internal static string AddBookmarkText => LocalizedStrings.Instance["Bookmark_Add"];
    internal static string AddBookmarkTip => LocalizedStrings.Instance["Bookmark_AddTip"];
    internal static string BookmarkListText => LocalizedStrings.Instance["Bookmark_List"];
    internal static string BookmarkListTip => LocalizedStrings.Instance["Bookmark_ListTip"];
    internal static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;

    internal IReadOnlyList<ArcMenuItem> BookmarkMenuItems
    {
        get
        {
            _ = _rev.Value;
            return ViewModel is { } vm ? BuildBookmarkMenuItems(vm) : Array.Empty<ArcMenuItem>();
        }
    }

    /// <summary>「目录收藏」下拉菜单：每条收藏一组「应用 / 编辑 / 删除」，末尾是「管理收藏」。</summary>
    internal static IReadOnlyList<ArcMenuItem> BuildBookmarkMenuItems(SftpDocumentViewModel vm)
    {
        var items = new List<ArcMenuItem>();
        if (vm.Bookmarks.Count == 0)
        {
            items.Add(new ArcMenuItem("bm-empty", Strings.Get("Bookmark_NoItems"), Disabled: true));
        }
        else
        {
            int idx = 0;
            DirectoryBookmarkViewModel[] snapshot = vm.Bookmarks.ToArray();
            foreach (DirectoryBookmarkViewModel bookmark in snapshot)
            {
                DirectoryBookmarkViewModel captured = bookmark;
                items.Add(new ArcMenuItem(
                    Key: $"bm-apply-{idx}",
                    Label: Strings.Format("Bookmark_MenuEntry", captured.Name, captured.LocalPath, captured.RemotePath),
                    Icon: ArcIconName.Star,
                    OnSelect: () => _ = vm.ApplyBookmarkAsync(captured)));
                items.Add(new ArcMenuItem(
                    Key: $"bm-edit-{idx}",
                    Label: Strings.Format("Bookmark_EditMenu", captured.Name),
                    Icon: ArcIconName.Pencil,
                    OnSelect: () => _ = vm.EditBookmarkAsync(captured)));
                items.Add(new ArcMenuItem(
                    Key: $"bm-del-{idx}",
                    Label: Strings.Format("Bookmark_DeleteMenu", captured.Name),
                    Icon: ArcIconName.Trash2,
                    Danger: true,
                    OnSelect: () => _ = vm.DeleteBookmarkAsync(captured)));
                idx++;
                if (idx < snapshot.Length)
                {
                    items.Add(ArcMenuItem.Separator($"bm-sep-{idx}"));
                }
            }
        }
        items.Add(ArcMenuItem.Separator("bm-sep-manage"));
        items.Add(new ArcMenuItem(
            Key: "bm-manage",
            Label: Strings.Get("Bookmark_Manage"),
            Icon: ArcIconName.SlidersHorizontal,
            OnSelect: () => _ = vm.ShowBookmarkManager?.Invoke() ?? Task.CompletedTask));
        return items;
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
        _splitRatio.Attach(ref disposables);
        _splitContainerSize.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        FilePaneLayoutMemory.RestoreSplit(ratio => _splitRatio.Value = ratio);

        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() => BindViewModel(ViewModel), scheduler));
        disposables.Add(new ActionDisposable(() => BindViewModel(null)));
        if (VelaUiHost.MainSession is { } session && ReferenceEquals(session.Arena, ctx.Arena))
        {
            session.FrameRendered += OnFrameRendered;
            disposables.Add(new ActionDisposable(() => session.FrameRendered -= OnFrameRendered));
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

    private void BindViewModel(SftpDocumentViewModel? next)
    {
        if (ReferenceEquals(_observedVm, next))
        {
            return;
        }
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged -= OnVmPropertyChanged;
            _observedVm.Bookmarks.CollectionChanged -= OnBookmarksChanged;
        }
        _observedVm = next;
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged += OnVmPropertyChanged;
            _observedVm.Bookmarks.CollectionChanged += OnBookmarksChanged;
            _observedVm.ShowSyncWindow = ShowSyncWindowAsync;
            _observedVm.EditBookmarkDialog = EditBookmarkAsync;
            _observedVm.ShowBookmarkManager = ShowBookmarkManagerAsync;
            _observedVm.ConfirmBookmarkDelete = ConfirmBookmarkDeleteAsync;
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();
    private void OnBookmarksChanged(object? sender, NotifyCollectionChangedEventArgs e) => BumpRevision();

    private void OnFrameRendered(FrameMetrics _)
    {
        if (MountedArena is not { } arena || _splitNode.IsNone || !arena.IsAlive(_splitNode))
        {
            return;
        }
        float width = arena.GetBoxModel(_splitNode).BorderBox.Width;
        if (width > 0f && MathF.Abs(_splitContainerSize.Peek() - width) > 0.5f)
        {
            _splitContainerSize.Value = width;
        }
    }

    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void HandleCompareClick() => ViewModel?.CompareDirectoriesCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleOpenSyncClick() => ViewModel?.OpenSyncCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleAddBookmarkClick() => ViewModel?.AddBookmarkCommand.Execute().Subscribe(_ => { }, _ => { });

    private void HandleSplitChange(float ratio)
    {
        _splitRatio.Value = ratio;
        FilePaneLayoutMemory.SaveSplit(ratio);
    }

    private Task ShowBookmarkManagerAsync()
    {
        if (ViewModel is not { } vm)
        {
            return Task.CompletedTask;
        }
        OpenBookmarkWindows.RemoveAll(w => !w.IsOpen);
        DirectoryBookmarksWindow? existing = OpenBookmarkWindows.FirstOrDefault(w => ReferenceEquals(w.ViewModel, vm));
        if (existing is not null)
        {
            existing.Activate();
            return Task.CompletedTask;
        }
        var window = new DirectoryBookmarksWindow(vm);
        OpenBookmarkWindows.Add(window);
        window.Closed += () => OpenBookmarkWindows.Remove(window);
        window.Show(VelaUiHost.MainSession);
        return Task.CompletedTask;
    }

    private static Task<RemoteDirectoryBookmark?> EditBookmarkAsync(RemoteDirectoryBookmark initial) =>
        DirectoryBookmarkDialogs.EditAsync(initial, VelaUiHost.MainSession);

    private static Task<bool> ConfirmBookmarkDeleteAsync(string name) =>
        DirectoryBookmarkDialogs.ConfirmDeleteAsync(name, VelaUiHost.MainSession);

    private static Task ShowSyncWindowAsync(DirectorySyncViewModel sync)
    {
        OpenSyncWindows.RemoveAll(w => !w.IsOpen);
        DirectorySyncWindow? existing = OpenSyncWindows.FirstOrDefault(w => ReferenceEquals(w.ViewModel, sync));
        if (existing is not null)
        {
            existing.Activate();
            return Task.CompletedTask;
        }
        var window = new DirectorySyncWindow(sync);
        OpenSyncWindows.Add(window);
        window.Closed += () => OpenSyncWindows.Remove(window);
        window.Show(VelaUiHost.MainSession);
        return Task.CompletedTask;
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
