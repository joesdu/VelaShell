using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.Settings;

/// <summary>支持与捐赠页：使用 <see cref="ArcQrCode" /> 展示捐赠二维码，并提供外部链接打开与剪贴板复制反馈。</summary>
public partial class DonatePage
{
    private const string WisePaymentLink = "https://wise.com/pay/me/yud162";
    private const string AfdianPaymentLink = "https://afdian.com/a/velashell";

    private bool _wiseCopied;
    private IDisposable? _copyResetTimer;

    /// <summary>初始化支持与捐赠页。</summary>
    public DonatePage()
    {
    }

    /// <summary>以指定视图模型初始化支持与捐赠页。</summary>
    public DonatePage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
    }

    private static string PageTitle => L("SetDonate_Title");
    private static string PageSubtitle => L("SetDonate_Subtitle");
    private static string IntroText => L("SetDonate_Intro");
    private static string ContributeTitle => L("SetDonate_ContributeTitle");
    private static string ContributeBody => L("SetDonate_ContributeBody");
    private static string CoffeeTitle => L("SetDonate_CoffeeTitle");
    private static string CoffeeDesc => L("SetDonate_CoffeeDesc");
    private static string AlipayLabel => L("SetDonate_Alipay");
    private static string WeChatPayLabel => L("SetDonate_WeChatPay");
    private static string InternationalTitle => L("SetDonate_InternationalTitle");
    private static string InternationalDesc => L("SetDonate_InternationalDesc");
    private static string WiseHint => L("SetDonate_WiseHint");
    private static string OpenInBrowserTip => L("SetDonate_OpenInBrowser");
    private static string ThanksText => L("SetDonate_Thanks");
    private static string WiseLink => WisePaymentLink;
    private static string AfdianLink => AfdianPaymentLink;

    private bool IsWiseCopied { get { TrackRevision(); return _wiseCopied; } }
    private string CopyWiseButtonText => IsWiseCopied ? L("SetDonate_Copied") : L("SetDonate_CopyPaymentLink");

    private static void HandleOpenAfdianLink() => _ = VelaUiHost.TryOpenExternalUrl(AfdianPaymentLink);
    private static void HandleOpenWiseLink() => _ = VelaUiHost.TryOpenExternalUrl(WisePaymentLink);

    private void HandleCopyWiseLink() => FireAndForget.Run(async () =>
    {
        bool copied = await VelaUiHost.Clipboard.SetTextAsync(WisePaymentLink);
        if (!copied)
        {
            return;
        }
        _wiseCopied = true;
        BumpRevision();
        _copyResetTimer?.Dispose();
        _copyResetTimer = VelaUiDispatcher.RunOnce(TimeSpan.FromSeconds(1.5), () =>
        {
            _wiseCopied = false;
            BumpRevision();
        });
    });

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) =>
        BeginPageBuild(ref ctx, ref disposables);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        CompletePageBuild(ref ctx, rootNode, ref disposables);
        disposables.Add(new ActionDisposable(() =>
        {
            _copyResetTimer?.Dispose();
            _copyResetTimer = null;
        }));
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
