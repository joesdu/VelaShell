using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using WowUI.Style;

namespace VelaShell.Services;

/// <summary>
/// 把一套界面主题(<see cref="UiTheme" />)展开成全部 <c>Vela*</c> 语义令牌，
/// 并同步应用到 <see cref="VelaUiHost.ThemeState" /> 与 <see cref="VelaUiHost.ArcConfig" />。
/// </summary>
internal static class ThemeTokenApplier
{
    /// <summary>全部支持按名称查找的 <c>Vela*</c> 颜色令牌键清单。</summary>
    internal static IReadOnlyList<string> TokenKeys => VelaThemeTokens.AllTokenKeys;

    /// <summary>
    /// 把指定界面主题与可选自定义强调色应用到当前运行期宿主（原子更新
    /// <see cref="VelaUiHost.ThemeState" /> 与配对的 <see cref="VelaUiHost.ArcConfig" />）。
    /// </summary>
    /// <param name="theme">目标界面主题。</param>
    /// <param name="customAccent">可选自定义强调色（<c>#RRGGBB</c> / <c>#RGB</c>）；为空时跟随主题默认。</param>
    /// <returns>本次派生的完整主题包。</returns>
    public static VelaArcTheme Apply(UiTheme theme, string? customAccent = null)
    {
        ArgumentNullException.ThrowIfNull(theme);
        VelaArcTheme mapped = VelaUiHost.ThemeState.ApplyTheme(theme, customAccent);
        if (VelaUiHost.ArcConfig is { } arcConfig
            && !ReferenceEquals(arcConfig, VelaUiHost.ThemeState.ArcProvider))
        {
            mapped.ApplyTo(arcConfig);
        }
        return mapped;
    }

    /// <summary>把强调色重置回当前主题自身的值（清空自定义强调色时调用）。</summary>
    /// <param name="theme">当前界面主题。</param>
    public static VelaArcTheme ResetAccent(UiTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        return Apply(theme, customAccent: null);
    }

    /// <summary>展开种子色为强类型 <see cref="VelaThemeTokens" />。</summary>
    /// <param name="theme">目标界面主题。</param>
    /// <param name="customAccent">可选自定义强调色。</param>
    public static VelaThemeTokens BuildTypedTokens(UiTheme theme, string? customAccent = null)
    {
        ArgumentNullException.ThrowIfNull(theme);
        return VelaThemeBridge.BuildTokens(theme, customAccent);
    }

    /// <summary>展开种子色为「令牌键 → <see cref="ColorRgba" />」只读字典。</summary>
    /// <param name="theme">目标界面主题。</param>
    /// <param name="customAccent">可选自定义强调色。</param>
    public static IReadOnlyDictionary<string, ColorRgba> BuildTokens(UiTheme theme, string? customAccent = null)
    {
        ArgumentNullException.ThrowIfNull(theme);
        VelaThemeTokens typed = VelaThemeBridge.BuildTokens(theme, customAccent);
        var result = new Dictionary<string, ColorRgba>(VelaThemeTokens.AllTokenKeys.Count, StringComparer.Ordinal);
        foreach (string key in VelaThemeTokens.AllTokenKeys)
        {
            if (typed.TryGetColor(key, out ColorRgba color))
            {
                result[key] = color;
            }
        }
        return result;
    }
}
