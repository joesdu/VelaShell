using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using ReactiveUI.Primitives;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Core.Sftp;
using VelaShell.Services;
using VelaShell.ViewModels;
using KeyModifiers = Avalonia.Input.KeyModifiers;
using WindowLayout = VelaShell.Services.WindowLayout;
using WindowLayoutStore = VelaShell.Services.WindowLayoutStore;

namespace VelaShell.Views;

/// <summary>上传选择框文件列表的视图形态。</summary>
public enum LocalPickerView
{
    /// <summary>列表(详细信息):一行一项,带大小与修改时间两列。</summary>
    List,

    /// <summary>图标(资源管理器「中等图标」):格子从左到右排,大图标在上、名字在下。</summary>
    Icons
}

/// <summary>
/// 上传用的本地路径选择器:文件与文件夹在同一个列表里,可混选、可多选。
/// <para>
/// 为什么不用系统对话框:Avalonia 的 <c>IStorageProvider</c> 只有
/// <c>OpenFilePickerAsync</c>(纯文件)与 <c>OpenFolderPickerAsync</c>(纯文件夹)两个入口,
/// Windows/Linux 的系统对话框本身也做不到一次同时选文件和文件夹 —— 上传因此长期被拆成
/// "上传文件""上传文件夹"两个菜单项。自绘一个就没这个限制,三个平台行为还一致。
/// </para>
/// </summary>
public partial class LocalPathPickerDialog : Window
{
    /// <summary>无参构造仅供 XAML 设计期使用。</summary>
    public LocalPathPickerDialog()
        : this(new()) { }

    /// <summary>创建选择器;没有目录记忆时使用给定的传输设置决定起始目录。</summary>
    public LocalPathPickerDialog(TransferOptions transferOptions)
        : this(new LocalFilePaneViewModel(transferOptions), loadInitial: true) { }

    /// <summary>用现成的面板视图模型创建选择器(测试用:可指定起始目录、跳过初始加载)。</summary>
    internal LocalPathPickerDialog(LocalFilePaneViewModel viewModel, bool loadInitial)
        : this(viewModel, loadInitial, new UploadPickerStateStore(null), null) { }

    internal LocalPathPickerDialog(LocalFilePaneViewModel viewModel, bool loadInitial,
        UploadPickerStateStore store, UploadPickerContext? context)
    {
        InitializeComponent();
        WindowChrome.Apply(this, WindowChromeKind.Dialog, ResizeGrips);
        ViewModel = viewModel;
        if (!viewModel.IsShowHiddenFilesExplicit)
        {
            viewModel.ShowHiddenFiles = viewModel.InitialShowHiddenFiles;
        }
        DataContext = ViewModel;
        ViewModel.Roots.CollectionChanged += OnRootsCollectionChanged;
        Picker = new(viewModel, store, context);
        MappingList.ItemsSource = Picker.Mappings;
        Picker.Changed += OnPickerChanged;
        UploadTargetText.Text = context is null ? string.Empty
            : Strings.Format("Sftp_UploadTarget", context.ServerName, context.RemotePath);
        UploadTargetText.IsVisible = context is not null;
        UpdateSelectionSummary();

        // 框选。这里的行不发起拖放,不存在"拖行 = 拖文件"的歧义,所以放开从行上起框 ——
        // 行是撑满整行宽的,只准从空白起框等于文件一多就用不上,正是最需要它的时候。
        // 图标视图同理从格子上也能起框;框中哪些格子由格子面板按二维几何算(见 MarqueeSelection.SweptIndices)。
        _marquee = MarqueeSelection.Attach(
            FileList,
            Marquee,
            item => item is LocalFileEntry { IsParentEntry: false },
            e => !IsCheckBoxSource(e.Source)
        );

        // 键入定位:在窗口里直接敲文件名开头几个字母就选中它,资源管理器同款。
        _typeAhead = TypeAheadSelection.Attach(FileList, this, item => item is LocalFileEntry { IsParentEntry: false } entry ? entry.Name : null);
        FileList.KeepFocusAcrossReloads();

        // 空格切换高亮项勾选必须走隧道:ListBox 自己的 KeyDown 会在冒泡前把多选坍缩成当前焦点单行。
        FileList.AddHandler(KeyDownEvent, OnFileListKeyDownTunnel, RoutingStrategies.Tunnel);

        // 列表里的回车。ListBoxItem 自己把回车标成已处理,默认的「上传」按钮因此收不到,
        // 所以这里连已处理的也收 —— 否则定位到文件之后还得伸手去点按钮。
        FileList.AddHandler(KeyDownEvent, OnFileListKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);

        // 手动输入路径(路径栏见 LocalPathBar)。Ctrl+L 走隧道,免得先被文件列表的键盘导航吃掉;
        // 输入框收起后焦点回到列表。
        AddHandler(KeyDownEvent, OnDialogKeyDownTunnel, RoutingStrategies.Tunnel);
        PathBar.EditFinished += (_, _) => FocusList();
        OnPickerChanged(this, EventArgs.Empty);

        if (loadInitial)
        {
            _ = Picker.InitializeAsync();
        }
    }

    /// <summary>尺寸与视图记在 windowLayout 里的键(见 <see cref="WindowLayoutStore" />)。</summary>
    private const string LayoutKey = "uploadPicker";

    /// <summary>左侧栏「快捷位置」与「目录映射」的出厂上下高度比例(快捷位置占 45%)。</summary>
    internal const double DefaultSidebarSplitRatio = 0.45;
    private const double MinSidebarSplitRatio = 0.16;
    private const double MaxSidebarSplitRatio = 0.80;
    private const double SidebarSplitterHeight = 8;
    private const double LocationsMinHeight = 88;
    private const double MappingMinHeight = 110;

    private LocalFilePaneViewModel ViewModel { get; }

    internal UploadPickerSelection Picker { get; }
    internal double SidebarSplitRatio => _sidebarSplitRatio;
    private double _sidebarSplitRatio = DefaultSidebarSplitRatio;
    private bool _locationsVisible = true;
    private bool _updatingChecks;
    private bool _allowClose;
    private bool _closing;
    private bool _closed;
    private object? _closeResult;
    private ISftpService? _remoteDirectories;
    private Guid _sessionId;
    private bool _bindingOpen;
    private bool _returnSelection;
    private bool _opened;
    private bool _mappingLocationScheduled;
    private bool _mappingLocated;
    internal ContextMenu? MappingContextMenu { get; private set; }
    internal Func<string, CancellationToken, Task<bool>>? NavigateRemoteForMapping { get; set; }

    private readonly MarqueeSelection _marquee;
    private readonly TypeAheadSelection _typeAhead;

    /// <summary>
    /// 文件列表的视图形态。两种视图共用一个格子面板(<see cref="VirtualizingTilePanel" />),
    /// 切换只换项模板与列表上的 <c>tiles</c> 类(格子尺寸由样式给);选中集在视图模型里,切换前后不变。
    /// </summary>
    internal LocalPickerView View
    {
        get;
        set
        {
            if (field == value)
            {
                return;
            }
            field = value;
            bool icons = value == LocalPickerView.Icons;
            FileList.Classes.Set("tiles", icons);
            FileList.ItemTemplate = (IDataTemplate)Resources[icons ? "TileTemplate" : "RowTemplate"]!;
            ColumnHeader.IsVisible = !icons;
            IconSelectionHeader.IsVisible = icons;
            ListViewButton.IsChecked = !icons;
            IconViewButton.IsChecked = icons;
        }
    } = LocalPickerView.List;

    /// <summary>关窗时务必收起框选,否则自动滚动的计时器会拽着已关闭的窗口继续跑。</summary>
    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        MappingContextMenu?.Close();
        _marquee.End();
        ViewModel.Roots.CollectionChanged -= OnRootsCollectionChanged;
        Picker.Changed -= OnPickerChanged;
        Picker.Dispose();
        ViewModel.Dispose();
        base.OnClosed(e);
    }

    /// <summary>标题栏和系统关闭也等待最新的选择记忆写完。</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_allowClose && !Picker.PrepareCloseAsync().IsCompleted)
        {
            e.Cancel = true;
            _ = CloseAfterSaveAsync(_closeResult);
        }
        base.OnClosing(e);
    }

    private async Task CloseAfterSaveAsync(object? result)
    {
        if (_closing)
        {
            return;
        }
        _closing = true;
        _closeResult = result;
        IsEnabled = false;
        await Picker.PrepareCloseAsync();
        _allowClose = true;
        this.PostClose(result);
    }

    /// <summary>
    /// 默认尺寸是按 1080p 定的;小屏(1366×768 的笔记本、高缩放)放不下,打开时按工作区夹一次,并摆回中央。
    /// </summary>
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        FitIntoWorkArea();
        _opened = true;
        QueueInitialMappingLocation();
    }

    private void QueueInitialMappingLocation()
    {
        if (!_opened || _closed || _mappingLocated || _mappingLocationScheduled || Picker.IsRestoring) { return; }
        _mappingLocationScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _mappingLocationScheduled = false;
            if (_closed || Picker.IsRestoring) { return; }
            _mappingLocated = true;
            if (Picker.Mappings.FirstOrDefault(item => item.Mapping.Id == Picker.ActiveMappingId) is { } mapping)
            {
                // 由面板计算最小滚动距离,不移动记录、不抢焦点;后续保存不再定位。
                MappingList.ScrollIntoView(mapping);
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 打开选择器,返回用户勾选的本地路径(文件与文件夹混合);取消则返回空列表。
    /// 上次调过的尺寸与选过的视图照旧(所有会话共用一条记录)。
    /// </summary>
    public static async Task<IReadOnlyList<string>> PickAsync(Window owner, TransferOptions transferOptions)
        => (await PickAsync(owner, transferOptions, null, null, Guid.Empty))?.LocalPaths ?? [];

    internal static async Task<UploadSelectionResult?> PickAsync(Window owner, TransferOptions transferOptions,
        UploadPickerContext? context, ISftpService? remoteDirectories, Guid sessionId,
        Func<string, CancellationToken, Task<bool>>? navigateRemote = null)
    {
        IServiceProvider? services = (Application.Current as App)?.Services;
        UploadPickerStateStore store = services?.GetService<UploadPickerStateStore>() ?? new(null);
        var dialog = new LocalPathPickerDialog(new LocalFilePaneViewModel(transferOptions), false, store, context)
        {
            _remoteDirectories = remoteDirectories,
            _sessionId = sessionId,
            _returnSelection = true,
            NavigateRemoteForMapping = navigateRemote
        };
        await dialog.Picker.InitializeAsync();
        if ((Application.Current as App)?.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            WindowLayout? layout = await layoutStore.LoadAsync(LayoutKey);
            dialog.FitIntoWorkArea();
            WindowLayoutStore.Apply(dialog, layout);
            if (Enum.TryParse(layout?.View, out LocalPickerView view))
            {
                dialog.View = view;
            }
            if (layout?.SplitRatio is { } splitRatio)
            {
                dialog.ApplySidebarSplitRatio(splitRatio);
            }
            dialog.Closing += (_, _) => _ = layoutStore.SaveAsync(LayoutKey, dialog, dialog.View.ToString(), dialog.CaptureSidebarSplitRatio());
        }
        return await dialog.ShowDialog<UploadSelectionResult?>(owner);
    }

    /// <summary>
    /// 视图切换器(右上角的「列表 | 图标」分段)。两段是一组 RadioButton,点中的那段触发这里;
    /// 被挤掉的那段也会来一次(IsChecked 变 false),不理它。
    /// </summary>
    private void OnViewSwitchChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true } button)
        {
            return;
        }
        LocalPickerView view = button == IconViewButton ? LocalPickerView.Icons : LocalPickerView.List;
        if (view == View)
        {
            return;
        }
        View = view;

        // 焦点回到列表(容器整批重建完再给):点完切换器接着按方向键、敲字定位,走的是文件而不是切换器。
        Dispatcher.UIThread.Post(FocusList, DispatcherPriority.Loaded);
    }

    /// <summary>当前勾选的真实条目,与列表的高亮和框选无关。</summary>
    private List<LocalFileEntry> PickedEntries() =>
        [.. Picker.CheckedEntries];

    private void UpdateSelectionSummary()
    {
        if (SelectionSummary is null)
        {
            return;
        }
        List<LocalFileEntry> picked = PickedEntries();
        int folders = picked.Count(entry => entry.IsDirectory);
        SelectionSummary.Text = picked.Count == 0
            ? Strings.Get("Sftp_PickUploadHint")
            : Strings.Format("Sftp_PickUploadSelected", picked.Count - folders, folders);

        // 没选东西时不给按,免得开一个空批次。
        ConfirmButton?.IsEnabled = picked.Count > 0 && !Picker.IsRestoring && !ViewModel.IsDirectoryLoading;
    }

    /// <summary>双击目录进入;双击文件只切换勾选。</summary>
    private void OnFileDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (IsCheckBoxSource(e.Source)
            || (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is not LocalFileEntry entry)
        {
            return;
        }
        if (entry.IsDirectory)
        {
            ViewModel.ActivateCommand.Execute(entry).Subscribe();
            return;
        }
        Picker.SetChecked(entry, !Picker.IsChecked(entry));
    }

    /// <summary>
    /// 列表里的空格(走隧道):不在键入定位拼写前缀中时,赶在 ListBox 把多选坍缩成单行之前,
    /// 批量切换所有高亮条目的勾选状态(有未勾项则全勾,已全勾则全取消)。
    /// </summary>
    private void OnFileListKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }
        if (IsCheckBoxSource(e.Source) || _typeAhead.HasActivePrefix)
        {
            return;
        }
        LocalFileEntry[] highlighted = [.. ViewModel.SelectedEntries.Where(entry => !entry.IsParentEntry)];
        if (highlighted.Length > 0)
        {
            bool shouldCheck = highlighted.Any(entry => !Picker.IsChecked(entry));
            Picker.SetCheckedRange(highlighted, shouldCheck);
        }
        e.Handled = true;
    }

    /// <summary>
    /// 列表里的回车:单个目录(含 "..")高亮时进入,其余情况与「上传」按钮一样提交勾选项。
    /// 进目录后焦点给新列表的第一行,接着能按方向键、敲字定位。
    /// </summary>
    private void OnFileListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }
        e.Handled = true;
        if (IsCheckBoxSource(e.Source))
        {
            return;
        }
        if (ViewModel.SelectedEntries is [{ IsDirectory: true } directory])
        {
            ViewModel.ActivateCommand.Execute(directory).Subscribe(_ => FocusList(), _ => { });
            return;
        }
        Confirm();
    }

    private void OnRootsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshLocationButtons();

    private void OnPickerChanged(object? sender, EventArgs e)
    {
        UpdateSelectionSummary();
        // 删掉当前映射后照常可以上传,目标沿用窗口显示的远端目录,只是不再记到任何映射上。
        UploadTargetText.Text = Strings.Format("Sftp_UploadTarget", Picker.ServerName, Picker.TargetRemotePath);
        BrowserArea.IsEnabled = !Picker.IsRestoring;
        LocationsArea.IsEnabled = !Picker.IsRestoring;
        // 映射仍可点击:用户的新选择取消上一笔在飞读取,内容区则等待成功后整体提交。
        MappingEmptyHint.IsVisible = Picker.Mappings.Count == 0;
        QueueInitialMappingLocation();
        string? error = Picker.ErrorMessage ?? ViewModel.ErrorMessage;
        PickerErrorText.Text = error;
        PickerErrorBanner.IsVisible = !string.IsNullOrEmpty(error);
        RefreshLocationButtons();
        RefreshCheckboxes();
    }

    private void RefreshLocationButtons()
    {
        bool hasRoots = ViewModel.Roots.Count > 0;
        if (_locationsVisible != hasRoots)
        {
            _locationsVisible = hasRoots;
            LocationsArea.IsVisible = hasRoots;
            SidebarSplitter.IsVisible = hasRoots;
            if (hasRoots)
            {
                ApplySidebarSplitRatio(_sidebarSplitRatio);
            }
            else
            {
                SidebarGrid.RowDefinitions[0].MinHeight = 0;
                SidebarGrid.RowDefinitions[0].Height = new GridLength(0, GridUnitType.Pixel);
                SidebarGrid.RowDefinitions[1].Height = new GridLength(0, GridUnitType.Pixel);
                SidebarGrid.RowDefinitions[2].MinHeight = 0;
                SidebarGrid.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
            }
        }
        foreach (Button button in LocationList.GetVisualDescendants().OfType<Button>())
        {
            SyncLocationButton(button);
        }
        if (!ReferenceEquals(RootComboBox.SelectedItem, ViewModel.SelectedRoot))
        {
            RootComboBox.SelectedItem = ViewModel.SelectedRoot;
        }
    }

    internal void ApplySidebarSplitRatio(double ratio)
    {
        if (!double.IsFinite(ratio))
        {
            return;
        }
        _sidebarSplitRatio = Math.Clamp(ratio, MinSidebarSplitRatio, MaxSidebarSplitRatio);
        if (!_locationsVisible)
        {
            return;
        }
        SidebarGrid.RowDefinitions[0].MinHeight = LocationsMinHeight;
        SidebarGrid.RowDefinitions[0].Height = new GridLength(_sidebarSplitRatio, GridUnitType.Star);
        SidebarGrid.RowDefinitions[1].Height = new GridLength(SidebarSplitterHeight, GridUnitType.Pixel);
        SidebarGrid.RowDefinitions[2].MinHeight = MappingMinHeight;
        SidebarGrid.RowDefinitions[2].Height = new GridLength(1 - _sidebarSplitRatio, GridUnitType.Star);
    }

    internal double CaptureSidebarSplitRatio()
    {
        if (_locationsVisible)
        {
            double top = SidebarGrid.RowDefinitions[0].ActualHeight;
            double bottom = SidebarGrid.RowDefinitions[2].ActualHeight;
            if (top + bottom > 0)
            {
                _sidebarSplitRatio = Math.Clamp(top / (top + bottom), MinSidebarSplitRatio, MaxSidebarSplitRatio);
            }
        }
        return _sidebarSplitRatio;
    }

    private void OnSidebarSplitterDragCompleted(object? sender, VectorEventArgs e) =>
        _ = CaptureSidebarSplitRatio();

    private void OnSidebarSplitterDoubleTapped(object? sender, TappedEventArgs e)
    {
        ApplySidebarSplitRatio(DefaultSidebarSplitRatio);
        e.Handled = true;
    }

    private void OnLocationButtonAttached(object? sender, VisualTreeAttachmentEventArgs e) => SyncLocationButton(sender);
    private void OnLocationButtonDataContextChanged(object? sender, EventArgs e) => SyncLocationButton(sender);

    private void SyncLocationButton(object? sender)
    {
        if (sender is Button { DataContext: LocalRootEntry root } button)
        {
            button.Classes.Set("active", ReferenceEquals(root, ViewModel.SelectedRoot));
        }
    }

    private void OnLocationClick(object? sender, RoutedEventArgs e) => FireAndForget.Run(async () =>
    {
        if (!_closed && sender is Button { DataContext: LocalRootEntry { IsAccessible: true } root })
        {
            await ViewModel.SwitchRootAsync(root);
            if (!_closed)
            {
                FocusList();
            }
        }
    });

    private void OnRootSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: LocalRootEntry root } comboBox
            && !ReferenceEquals(root, ViewModel.SelectedRoot))
        {
            if (!root.IsAccessible)
            {
                comboBox.SelectedItem = ViewModel.SelectedRoot;
                return;
            }
            ViewModel.SwitchRootCommand.Execute(root).Subscribe(_ => FocusList(), _ => { });
        }
    }

    private void OnFilterToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { IsChecked: true })
        {
            FilePaneFilter.FocusWhenShown(FilterBox);
        }
    }

    private void OnFilterBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (FilePaneFilter.HandleKey(e, FileList, () => ViewModel.IsFilterOpen = false))
        {
            e.Handled = true;
        }
    }

    private void RefreshCheckboxes()
    {
        _updatingChecks = true;
        try
        {
            foreach (CheckBox checkBox in FileList.GetVisualDescendants().OfType<CheckBox>())
            {
                if (checkBox.DataContext is LocalFileEntry entry)
                {
                    checkBox.IsChecked = Picker.IsChecked(entry);
                }
            }
            SelectAllCheck.IsChecked = Picker.AllChecked;
            IconSelectAllCheck.IsChecked = Picker.AllChecked;
            SelectAllCheck.IsEnabled = IconSelectAllCheck.IsEnabled = Picker.HasEntries && !Picker.IsRestoring;
        }
        finally
        {
            _updatingChecks = false;
        }
    }

    private void OnEntryCheckAttached(object? sender, VisualTreeAttachmentEventArgs e) => SyncEntryCheck(sender);
    private void OnEntryCheckDataContextChanged(object? sender, EventArgs e) => SyncEntryCheck(sender);

    private void SyncEntryCheck(object? sender)
    {
        if (Picker is null || sender is not CheckBox { DataContext: LocalFileEntry entry } checkBox)
        {
            return;
        }
        bool updating = _updatingChecks;
        _updatingChecks = true;
        checkBox.IsChecked = Picker.IsChecked(entry);
        _updatingChecks = updating;
    }

    private void OnEntryCheckChanged(object? sender, RoutedEventArgs e)
    {
        if (!_updatingChecks && Picker is not null
            && sender is CheckBox { DataContext: LocalFileEntry entry } checkBox
            && GetTopLevel(checkBox) is not null)
        {
            Picker.SetChecked(entry, checkBox.IsChecked == true);
        }
    }

    private void OnSelectAllClick(object? sender, RoutedEventArgs e) => Picker.SetAll(Picker.AllChecked != true);

    private void OnMappingClick(object? sender, RoutedEventArgs e) => FireAndForget.Run(async () =>
    {
        if (!_closed && sender is Button { DataContext: UploadMappingItem item })
        {
            await Picker.ApplyMappingAsync(item, NavigateRemoteForMapping);
            if (!_closed)
            {
                FocusList();
            }
        }
    });

    internal Func<string, string, Task<UploadMappingBinding?>>? BindMapping { get; set; }

    private void OnMappingsContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        Button? row = (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true);
        var item = row?.DataContext as UploadMappingItem;
        var action = new MenuItem
        {
            Header = Strings.Get(item is null ? "Sftp_UploadMappingAdd" : "Sftp_UploadMappingDelete"),
            IsEnabled = !Picker.IsRestoring && !_bindingOpen && Picker.CanManageMappings
                && (item is not null || BindMapping is not null || _remoteDirectories is not null),
        };
        if (item is null)
        {
            action.Click += (_, _) => FireAndForget.Run(AddMappingAsync);
        }
        else
        {
            action.Classes.Add("danger");
            action.Bind(ForegroundProperty, this.GetResourceObservable("VelaError"));
            action.Click += (_, _) => FireAndForget.Run(() => Picker.DeleteMappingAsync(item));
        }
        var menu = new ContextMenu { ItemsSource = new[] { action } };
        MappingContextMenu?.Close();
        MappingContextMenu = menu;
        menu.Open((Control?)row ?? MappingArea);
        e.Handled = true;
    }

    private async Task AddMappingAsync()
    {
        if (_bindingOpen || _closed || !Picker.CanManageMappings || Picker.IsRestoring)
        {
            return;
        }
        _bindingOpen = true;
        try
        {
            UploadMappingBinding? binding = BindMapping is { } bind
                ? await bind(Picker.TargetRemotePath, ViewModel.CurrentPath)
                : _remoteDirectories is not null
                    ? await UploadMappingDialog.BindAsync(this, _remoteDirectories, _sessionId,
                        Picker.TargetRemotePath, ViewModel.CurrentPath)
                    : null;
            if (!_closed && binding is not null)
            {
                await Picker.AddMappingAsync(binding.RemotePath, binding.LocalPath);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closed)
            {
                Picker.ReportError(ex.Message);
            }
        }
        finally
        {
            _bindingOpen = false;
        }
    }

    internal Func<Task<string?>>? PickDirectory { get; set; }

    private void OnChooseDirectoryClick(object? sender, RoutedEventArgs e) => FireAndForget.Run(ChooseDirectoryAsync);

    private async Task ChooseDirectoryAsync()
    {
        try
        {
            string? path;
            if (PickDirectory is { } pick)
            {
                path = await pick();
            }
            else
            {
                IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new()
                {
                    Title = Strings.Get("Sftp_UploadChooseDirectory"),
                    AllowMultiple = false,
                    SuggestedStartLocation = await StorageDefaults.FolderAsync(this, ViewModel.CurrentPath),
                });
                path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
            }
            if (!_closed && !string.IsNullOrEmpty(path))
            {
                await ViewModel.NavigateToAsync(path);
                if (!_closed)
                {
                    FocusList();
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closed)
            {
                Picker.ReportError(Strings.Format("Sftp_UploadDirectoryPickerFailed", ex.Message));
            }
        }
    }

    private static bool IsCheckBoxSource(object? source) =>
        (source as Visual)?.FindAncestorOfType<CheckBox>(includeSelf: true) is not null;

    private void OnConfirmClick(object? sender, RoutedEventArgs e) => Confirm();

    // 推迟关闭:同步 Close 会让本轮点击/按键的后续路由打到已销毁的窗口刷
    // "PlatformImpl is null" 警告(见 WindowCloseExtensions)。
    private void Confirm()
    {
        if (!_closing && Picker.Submit() is { } result)
        {
            // 保留不带连接上下文的纯路径选择器对话框返回类型。
            _ = CloseAfterSaveAsync(_returnSelection ? result : result.LocalPaths);
        }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => _ = CloseAfterSaveAsync(null);

    // ---- 手动输入路径、当前目录过滤与导航快捷键 ----

    private void OnDialogKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if ((e.Key == Key.L && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta)
            || (e.Key == Key.G && e.KeyModifiers == (KeyModifiers.Meta | KeyModifiers.Shift)))
        {
            ViewModel.BeginPathEdit();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta)
        {
            ViewModel.IsFilterOpen = true;
            FilePaneFilter.FocusWhenShown(FilterBox);
            e.Handled = true;
            return;
        }
        if (e.Handled || Picker.IsRestoring || FilePaneKeys.IsInTextBox(e.Source))
        {
            return;
        }
        switch (e.Key, e.KeyModifiers)
        {
            case (Key.F5, KeyModifiers.None):
                ViewModel.RefreshCommand.Execute().Subscribe(_ => { }, _ => { });
                e.Handled = true;
                return;
            case (Key.Left, KeyModifiers.Alt):
            case (Key.Left, KeyModifiers.Meta):
            case (Key.OemOpenBrackets, KeyModifiers.Meta):
                FilePaneKeys.Run(ViewModel.GoBackCommand);
                e.Handled = true;
                return;
            case (Key.Right, KeyModifiers.Alt):
            case (Key.Right, KeyModifiers.Meta):
            case (Key.OemCloseBrackets, KeyModifiers.Meta):
                FilePaneKeys.Run(ViewModel.GoForwardCommand);
                e.Handled = true;
                return;
            case (Key.Up, KeyModifiers.Alt):
            case (Key.Up, KeyModifiers.Meta):
            case (Key.Back, KeyModifiers.None):
                FilePaneKeys.Run(ViewModel.GoUpCommand);
                e.Handled = true;
                return;
            case (Key.Down or Key.O, KeyModifiers.Meta) when ViewModel.SelectedEntries is [{ IsDirectory: true } directory]:
                ViewModel.ActivateCommand.Execute(directory).Subscribe(_ => FocusList(), _ => { });
                e.Handled = true;
                return;
        }
    }

    /// <summary>
    /// 跳转之后把焦点放回列表,接着就能按方向键、回车:有选中项(路径指向文件时它已被选中)就滚到它并给它,否则给第一行。
    /// </summary>
    private void FocusList() => FileList.FocusSelectedOrFirstRow();

    /// <summary>Esc 取消。</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _ = CloseAfterSaveAsync(null);
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            this.BeginWindowMoveDrag(e);
        }
    }

    /// <summary>缩放抓取区。只认左键:系统 sizing 模态循环只在左键弹起时退出(#116)。</summary>
    private void ResizeEdge_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        if (WindowState == WindowState.Normal
            && sender is Border { Tag: string tag }
            && Enum.TryParse(tag, out WindowEdge edge))
        {
            BeginResizeDrag(edge, e);
        }
    }

    private void FitIntoWorkArea()
    {
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen)
        {
            return;
        }
        // WorkingArea 是物理像素,而窗口尺寸按 DIP 计 —— 高 DPI 下不换算就会算出一个"看起来放得下"的假结论。
        double scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        // Wayland 的阴影与描边画在 Width/Height 之外,要一起算进去;其它平台窗口尺寸就是全部。
        double frame = WindowChrome.OuterFrameSize(this);
        double availableWidth = (screen.WorkingArea.Width / scaling) - frame;
        double availableHeight = (screen.WorkingArea.Height / scaling) - frame;

        // 留一点余量,免得正好顶到工作区边缘(某些桌面环境的自动隐藏面板会占掉几像素)。
        const double margin = 16;
        MinWidth = Math.Min(MinWidth, Math.Max(1, availableWidth - margin));
        MinHeight = Math.Min(MinHeight, Math.Max(1, availableHeight - margin));
        double width = Math.Clamp(Width, MinWidth, Math.Max(MinWidth, availableWidth - margin));
        double height = Math.Clamp(Height, MinHeight, Math.Max(MinHeight, availableHeight - margin));
        if (Math.Abs(width - Width) < 0.5 && Math.Abs(height - Height) < 0.5)
        {
            return; // 放得下,保持 CenterOwner 定好的位置。
        }
        Width = width;
        Height = height;
        // 尺寸变了,CenterOwner 算出来的位置就不再居中(还可能把标题栏顶出屏幕外)。
        Position = new PixelPoint(
            screen.WorkingArea.X + (int)Math.Max(0, (screen.WorkingArea.Width - (width * scaling)) / 2),
            screen.WorkingArea.Y + (int)Math.Max(0, (screen.WorkingArea.Height - (height * scaling)) / 2));
    }
}
