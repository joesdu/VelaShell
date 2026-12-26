using System.Reflection;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Rendering.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.Settings;

/// <summary>支持与捐赠页：展示内置支付宝、微信与 Wise 收款码图片，并提供链接打开与剪贴板复制反馈。</summary>
public partial class DonatePage
{
    private const string WisePaymentLink = "https://wise.com/pay/me/yud162";
    private const string AlipayAssetUri = "velashell://asset/donate-alipay.png";
    private const string WeChatAssetUri = "velashell://asset/donate-wechat.png";
    private const string WiseAssetUri = "velashell://asset/donate-wise.png";

    private static readonly Lazy<DecodedImage?> AlipayBitmap = new(() => DecodeEmbeddedAsset("VelaShell.Assets.donate-alipay.png"));
    private static readonly Lazy<DecodedImage?> WeChatBitmap = new(() => DecodeEmbeddedAsset("VelaShell.Assets.donate-wechat.png"));
    private static readonly Lazy<DecodedImage?> WiseBitmap = new(() => DecodeEmbeddedAsset("VelaShell.Assets.donate-wise.png"));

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
    private static string AlipayImageUri => AlipayBitmap.Value is not null ? AlipayAssetUri : string.Empty;
    private static string WeChatImageUri => WeChatBitmap.Value is not null ? WeChatAssetUri : string.Empty;
    private static string WiseImageUri => WiseBitmap.Value is not null ? WiseAssetUri : string.Empty;
    private static float AlipayImageHeight => ComputeHeight(AlipayBitmap.Value, 220f, 261f);
    private static float WeChatImageHeight => ComputeHeight(WeChatBitmap.Value, 220f, 261f);
    private static float WiseImageHeight => ComputeHeight(WiseBitmap.Value, 180f, 180f);

    private bool IsWiseCopied { get { TrackRevision(); return _wiseCopied; } }
    private string CopyWiseButtonText => IsWiseCopied ? L("SetDonate_Copied") : L("SetDonate_CopyPaymentLink");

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

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        BeginPageBuild(ref ctx, ref disposables);
        RegisterDonateImages(ctx.Arena);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        RegisterDonateImages(ctx.Arena);
        CompletePageBuild(ref ctx, rootNode, ref disposables);
        disposables.Add(new ActionDisposable(() =>
        {
            _copyResetTimer?.Dispose();
            _copyResetTimer = null;
        }));
    }

    private void RegisterDonateImages(NodeArena arena)
    {
        RenderFramePipeline? pipeline = NodeImageBinding.TryGetPipeline(arena) ?? OwnerSession?.Pipeline;
        if (pipeline is null)
        {
            return;
        }
        if (AlipayBitmap.Value is { } alipay)
        {
            pipeline.Images.Register(ImageKey.FromUri(AlipayAssetUri), alipay);
        }
        if (WeChatBitmap.Value is { } wechat)
        {
            pipeline.Images.Register(ImageKey.FromUri(WeChatAssetUri), wechat);
        }
        if (WiseBitmap.Value is { } wise)
        {
            pipeline.Images.Register(ImageKey.FromUri(WiseAssetUri), wise);
        }
    }

    private static float ComputeHeight(DecodedImage? image, float targetWidth, float fallbackHeight)
    {
        if (image is null || image.Width <= 0 || image.Height <= 0)
        {
            return fallbackHeight;
        }
        return MathF.Round(targetWidth * image.Height / image.Width);
    }

    private static DecodedImage? DecodeEmbeddedAsset(string resourceName)
    {
        using Stream? stream = typeof(DonatePage).Assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return null;
        }
        using var ms = new MemoryStream((int)Math.Min(stream.Length, 2 * 1024 * 1024));
        stream.CopyTo(ms);
        return SimdCodecsImageDecoder.Default.TryDecode(ms.ToArray(), out DecodedImage? decoded, premultiplyAlpha: true)
            ? decoded
            : null;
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
