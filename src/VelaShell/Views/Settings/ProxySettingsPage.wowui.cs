using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Views.Settings;

/// <summary>网络代理设置页：配置应用出站连接代理类型、地址端口、认证凭据、远端 DNS 与模式说明。</summary>
public partial class ProxySettingsPage
{
    internal sealed record ProxyModeHelpRow(string Key, string Name, string Description);

    /// <summary>初始化网络代理设置页。</summary>
    public ProxySettingsPage()
    {
    }

    /// <summary>以指定视图模型初始化网络代理设置页。</summary>
    public ProxySettingsPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
    }

    /// <inheritdoc />
    protected override void CollectWatches(
        SettingsViewModel viewModel,
        ICollection<INotifyPropertyChanged> npcTargets,
        ICollection<INotifyCollectionChanged> nccTargets)
    {
        npcTargets.Add(viewModel);
        npcTargets.Add(viewModel.Proxy);
    }

    private static string PageTitle => L("SetProxy_Title");
    private static string PageSubtitle => L("SetProxy_Subtitle");
    private static string ProxyTypeLabel => L("SetProxy_Type");
    private static string ProxyTypeDesc => L("SetProxy_TypeDesc");
    private static string SettingsSectionTitle => L("SetProxy_SettingsSection");
    private static string HostLabel => L("SetProxy_Host");
    private static string PortLabel => L("SetProxy_Port");
    private static string UsernameLabel => L("SetProxy_Username");
    private static string PasswordLabel => L("SetProxy_Password");
    private static string ProxyDnsLabel => L("SetProxy_ProxyDns");
    private static string ProxyDnsDesc => L("SetProxy_ProxyDnsDesc");
    private static string ModesTitle => L("SetProxy_ModesTitle");
    private static string ModesIntro => L("SetProxy_ModesIntro");
    private static string ModesScope => L("SetProxy_ModesScope");
    private static string ModesPick => L("SetProxy_ModesPick");

    private int ProxyTypeIndex { get { TrackRevision(); return ViewModel?.ProxyTypeIndex ?? 0; } }
    private bool IsProxyEditable { get { TrackRevision(); return ViewModel?.IsProxyEditable ?? false; } }
    private string ProxyHost { get { TrackRevision(); return ViewModel?.Proxy.Host ?? string.Empty; } }
    private decimal ProxyPort { get { TrackRevision(); return ViewModel?.Proxy.Port ?? 0; } }
    private string ProxyUsername { get { TrackRevision(); return ViewModel?.Proxy.Username ?? string.Empty; } }
    private string ProxyPassword { get { TrackRevision(); return ViewModel?.Proxy.Password ?? string.Empty; } }
    private bool ProxyDns { get { TrackRevision(); return ViewModel?.Proxy.ProxyDns ?? true; } }

    private static IReadOnlyList<ArcSelectOption<int>> ProxyTypeOptions =>
    [
        new(0, L("SetProxy_TypeNone")),
        new(1, L("SetProxy_TypeSystem")),
        new(2, L("SetProxy_TypeHttp")),
        new(3, L("SetProxy_TypeSocks5")),
        new(4, L("SetProxy_TypeHttps"))
    ];

    internal static IReadOnlyList<ProxyModeHelpRow> ModeDescriptions =>
    [
        new("none", L("SetProxy_TypeNone"), L("SetProxy_ModeNoneDesc")),
        new("system", L("SetProxy_TypeSystem"), L("SetProxy_ModeSystemDesc")),
        new("http", L("SetProxy_TypeHttp"), L("SetProxy_ModeHttpDesc")),
        new("socks5", L("SetProxy_TypeSocks5"), L("SetProxy_ModeSocks5Desc")),
        new("https", L("SetProxy_TypeHttps"), L("SetProxy_ModeHttpsDesc"))
    ];

    private void OnProxyTypeChanged(int value) { if (ViewModel is { } vm) vm.ProxyTypeIndex = value; }
    private void OnProxyHostChanged(string value) { if (ViewModel is { } vm) vm.Proxy.Host = value; }
    private void OnProxyPortChanged(decimal value) { if (ViewModel is { } vm) vm.Proxy.Port = (int)value; }
    private void OnProxyUsernameChanged(string value) { if (ViewModel is { } vm) vm.Proxy.Username = value; }
    private void OnProxyPasswordChanged(string value) { if (ViewModel is { } vm) vm.Proxy.Password = value; }
    private void OnProxyDnsChanged(bool value) { if (ViewModel is { } vm) vm.Proxy.ProxyDns = value; }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) =>
        BeginPageBuild(ref ctx, ref disposables);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables) =>
        CompletePageBuild(ref ctx, rootNode, ref disposables);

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
