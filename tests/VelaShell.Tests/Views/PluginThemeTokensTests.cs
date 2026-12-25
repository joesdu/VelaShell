using System.Globalization;
using VelaShell.PluginSdk.Rpc;
using VelaShell.Services.Plugins;
using VelaShell.Tests.TestSupport;

namespace VelaShell.Tests.Views;

[TestClass]
[TestCategory("Plugins")]
public sealed class PluginThemeTokensTests
{
    [TestMethod]
    public Task Collect_ResolvesColorDoubleAndFontTokens() => HeadlessUi.RunOnUiAsync(async _ =>
    {
        IReadOnlyList<ThemeTokenDto> tokens = await PluginThemeTokens.CollectAsync();
        var byKey = tokens.ToDictionary(t => t.Key);

        // 语义色令牌(强类型 VelaThemeTokens 解析):#RRGGBB / #AARRGGBB。
        ThemeTokenDto error = byKey["VelaError"];
        Assert.AreEqual("color", error.Kind);
        Assert.StartsWith("#", error.Value);

        // 字号阶梯(与主题无关的 double)。
        ThemeTokenDto fontSize = byKey["VelaFontSize12"];
        Assert.AreEqual("double", fontSize.Kind);
        Assert.AreEqual(12d, double.Parse(fontSize.Value, CultureInfo.InvariantCulture));
        Assert.AreEqual(15d, double.Parse(byKey["VelaFontSizeLG"].Value, CultureInfo.InvariantCulture));
        Assert.AreEqual(18d, double.Parse(byKey["VelaFontSizeXL"].Value, CultureInfo.InvariantCulture));
        Assert.AreEqual(20d, double.Parse(byKey["VelaFontSize2XL"].Value, CultureInfo.InvariantCulture));

        // 字体令牌:内嵌集合段(fonts:...#)被剔除,只留可移植回退链。
        ThemeTokenDto uiFont = byKey["VelaUiFont"];
        Assert.AreEqual("font", uiFont.Kind);
        Assert.IsFalse(uiFont.Value.Contains('#'), $"内嵌字体段应被剔除: {uiFont.Value}");
        Assert.IsFalse(string.IsNullOrWhiteSpace(uiFont.Value));

        // 图标几何等非 Vela* 或不可序列化资源不外发。
        Assert.DoesNotContain(k => k.StartsWith("Icon.", StringComparison.Ordinal), byKey.Keys);
    });
}
