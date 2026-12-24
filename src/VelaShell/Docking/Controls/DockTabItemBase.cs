using System.ComponentModel;
using VelaShell.Core.Resources;
using VelaShell.Docking.Model;
using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Docking.Controls;

/// <summary>
/// 停靠标签项的公共基类（<see cref="ArcComponentBase" />）：
/// 统一实现左键激活与拖拽起手、中键关非固定标签、右键弹出 <see cref="ArcContextMenu" /> 菜单、
/// 就地重命名（#927）、固定 / 取消固定、批量关闭、水平 / 垂直拆分、窗格最大化与标签位置切换。
/// </summary>
public abstract class DockTabItemBase : ArcComponentBase
{
    private readonly ArcScopedState<bool> _isSelected = new(false);
    private readonly ArcScopedState<bool> _isDragging = new(false);
    private readonly ArcScopedState<bool> _isEditingTitle = new(false);
    private readonly ArcScopedState<string> _renameDraft = new(string.Empty);
    private readonly ArcScopedState<int> _modelRevision = new(0);

    private DockDocument? _document;
    private DockGroupControl? _owner;
    private DockWorkspace? _hookedWorkspace;
    private DockGroup? _hookedGroup;
    private NodeId _titleEditorNode = NodeId.None;
    private bool _editorGotFocus;
    private ArcContextMenu? _contextMenu;

    /// <summary>本标签承载的停靠文档。</summary>
    public DockDocument? Document
    {
        get => _document;
        set
        {
            if (ReferenceEquals(_document, value))
            {
                return;
            }
            DetachDocumentSubscriptions();
            _document = value;
            AttachDocumentSubscriptions();
            BumpModelRevision();
            SyncSelectionState();
        }
    }

    /// <summary>所属的标签组控件。</summary>
    public DockGroupControl? OwnerGroupControl
    {
        get => _owner;
        internal set
        {
            if (ReferenceEquals(_owner, value))
            {
                return;
            }
            DetachGroupSubscriptions();
            _owner = value;
            AttachGroupSubscriptions();
            SyncSelectionState();
        }
    }

    /// <summary>所属停靠工作区。</summary>
    protected DockWorkspace? Workspace => _owner?.Workspace;

    /// <summary>所属标签组。</summary>
    protected DockGroup? Group => _owner?.Group;

    /// <summary>本标签是否为所属组当前选中的标签。</summary>
    public bool IsSelected => _isSelected.Value;

    /// <summary>本标签当前是否正被拖拽。</summary>
    public bool IsDragging => _isDragging.Value;

    /// <summary>该标签页当前是否处于标题就地编辑态（#927）。</summary>
    public bool IsEditingTitle => _isEditingTitle.Value;

    /// <summary>就地重命名输入框草稿文本。</summary>
    public string RenameDraft
    {
        get => _renameDraft.Value;
        set => _renameDraft.Value = value ?? string.Empty;
    }

    /// <summary>底层文档属性版本号（供派生模板读取以建立响应式依赖）。</summary>
    protected int ModelRevision => _modelRevision.Value;

    /// <summary>显示标题（自动追踪文档标题变更）。</summary>
    protected string DisplayTitle
    {
        get
        {
            _ = _modelRevision.Value;
            return _document?.Title ?? string.Empty;
        }
    }

    /// <summary>是否已固定（自动追踪文档变更）。</summary>
    protected bool IsPinned
    {
        get
        {
            _ = _modelRevision.Value;
            return _document?.IsPinned == true;
        }
    }

    /// <summary>是否有自定义标题。</summary>
    protected bool HasCustomTitle
    {
        get
        {
            _ = _modelRevision.Value;
            return _document?.HasCustomTitle == true;
        }
    }

    /// <summary>由 <see cref="DockDragController" /> 更新拖拽态。</summary>
    internal void SetDragging(bool dragging) => _isDragging.Value = dragging;

    /// <summary>供派生类在 <c>OnBuilding</c> 中注册基类状态与上下文菜单挂载。</summary>
    protected void AttachBaseState(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _isSelected.Attach(ref disposables);
        _isDragging.Attach(ref disposables);
        _isEditingTitle.Attach(ref disposables);
        _renameDraft.Attach(ref disposables);
        _modelRevision.Attach(ref disposables);
    }

    /// <summary>供派生类在 <c>OnBuilt</c> 中绑定文档 / 组 / 工作区订阅与右键菜单。</summary>
    protected void WireBaseAfterBuild(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;

        // 创建隐藏托管的 ArcContextMenu，供右键动态填充菜单项并在指针处弹出。
        var menu = new ArcContextMenu();
        ctx.MountChild(menu, rootNode, ref disposables);
        _contextMenu = menu;

        AttachDocumentSubscriptions();
        AttachGroupSubscriptions();
        SyncSelectionState();

        disposables.Add(new ActionDisposable(() =>
        {
            if (_isEditingTitle.Peek())
            {
                FinishRename(restoreFocus: false);
            }
            DetachDocumentSubscriptions();
            DetachGroupSubscriptions();
            _contextMenu = null;
            _titleEditorNode = NodeId.None;
        }));

        BindConfigThemeIfPresent(arena, rootNode, ref disposables);
    }

    /// <summary>登记标题就地编辑框节点引用（由派生类 <c>ref</c> 提供）。</summary>
    protected void RegisterTitleEditorNode(NodeId node) => _titleEditorNode = node;

    /// <summary>处理标签根节点按下：左键激活并起拖、中键关非固定标签、右键激活并弹菜单。</summary>
    protected void HandleTabPointerDown(RoutedEvent evt)
    {
        if (_isEditingTitle.Peek() || _document is not { } document || Workspace is not { } workspace)
        {
            return;
        }

        if (evt.PointerButton == 1)
        {
            evt.PreventDefault();
            evt.StopPropagation();
            if (!document.IsPinned)
            {
                workspace.RequestClose(document);
            }
            return;
        }

        if (evt.PointerButton == 0)
        {
            workspace.ActivateDocument(document);
            _owner?.WorkspaceControl?.DragController.OnTabPressed(this, evt);
            return;
        }

        if (evt.PointerButton == 2)
        {
            evt.PreventDefault();
            evt.StopPropagation();
            workspace.ActivateDocument(document);
            OpenContextMenuAt(evt.PointerX, evt.PointerY);
        }
    }

    /// <summary>在指定视口坐标弹出右键菜单。</summary>
    protected void OpenContextMenuAt(float x, float y)
    {
        if (_contextMenu is not { } menu)
        {
            return;
        }
        IReadOnlyList<ArcMenuItem> items = BuildContextMenuItems();
        if (items.Count == 0)
        {
            return;
        }
        // WowUI 0.1.5 的 OpenAt 会在清理旧弹层时重置指针锚点，改用显式视口坐标。
        menu.Close();
        menu.Items = items;
        menu.AnchorX = x;
        menu.AnchorY = y;
        menu.SetOpen(true);
    }

    /// <summary>构造标签右键菜单项（默认包含关闭系列、重命名、固定、拆分、最大化、标签位置与多行开关）。</summary>
    protected virtual IReadOnlyList<ArcMenuItem> BuildContextMenuItems()
    {
        var items = new List<ArcMenuItem>(16);
        AppendCloseMenuItems(items);
        if (_document is { CanRename: true })
        {
            items.Add(ArcMenuItem.Separator("sep-rename"));
            items.Add(new ArcMenuItem("rename", Strings.Get("Dock_RenameTab"), ArcIconName.Pencil, OnSelect: RenameTab));
            if (HasCustomTitle)
            {
                items.Add(new ArcMenuItem("reset-title", Strings.Get("Dock_ResetTabTitle"), OnSelect: ResetTabTitle));
            }
        }
        AppendPinMenuItem(items, includeLeadingSeparator: _document is not { CanRename: true });
        AppendSplitAndMaximizeMenuItems(items);
        AppendTabsPositionAndMultiRowItems(items, includePositionItems: true);
        return items;
    }

    /// <summary>向菜单追加「关闭 / 关闭其他 / 关闭全部 / 关闭左侧 / 关闭右侧」。</summary>
    protected void AppendCloseMenuItems(List<ArcMenuItem> items)
    {
        items.Add(new ArcMenuItem("close", Strings.Get("Dock_Close"), ArcIconName.X, OnSelect: CloseTab));
        items.Add(new ArcMenuItem("close-others", Strings.Get("Dock_CloseOthers"), OnSelect: CloseOthers));
        items.Add(new ArcMenuItem("close-all", Strings.Get("Dock_CloseAll"), OnSelect: CloseAll));
        items.Add(new ArcMenuItem("close-left", Strings.Get("Dock_CloseLeft"), OnSelect: CloseLeft));
        items.Add(new ArcMenuItem("close-right", Strings.Get("Dock_CloseRight"), OnSelect: CloseRight));
    }

    /// <summary>向菜单追加「固定 / 取消固定」二选一菜单项。</summary>
    protected void AppendPinMenuItem(List<ArcMenuItem> items, bool includeLeadingSeparator)
    {
        if (includeLeadingSeparator)
        {
            items.Add(ArcMenuItem.Separator("sep-pin"));
        }
        if (!IsPinned)
        {
            items.Add(new ArcMenuItem("pin", Strings.Get("Dock_PinTab"), ArcIconName.Pin, OnSelect: PinTab));
        }
        else
        {
            items.Add(new ArcMenuItem("unpin", Strings.Get("Dock_UnpinTab"), ArcIconName.Pin, OnSelect: UnpinTab));
        }
    }

    /// <summary>向菜单追加「水平拆分 / 垂直拆分 / 最大化窗格」。</summary>
    protected void AppendSplitAndMaximizeMenuItems(List<ArcMenuItem> items)
    {
        items.Add(ArcMenuItem.Separator("sep-split"));
        items.Add(new ArcMenuItem("split-h", Strings.Get("Dock_SplitHorizontal"), ArcIconName.Columns2, OnSelect: SplitHorizontal));
        items.Add(new ArcMenuItem("split-v", Strings.Get("Dock_SplitVertical"), ArcIconName.Rows2, OnSelect: SplitVertical));
        items.Add(new ArcMenuItem("maximize", Strings.Get("Dock_ToggleMaximizePane"), ArcIconName.Maximize2, OnSelect: ToggleMaximizePane));
    }

    /// <summary>ArcMenuItem 无子菜单，直接列出四边并勾选本组生效的位置。纵排保留多行开关但置灰。</summary>
    protected void AppendTabsPositionAndMultiRowItems(List<ArcMenuItem> items, bool includePositionItems)
    {
        items.Add(ArcMenuItem.Separator("sep-layout"));
        DockTabsPosition effective = Group?.TabsPosition ?? Workspace?.DefaultTabsPosition ?? DockTabsPosition.Top;
        if (includePositionItems)
        {
            ArcIconName Check(DockTabsPosition position) => effective == position ? ArcIconName.Check : ArcIconName.None;
            items.Add(new ArcMenuItem("tabs-top", Strings.Get("Dock_TabsTop"), Check(DockTabsPosition.Top), OnSelect: TabsTop));
            items.Add(new ArcMenuItem("tabs-bottom", Strings.Get("Dock_TabsBottom"), Check(DockTabsPosition.Bottom), OnSelect: TabsBottom));
            items.Add(new ArcMenuItem("tabs-left", Strings.Get("Dock_TabsLeft"), Check(DockTabsPosition.Left), OnSelect: TabsLeft));
            items.Add(new ArcMenuItem("tabs-right", Strings.Get("Dock_TabsRight"), Check(DockTabsPosition.Right), OnSelect: TabsRight));
        }
        bool canMultiRow = Workspace is not null && !effective.IsVertical();
        bool multiRowChecked = Workspace?.MultiRowTabs == true;
        items.Add(new ArcMenuItem(
            "multi-row",
            Strings.Get("Dock_MultiRowTabs"),
            Icon: multiRowChecked ? ArcIconName.Check : ArcIconName.None,
            Disabled: !canMultiRow,
            OnSelect: ToggleMultiRowTabs));
    }

    /// <summary>进入标签头就地重命名态（#927）。</summary>
    public void BeginRename()
    {
        if (_document is not { CanRename: true } document || _isEditingTitle.Peek())
        {
            return;
        }
        _editorGotFocus = false;
        _renameDraft.Value = document.HasCustomTitle ? (document.CustomTitle ?? document.Title) : document.Title;
        _isEditingTitle.Value = true;
        (_hookedWorkspace ?? Workspace)?.SetRenamingTab(this, renaming: true);

        VelaUiDispatcher.Post(() =>
        {
            if (!_isEditingTitle.Peek()
                || MountedArena is not { } arena
                || _titleEditorNode.IsNone
                || !arena.IsAlive(_titleEditorNode))
            {
                return;
            }
            VelaUiHost.MainContext?.Focus.Focus(_titleEditorNode, FocusOrigin.Programmatic);
            string draft = _renameDraft.Peek();
            TextInputStateTable.For(arena).UpdateCaretAndSelection(
                arena,
                _titleEditorNode,
                caretIndex: draft.Length,
                selectionStart: 0,
                selectionEnd: draft.Length,
                isShowingPlaceholder: false);
        });
    }

    /// <summary>提交当前编辑框标题（留空恢复默认）并退出就地编辑态。</summary>
    public void CommitRename()
    {
        if (!_isEditingTitle.Peek() || _document is not { } document)
        {
            return;
        }
        string text = _renameDraft.Peek();
        DockWorkspace? workspace = _hookedWorkspace ?? Workspace;
        FinishRename(restoreFocus: true);
        workspace?.CommitRename(document, text);
    }

    /// <summary>取消就地重命名并保持原标题不变。</summary>
    public void CancelRename()
    {
        if (!_isEditingTitle.Peek())
        {
            return;
        }
        FinishRename(restoreFocus: true);
    }

    /// <summary>标题编辑框获得焦点。</summary>
    protected void HandleTitleEditorFocus(RoutedEvent _) => _editorGotFocus = true;

    /// <summary>标题编辑框失去焦点时自动提交。</summary>
    protected void HandleTitleEditorBlur(RoutedEvent _)
    {
        if (_isEditingTitle.Peek() && _editorGotFocus)
        {
            CommitRename();
        }
    }

    /// <summary>标题编辑框键盘处理：Enter 提交、Escape 取消。</summary>
    protected void HandleTitleEditorKeyDown(RoutedEvent evt)
    {
        if (!_isEditingTitle.Peek())
        {
            return;
        }
        VirtualKey key = (VirtualKey)evt.KeyCode;
        if (key == VirtualKey.Enter)
        {
            CommitRename();
            evt.PreventDefault();
            evt.StopPropagation();
        }
        else if (key == VirtualKey.Escape)
        {
            CancelRename();
            evt.PreventDefault();
            evt.StopPropagation();
        }
    }

    /// <summary>处理右端关闭按钮点击（阻止冒泡以免激活后重复触发）。</summary>
    protected void HandleCloseClick(RoutedEvent evt)
    {
        evt.StopPropagation();
        CloseTab();
    }

    /// <summary>处理右端取消固定按钮点击。</summary>
    protected void HandleUnpinClick(RoutedEvent evt)
    {
        evt.StopPropagation();
        UnpinTab();
    }

    /// <summary>关闭当前标签文档。</summary>
    protected void CloseTab()
    {
        if (_document is { } doc) Workspace?.RequestClose(doc);
    }

    /// <summary>关闭同组除当前标签外的其他未固定标签。</summary>
    protected void CloseOthers()
    {
        if (_document is { } doc) Workspace?.CloseOtherDocuments(doc);
    }

    /// <summary>关闭同组全部未固定标签。</summary>
    protected void CloseAll()
    {
        if (_document is { } doc) Workspace?.CloseAllDocuments(doc);
    }

    /// <summary>关闭当前标签左侧全部未固定标签。</summary>
    protected void CloseLeft()
    {
        if (_document is { } doc) Workspace?.CloseLeftDocuments(doc);
    }

    /// <summary>关闭当前标签右侧全部未固定标签。</summary>
    protected void CloseRight()
    {
        if (_document is { } doc) Workspace?.CloseRightDocuments(doc);
    }

    /// <summary>固定当前标签。</summary>
    protected void PinTab()
    {
        if (_document is { } doc) Workspace?.SetPinned(doc, pinned: true);
    }

    /// <summary>取消固定当前标签。</summary>
    protected void UnpinTab()
    {
        if (_document is { } doc) Workspace?.SetPinned(doc, pinned: false);
    }

    /// <summary>请求就地重命名当前标签。</summary>
    protected void RenameTab()
    {
        if (_document is { CanRename: true } doc) Workspace?.RequestRename(doc);
    }

    /// <summary>恢复当前标签默认名称。</summary>
    protected void ResetTabTitle()
    {
        if (_document is { CanRename: true } doc) Workspace?.ResetTitle(doc);
    }

    /// <summary>水平拆分当前标签。</summary>
    protected void SplitHorizontal()
    {
        if (_document is { } doc) Workspace?.SplitDocument(doc, DockOrientation.Horizontal);
    }

    /// <summary>垂直拆分当前标签。</summary>
    protected void SplitVertical()
    {
        if (_document is { } doc) Workspace?.SplitDocument(doc, DockOrientation.Vertical);
    }

    /// <summary>切换当前窗格最大化状态。</summary>
    protected void ToggleMaximizePane()
    {
        if (Workspace is { } ws && Group is { } group) ws.ToggleMaximizeGroup(group);
    }

    /// <summary>切换标签条至顶部横排。</summary>
    protected void TabsTop() => SetTabsPosition(DockTabsPosition.Top);

    /// <summary>切换标签条至底部横排。</summary>
    protected void TabsBottom() => SetTabsPosition(DockTabsPosition.Bottom);

    /// <summary>切换标签条至左侧纵排。</summary>
    protected void TabsLeft() => SetTabsPosition(DockTabsPosition.Left);

    /// <summary>切换标签条至右侧纵排。</summary>
    protected void TabsRight() => SetTabsPosition(DockTabsPosition.Right);

    /// <summary>切换多行标签开关。</summary>
    protected void ToggleMultiRowTabs()
    {
        if (Workspace is { } ws) ws.MultiRowTabs = !ws.MultiRowTabs;
    }

    /// <summary>文档或辅助模型属性变化时触发版本号递增以刷新绑定。</summary>
    protected void BumpModelRevision()
    {
        if (!VelaUiDispatcher.CheckAccess())
        {
            VelaUiDispatcher.Post(BumpModelRevision);
            return;
        }
        _modelRevision.Value = _modelRevision.Peek() + 1;
    }

    /// <summary>子类覆写以订阅额外子视图模型（如 <c>TerminalTabViewModel</c> / <c>ISftpDocumentContent</c>）。</summary>
    protected virtual void OnDocumentAttached(DockDocument document) { }

    /// <summary>子类覆写以退订额外子视图模型。</summary>
    protected virtual void OnDocumentDetached(DockDocument document) { }

    private void AttachDocumentSubscriptions()
    {
        if (_document is null)
        {
            return;
        }
        _document.PropertyChanged += OnDocumentPropertyChanged;
        OnDocumentAttached(_document);
    }

    private void DetachDocumentSubscriptions()
    {
        if (_document is null)
        {
            return;
        }
        _document.PropertyChanged -= OnDocumentPropertyChanged;
        OnDocumentDetached(_document);
    }

    private void AttachGroupSubscriptions()
    {
        if (_owner?.Group is { } group)
        {
            _hookedGroup = group;
            group.PropertyChanged += OnGroupPropertyChanged;
        }
        if (_owner?.Workspace is { } workspace)
        {
            _hookedWorkspace = workspace;
            workspace.RenameRequested += OnWorkspaceRenameRequested;
        }
    }

    private void DetachGroupSubscriptions()
    {
        if (_hookedGroup is not null)
        {
            _hookedGroup.PropertyChanged -= OnGroupPropertyChanged;
            _hookedGroup = null;
        }
        if (_hookedWorkspace is not null)
        {
            _hookedWorkspace.RenameRequested -= OnWorkspaceRenameRequested;
            _hookedWorkspace = null;
        }
    }

    private void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpModelRevision();

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!VelaUiDispatcher.CheckAccess())
        {
            VelaUiDispatcher.Post(() => OnGroupPropertyChanged(sender, e));
            return;
        }
        if (e.PropertyName == nameof(DockGroup.ActiveDocument))
        {
            SyncSelectionState();
        }
    }

    private void OnWorkspaceRenameRequested(DockDocument target)
    {
        if (!VelaUiDispatcher.CheckAccess())
        {
            VelaUiDispatcher.Post(() => OnWorkspaceRenameRequested(target));
            return;
        }
        if (ReferenceEquals(target, _document))
        {
            BeginRename();
        }
    }

    private void SyncSelectionState()
    {
        if (!VelaUiDispatcher.CheckAccess())
        {
            VelaUiDispatcher.Post(SyncSelectionState);
            return;
        }
        _isSelected.Value = _document is not null && ReferenceEquals(Group?.ActiveDocument, _document);
    }

    private void FinishRename(bool restoreFocus)
    {
        _isEditingTitle.Value = false;
        _editorGotFocus = false;
        (_hookedWorkspace ?? Workspace)?.SetRenamingTab(this, renaming: false);
        if (restoreFocus)
        {
            _owner?.WorkspaceControl?.NotifyTabRenameCompleted();
        }
    }

    private void SetTabsPosition(DockTabsPosition position)
    {
        if (Group is { } group)
        {
            group.TabsPosition = position;
        }
    }
}
