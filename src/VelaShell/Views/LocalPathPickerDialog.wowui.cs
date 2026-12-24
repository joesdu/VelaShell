using Microsoft.Extensions.DependencyInjection;
using VelaShell.Core.Models;
using VelaShell.Core.Sftp;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>上传选择框文件列表的视图形态。</summary>
public enum LocalPickerView
{
    /// <summary>列表（详细信息）：一行一项，带大小与修改时间两列。</summary>
    List,

    /// <summary>图标：网格排布，图标在上、名称在下。</summary>
    Icons
}

/// <summary>
/// 上传用的本地路径选择器：文件与文件夹同列表混选多选，支持目录映射记忆与列表/图标视图切换。
/// </summary>
public partial class LocalPathPickerDialog
{
    private const string LayoutKey = "uploadPicker";

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly ArcScopedState<string> _pathInputText = new(string.Empty);
    private readonly bool _loadInitial;
    private ArcInput? _pathInput;
    private bool _closing;
    private bool _closed;
    private bool _bindingOpen;
    private ISftpService? _remoteDirectories;
    private Guid _sessionId;
    private LocalPickerView _view = LocalPickerView.List;

    /// <summary>默认构造。</summary>
    public LocalPathPickerDialog()
        : this(new TransferOptions()) { }

    /// <summary>创建选择器；使用给定的传输设置决定起始目录。</summary>
    public LocalPathPickerDialog(TransferOptions transferOptions)
        : this(new LocalFilePaneViewModel(transferOptions), loadInitial: true) { }

    internal LocalPathPickerDialog(LocalFilePaneViewModel viewModel, bool loadInitial)
        : this(viewModel, loadInitial, new UploadPickerStateStore(null), null) { }

    internal LocalPathPickerDialog(
        LocalFilePaneViewModel viewModel,
        bool loadInitial,
        UploadPickerStateStore store,
        UploadPickerContext? context)
    {
        ViewModel = viewModel;
        Picker = new UploadPickerSelection(viewModel, store, context);
        _loadInitial = loadInitial;
        _pathInputText.Value = viewModel.CurrentPath ?? string.Empty;
    }

    private LocalFilePaneViewModel ViewModel { get; }

    internal UploadPickerSelection Picker { get; }

    internal Func<string, CancellationToken, Task<bool>>? NavigateRemoteForMapping { get; set; }
    internal Func<string, string, Task<UploadMappingBinding?>>? BindMapping { get; set; }
    internal Func<Task<string?>>? PickDirectory { get; set; }

    internal LocalPickerView View
    {
        get => _view;
        set
        {
            if (_view != value)
            {
                _view = value;
                Bump();
            }
        }
    }

    /// <summary>打开选择器，返回用户勾选的本地路径（文件与文件夹混合）；取消则返回空列表。</summary>
    public static async Task<IReadOnlyList<string>> PickAsync(
        TransferOptions transferOptions,
        WowUIDesktopSession? owner = null)
    {
        UploadSelectionResult? result = await PickAsync(transferOptions, null, null, Guid.Empty, null, owner);
        return result?.LocalPaths ?? [];
    }

    internal static async Task<UploadSelectionResult?> PickAsync(
        TransferOptions transferOptions,
        UploadPickerContext? context,
        ISftpService? remoteDirectories,
        Guid sessionId,
        Func<string, CancellationToken, Task<bool>>? navigateRemote = null,
        WowUIDesktopSession? owner = null)
    {
        UploadPickerStateStore store = VelaUiHost.Services?.GetService<UploadPickerStateStore>() ?? new UploadPickerStateStore(null);
        var dialog = new LocalPathPickerDialog(new LocalFilePaneViewModel(transferOptions), loadInitial: false, store, context)
        {
            _remoteDirectories = remoteDirectories,
            _sessionId = sessionId,
            NavigateRemoteForMapping = navigateRemote
        };
        await dialog.Picker.InitializeAsync();

        int width = 1080;
        int height = 640;
        if (VelaUiHost.Services?.GetService<WindowLayoutStore>() is { } layoutStore)
        {
            WindowLayout? layout = await layoutStore.LoadAsync(LayoutKey);
            if (layout is { Width: >= 800, Height: >= 380 })
            {
                width = (int)Math.Round(layout.Width);
                height = (int)Math.Round(layout.Height);
            }
            if (Enum.TryParse(layout?.View, out LocalPickerView savedView))
            {
                dialog.View = savedView;
            }
        }

        return await VelaWindowHost.ShowModalAsync(
            dialog,
            LocalizedStrings.Instance["Sftp_PickUploadTitle"],
            width: width,
            height: height,
            minWidth: 800f,
            minHeight: 400f,
            owner: owner);
    }

    private bool IsIconsView { get { _ = _vmRevision.Value; return _view == LocalPickerView.Icons; } }
    private bool IsRestoring { get { _ = _vmRevision.Value; return Picker.IsRestoring; } }
    private bool CanManageMappings { get { _ = _vmRevision.Value; return Picker.CanManageMappings; } }
    private bool CanAddMapping { get { _ = _vmRevision.Value; return Picker.CanManageMappings && !_bindingOpen && (BindMapping is not null || _remoteDirectories is not null); } }
    private bool CanSelectAll { get { _ = _vmRevision.Value; return Picker.HasEntries && !Picker.IsRestoring; } }
    private bool? AllChecked { get { _ = _vmRevision.Value; return Picker.AllChecked; } }
    private string PathInputText => _pathInputText.Value;

    private string UploadTargetText
    {
        get
        {
            _ = _vmRevision.Value;
            return string.IsNullOrEmpty(Picker.ServerName)
                ? string.Empty
                : LocalizedStrings.Instance.Format("Sftp_UploadTarget", Picker.ServerName, Picker.TargetRemotePath);
        }
    }

    private string ErrorBannerText
    {
        get
        {
            _ = _vmRevision.Value;
            return Picker.ErrorMessage ?? ViewModel.ErrorMessage ?? string.Empty;
        }
    }

    private string SelectionSummaryText
    {
        get
        {
            _ = _vmRevision.Value;
            IReadOnlyList<LocalFileEntry> picked = Picker.CheckedEntries;
            if (picked.Count == 0)
            {
                return Loc("Sftp_PickUploadHint");
            }
            int folders = picked.Count(static e => e.IsDirectory);
            return LocalizedStrings.Instance.Format("Sftp_PickUploadSelected", picked.Count - folders, folders);
        }
    }

    private bool CanConfirm
    {
        get
        {
            _ = _vmRevision.Value;
            return Picker.CheckedEntries.Count > 0 && !Picker.IsRestoring && !ViewModel.IsDirectoryLoading;
        }
    }

    private static IReadOnlyList<ArcSegmentedOption> ViewSwitchOptions =>
    [
        new("list", Loc("Sftp_PickerListView"), ArcIconName.List),
        new("icons", Loc("Sftp_PickerIconView"), ArcIconName.LayoutGrid)
    ];

    private IReadOnlyList<MappingCardView> Mappings
    {
        get
        {
            _ = _vmRevision.Value;
            var list = new MappingCardView[Picker.Mappings.Count];
            for (int i = 0; i < Picker.Mappings.Count; i++)
            {
                UploadMappingItem m = Picker.Mappings[i];
                list[i] = new MappingCardView(m.Mapping.Id, m.RemotePath, m.LocalPath, m.IsCurrent);
            }
            return list;
        }
    }

    private IReadOnlyList<FileRowView> FileEntries
    {
        get
        {
            _ = _vmRevision.Value;
            var list = new FileRowView[ViewModel.Entries.Count];
            for (int i = 0; i < ViewModel.Entries.Count; i++)
            {
                LocalFileEntry e = ViewModel.Entries[i];
                string iconKey = e.IsParentEntry ? "Icon.corner-left-up"
                    : e.IsRegularDirectory ? "Icon.folder"
                    : "Icon.file";
                list[i] = new FileRowView(
                    e.FullPath,
                    e.DisplayName,
                    e.FormattedSize,
                    e.FormattedModifiedTime,
                    iconKey,
                    e.IsParentEntry,
                    e.IsRegularDirectory,
                    Picker.IsChecked(e));
            }
            return list;
        }
    }

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    private void Bump() => VelaUiDispatcher.Post(() =>
    {
        if (!_closed)
        {
            _vmRevision.Value = _vmRevision.Peek() + 1;
        }
    });

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        _pathInputText.Attach(ref disposables);

        disposables.Add(DialogReactiveHelper.Observe(ViewModel, _vmRevision, propName =>
        {
            if (propName == nameof(LocalFilePaneViewModel.CurrentPath))
            {
                _pathInputText.Value = ViewModel.CurrentPath ?? string.Empty;
            }
        }));
        disposables.Add(DialogReactiveHelper.ObserveCollection(ViewModel.Entries, _vmRevision));
        disposables.Add(DialogReactiveHelper.ObserveCollection(Picker.Mappings, _vmRevision));

        void OnPickerChanged(object? sender, EventArgs e) => Bump();
        Picker.Changed += OnPickerChanged;
        disposables.Add(new ActionDisposable(() =>
        {
            _closed = true;
            Picker.Changed -= OnPickerChanged;
            Picker.Dispose();
            ViewModel.Dispose();
        }));
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        _pathInputText.Value = ViewModel.CurrentPath ?? string.Empty;
        if (_loadInitial)
        {
            FireAndForget.Run(Picker.InitializeAsync);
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

    private void HandleViewSwitch(int index) => View = index == 1 ? LocalPickerView.Icons : LocalPickerView.List;

    private void HandlePathInputChange(string value) => _pathInputText.Value = value;

    private void HandlePathSubmit(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            FireAndForget.Run(() => ViewModel.NavigateToAsync(value.Trim()));
        }
    }

    private void HandleGoUp() => FireAndForget.Run(() => ViewModel.GoUpAsync());

    private void HandleRefresh() => FireAndForget.Run(() => ViewModel.RefreshAsync());

    private void HandleChooseDirectory() => FireAndForget.Run(ChooseDirectoryAsync);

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
                path = await DialogFilePicker.PickFolderAsync(
                    Loc("Sftp_UploadChooseDirectory"),
                    initialDirectory: ViewModel.CurrentPath,
                    owner: DialogSession);
            }
            if (!_closed && !string.IsNullOrEmpty(path))
            {
                await ViewModel.NavigateToAsync(path);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closed)
            {
                Picker.ReportError(LocalizedStrings.Instance.Format("Sftp_UploadDirectoryPickerFailed", ex.Message));
            }
        }
    }

    private void HandleSelectAllChange(bool _) => Picker.SetAll(Picker.AllChecked != true);

    private LocalFileEntry? FindEntry(string fullPath) =>
        ViewModel.Entries.FirstOrDefault(e => string.Equals(e.FullPath, fullPath, StringComparison.Ordinal));

    private void HandleEntryCheck(string fullPath, bool isChecked)
    {
        if (FindEntry(fullPath) is { IsParentEntry: false } entry)
        {
            Picker.SetChecked(entry, isChecked);
        }
    }

    private void HandleEntryClick(string fullPath)
    {
        if (FindEntry(fullPath) is { } entry)
        {
            ViewModel.SelectedEntries.Clear();
            ViewModel.SelectedEntries.Add(entry);
        }
    }

    private void HandleEntryDoubleClick(string fullPath)
    {
        if (FindEntry(fullPath) is not { } entry)
        {
            return;
        }
        if (entry.IsDirectory)
        {
            FireAndForget.Run(() => ViewModel.ActivateAsync(entry));
            return;
        }
        Picker.SetChecked(entry, !Picker.IsChecked(entry));
    }

    private void HandleApplyMapping(Guid id) => FireAndForget.Run(async () =>
    {
        if (_closed)
        {
            return;
        }
        UploadMappingItem? item = Picker.Mappings.FirstOrDefault(m => m.Mapping.Id == id);
        if (item is not null)
        {
            await Picker.ApplyMappingAsync(item, NavigateRemoteForMapping);
        }
    });

    private void HandleDeleteMapping(Guid id) => FireAndForget.Run(async () =>
    {
        if (_closed || !Picker.CanManageMappings || Picker.IsRestoring)
        {
            return;
        }
        UploadMappingItem? item = Picker.Mappings.FirstOrDefault(m => m.Mapping.Id == id);
        if (item is not null)
        {
            await Picker.DeleteMappingAsync(item);
        }
    });

    private void HandleAddMapping() => FireAndForget.Run(AddMappingAsync);

    private async Task AddMappingAsync()
    {
        if (_bindingOpen || _closed || !Picker.CanManageMappings || Picker.IsRestoring)
        {
            return;
        }
        _bindingOpen = true;
        Bump();
        try
        {
            UploadMappingBinding? binding = BindMapping is { } bind
                ? await bind(Picker.TargetRemotePath, ViewModel.CurrentPath)
                : _remoteDirectories is not null
                    ? await UploadMappingDialog.BindAsync(
                        _remoteDirectories,
                        _sessionId,
                        Picker.TargetRemotePath,
                        ViewModel.CurrentPath,
                        owner: DialogSession)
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
            if (!_closed)
            {
                Bump();
            }
        }
    }

    private void HandleConfirm()
    {
        if (!_closing && Picker.Submit() is { } result)
        {
            FireAndForget.Run(() => CloseAfterSaveAsync(result));
        }
    }

    private void HandleCancel() => FireAndForget.Run(() => CloseAfterSaveAsync(null));

    private async Task CloseAfterSaveAsync(UploadSelectionResult? result)
    {
        if (_closing)
        {
            return;
        }
        _closing = true;
        await Picker.PrepareCloseAsync();
        Close(result);
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        var key = (VirtualKey)evt.KeyCode;
        if (key == VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleCancel();
            return;
        }
        if (key == VirtualKey.L && evt.Modifiers.HasFlag(KeyModifiers.Control))
        {
            evt.StopPropagation();
            if (_pathInput is { } input && !input.InputNode.IsNone)
            {
                input.SelectAll();
                DialogSession?.Context.Focus.Focus(input.InputNode);
            }
        }
    }

    private readonly record struct MappingCardView(Guid Id, string RemotePath, string LocalPath, bool IsCurrent);

    private readonly record struct FileRowView(
        string FullPath,
        string DisplayName,
        string FormattedSize,
        string FormattedModifiedTime,
        string IconKey,
        bool IsParentEntry,
        bool IsRegularDirectory,
        bool IsChecked);
}
