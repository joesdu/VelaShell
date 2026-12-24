using VelaShell.Controls.Themes;
using WowUI.Style;

namespace VelaShell.Services;

/// <summary>
/// 从运行期 <see cref="VelaUiHost.ThemeState" /> 按令牌名读取当前主题颜色，
/// 供非组件层的静态配色服务与 ViewModel 使用。
/// </summary>
/// <remarks>
/// 每次调用现取、不缓存：令牌快照会随主题切换整体原子替换（见 <see cref="ThemeTokenApplier" />）。
/// </remarks>
public static class ThemeBrushes
{
    /// <summary>尝试按令牌名读取当前主题的 <see cref="ColorRgba" />。</summary>
    /// <param name="key">令牌名（如 <c>VelaStatusConnected</c>）。</param>
    /// <param name="color">找到的颜色；未命中时为 <c>default</c>。</param>
    /// <returns>是否命中。</returns>
    public static bool TryGet(string key, out ColorRgba color)
    {
        if (string.IsNullOrEmpty(key))
        {
            color = default;
            return false;
        }
        return VelaUiHost.ThemeState.Tokens.Peek().TryGetColor(key, out color);
    }

    /// <summary>按令牌名读取当前主题色；未命中时回退至默认暗色主题令牌。</summary>
    /// <param name="key">令牌名（如 <c>VelaAccent</c>）。</param>
    /// <returns>解析到的颜色。</returns>
    public static ColorRgba Get(string key)
    {
        if (TryGet(key, out ColorRgba color))
        {
            return color;
        }
        return !string.IsNullOrEmpty(key) && VelaThemeTokens.DefaultDark.TryGetColor(key, out ColorRgba fallback)
            ? fallback
            : default;
    }

    /// <summary>按令牌名读取当前主题色；取不到时返回 <paramref name="fallback" />。</summary>
    /// <param name="key">令牌名（如 <c>VelaStatusConnected</c>）。</param>
    /// <param name="fallback">取不到令牌时的兜底颜色。</param>
    /// <returns>解析到的颜色。</returns>
    public static ColorRgba Resolve(string key, ColorRgba fallback) =>
        TryGet(key, out ColorRgba color) ? color : fallback;
}
