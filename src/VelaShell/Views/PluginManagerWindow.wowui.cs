using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using VelaShell.Core.Resources;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Infrastructure.Plugins.Market;
using VelaShell.Localization;
using VelaShell.PluginSdk.Packaging;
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
/// 插件管理窗口: 列出已安装插件、启停、热重载、卸载、撤销终端授权、查看插件日志、
/// 从本地 <c>.vpx</c> 安装以及浏览插件商店。
/// </summary>
public partial class PluginManagerWindow
{
    internal sealed record PluginRowItem(string Key, PluginRowViewModel Row);
    internal sealed record MarketEntryItem(string Key, PluginMarketEntry Entry, bool IsSelected);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly ArcScopedState<string> _activeTab = new("installed");
    private readonly Dictionary<string, PluginLogWindow> _logWindows = new(StringComparer.Ordinal);
    private PluginManagerViewModel? _viewModel;
    private IDisposable? _permissionTimer;
    private bool _cancelOperations;
    private bool _closed;

    /// <summary>构造无参插件管理窗口。</summary>
    public PluginManagerWindow()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造插件管理窗口。</summary>
    public PluginManagerWindow(PluginManagerViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的插件管理视图模型。</summary>
    public PluginManagerViewModel? ViewModel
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
        set => ViewModel = value as PluginManagerViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false } && !_closed;

    /// <summary>以独立工具窗口打开插件管理窗口并启动权限状态轮询。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        _closed = false;
        WowUIDesktopSession? session = VelaWindowHost.OpenToolWindow(
            this,
            _viewModel?.Title ?? Strings.Get("PluginManager_Title"),
            width: 980,
            height: 720,
            minWidth: 740f,
            minHeight: 520f,
            owner: owner);
        StartPermissionTimer();
        RefreshPermissions();
        return session;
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
        RefreshPermissions();
    }

    /// <summary>请求关闭窗口。</summary>
    public void Close() => RequestClose();

    private string ActiveTabKey => _activeTab.Value;
    private bool CanBrowseMarket { get { _ = _vmRevision.Value; return _viewModel?.Store.CanBrowse == true; } }
    private static string InstalledTabLabel => LocalizedStrings.Instance["PluginMarket_InstalledTab"];
    private static string MarketTabLabel => LocalizedStrings.Instance["PluginManager_Market"];

    private string WindowTitle { get { _ = _vmRevision.Value; return _viewModel?.Title ?? LocalizedStrings.Instance["PluginManager_Title"]; } }
    private string CheckUpdatesText { get { _ = _vmRevision.Value; return _viewModel?.CheckUpdatesText ?? LocalizedStrings.Instance["PluginManager_CheckUpdates"]; } }
    private string InstallText { get { _ = _vmRevision.Value; return _viewModel?.InstallText ?? LocalizedStrings.Instance["PluginManager_Install"]; } }
    private string SecurityTipText { get { _ = _vmRevision.Value; return _viewModel?.SecurityTipText ?? LocalizedStrings.Instance["PluginManager_SecurityTip"]; } }
    private string FilterText { get { _ = _vmRevision.Value; return _viewModel?.FilterText ?? string.Empty; } }
    private string FilterHintText { get { _ = _vmRevision.Value; return _viewModel?.FilterHintText ?? LocalizedStrings.Instance["PluginManager_FilterHint"]; } }
    private string SummaryText { get { _ = _vmRevision.Value; return _viewModel?.SummaryText ?? string.Empty; } }
    private string UpdateAllText { get { _ = _vmRevision.Value; return _viewModel?.UpdateAllText ?? LocalizedStrings.Instance["PluginManager_UpdateAll"]; } }
    private string EmptyText { get { _ = _vmRevision.Value; return _viewModel?.EmptyText ?? LocalizedStrings.Instance["PluginManager_Empty"]; } }
    private string NoMatchesText { get { _ = _vmRevision.Value; return _viewModel?.NoMatchesText ?? string.Empty; } }
    private string DismissNoticeText { get { _ = _vmRevision.Value; return _viewModel?.DismissNoticeText ?? LocalizedStrings.Instance["PluginManager_DismissNotice"]; } }
    private string NoticeText { get { _ = _vmRevision.Value; return _viewModel?.Notice ?? string.Empty; } }
    private string StoreOperationNoticeText { get { _ = _vmRevision.Value; return _viewModel?.Store.OperationNotice ?? string.Empty; } }
    private bool CanCheckUpdates { get { _ = _vmRevision.Value; return _viewModel?.CanCheckUpdates == true; } }
    private bool CanInstall { get { _ = _vmRevision.Value; return _viewModel?.CanInstall == true; } }
    private bool IsPackageBusy { get { _ = _vmRevision.Value; return _viewModel?.IsPackageBusy == true; } }
    private bool IsEmpty { get { _ = _vmRevision.Value; return _viewModel?.IsEmpty ?? true; } }
    private bool HasNoMatches { get { _ = _vmRevision.Value; return _viewModel?.HasNoMatches == true; } }
    private bool HasUpdates { get { _ = _vmRevision.Value; return _viewModel?.HasUpdates == true; } }
    private bool IsNoticeError { get { _ = _vmRevision.Value; return _viewModel?.IsNoticeError == true; } }
    private bool IsStoreDownloading { get { _ = _vmRevision.Value; return _viewModel?.Store.IsDownloading == true; } }
    private bool ShowFooter { get { _ = _vmRevision.Value; return _viewModel is { } vm && (vm.HasStatus || vm.Store.IsDownloading); } }

    private string TransferTitleText { get { _ = _vmRevision.Value; return _viewModel?.Store.TransferTitle ?? string.Empty; } }
    private string TransferVersionText { get { _ = _vmRevision.Value; return _viewModel?.Store.TransferVersion ?? string.Empty; } }
    private string TransferPercentText { get { _ = _vmRevision.Value; return _viewModel?.Store.TransferPercentText ?? string.Empty; } }
    private float DownloadProgress { get { _ = _vmRevision.Value; return _viewModel?.Store.DownloadProgress ?? 0f; } }
    private bool HasDownloadProgress { get { _ = _vmRevision.Value; return _viewModel?.Store.HasDownloadProgress == true; } }
    private string TransferSizeText { get { _ = _vmRevision.Value; return _viewModel?.Store.TransferSizeText ?? string.Empty; } }
    private string TransferSpeedText { get { _ = _vmRevision.Value; return _viewModel?.Store.TransferSpeedText ?? string.Empty; } }
    private string TransferEtaText { get { _ = _vmRevision.Value; return _viewModel?.Store.TransferEtaText ?? string.Empty; } }
    private static string CancelDownloadLabel => LocalizedStrings.Instance["PluginMarket_CancelDownload"];

    // Market tab properties
    private string MarketQuery { get { _ = _vmRevision.Value; return _viewModel?.Store.Query ?? string.Empty; } }
    private static string MarketSearchHint => LocalizedStrings.Instance["PluginMarket_SearchHint"];
    private static string MarketSearchLabel => LocalizedStrings.Instance["PluginMarket_Search"];
    private static string MarketRetryLabel => LocalizedStrings.Instance["PluginMarket_Retry"];
    private static string MarketEmptyText => LocalizedStrings.Instance["PluginMarket_Empty"];
    private static string MarketSelectHint => LocalizedStrings.Instance["PluginMarket_Select"];
    private static string MarketPreviousLabel => LocalizedStrings.Instance["PluginMarket_Previous"];
    private static string MarketNextLabel => LocalizedStrings.Instance["PluginMarket_Next"];
    private static string MarketOpenWebLabel => LocalizedStrings.Instance["PluginMarket_OpenWeb"];
    private bool MarketIsLoading { get { _ = _vmRevision.Value; return _viewModel?.Store.IsLoading == true; } }
    private bool MarketIsLoadingDetail { get { _ = _vmRevision.Value; return _viewModel?.Store.IsLoadingDetail == true; } }
    private bool MarketIsEmpty { get { _ = _vmRevision.Value; return _viewModel?.Store.IsEmpty == true; } }
    private bool MarketCanPrevious { get { _ = _vmRevision.Value; return _viewModel?.Store.CanPrevious == true; } }
    private bool MarketCanNext { get { _ = _vmRevision.Value; return _viewModel?.Store.CanNext == true; } }
    private string MarketPageText { get { _ = _vmRevision.Value; return _viewModel?.Store.PageText ?? string.Empty; } }
    private string MarketSearchError { get { _ = _vmRevision.Value; return _viewModel?.Store.SearchError ?? string.Empty; } }
    private string MarketDetailError { get { _ = _vmRevision.Value; return _viewModel?.Store.DetailError ?? string.Empty; } }
    private bool MarketShowDetailPlaceholder { get { _ = _vmRevision.Value; return _viewModel?.Store.ShowDetailPlaceholder ?? true; } }
    private bool MarketHasDetail { get { _ = _vmRevision.Value; return _viewModel?.Store.HasDetail == true; } }
    private string MarketDetailDisplayName { get { _ = _vmRevision.Value; return _viewModel?.Store.DetailDisplayName ?? string.Empty; } }
    private string MarketDetailId { get { _ = _vmRevision.Value; return _viewModel?.Store.DetailId ?? string.Empty; } }
    private string MarketDetailSummary { get { _ = _vmRevision.Value; return _viewModel?.Store.DetailSummary ?? string.Empty; } }
    private string MarketVersionText { get { _ = _vmRevision.Value; return _viewModel?.Store.VersionText ?? string.Empty; } }
    private string MarketAuthorText { get { _ = _vmRevision.Value; return _viewModel?.Store.AuthorText ?? string.Empty; } }
    private string MarketLicenseText { get { _ = _vmRevision.Value; return _viewModel?.Store.LicenseText ?? string.Empty; } }
    private string MarketSizeText { get { _ = _vmRevision.Value; return _viewModel?.Store.SizeText ?? string.Empty; } }
    private string MarketStateText { get { _ = _vmRevision.Value; return _viewModel?.Store.StateText ?? string.Empty; } }
    private string MarketBlockerText { get { _ = _vmRevision.Value; return _viewModel?.Store.Blocker ?? string.Empty; } }
    private string MarketDescriptionText { get { _ = _vmRevision.Value; return _viewModel?.Store.Description ?? string.Empty; } }
    private string MarketInstallLabel { get { _ = _vmRevision.Value; return _viewModel?.Store.InstallText ?? LocalizedStrings.Instance["PluginMarket_Install"]; } }
    private bool MarketCanInstall { get { _ = _vmRevision.Value; return _viewModel?.Store.CanInstall == true; } }
    private string MarketSortIndexText { get { _ = _vmRevision.Value; return (_viewModel?.Store.SortIndex ?? 0).ToString(CultureInfo.InvariantCulture); } }

    private IReadOnlyList<PluginRowItem> PluginItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Plugins: { Count: > 0 } plugins })
            {
                return [];
            }
            var items = new PluginRowItem[plugins.Count];
            for (int i = 0; i < plugins.Count; i++)
            {
                PluginRowViewModel row = plugins[i];
                items[i] = new PluginRowItem($"{row.Id}:{i}", row);
            }
            return items;
        }
    }

    private IReadOnlyList<ArcSelectOption<string>> MarketSortOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel?.Store is not { } store)
            {
                return [];
            }
            string[] labels = store.SortLabels;
            var items = new ArcSelectOption<string>[labels.Length];
            for (int i = 0; i < labels.Length; i++)
            {
                items[i] = new ArcSelectOption<string>(i.ToString(CultureInfo.InvariantCulture), labels[i]);
            }
            return items;
        }
    }

    private IReadOnlyList<MarketEntryItem> MarketEntryItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel?.Store is not { Entries.Count: > 0 } store)
            {
                return [];
            }
            string? selectedId = store.Detail?.Id;
            var items = new MarketEntryItem[store.Entries.Count];
            for (int i = 0; i < store.Entries.Count; i++)
            {
                PluginMarketEntry entry = store.Entries[i];
                items[i] = new MarketEntryItem(
                    $"{entry.Id}:{i}",
                    entry,
                    string.Equals(entry.Id, selectedId, StringComparison.Ordinal));
            }
            return items;
        }
    }

    private void HandleTabChanged(string key)
    {
        _activeTab.Value = key;
        if (string.Equals(key, "market", StringComparison.Ordinal) && _viewModel is { } vm)
        {
            FireAndForget.Run(vm.Store.EnsureLoadedAsync);
        }
    }

    private void HandleFilterChanged(string value)
    {
        if (_viewModel is not null)
        {
            _viewModel.FilterText = value ?? string.Empty;
        }
    }

    private void HandleCheckUpdates()
    {
        if (IsPackageBusy)
        {
            return;
        }
        FireAndForget.Run(async () =>
        {
            if (_viewModel is { } vm)
            {
                await vm.CheckUpdatesAsync();
            }
        });
    }

    private void HandleInstallVpx() => RunPackageOperation(async vm =>
    {
        string? initialDir = await StorageDefaults.DownloadsDirectoryAsync();
        IReadOnlyList<SelectedFileInfo> files = await VelaUiHost.FileDialogs.ShowOpenFileDialogAsync(new OpenFileDialogOptions
        {
            Title = Strings.Get("PluginManager_Install"),
            InitialDirectory = initialDir,
            AllowMultiple = false,
            Filters = [new FileDialogFilter(Strings.Get("PluginManager_VpxFilter"), ["vpx"])],
            OwnerWindowHandle = WindowSession?.Window.NativeWindowHandle ?? 0
        });
        if (files is [{ Path.Length: > 0 } file])
        {
            await InstallWithPromptsAsync(vm, file.Path);
        }
    });

    private void HandleUpdateAll() => RunPackageOperation(async vm =>
    {
        List<PluginRowViewModel> snapshot = vm.Plugins.Where(static r => r.CanUpdate).ToList();
        foreach (PluginRowViewModel row in snapshot)
        {
            if (_cancelOperations || !IsOpen)
            {
                break;
            }
            await UpdateRowAsync(vm, row);
        }
    });

    private void HandleUpdateRow(PluginRowViewModel row) => RunPackageOperation(vm => UpdateRowAsync(vm, row));
    private void HandleToggle(PluginRowViewModel row) { if (_viewModel is { } vm) _ = vm.ToggleAsync(row); }
    private void HandleReload(PluginRowViewModel row) { if (_viewModel is { } vm) _ = vm.ReloadPluginAsync(row); }
    private void HandleRevoke(PluginRowViewModel row) { if (_viewModel is { } vm) _ = vm.RevokeTerminalAsync(row); }
    private void HandleToggleNotifications(PluginRowViewModel row) { if (_viewModel is { } vm) FireAndForget.Run(() => vm.ToggleNotificationsAsync(row)); }
    private void HandlePluginStatusAction(PluginRowViewModel row) { if (_viewModel is { } vm) FireAndForget.Run(() => vm.RunPluginStatusActionAsync(row)); }
    private void HandleDismissNotice() => _viewModel?.DismissNotice();

    private void HandleCancelDownload()
    {
        _cancelOperations = true;
        _viewModel?.Store.CancelDownload();
    }

    private void HandleViewLog(PluginRowViewModel row) => FireAndForget.Run(async () =>
    {
        if (_viewModel is not { } vm)
        {
            return;
        }
        if (_logWindows.TryGetValue(row.Id, out PluginLogWindow? existing) && existing.IsOpen)
        {
            existing.Activate();
            await existing.RefreshAsync();
            return;
        }
        PluginLogWindow logWindow = new(vm.CreateLogViewer(row));
        _logWindows[row.Id] = logWindow;
        logWindow.Closed += () => _logWindows.Remove(row.Id);
        WowUIDesktopSession? logSession = logWindow.Open(WindowSession);
        if (logSession is not null
            && VelaUiHost.Services?.GetService(typeof(WindowLayoutStore)) is WindowLayoutStore layoutStore)
        {
            await layoutStore.RememberAsync("pluginLog", logSession, minWidth: 520, minHeight: 320);
        }
        else if (logSession is null)
        {
            _logWindows.Remove(row.Id);
        }
    });

    private void HandleUninstall(PluginRowViewModel row) => RunPackageOperation(async vm =>
    {
        bool confirmed = await MessageDialog.ConfirmAsync(
            Strings.Get("PluginManager_Uninstall"),
            Strings.Format("PluginManager_ConfirmUninstall", row.DisplayName),
            confirmText: Strings.Get("PluginManager_Uninstall"),
            danger: true,
            owner: WindowSession);
        if (confirmed && IsOpen)
        {
            await vm.UninstallAsync(row);
        }
    });

    // Market interactions
    private void HandleMarketQueryChanged(string value)
    {
        if (_viewModel?.Store is { } store)
        {
            store.Query = value ?? string.Empty;
        }
    }

    private void HandleMarketSearchSubmit(string _) => HandleMarketSearch();
    private void HandleMarketSearch() { if (_viewModel?.Store is { } store) FireAndForget.Run(store.SearchAsync); }
    private void HandleMarketRetry() { if (_viewModel?.Store is { } store) FireAndForget.Run(store.RetrySearchAsync); }
    private void HandleMarketRetryDetail() { if (_viewModel?.Store is { } store) FireAndForget.Run(store.LoadDetailAsync); }
    private void HandleMarketPrevious() { if (_viewModel?.Store is { } store) FireAndForget.Run(store.PreviousAsync); }
    private void HandleMarketNext() { if (_viewModel?.Store is { } store) FireAndForget.Run(store.NextAsync); }

    private void HandleMarketSortSelect(string? indexText)
    {
        if (_viewModel?.Store is { } store
            && int.TryParse(indexText, CultureInfo.InvariantCulture, out int index)
            && store.SortIndex != index)
        {
            store.SortIndex = index;
            FireAndForget.Run(store.SearchAsync);
        }
    }

    private void HandleMarketSelect(PluginMarketEntry entry)
    {
        if (_viewModel?.Store is { } store)
        {
            store.SelectedEntry = entry;
            BumpRevision();
        }
    }

    private void HandleMarketOpenWeb()
    {
        if (_viewModel?.Store.DetailUrl is { Length: > 0 } url)
        {
            VelaUiHost.TryOpenExternalUrl(url);
        }
    }

    private void HandleMarketInstall()
    {
        if (_viewModel?.Store is not { } store || store.CreateInstallRequest() is not { } selected)
        {
            return;
        }
        string displayName = store.DetailDisplayName;
        RunPackageOperation(async vm =>
        {
            bool trustOk = await EnsureTrustStoreUsableAsync(vm);
            if (!trustOk || !IsOpen)
            {
                return;
            }
            string? path = await vm.Store.DownloadAsync(selected, displayName);
            if (path is null)
            {
                return;
            }
            try
            {
                await InstallWithPromptsAsync(vm, path, selected);
            }
            finally
            {
                PluginManagerViewModel.DiscardDownloadedUpdate(path);
            }
        });
    }

    private async Task InstallWithPromptsAsync(
        PluginManagerViewModel vm,
        string path,
        PluginMarketVersion? expectedPackage = null,
        Func<string, CancellationToken, Task>? beforeReplace = null)
    {
        if (!IsOpen)
        {
            return;
        }
        bool trustOk = await EnsureTrustStoreUsableAsync(vm);
        if (!trustOk || !IsOpen)
        {
            return;
        }
        PluginPackageTrustInfo trust;
        try
        {
            trust = vm.InspectPackageTrust(path);
        }
        catch
        {
            await vm.InstallFromVpxAsync(path, expectedPackage: expectedPackage, beforeReplace: beforeReplace);
            return;
        }
        bool allowUntrusted = false;
        bool trustPublisher = false;
        if (trust.State == VpxSignatureState.Unsigned)
        {
            allowUntrusted = await MessageDialog.ConfirmAsync(
                Strings.Get("PluginManager_UntrustedTitle"),
                Strings.Format("PluginManager_UnsignedWarning", Path.GetFileName(path)),
                confirmText: Strings.Get("PluginManager_InstallAnyway"),
                danger: true,
                owner: WindowSession);
            if (!allowUntrusted)
            {
                return;
            }
        }
        else if (trust.State == VpxSignatureState.Untrusted)
        {
            trustPublisher = await MessageDialog.ConfirmAsync(
                Strings.Get("PluginManager_UntrustedTitle"),
                Strings.Format("PluginManager_UntrustedWarning",
                    Path.GetFileName(path), trust.PublisherFingerprint ?? "(unavailable)"),
                confirmText: Strings.Get("PluginManager_TrustAndInstall"),
                danger: true,
                owner: WindowSession);
            if (!trustPublisher)
            {
                return;
            }
            allowUntrusted = true;
        }
        if (!IsOpen)
        {
            return;
        }
        bool installed = await InstallWithPublisherCheckAsync(vm, path, allowUntrusted, expectedPackage, beforeReplace);
        if (!installed)
        {
            return;
        }
        if (trustPublisher)
        {
            try
            {
                await vm.TrustPackagePublisherAsync(path);
            }
            catch (Exception ex)
            {
                if (IsOpen)
                {
                    await MessageDialog.ShowMessageAsync(
                        Strings.Get("PluginManager_UntrustedTitle"),
                        ex.Message,
                        MessageDialogKind.Error,
                        owner: WindowSession);
                }
            }
        }
    }

    private async Task<bool> EnsureTrustStoreUsableAsync(PluginManagerViewModel vm)
    {
        string? error = await vm.GetTrustStoreErrorAsync();
        if (error is null)
        {
            return true;
        }
        if (!IsOpen)
        {
            return false;
        }
        bool reset = await MessageDialog.ConfirmAsync(
            Strings.Get("PluginManager_TrustStoreBrokenTitle"),
            Strings.Format("PluginManager_TrustStoreBrokenWarning", error),
            confirmText: Strings.Get("PluginManager_TrustStoreReset"),
            danger: true,
            owner: WindowSession);
        if (!reset || !IsOpen)
        {
            return false;
        }
        return await vm.ResetTrustStoreAsync();
    }

    private async Task UpdateRowAsync(PluginManagerViewModel vm, PluginRowViewModel row)
    {
        if (!IsOpen || !row.CanUpdate || row.AvailableVersion is not { } version)
        {
            return;
        }
        bool trustOk = await EnsureTrustStoreUsableAsync(vm);
        if (!trustOk || !IsOpen)
        {
            return;
        }
        PluginMarketVersion expected = new() { Id = row.Id, Version = version };
        string? package = await vm.DownloadUpdateAsync(row);
        if (package is null)
        {
            return;
        }
        try
        {
            if (!IsOpen)
            {
                return;
            }
            int openConnections = vm.GetOpenConnectionCount(row.Id);
            Func<string, CancellationToken, Task>? beforeReplace = null;
            if (openConnections > 0)
            {
                bool disconnect = await MessageDialog.ConfirmAsync(
                    Strings.Get("PluginManager_ActiveConnectionsTitle"),
                    Strings.Format("PluginManager_ActiveConnectionsWarning", row.DisplayName, openConnections),
                    confirmText: Strings.Get("PluginManager_DisconnectAndUpdate"),
                    danger: true,
                    owner: WindowSession);
                if (!disconnect || !IsOpen)
                {
                    return;
                }
                beforeReplace = (_, _) => vm.CloseOpenConnectionsAsync(row.Id);
            }
            if (row.PublisherUnchanged)
            {
                await vm.InstallFromVpxAsync(package, allowUntrustedPackage: true, expectedPackage: expected,
                    beforeReplace: beforeReplace);
                return;
            }
            await InstallWithPromptsAsync(vm, package, expected, beforeReplace);
        }
        finally
        {
            PluginManagerViewModel.DiscardDownloadedUpdate(package);
        }
    }

    private async Task<bool> InstallWithPublisherCheckAsync(
        PluginManagerViewModel vm,
        string path,
        bool allowUntrusted,
        PluginMarketVersion? expectedPackage,
        Func<string, CancellationToken, Task>? beforeReplace = null)
    {
        if (!IsOpen)
        {
            return false;
        }
        try
        {
            return await vm.InstallFromVpxAsync(path, allowUntrusted, expectedPackage: expectedPackage, beforeReplace: beforeReplace);
        }
        catch (PluginPublisherChangedException ex)
        {
            if (!IsOpen)
            {
                return false;
            }
            bool approved = await MessageDialog.ConfirmAsync(
                Strings.Get("PluginManager_PublisherChangedTitle"),
                Strings.Format("PluginManager_PublisherChangedWarning",
                    ex.DisplayName,
                    ex.PinnedFingerprint,
                    ex.PackageFingerprint ?? Strings.Get("PluginManager_PackageUnsigned")),
                confirmText: Strings.Get("PluginManager_InstallAnyway"),
                danger: true,
                owner: WindowSession);
            if (!approved || !IsOpen)
            {
                return false;
            }
            return await vm.InstallFromVpxAsync(path, allowUntrusted, allowPublisherChange: true, expectedPackage: expectedPackage,
                beforeReplace: beforeReplace);
        }
    }

    private void RunPackageOperation(Func<PluginManagerViewModel, Task> operation) => FireAndForget.Run(async () =>
    {
        if (_viewModel is not { IsPackageBusy: false } vm || !IsOpen)
        {
            return;
        }
        _cancelOperations = false;
        vm.IsPackageBusy = true;
        try
        {
            await operation(vm);
        }
        finally
        {
            vm.IsPackageBusy = false;
        }
    });

    private void StartPermissionTimer()
    {
        _permissionTimer?.Dispose();
        _permissionTimer = VelaUiDispatcher.StartPeriodic(TimeSpan.FromMilliseconds(500), RefreshPermissions);
    }

    private void RefreshPermissions()
    {
        if (IsOpen && _viewModel is { } vm)
        {
            FireAndForget.Run(vm.RefreshPermissionGrantsAsync);
        }
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            RequestClose();
        }
    }

    private void HandleClosed()
    {
        _closed = true;
        _permissionTimer?.Dispose();
        _permissionTimer = null;
        foreach (PluginLogWindow logWin in _logWindows.Values.ToArray())
        {
            logWin.RequestClose();
        }
        _logWindows.Clear();
        PluginManagerViewModel? vm = _viewModel;
        DetachViewModel();
        vm?.Dispose();
    }

    private void AttachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Plugins.CollectionChanged += OnCollectionChanged;
        _viewModel.Store.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Store.Entries.CollectionChanged += OnCollectionChanged;
    }

    private void DetachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Plugins.CollectionChanged -= OnCollectionChanged;
        _viewModel.Store.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Store.Entries.CollectionChanged -= OnCollectionChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void BumpRevision() => _vmRevision.Value = _vmRevision.Peek() + 1;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        _activeTab.Attach(ref disposables);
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
