using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Core.Models;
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

/// <summary>连接级本地 ↔ 远程目录收藏管理窗口。</summary>
public partial class DirectoryBookmarksWindow
{
    internal sealed record BookmarkRowItem(string Key, DirectoryBookmarkViewModel Bookmark, bool IsSelected);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly ArcScopedState<DirectoryBookmarkViewModel?> _selectedBookmark = new(null);
    private SftpDocumentViewModel? _viewModel;
    private bool _closed;

    /// <summary>构造无参目录收藏管理窗口。</summary>
    public DirectoryBookmarksWindow()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定 SFTP 文档视图模型构造目录收藏管理窗口。</summary>
    public DirectoryBookmarksWindow(SftpDocumentViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的 SFTP 文档视图模型。</summary>
    public SftpDocumentViewModel? ViewModel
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
        set => ViewModel = value as SftpDocumentViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开目录收藏管理窗口。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        return VelaWindowHost.OpenToolWindow(
            this,
            Strings.Get("Bookmark_Manage"),
            width: 760,
            height: 520,
            minWidth: 560f,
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

    private static string TitleText => LocalizedStrings.Instance["Bookmark_Manage"];
    private static string ManageHintText => LocalizedStrings.Instance["Bookmark_ManageHint"];
    private static string NoItemsText => LocalizedStrings.Instance["Bookmark_NoItems"];
    private static string ApplyTipText => LocalizedStrings.Instance["Bookmark_Apply"];
    private static string EditTipText => LocalizedStrings.Instance["Edit"];
    private static string DeleteTipText => LocalizedStrings.Instance["Delete"];
    private static string AddLabel => LocalizedStrings.Instance["Bookmark_Add"];

    private static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    private static ColorRgba TertiaryColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;
    private static ColorRgba DangerColor => VelaUiHost.ThemeState.Tokens.Value.Error;
    private static ColorRgba AccentForegroundColor => VelaUiHost.ThemeState.Tokens.Value.AccentForeground;

    private bool HasBookmarks
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.HasBookmarks == true;
        }
    }

    private string ErrorMessageText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.BookmarkErrorMessage ?? string.Empty;
        }
    }

    private bool HasError => !string.IsNullOrEmpty(ErrorMessageText);

    private IReadOnlyList<BookmarkRowItem> BookmarkItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Bookmarks: { Count: > 0 } bookmarks })
            {
                return [];
            }
            DirectoryBookmarkViewModel? selected = _selectedBookmark.Value;
            var items = new BookmarkRowItem[bookmarks.Count];
            for (int i = 0; i < bookmarks.Count; i++)
            {
                DirectoryBookmarkViewModel bm = bookmarks[i];
                items[i] = new BookmarkRowItem($"{bm.Id}:{i}", bm, ReferenceEquals(bm, selected));
            }
            return items;
        }
    }

    private void SelectBookmark(DirectoryBookmarkViewModel item) => _selectedBookmark.Value = item;

    private void HandleAdd() => FireAndForget.Run(async () =>
    {
        if (_viewModel is not null)
        {
            await _viewModel.AddBookmarkAsync(EditBookmarkAsync);
        }
    });

    private void HandleApply(DirectoryBookmarkViewModel item) => FireAndForget.Run(async () =>
    {
        if (_viewModel is not null)
        {
            await _viewModel.ApplyBookmarkAsync(item);
        }
    });

    private void HandleEdit(DirectoryBookmarkViewModel item) => FireAndForget.Run(async () =>
    {
        if (_viewModel is not null)
        {
            await _viewModel.EditBookmarkAsync(item, EditBookmarkAsync);
        }
    });

    private void HandleDelete(DirectoryBookmarkViewModel item) => FireAndForget.Run(async () =>
    {
        if (_viewModel is not null)
        {
            await _viewModel.DeleteBookmarkAsync(item, ConfirmDeleteAsync);
        }
    });

    private async Task<RemoteDirectoryBookmark?> EditBookmarkAsync(RemoteDirectoryBookmark initial)
    {
        var form = new BookmarkEditForm(initial);
        string title = Strings.Get(initial.Id == Guid.Empty ? "Bookmark_AddTitle" : "Bookmark_EditTitle");
        bool accepted = await MessageDialog.ShowCustomAsync(
            title,
            form,
            confirmText: Strings.Get("Save"),
            cancelText: Strings.Get("Cancel"),
            showCancel: true,
            kind: MessageDialogKind.Question,
            width: 480,
            height: 310,
            owner: WindowSession);
        return accepted ? form.BuildResult(initial.Id) : null;
    }

    private Task<bool> ConfirmDeleteAsync(string name) =>
        MessageDialog.ConfirmAsync(
            Strings.Get("Bookmark_DeleteTitle"),
            Strings.Format("Bookmark_DeleteMessage", name),
            confirmText: Strings.Get("Delete"),
            cancelText: Strings.Get("Cancel"),
            kind: MessageDialogKind.Warning,
            danger: true,
            owner: WindowSession);

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            RequestClose();
        }
    }

    private void OnViewModelDetached(object? sender, EventArgs e)
    {
        if (!_closed)
        {
            VelaUiDispatcher.Post(RequestClose);
        }
    }

    private void HandleClosed()
    {
        _closed = true;
        DetachViewModel();
    }

    private void AttachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Detached += OnViewModelDetached;
        _viewModel.Bookmarks.CollectionChanged += OnBookmarksCollectionChanged;
    }

    private void DetachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Detached -= OnViewModelDetached;
        _viewModel.Bookmarks.CollectionChanged -= OnBookmarksCollectionChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void OnBookmarksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void BumpRevision() => _vmRevision.Value = _vmRevision.Peek() + 1;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        _selectedBookmark.Attach(ref disposables);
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

    /// <summary>目录收藏新增/编辑表单（挂载在 <see cref="MessageDialog.ShowCustomAsync" /> 中）。</summary>
    private sealed class BookmarkEditForm(RemoteDirectoryBookmark initial) : ArcComponentBase
    {
        private string _name = initial.Name ?? string.Empty;
        private string _localPath = initial.LocalPath ?? string.Empty;
        private string _remotePath = initial.RemotePath ?? string.Empty;
        private NodeId _rootNode = NodeId.None;
        private readonly List<NodeId> _labelNodes = [];

        public RemoteDirectoryBookmark BuildResult(Guid id) => new()
        {
            Id = id,
            Name = _name,
            LocalPath = _localPath,
            RemotePath = _remotePath
        };

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            AttachArena(ctx.Arena);
            _rootNode = ctx.CreateElement(ElementTag.Div, "BookmarkEditForm");
            _labelNodes.Clear();

            AddField(ref ctx, ref disposables, "Bookmark_Name", _name, v => _name = v);
            AddField(ref ctx, ref disposables, "Bookmark_LocalPath", _localPath, v => _localPath = v);
            AddField(ref ctx, ref disposables, "Bookmark_RemotePath", _remotePath, v => _remotePath = v);

            BindConfigThemeIfPresent(ctx.Arena, _rootNode, ref disposables);
            return _rootNode;
        }

        private void AddField(
            ref ComponentMountContext ctx,
            ref DisposableBag disposables,
            string labelKey,
            string initialValue,
            Action<string> onChanged)
        {
            NodeId label = ctx.CreateText(_rootNode, Strings.Get(labelKey), labelKey);
            _labelNodes.Add(label);
            var input = new ArcInput
            {
                Value = initialValue,
                Size = ArcControlSize.Small,
                OnChange = onChanged
            };
            ctx.MountChild(input, _rootNode, ref disposables);
        }

        protected override void RegisterOwnStyleSheet(
            NodeArena arena,
            in ResolvedTheme theme,
            StyleSheetCache cache,
            ArcConfigProvider? config)
        {
            ArcGlobalToken token = ResolveArcToken(in theme, config, out _);
            if (!_rootNode.IsNone && arena.IsAlive(_rootNode))
            {
                StyleResolver.SetInlineStyle(arena, _rootNode, new StyleDeclaration
                {
                    IsFlexRow = false,
                    Gap = token.Space2,
                    WidthLength = CssLength.Percent(100f)
                });
            }
            for (int i = 0; i < _labelNodes.Count; i++)
            {
                NodeId lbl = _labelNodes[i];
                if (!lbl.IsNone && arena.IsAlive(lbl))
                {
                    StyleResolver.SetInlineStyle(arena, lbl, new StyleDeclaration
                    {
                        FontSize = token.TypeXS,
                        Color = token.TextSecondary
                    });
                }
            }
        }
    }
}
