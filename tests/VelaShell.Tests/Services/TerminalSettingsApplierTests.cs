using System.Text;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;

namespace VelaShell.Tests.Services;

/// <summary>
/// 「设置 → 终端控件」的映射。
/// </summary>
[TestClass]
[TestCategory("TerminalSettings")]
public sealed class TerminalSettingsApplierTests
{
    [ClassInitialize]
    public static void Init(TestContext _)
    {
        HeadlessUi.EnsureInitialized();
        // GBK / Big5 一族在旧代码页里,注册之后才取得到(生产路径由 Program.Main 注册)。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static void OnUi(Action body) => HeadlessUi.RunOnUi(_ => body());

    private static UiTheme Theme() => UiThemeCatalog.Resolve("VelaDark", systemPrefersDark: true);

    [TestMethod]
    public void AnUnknownEncodingNameFallsBackToUtf8()
    {
        Assert.AreEqual(Encoding.UTF8, TerminalSettingsApplier.ResolveEncoding("不是编码"));
        Assert.AreEqual(Encoding.UTF8, TerminalSettingsApplier.ResolveEncoding(null));
        Assert.AreEqual(Encoding.UTF8, TerminalSettingsApplier.ResolveEncoding("   "));
    }

    [TestMethod]
    public void ALegacyCodePageResolves()
    {
        Assert.AreEqual(936, TerminalSettingsApplier.ResolveEncoding("GBK").CodePage);
        Assert.AreEqual(950, TerminalSettingsApplier.ResolveEncoding("Big5").CodePage);
    }

    [TestMethod]
    public void LegacyFontPrefixIsStrippedForWowUiFontManager()
    {
        // WowUI 字体管理器直接按家族名寻址:兼容历史配置里的 fonts:VelaShell# 前缀。
        Assert.AreEqual("Cascadia Mono", TerminalSettingsApplier.ResolveFontFamily("fonts:VelaShell#Cascadia Mono"));
        Assert.AreEqual("Cascadia Mono", TerminalSettingsApplier.ResolveFontFamily("Cascadia Mono"));
        Assert.AreEqual("JetBrains Mono", TerminalSettingsApplier.ResolveFontFamily("JetBrains Mono"));
    }

    [TestMethod]
    public void TheSessionEncodingOverrideWinsOverTheGlobalOne() =>
        OnUi(() =>
        {
            using var control = new VelaTerminalControl();
            AppSettings settings = new() { TerminalEncoding = "UTF-8" };
            SessionProfile profile = new() { Terminal = new() { Encoding = "GBK" } };

            TerminalSettingsApplier.Apply(control, settings, Theme(), profile: profile);

            control.Feed([0xD6, 0xD0]);
            Assert.AreEqual('中', control.GetBufferLine(0)[0]);
        });

    [TestMethod]
    public void ALocalShellIsAlwaysUtf8RegardlessOfTheOverride() =>
        OnUi(() =>
        {
            using var control = new VelaTerminalControl();
            AppSettings settings = new() { TerminalEncoding = "GBK" };
            SessionProfile profile = new() { Terminal = new() { Encoding = "Big5" } };

            TerminalSettingsApplier.Apply(control, settings, Theme(), forceUtf8: true, profile: profile);

            control.Feed(Encoding.UTF8.GetBytes("中"));
            Assert.AreEqual('中', control.GetBufferLine(0)[0]);
        });

    [TestMethod]
    public void BehaviourSwitchesLandOnTheControl() =>
        OnUi(() =>
        {
            using var control = new VelaTerminalControl();
            AppSettings settings = new()
            {
                ScrollbackLines = 12_345,
                TerminalFontSize = 17,
                TerminalBehavior = new()
                {
                    CopyOnSelect = true,
                    AlternateScroll = true,
                    ShowLineNumber = true,
                    ShowFoldGuideLine = true,
                    ShowFoldMarker = false,
                    ConfirmMultilinePaste = true,
                },
            };

            TerminalSettingsApplier.Apply(control, settings, Theme());

            Assert.AreEqual(12_345, control.ScrollbackLines);
            Assert.AreEqual(17, control.FontSize);
            Assert.IsTrue(control.CopyOnSelect);
            Assert.IsTrue(control.AlternateScrollEnabled);
            Assert.IsTrue(control.ShowLineNumber);
            Assert.IsTrue(control.ShowFoldGuideLine);
            Assert.IsFalse(control.ShowFoldMarker);
            Assert.IsTrue(control.ConfirmMultilinePaste);
        });

    [TestMethod]
    public void TheTerminalAlwaysAssumesThePeerEchoes() =>
        OnUi(() =>
        {
            using var control = new VelaTerminalControl();
            AppSettings settings = new() { TerminalBehavior = new() { LocalEcho = true } };

            TerminalSettingsApplier.Apply(control, settings, Theme());

            Assert.IsTrue(control.LocalEchoEnabled, "开关本身照常传下去。");
            Assert.IsTrue(control.PeerEchoesInput, "但当前两种传输一律按「对端会回显」处理。");
        });

    [TestMethod]
    public void ABackgroundImageMakesTheTerminalFillTransparent() =>
        OnUi(() =>
        {
            using var control = new VelaTerminalControl();
            AppSettings withImage = new() { Appearance = new() { BackgroundImagePath = @"C:\bg.png" } };
            AppSettings without = new();

            TerminalSettingsApplier.Apply(control, withImage, Theme());
            Assert.AreEqual(0.0, control.BackgroundOpacity);

            TerminalSettingsApplier.Apply(control, without, Theme());
            Assert.AreEqual(1.0, control.BackgroundOpacity);
        });

    [TestMethod]
    public void ASessionNeverGetsAPaletteOfItsOwn() =>
        OnUi(() =>
        {
            using var control = new VelaTerminalControl();
            SessionProfile profile = new() { Terminal = new() { TerminalType = "vt220", TabColor = "#E05252" } };

            TerminalSettingsApplier.Apply(control, new(), Theme(), profile: profile);

            Assert.IsNull(control.PaletteOverrides,
                "全局处于「跟随主题」时,带不带会话配置都不该压下一套配色。");
        });

    [TestMethod]
    public void AnEmptyFontNameLeavesTheExistingFontAlone() =>
        OnUi(() =>
        {
            using var control = new VelaTerminalControl();
            TerminalSettingsApplier.Apply(control, new() { TerminalFont = "Consolas" }, Theme());
            string applied = control.FontFamily;

            TerminalSettingsApplier.Apply(control, new() { TerminalFont = "   " }, Theme());

            Assert.AreEqual(applied, control.FontFamily);
        });

    [TestMethod]
    public void ReapplyingSettingsWithUnchangedFontSize_PreservesTemporaryZoom() =>
        OnUi(() =>
        {
            using var control = new VelaTerminalControl();
            TerminalSettingsApplier.Apply(control, new() { TerminalFontSize = 15 }, Theme());
            Assert.AreEqual(15, control.BaseFontSize);
            Assert.AreEqual(15, control.FontSize);

            control.AdjustFontSize(3);
            Assert.AreEqual(18, control.FontSize);
            Assert.AreEqual(15, control.BaseFontSize);

            TerminalSettingsApplier.Apply(
                control,
                new() { TerminalFontSize = 15, TerminalBehavior = new() { ShowLineNumber = true } },
                Theme());

            Assert.IsTrue(control.ShowLineNumber);
            Assert.AreEqual(18, control.FontSize, "设置字号未变时应保留临时缩放");

            control.ResetFontSize();
            Assert.AreEqual(15, control.FontSize, "重置字号应回到基准字号");
        });

    [TestMethod]
    public void ChangingFontSizeInSettings_UpdatesBaseAndEffectiveFontSize() =>
        OnUi(() =>
        {
            using var control = new VelaTerminalControl();
            TerminalSettingsApplier.Apply(control, new() { TerminalFontSize = 15 }, Theme());
            control.AdjustFontSize(3);
            Assert.AreEqual(18, control.FontSize);

            TerminalSettingsApplier.Apply(control, new() { TerminalFontSize = 17 }, Theme());

            Assert.AreEqual(17, control.BaseFontSize);
            Assert.AreEqual(17, control.FontSize, "设置页显式修改字号时应立刻应用新字号");

            control.AdjustFontSize(-2);
            Assert.AreEqual(15, control.FontSize);

            control.ResetFontSize();
            Assert.AreEqual(17, control.FontSize, "此后重置应回到新的设置字号");
        });
}
