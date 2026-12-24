using System.Globalization;
using VelaShell.Core.Models;
using VelaShell.Services.XServer;
using VelaShell.Splash;
using VelaShell.Splash.Designs;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Tests.Splash;

/// <summary>
/// 五套启动画面样式在不同主题、不同时刻下都画得出来,而且画在该画的地方。
/// </summary>
/// <remarks>
/// 渲染进一块托管像素画布再看像素:卡片圆角外必须透明(分层窗口靠它露出投影、穿透点击),
/// 卡片内贴边处必须是该样式的底色(说明配色确实来自所选主题),内容区必须真画了东西。
/// 设 <c>VELASHELL_VISUAL_QA_DIR</c> 时把每一张都存成 PNG,方便人眼过一遍。
/// </remarks>
[TestClass]
public sealed class SplashRendererTests
{
    private static readonly string[] Themes = ["dark", "light", "tokyo-night", "github-light", "sakura"];

    private static readonly double[] Moments = [0, 200, 700, 2000, 4500];

    public static IEnumerable<object[]> StyleAndTheme =>
        from style in SplashStyles.All
        where style != SplashStyles.None
        from theme in Themes
        select new object[] { style, theme };

    [TestMethod]
    [DynamicData(nameof(StyleAndTheme))]
    public void EveryStyle_RendersInEveryTheme(string style, string theme)
    {
        var palette = SplashPalette.Resolve(theme, null, systemPrefersDark: true);
        using SplashRenderer renderer = CreateRenderer(style, palette);
        SplashSimulation simulation = new();

        foreach (double moment in Moments)
        {
            DecodedImage image = Render(renderer, simulation.At(moment));

            Assert.AreEqual((byte)0, GetPixel(image, 0, 0).A, $"{style}/{theme}@{moment}: 圆角外应当透明。");
            ColorRgba expected = style is SplashStyles.Terminal or SplashStyles.Prompt ? palette.Terminal : palette.Page;
            AssertClose(expected, GetPixel(image, 3, 170), $"{style}/{theme}@{moment}: 贴边处应是主题底色。");
            Assert.IsGreaterThan(120, CountInk(image, expected), $"{style}/{theme}@{moment}: 内容区几乎什么都没画。");
            SaveForReview(image, $"splash-{style}-{theme}-{moment:0}.png");
        }
    }

    [TestMethod]
    public void NoneAndUnknownStyles_FallBackToClassic()
    {
        var palette = SplashPalette.Resolve("dark", null, true);
        using SplashRenderer none = CreateRenderer(SplashStyles.None, palette);
        using SplashRenderer unknown = CreateRenderer("hologram", palette);

        Assert.AreEqual(SplashStyles.None, none.Style);
        Assert.AreEqual(SplashStyles.Classic, unknown.Style);
        DecodedImage image = Render(none, new SplashSimulation().At(500));
        AssertClose(palette.Page, GetPixel(image, 3, 170), "「不显示」不会走到渲染;真走到了也按经典样式画。");
    }

    [TestMethod]
    public void ReleasingTheOldRenderer_DoesNotBreakTheOneThatReplacedIt()
    {
        // 设置页换样式时是「先建新的、再放旧的」:旧渲染器释放后不得破坏新渲染器的共享字形/图像资源。
        var palette = SplashPalette.Resolve("dark", null, true);
        SplashFrame frame = new SplashSimulation().At(2000);
        DecodedImage expected = RenderIsolated("terminal", palette, frame);

        SplashRenderer old = CreateRenderer("classic", palette);
        _ = Render(old, frame);
        using SplashRenderer replacement = CreateRenderer("terminal", palette);
        old.Dispose();
        DecodedImage actual = Render(replacement, frame);

        Assert.AreEqual(0, CountDifferences(expected, actual), "旧渲染器释放之后,新渲染器画出来的和单独画的不一样。");
    }

    [TestMethod]
    public void Palette_FollowsSystemAndAccentOverride()
    {
        Assert.AreEqual(SplashPalette.From(UiThemeCatalog.DefaultDark, null), SplashPalette.Resolve("system", null, true));
        Assert.AreEqual(SplashPalette.From(UiThemeCatalog.DefaultLight, null), SplashPalette.Resolve("system", null, false));
        Assert.AreEqual(SplashPalette.From(UiThemeCatalog.DefaultDark, null), SplashPalette.Resolve("no-such-theme", "", true));

        var custom = SplashPalette.Resolve("nord", "#FF8800", true);
        Assert.AreEqual(new ColorRgba(0xFF, 0x88, 0x00, 0xFF), custom.Accent);
        Assert.AreEqual(SplashPalette.Resolve("nord", null, true).Accent, SplashPalette.Resolve("nord", "not a color", true).Accent);
    }

    [TestMethod]
    public void ClassicDots_SlowDownInTheMiddleAndFadeAtTheEnds()
    {
        (double start, double startOpacity) = ClassicSplash.DotAt(0);
        (double end, double endOpacity) = ClassicSplash.DotAt(0.9999);
        Assert.IsLessThan(0, start);
        Assert.IsGreaterThan(1, end);
        Assert.AreEqual(0, startOpacity, 1e-9);
        Assert.AreEqual(0, endOpacity, 1e-2);

        double middleSpeed = ClassicSplash.DotAt(0.55).Position - ClassicSplash.DotAt(0.45).Position;
        double edgeSpeed = ClassicSplash.DotAt(0.25).Position - ClassicSplash.DotAt(0.15).Position;
        Assert.IsLessThan(edgeSpeed, middleSpeed, "中段应当比两头慢。");
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("zh-CN")]
    [DataRow("zh-TW")]
    [DataRow("ja-JP")]
    [DataRow("ko-KR")]
    public void Strings_ResolveInEveryLanguage(string culture)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo(culture);
            var strings = SplashStrings.Load();

            string[] all = [.. strings.Stages, .. strings.MascotLines, strings.Starting, strings.Ready, strings.Tagline,
                            strings.ConstellationName, strings.MascotHello, strings.MascotReady];
            Assert.DoesNotContain(s => s.StartsWith("Splash_", StringComparison.Ordinal), all, "有文案没取到,显示成了键名。");
            Assert.StartsWith("v", strings.Version);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private static SplashRenderer CreateRenderer(string style, SplashPalette palette) =>
        SplashRenderer.Create(style, palette, SplashStrings.Load(), SplashResources.Create(CultureInfo.GetCultureInfo("zh-CN")));

    private static DecodedImage Render(SplashRenderer renderer, SplashFrame frame) =>
        renderer.RenderToImage(frame, (int)SplashRenderer.Width, (int)SplashRenderer.Height);

    private static DecodedImage RenderIsolated(string style, SplashPalette palette, SplashFrame frame)
    {
        using SplashRenderer renderer = CreateRenderer(style, palette);
        return Render(renderer, frame);
    }

    private static ColorRgba GetPixel(DecodedImage image, int x, int y)
    {
        int offset = ((y * image.Width) + x) * 4;
        ReadOnlySpan<byte> px = image.Rgba8888Pixels;
        return new ColorRgba(px[offset], px[offset + 1], px[offset + 2], px[offset + 3]);
    }

    private static int CountDifferences(DecodedImage left, DecodedImage right)
    {
        if (left.Width != right.Width || left.Height != right.Height)
        {
            return Math.Max(left.Width * left.Height, right.Width * right.Height);
        }
        ReadOnlySpan<byte> a = left.Rgba8888Pixels;
        ReadOnlySpan<byte> b = right.Rgba8888Pixels;
        int count = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2] || a[i + 3] != b[i + 3])
            {
                count++;
            }
        }
        return count;
    }

    private static int CountInk(DecodedImage image, ColorRgba background)
    {
        int count = 0;
        for (int y = 10; y < image.Height - 10; y += 2)
        {
            for (int x = 10; x < image.Width - 10; x += 2)
            {
                ColorRgba pixel = GetPixel(image, x, y);
                if (Math.Abs(pixel.R - background.R) + Math.Abs(pixel.G - background.G) + Math.Abs(pixel.B - background.B) > 30)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static void AssertClose(ColorRgba expected, ColorRgba actual, string message)
    {
        int distance = Math.Abs(expected.R - actual.R) + Math.Abs(expected.G - actual.G) + Math.Abs(expected.B - actual.B);
        Assert.IsLessThanOrEqualTo(6, distance, $"{message} 期望 {expected},实际 {actual}");
    }

    private static void SaveForReview(DecodedImage image, string fileName)
    {
        string? directory = Environment.GetEnvironmentVariable("VELASHELL_VISUAL_QA_DIR");
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }
        Directory.CreateDirectory(directory);
        using FileStream output = File.Create(Path.Combine(directory, fileName));
        WindowScreenshot.EncodePng(image, output);
    }
}
