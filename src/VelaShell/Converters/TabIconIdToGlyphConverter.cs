using VelaShell.Controls.Controls;
using VelaShell.Core.Models;
using VelaShell.Services;

namespace VelaShell.Converters;

/// <summary>
/// 把会话自定义的标签页图标 id（<see cref="SessionTabIcons" />）解析为多色 logo（<see cref="ColorGlyph" />）。
/// </summary>
public static class TabIconIdToGlyphConverter
{
    /// <summary>返回 id 对应的多色 logo；空、认不出或为单色字形时返回 null。</summary>
    public static ColorGlyph? ToGlyph(string? iconId) =>
        ConnectionIcon.GlyphFor(SessionTabIcons.ResourceKey(iconId));

    /// <summary><see cref="ToGlyph" /> 的兼容别名。</summary>
    public static ColorGlyph? Convert(string? iconId) => ToGlyph(iconId);
}
