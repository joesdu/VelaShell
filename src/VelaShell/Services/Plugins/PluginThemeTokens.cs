using System.Globalization;
using VelaShell.Controls.Themes;
using VelaShell.PluginSdk.Rpc;

namespace VelaShell.Services.Plugins;

/// <summary>
/// 采集宿主的主题令牌快照(<c>Vela*</c> 语义色、字号阶梯与字体栈)供隔离插件进程使用:
/// 直接从 <see cref="VelaUiHost.ThemeState" /> 读取已解析的十六进制颜色与字体度量，零 UI 树遍历。
/// </summary>
internal static class PluginThemeTokens
{
    /// <summary>采集全部 <c>Vela*</c> 令牌(颜色/数值/字体)。</summary>
    public static Task<IReadOnlyList<ThemeTokenDto>> CollectAsync() =>
        VelaUiDispatcher.InvokeAsync(CollectSnapshot);

    /// <summary>同步采集当前主题令牌快照。</summary>
    internal static IReadOnlyList<ThemeTokenDto> CollectSnapshot()
    {
        VelaThemeState state = VelaUiHost.ThemeState;
        VelaThemeTokens typed = state.Tokens.Peek();
        IReadOnlyDictionary<string, string> hexColors = typed.ToHexDictionary();

        var tokens = new List<ThemeTokenDto>(hexColors.Count + 20);
        foreach ((string key, string hex) in hexColors.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            tokens.Add(new ThemeTokenDto(key, "color", hex));
        }

        // 字号阶梯与 ArcDesign 语义字号令牌
        AddNumber(tokens, "VelaFontSize8", state.FontSize8);
        AddNumber(tokens, "VelaFontSize9", state.FontSize9);
        AddNumber(tokens, "VelaFontSize10", state.FontSize10);
        AddNumber(tokens, "VelaFontSize11", state.FontSize11);
        AddNumber(tokens, "VelaFontSize12", state.FontSize12);
        AddNumber(tokens, "VelaFontSize13", state.FontSize13);
        AddNumber(tokens, "VelaFontSize14", state.FontSize14);
        AddNumber(tokens, "VelaFontSize15", state.FontSize15);
        AddNumber(tokens, "VelaFontSize16", state.FontSize16);
        AddNumber(tokens, "VelaFontSize18", state.FontSize18);
        AddNumber(tokens, "VelaFontSize20", state.FontSize20);
        AddNumber(tokens, "VelaFontSizeDesc", state.FontSizeDesc);
        AddNumber(tokens, "VelaFontSizeXS", state.FontSize11);
        AddNumber(tokens, "VelaFontSizeSM", state.FontSize12);
        AddNumber(tokens, "VelaFontSizeBase", state.FontSize13);
        AddNumber(tokens, "VelaFontSizeLG", state.FontSize15);
        AddNumber(tokens, "VelaFontSizeXL", state.FontSize18);
        AddNumber(tokens, "VelaFontSize2XL", state.FontSize20);

        // 可移植字体回退链（剥离历史内嵌集合前缀）
        string uiFont = PortableFontFallback(state.UiFontFamily.Peek());
        if (uiFont.Length > 0)
        {
            tokens.Add(new ThemeTokenDto("VelaUiFont", "font", uiFont));
        }
        string monoFont = PortableFontFallback(state.UiMonoFontFamily.Peek());
        if (monoFont.Length > 0)
        {
            tokens.Add(new ThemeTokenDto("VelaUiMonoFont", "font", monoFont));
        }

        return tokens;
    }

    private static void AddNumber(List<ThemeTokenDto> tokens, string key, float value)
    {
        if (float.IsFinite(value) && value > 0f)
        {
            tokens.Add(new ThemeTokenDto(key, "double", value.ToString(CultureInfo.InvariantCulture)));
        }
    }

    private static string PortableFontFallback(string? fontStack)
    {
        if (string.IsNullOrWhiteSpace(fontStack))
        {
            return string.Empty;
        }
        return string.Join(
            ", ",
            fontStack
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(static name => name.Length > 0 && !name.Contains('#') && !name.Contains(':')));
    }
}
