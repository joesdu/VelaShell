using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VelaShell.Core.Resources;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Infrastructure.Plugins.Market;
using VelaShell.PluginSdk.Packaging;
using VelaShell.ViewModels;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>
/// 插件管理窗口(自绘卡片窗口,与资源监视器同规格):列出插件、启停、卸载、
/// 撤销敏感能力授权、从本地 .vpx 或商店安装。
/// </summary>
public partial class PluginManagerWindow : Window
{
    private readonly DispatcherTimer _permissionRefresh = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _cancelOperations;
    /// <summary>初始化窗口,按平台装外框(最大化时卡片铺满、抓取区让位也由 <see cref="WindowChrome" /> 管)。</summary>
    public PluginManagerWindow()
    {
        InitializeComponent();
        WindowChrome.Apply(this, WindowChromeKind.Tool, ResizeGrips);
        _permissionRefresh.Tick += (_, _) => RefreshPermissions();
        Opened += (_, _) => { _permissionRefresh.Start(); RefreshPermissions(); };
        Activated += (_, _) => RefreshPermissions();
        Closed += (_, _) =>
        {
            _permissionRefresh.Stop();
            (DataContext as PluginManagerViewModel)?.Dispose();
        };
    }

    private PluginManagerViewModel? ViewModel => DataContext as PluginManagerViewModel;

    private void RefreshPermissions()
    {
        if (IsVisible && ViewModel is { } vm)
            FireAndForget.Run(vm.RefreshPermissionGrantsAsync);
    }

    private void Header_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }
        this.BeginWindowMoveDrag(e);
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

    private void Minimize_Click(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void Close_Click(object? sender, RoutedEventArgs e) => this.PostClose();

    private void DismissNotice_Click(object? sender, RoutedEventArgs e) => ViewModel?.DismissNotice();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Toggle_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PluginRowViewModel row } && ViewModel is { } vm)
        {
            _ = vm.ToggleAsync(row);
        }
    }

    private void Reload_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PluginRowViewModel row } && ViewModel is { } vm)
        {
            _ = vm.ReloadPluginAsync(row);
        }
    }

    /// <summary>每个插件至多一扇日志窗口,按插件 id 去重;关掉插件管理窗口时一并关掉(它们以本窗口为属主)。</summary>
    private readonly Dictionary<string, PluginLogWindow> _logWindows = [with(StringComparer.Ordinal)];

    private void ViewLog_Click(object? sender, RoutedEventArgs e) => FireAndForget.Run(async () =>
    {
        if (sender is not Control { DataContext: PluginRowViewModel row } || ViewModel is not { } vm)
        {
            return;
        }
        if (_logWindows.TryGetValue(row.Id, out PluginLogWindow? existing))
        {
            existing.Activate();
            await existing.RefreshAsync();
            return;
        }
        PluginLogWindow window = new() { DataContext = vm.CreateLogViewer(row) };
        _logWindows[row.Id] = window;
        window.Closed += (_, _) => _logWindows.Remove(row.Id);
        // 尺寸与位置记忆同其它工具窗口:各插件的日志窗口共用一条 —— 用户调的是「日志窗口」,不是某个插件的。
        if ((Avalonia.Application.Current as App)?.Services?.GetService(typeof(Services.WindowLayoutStore))
            is Services.WindowLayoutStore layoutStore)
        {
            await layoutStore.RememberAsync("pluginLog", window);
        }
        // 读布局那一下里插件管理窗口可能已经关了:那就不开了(属主没了,开出来的是一扇孤窗)。
        if (IsVisible)
        {
            window.Show(this);
        }
        else
        {
            _logWindows.Remove(row.Id);
        }
    });

    private void Revoke_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PluginRowViewModel row } && ViewModel is { } vm)
        {
            _ = vm.RevokeTerminalAsync(row);
        }
    }

    private void ToggleNotifications_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PluginRowViewModel row } && ViewModel is { } vm)
        {
            FireAndForget.Run(() => vm.ToggleNotificationsAsync(row));
        }
    }

    private void PluginStatusAction_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PluginRowViewModel row } && ViewModel is { } vm)
        {
            FireAndForget.Run(() => vm.RunPluginStatusActionAsync(row));
        }
    }

    private void Uninstall_Click(object? sender, RoutedEventArgs e) => RunPackageOperation(async vm =>
    {
        if (sender is not Control { DataContext: PluginRowViewModel row })
        {
            return;
        }
        bool confirmed = await MessageDialog.ConfirmAsync(this,
            Strings.Get("PluginManager_Uninstall"),
            Strings.Format("PluginManager_ConfirmUninstall", row.DisplayName),
            confirmText: Strings.Get("PluginManager_Uninstall"),
            danger: true);
        if (confirmed && IsVisible)
        {
            await vm.UninstallAsync(row);
        }
    });

    private void Install_Click(object? sender, RoutedEventArgs e) => RunPackageOperation(async vm =>
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Strings.Get("PluginManager_Install"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(Strings.Get("PluginManager_VpxFilter")) { Patterns = ["*.vpx"] }
            ]
        });
        if (files is [{ } file] && file.TryGetLocalPath() is { } path)
        {
            await InstallWithPromptsAsync(vm, path);
        }
    });

    /// <summary>
    /// 走一遍"该问的都问过"的安装:未签名 / 陌生发布者先确认一次,装的时候撞上"换了发布者"
    /// 再把两个指纹摆出来问第二次。
    /// </summary>
    /// <remarks>
    /// 手动装 <c>.vpx</c> 与"更新时发布者变过"共用这一条。两条路各写一份的话,
    /// 迟早有一份会漏掉其中一问 —— 而漏掉的那一问正是拦住冒名覆盖安装的那道闸。
    /// </remarks>
    /// <param name="vm">插件管理视图模型。</param>
    /// <param name="path">包路径。</param>
    /// <param name="expectedPackage">商店安装目标,在所有确认重试中保持一致。</param>
    /// <param name="beforeReplace">全部校验通过、即将替换旧版前的回调(用于断开该插件的连接)。</param>
    private async Task InstallWithPromptsAsync(PluginManagerViewModel vm, string path, PluginMarketVersion? expectedPackage = null,
        Func<string, CancellationToken, Task>? beforeReplace = null)
    {
        if (!IsVisible || !await EnsureTrustStoreUsableAsync(vm) || !IsVisible)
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
            // 让统一安装路径生成本地化错误提示(损坏摘要/错误格式等)。
            await vm.InstallFromVpxAsync(path, expectedPackage: expectedPackage, beforeReplace: beforeReplace);
            return;
        }
        bool allowUntrusted = false;
        bool trustPublisher = false;
        if (trust.State == VpxSignatureState.Unsigned)
        {
            allowUntrusted = await MessageDialog.ConfirmAsync(this,
                Strings.Get("PluginManager_UntrustedTitle"),
                Strings.Format("PluginManager_UnsignedWarning", Path.GetFileName(path)),
                confirmText: Strings.Get("PluginManager_InstallAnyway"),
                danger: true);
            if (!allowUntrusted)
            {
                return;
            }
        }
        else if (trust.State == VpxSignatureState.Untrusted)
        {
            trustPublisher = await MessageDialog.ConfirmAsync(this,
                Strings.Get("PluginManager_UntrustedTitle"),
                Strings.Format("PluginManager_UntrustedWarning",
                    Path.GetFileName(path), trust.PublisherFingerprint ?? "(unavailable)"),
                confirmText: Strings.Get("PluginManager_TrustAndInstall"),
                danger: true);
            if (!trustPublisher)
            {
                return;
            }
            allowUntrusted = true;
        }
        // 信任发布者这一步挪到安装之后:这个包可能正是在顶替一个已装插件的发布者身份,
        // 而那一问要等解出包里的 id 才问得出来。先把新公钥收进信任库,等于用户还没被告知
        // "换人了",就已经替这把钥匙签下了"以后它的包一律直接信任"。
        if (!IsVisible || !await InstallWithPublisherCheckAsync(vm, path, allowUntrusted, expectedPackage, beforeReplace))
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
                // 装是装上了(它自带的收据钉住了这把公钥),只是没进全局信任库 ——
                // 失败方向朝着"信任更少",说清楚即可,不必回滚一次用户明确要的安装。
                if (IsVisible)
                {
                    await MessageDialog.ShowMessageAsync(this,
                        Strings.Get("PluginManager_UntrustedTitle"), ex.Message, MessageDialogKind.Error);
                }
            }
        }
    }

    /// <summary>
    /// 信任库读不出来时先问一句要不要重建;可用、或用户同意重建且成功时返回 <see langword="true" />。
    /// </summary>
    /// <remarks>
    /// 放在签名那几问之前:库读不出来时,"信任发布者"要写进的正是这个库,
    /// 用户点了"信任并安装"只会先装失败、再收一个信任失败的错 —— 看起来就像"我明明信任了还是不行"。
    /// 重建不自动做:读不出来也可能是有人改写了密文,抹掉已信任发布者与防篡改收据得由用户点头。
    /// </remarks>
    private async Task<bool> EnsureTrustStoreUsableAsync(PluginManagerViewModel vm)
    {
        if (await vm.GetTrustStoreErrorAsync() is not { } error)
        {
            return true;
        }
        if (!IsVisible) return false;
        bool reset = await MessageDialog.ConfirmAsync(this,
            Strings.Get("PluginManager_TrustStoreBrokenTitle"),
            Strings.Format("PluginManager_TrustStoreBrokenWarning", error),
            confirmText: Strings.Get("PluginManager_TrustStoreReset"),
            danger: true);
        return reset && IsVisible && await vm.ResetTrustStoreAsync();
    }

    /// <summary>行内「更新到 x.y.z」:先把包下下来,再按发布者变没变决定怎么装。</summary>
    /// <remarks>
    /// 指纹与安装时钉住的那一个对得上,就直接装 —— 用户当初点头认下的就是这把钥匙,
    /// 为同一个人的下一版再问一遍,问的是同一个问题。对不上(换人了,或者这一版干脆没签名)
    /// 则一律走完整确认流程,把指纹摆出来让用户自己判断。
    /// </remarks>
    private void Update_Click(object? sender, RoutedEventArgs e) => RunPackageOperation(async vm =>
    {
        if (sender is Control { DataContext: PluginRowViewModel row })
        {
            await UpdateRowAsync(vm, row);
        }
    });

    /// <summary>「全部更新」:把此刻能直接装的都装了。</summary>
    private void UpdateAll_Click(object? sender, RoutedEventArgs e) => RunPackageOperation(async vm =>
    {
        // 先快照:每装完一个,Changed 事件都会把 Plugins 整体重建,边遍历边重建必然出事。
        foreach (PluginRowViewModel row in vm.Plugins.Where(r => r.CanUpdate).ToList())
        {
            if (_cancelOperations || !IsVisible) break;
            await UpdateRowAsync(vm, row);
        }
    });

    /// <summary>「检查更新」:离线时那一次查不到,用户得有个地方重来。</summary>
    private void CheckUpdates_Click(object? sender, RoutedEventArgs e) => FireAndForget.Run(async () =>
    {
        if (ViewModel is { } vm)
        {
            await vm.CheckUpdatesAsync();
        }
    });

    /// <summary>下载并安装某一行的新版本。</summary>
    /// <param name="vm">插件管理视图模型。</param>
    /// <param name="row">要更新的那一行。</param>
    private async Task UpdateRowAsync(PluginManagerViewModel vm, PluginRowViewModel row)
    {
        if (!IsVisible || !row.CanUpdate || row.AvailableVersion is not { } version
            || !await EnsureTrustStoreUsableAsync(vm) || !IsVisible)
        {
            return;
        }
        PluginMarketVersion expected = new() { Id = row.Id, Version = version };
        if (await vm.DownloadUpdateAsync(row) is not { } package)
        {
            return;
        }
        try
        {
            if (!IsVisible) return;
            int openConnections = vm.GetOpenConnectionCount(row.Id);
            Func<string, CancellationToken, Task>? beforeReplace = null;
            if (openConnections > 0)
            {
                bool disconnect = await MessageDialog.ConfirmAsync(this,
                    Strings.Get("PluginManager_ActiveConnectionsTitle"),
                    Strings.Format("PluginManager_ActiveConnectionsWarning", row.DisplayName, openConnections),
                    confirmText: Strings.Get("PluginManager_DisconnectAndUpdate"),
                    danger: true);
                if (!disconnect || !IsVisible)
                {
                    return;
                }
                // 不在这里就断:后面还有发布者变更确认、验签与清单校验,任何一步被拒或失败,
                // 连接都白断了。交给安装流程,在所有闸都放行、即将替换旧版时再断。
                beforeReplace = (_, _) => vm.CloseOpenConnectionsAsync(row.Id);
            }
            if (row.PublisherUnchanged)
            {
                // 同一把私钥签的下一版:发布者连续性那一闸自会放行。这里的 allowUntrustedPackage
                // 补的是另一种情况 —— 这把公钥本就不在全局信任库里(它当初正是这么装进来的),
                // 不给放行的话,一个从未换过人的插件反而永远升不了级。
                await vm.InstallFromVpxAsync(package, allowUntrustedPackage: true, expectedPackage: expected,
                    beforeReplace: beforeReplace);
                return;
            }
            await InstallWithPromptsAsync(vm, package, expected, beforeReplace);
        }
        finally
        {
            // 包下在数据根里(不是系统临时目录),没人替我们清:装完、没装、取消都删。
            PluginManagerViewModel.DiscardDownloadedUpdate(package);
        }
    }

    /// <summary>
    /// 装一次;撞上"发布者换了"就把两个指纹摆给用户,认了再带着授权装第二次。
    /// </summary>
    /// <remarks>
    /// 拦下时那个已经装着的插件一根毫毛都没动(闸在卸载旧版之前),所以"再来一次"是安全的。
    /// 之所以不由界面先去解析包、把这一问并进前面那个对话框:那样"问的时候看到的"与
    /// "装下去的"就成了两次独立的解析,中间留一条缝。判断只在 PluginManager 里做一次,
    /// 界面只负责把它抛出来的那几个字段念给用户听。
    /// </remarks>
    /// <returns>是否已经装上。</returns>
    private async Task<bool> InstallWithPublisherCheckAsync(
        PluginManagerViewModel vm, string path, bool allowUntrusted, PluginMarketVersion? expectedPackage,
        Func<string, CancellationToken, Task>? beforeReplace = null)
    {
        if (!IsVisible) return false;
        try
        {
            return await vm.InstallFromVpxAsync(path, allowUntrusted, expectedPackage: expectedPackage, beforeReplace: beforeReplace);
        }
        catch (PluginPublisherChangedException ex)
        {
            if (!IsVisible) return false;
            bool approved = await MessageDialog.ConfirmAsync(this,
                Strings.Get("PluginManager_PublisherChangedTitle"),
                Strings.Format("PluginManager_PublisherChangedWarning",
                    ex.DisplayName, ex.PinnedFingerprint,
                    ex.PackageFingerprint ?? Strings.Get("PluginManager_PackageUnsigned")),
                confirmText: Strings.Get("PluginManager_InstallAnyway"),
                danger: true);
            if (!approved || !IsVisible)
            {
                return false;
            }
            return await vm.InstallFromVpxAsync(path, allowUntrusted, allowPublisherChange: true, expectedPackage: expectedPackage,
                beforeReplace: beforeReplace);
        }
    }

    private void RunPackageOperation(Func<PluginManagerViewModel, Task> operation) => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { IsPackageBusy: false } vm || !IsVisible) return;
        _cancelOperations = false;
        vm.IsPackageBusy = true;
        try { await operation(vm); }
        finally { vm.IsPackageBusy = false; }
    });

    private void ManagerTabs_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, ManagerTabs) && ManagerTabs.SelectedIndex == 1 && ViewModel is { } vm)
            FireAndForget.Run(vm.Store.EnsureLoadedAsync);
    }

    private void CancelDownload_Click(object? sender, RoutedEventArgs e)
    {
        _cancelOperations = true;
        ViewModel?.Store.CancelDownload();
    }

    private void MarketInstall_Click(object? sender, EventArgs e)
    {
        if (ViewModel?.Store is not { } store || store.CreateInstallRequest() is not { } selected) return;
        string displayName = store.DetailDisplayName;
        RunPackageOperation(async vm =>
        {
            if (!await EnsureTrustStoreUsableAsync(vm) || !IsVisible) return;
            if (await vm.Store.DownloadAsync(selected, displayName) is not { } path) return;
            try { await InstallWithPromptsAsync(vm, path, selected); }
            finally { PluginManagerViewModel.DiscardDownloadedUpdate(path); }
        });
    }

    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            this.PostClose();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }
}
