using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VelaShell.Core.Resources;
using VelaShell.Docking.Model;
using VelaShell.Views;

namespace VelaShell.Docking.Controls;

/// <summary>共用的激活、选中、拖拽、关闭、固定、拆分与标签位置行为。</summary>
public abstract class DockTabItemBase : UserControl
{
    /// <summary>
    /// 右键菜单里「多行显示标签页」那一项的名字。五种标签各自在 XAML 里声明这一项,
    /// 打开菜单时由基类按名字找到它、填上当前状态。
    /// </summary>
    /// <remarks>
    /// 勾选状态没法直接绑:菜单的数据上下文是文档,而这个开关属于整个工作区;
    /// 菜单又开在独立的弹出层里,<c>$parent</c> 够不到标签本身。
    /// </remarks>
    internal const string MultiRowTabsMenuItemName = "MultiRowTabsMenuItem";

    /// <summary>「标签位置」子菜单四向单选项的名字(有这个子菜单的三种标签各自声明)。</summary>
    internal const string TabsTopMenuItemName = "TabsTopMenuItem";
    internal const string TabsBottomMenuItemName = "TabsBottomMenuItem";
    internal const string TabsLeftMenuItemName = "TabsLeftMenuItem";
    internal const string TabsRightMenuItemName = "TabsRightMenuItem";
    internal const string TitleTextName = "TitleText";
    internal const string TitleEditorName = "TitleEditor";

    private DockGroupControl? _owner;
    private DockWorkspace? _hookedWorkspace;
    private ContextMenu? _hookedMenu;
    private TextBlock? _titleText;
    private TextBox? _titleEditor;
    private bool _isEditingTitle;
    private bool _editorGotFocus;

    /// <summary>该标签页当前是否处于标题就地编辑态(#927)。</summary>
    public bool IsEditingTitle => _isEditingTitle;

    /// <summary>经数据上下文绑定到本标签的文档。</summary>
    protected DockDocument? Document => DataContext as DockDocument;
    /// <summary>拥有本标签所属组的 workspace。</summary>
    protected DockWorkspace? Workspace => _owner?.Workspace;
    /// <summary>包含本标签的停靠组。</summary>
    protected DockGroup? Group => _owner?.Group;

    /// <summary>定位所属组控件,并订阅激活文档变更与重命名请求。</summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _owner = this.FindAncestorOfType<DockGroupControl>();
        if (_owner?.Group is { } group)
        {
            group.PropertyChanged += OnGroupPropertyChanged;
        }
        _hookedWorkspace = Workspace;
        _hookedWorkspace?.RenameRequested += OnWorkspaceRenameRequested;
        _hookedMenu = ContextMenu;
        _hookedMenu?.Opening += OnContextMenuOpening;
        _titleText = this.FindControl<TextBlock>(TitleTextName);
        _titleEditor = this.FindControl<TextBox>(TitleEditorName);
        if (_titleEditor is not null)
        {
            _titleEditor.AddHandler(KeyDownEvent, OnTitleEditorKeyDown, RoutingStrategies.Tunnel);
            _titleEditor.GotFocus += OnTitleEditorGotFocus;
            _titleEditor.LostFocus += OnTitleEditorLostFocus;
        }
        UpdateSelected();
    }

    /// <summary>取消组属性变更订阅并释放所属引用。</summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_isEditingTitle)
        {
            FinishRename(restoreFocus: false);
        }
        if (_titleEditor is not null)
        {
            _titleEditor.RemoveHandler(KeyDownEvent, OnTitleEditorKeyDown);
            _titleEditor.GotFocus -= OnTitleEditorGotFocus;
            _titleEditor.LostFocus -= OnTitleEditorLostFocus;
            _titleEditor = null;
        }
        _titleText = null;
        if (_owner?.Group is { } group)
        {
            group.PropertyChanged -= OnGroupPropertyChanged;
        }
        _hookedWorkspace?.RenameRequested -= OnWorkspaceRenameRequested;
        _hookedWorkspace = null;
        _hookedMenu?.Opening -= OnContextMenuOpening;
        _hookedMenu = null;
        _owner = null;
    }

    /// <summary>
    /// 菜单打开前填上「多行显示标签页」的勾选状态与「标签位置」四向单选状态。
    /// 标签条停在左 / 右侧时多行显示不起作用,置灰而不是藏起来 —— 藏起来的话,用户会以为这个功能不见了。
    /// </summary>
    private void OnContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (sender is not ContextMenu menu)
        {
            return;
        }
        DockTabsPosition effective = Group?.TabsPosition ?? Workspace?.DefaultTabsPosition ?? DockTabsPosition.Top;
        if (FindMenuItem(menu.Items, MultiRowTabsMenuItemName) is { } multiRow)
        {
            multiRow.IsChecked = Workspace?.MultiRowTabs == true;
            multiRow.IsEnabled = Workspace is not null && !effective.IsVertical();
        }
        SetMenuItemChecked(menu.Items, TabsTopMenuItemName, effective == DockTabsPosition.Top);
        SetMenuItemChecked(menu.Items, TabsBottomMenuItemName, effective == DockTabsPosition.Bottom);
        SetMenuItemChecked(menu.Items, TabsLeftMenuItemName, effective == DockTabsPosition.Left);
        SetMenuItemChecked(menu.Items, TabsRightMenuItemName, effective == DockTabsPosition.Right);
    }

    private static void SetMenuItemChecked(IEnumerable<object?> items, string name, bool isChecked)
    {
        if (FindMenuItem(items, name) is { } item)
        {
            item.IsChecked = isChecked;
        }
    }

    private static MenuItem? FindMenuItem(IEnumerable<object?> items, string name)
    {
        foreach (object? entry in items)
        {
            if (entry is not MenuItem item)
            {
                continue;
            }
            if (item.Name == name)
            {
                return item;
            }
            if (FindMenuItem(item.Items, name) is { } nested)
            {
                return nested;
            }
        }
        return null;
    }

    /// <summary>左键单击激活文档,按下时发起拖拽;处于就地重命名态时放行给输入框,不触发拖拽与中键关闭。</summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_isEditingTitle)
        {
            return;
        }
        if (Document is not { } document || Workspace is not { } workspace)
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(this);
        if (point.Properties.IsMiddleButtonPressed)
        {
            // 中键关标签:浏览器与各家编辑器通用的手势,省掉"先瞄准那枚 11px 的 ×"。
            // 同样走 RequestClose —— 已连接会话的确认闸对哪个入口都得生效。
            // 固定的标签不响应(VS Code 默认同样如此):中键是最容易误触的关闭方式,
            // 而固定它正是为了不被随手关掉;真要关就右键「关闭」或 Ctrl+W。
            e.Handled = true;
            if (!document.IsPinned)
            {
                workspace.RequestClose(document);
            }
            return;
        }
        if (point.Properties.IsLeftButtonPressed)
        {
            workspace.ActivateDocument(document);
            _owner?.WorkspaceControl?.DragController.OnTabPressed(this, e);
        }
        else if (point.Properties.IsRightButtonPressed)
        {
            workspace.ActivateDocument(document);
        }
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DockGroup.ActiveDocument))
        {
            UpdateSelected();
        }
    }

    private void UpdateSelected() =>
        PseudoClasses.Set(":selected", Document is not null && ReferenceEquals(Group?.ActiveDocument, Document));

    /// <summary>关闭当前标签的文档。</summary>
    // 走 RequestClose 而不是 CloseDocument:关闭已连接会话前的确认闸挂在前者上。
    protected void CloseTab_Click(object? sender, RoutedEventArgs e) => Workspace?.RequestClose(Document!);
    /// <summary>关闭组内除当前标签外的所有文档。</summary>
    protected void CloseOthers_Click(object? sender, RoutedEventArgs e) => Workspace?.CloseOtherDocuments(Document!);
    /// <summary>关闭组内的全部文档。</summary>
    protected void CloseAll_Click(object? sender, RoutedEventArgs e) => Workspace?.CloseAllDocuments(Document!);
    /// <summary>关闭当前标签左侧的全部文档。</summary>
    protected void CloseLeft_Click(object? sender, RoutedEventArgs e) => Workspace?.CloseLeftDocuments(Document!);
    /// <summary>关闭当前标签右侧的全部文档。</summary>
    protected void CloseRight_Click(object? sender, RoutedEventArgs e) => Workspace?.CloseRightDocuments(Document!);
    /// <summary>固定当前标签:挪到固定区末尾,批量关闭与中键都绕开它。</summary>
    protected void PinTab_Click(object? sender, RoutedEventArgs e) => Workspace?.SetPinned(Document!, pinned: true);
    /// <summary>取消固定当前标签(右键菜单,或固定标签上替代 × 的那枚图钉)。</summary>
    protected void UnpinTab_Click(object? sender, RoutedEventArgs e) => Workspace?.SetPinned(Document!, pinned: false);
    /// <summary>启动当前会话标签的就地重命名(#927)。</summary>
    protected void RenameTab_Click(object? sender, RoutedEventArgs e)
    {
        if (Document is { CanRename: true } document)
        {
            Workspace?.RequestRename(document);
        }
    }
    /// <summary>清除当前会话标签的自定义标题,恢复为默认名与既有序号(#927)。</summary>
    protected void ResetTabTitle_Click(object? sender, RoutedEventArgs e)
    {
        if (Document is { CanRename: true } document)
        {
            Workspace?.ResetTitle(document);
        }
    }

    /// <summary>进入标签头就地重命名态:藏起标题文本与工具提示,展开单行输入框并全选当前标题。</summary>
    public void BeginRename()
    {
        if (Document is not { CanRename: true } document
            || _titleText is null
            || _titleEditor is null
            || _isEditingTitle)
        {
            return;
        }
        _isEditingTitle = true;
        _editorGotFocus = false;
        (_hookedWorkspace ?? Workspace)?.SetRenamingTab(this, renaming: true);
        _titleEditor.Text = document.HasCustomTitle ? (document.CustomTitle ?? document.Title) : document.Title;
        _titleText.IsVisible = false;
        _titleEditor.IsVisible = true;
        // 右键菜单关闭后会把焦点还给先前的控件;延后到 Input 优先级再聚焦,避免菜单收起时误触发 LostFocus。
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isEditingTitle || _titleEditor is null || !_titleEditor.IsVisible)
            {
                return;
            }
            _titleEditor.Focus();
            _titleEditor.SelectAll();
        }, DispatcherPriority.Input);
    }

    /// <summary>提交当前输入框中的标题(留空即恢复默认)并退出就地重命名态。</summary>
    public void CommitRename()
    {
        if (!_isEditingTitle || Document is not { } document || _titleEditor is null)
        {
            return;
        }
        string? text = _titleEditor.Text;
        DockWorkspace? workspace = _hookedWorkspace ?? Workspace;
        FinishRename(restoreFocus: true);
        workspace?.CommitRename(document, text);
    }

    /// <summary>取消就地重命名,保持原标题不变。</summary>
    public void CancelRename()
    {
        if (!_isEditingTitle)
        {
            return;
        }
        FinishRename(restoreFocus: true);
    }

    private void OnWorkspaceRenameRequested(DockDocument target)
    {
        if (ReferenceEquals(target, Document))
        {
            BeginRename();
        }
    }

    private void OnTitleEditorGotFocus(object? sender, FocusChangedEventArgs e) => _editorGotFocus = true;

    private void OnTitleEditorLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_isEditingTitle && _editorGotFocus)
        {
            CommitRename();
        }
    }

    private void OnTitleEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_isEditingTitle)
        {
            return;
        }
        if (e.Key == Key.Enter)
        {
            CommitRename();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelRename();
            e.Handled = true;
        }
    }

    private void FinishRename(bool restoreFocus)
    {
        _isEditingTitle = false;
        _editorGotFocus = false;
        if (_titleEditor is not null)
        {
            _titleEditor.IsVisible = false;
        }
        if (_titleText is not null)
        {
            _titleText.IsVisible = true;
        }
        (_hookedWorkspace ?? Workspace)?.SetRenamingTab(this, renaming: false);
        if (restoreFocus && TopLevel.GetTopLevel(this) is MainWindow main)
        {
            main.RestoreFocusAfterTabRename();
        }
    }

    /// <summary>切换「多行显示标签页」:整个工作区一起变,宿主负责写回设置。</summary>
    protected void ToggleMultiRowTabs_Click(object? sender, RoutedEventArgs e)
    {
        if (Workspace is { } workspace)
        {
            workspace.MultiRowTabs = !workspace.MultiRowTabs;
        }
    }
    /// <summary>把本窗格最大化到整片工作区,或从最大化状态还原。</summary>
    protected void ToggleMaximizePane_Click(object? sender, RoutedEventArgs e)
    {
        if (Workspace is { } workspace && Group is { } group)
        {
            workspace.ToggleMaximizeGroup(group);
        }
    }

    /// <summary>将文档水平拆分为新组。</summary>
    protected void SplitHorizontal_Click(object? sender, RoutedEventArgs e) => Workspace?.SplitDocument(Document!, DockOrientation.Horizontal);
    /// <summary>将文档垂直拆分为新组。</summary>
    protected void SplitVertical_Click(object? sender, RoutedEventArgs e) => Workspace?.SplitDocument(Document!, DockOrientation.Vertical);
    /// <summary>将标签条移到组的顶部。</summary>
    protected void TabsTop_Click(object? sender, RoutedEventArgs e) => SetTabsPosition(DockTabsPosition.Top);
    /// <summary>将标签条移到组的底部。</summary>
    protected void TabsBottom_Click(object? sender, RoutedEventArgs e) => SetTabsPosition(DockTabsPosition.Bottom);
    /// <summary>将标签条移到组的左侧。</summary>
    protected void TabsLeft_Click(object? sender, RoutedEventArgs e) => SetTabsPosition(DockTabsPosition.Left);
    /// <summary>将标签条移到组的右侧。</summary>
    protected void TabsRight_Click(object? sender, RoutedEventArgs e) => SetTabsPosition(DockTabsPosition.Right);

    private void SetTabsPosition(DockTabsPosition position)
    {
        if (Group is { } group)
        {
            group.TabsPosition = position;
        }
    }
}
