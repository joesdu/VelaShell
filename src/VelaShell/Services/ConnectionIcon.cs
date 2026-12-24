using VelaShell.Controls.Controls;
using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using VelaShell.PluginSdk;
using WowUI.Style;

namespace VelaShell.Services;

/// <summary>
/// 标签页上要画的那个图标:矢量路径、它的原生视框,以及描边还是填充。
/// </summary>
/// <remarks>
/// 用户挑的多色 logo 走 <see cref="Glyph" />:那是一层层各自上色的图形,一条路径装不下,
/// 视框与颜色都在图形自己身上。<see cref="Path" /> 与 <see cref="Glyph" /> 恰有一个非空。
/// </remarks>
public sealed class TabIcon
{
    /// <summary>可选内置图标键（如 <c>Icon.square-terminal</c> / <c>Icon.logo-ubuntu</c>）。</summary>
    public string? IconKey { get; init; }

    /// <summary>要绘制的矢量路径;多色 logo 时为 null(见 <see cref="Glyph" />)。</summary>
    public VectorPath? Path { get; init; }

    /// <summary>矢量路径填充规则。</summary>
    public VectorFillRule FillRule { get; init; } = VectorFillRule.NonZero;

    /// <summary>多色 logo(<see cref="SessionTabIcons" /> 里 IsLogo 的那些);单色字形时为 null。</summary>
    public ColorGlyph? Glyph { get; init; }

    /// <summary>几何的原生视框边长,默认 24(lucide)。</summary>
    public double ViewBoxSize { get; init; } = 24d;

    /// <summary>非 <c>null</c> 即填充渲染;<c>null</c> 表示描边(宿主图标集的语言)。</summary>
    public ColorRgba? Fill { get; init; }
}

/// <summary>
/// 标签页上的图标该画什么:宿主内建的三种协议各有字形,插件的由插件自己交出来。
/// </summary>
public static class ConnectionIcon
{
    /// <summary>SSH 会话:带框的终端字形。</summary>
    public const string SshKey = "Icon.square-terminal";

    /// <summary>SFTP / FTP:标签内容是双栏文件浏览器,不是终端。</summary>
    public const string FileKey = "Icon.hard-drive";

    /// <summary>插件没有自报图标时的通用兜底。</summary>
    public const string PluginKey = "Icon.plug";

    private static readonly ColorRgba SteelBlueFallback = new(0x46, 0x82, 0xB4);

    /// <summary>返回该配置对应的内建图标资源键。</summary>
    public static string? ResourceKeyFor(SessionProfile? profile) =>
        profile?.ConnectionType switch
        {
            ConnectionType.SSH => SshKey,
            ConnectionType.SFTP or ConnectionType.FTP => FileKey,
            ConnectionType.Plugin => PluginKey,
            _ => null
        };

    /// <summary>
    /// 会话标签页(终端 / SFTP / 插件工作台)的图标:用户在连接里挑的优先,其次插件自报的,
    /// 都没有才按连接类型取内建字形。
    /// </summary>
    public static TabIcon? ForSession(SessionProfile? profile, PluginIcon? pluginIcon = null) =>
        FromKey(SessionTabIcons.ResourceKey(SessionTabIcons.For(profile)))
        ?? FromPlugin(pluginIcon, () => ConnectionAccent.ColorForProfile(profile))
        ?? FromKey(ResourceKeyFor(profile));

    /// <summary>按资源键取宿主图标集里的矢量路径;取不到为 null。</summary>
    public static VectorPath? PathFor(string? key) =>
        VelaIcons.TryResolveVectorPath(key, out VectorPath? path) ? path : null;

    /// <summary><see cref="PathFor" /> 的兼容别名。</summary>
    public static VectorPath? GeometryFor(string? key) => PathFor(key);

    /// <summary>按资源键取多色 logo(<c>Icon.logo-*</c>);取不到或那个键是单色路径时为 null。</summary>
    public static ColorGlyph? GlyphFor(string? key) =>
        VelaTabLogos.TryGet(key, out ColorGlyph? glyph) ? glyph : null;

    /// <summary>插件面板标签页的图标:插件自报的优先,没有就是通用插头。</summary>
    public static TabIcon? ForPanel(PluginIcon? pluginIcon) =>
        FromPlugin(pluginIcon, static () => ThemeBrushes.Resolve("VelaAccent", SteelBlueFallback))
        ?? FromKey(PluginKey);

    private static TabIcon? FromPlugin(PluginIcon? icon, Func<ColorRgba> tint)
    {
        if (icon is null || string.IsNullOrWhiteSpace(icon.PathData))
        {
            return null;
        }
        VectorPath path;
        VectorFillRule fillRule;
        try
        {
            path = VelaIcons.ParseSvgPath(icon.PathData, out fillRule);
        }
        catch (Exception)
        {
            // 插件传入的任意畸形路径不得影响宿主标签条渲染。
            return null;
        }
        if (path.VerbCount == 0)
        {
            return null;
        }
        return new()
        {
            Path = path,
            FillRule = fillRule,
            ViewBoxSize = icon.ViewBoxSize is > 0 and < double.PositiveInfinity ? icon.ViewBoxSize : 24d,
            Fill = icon.IsFilled ? tint() : null
        };
    }

    private static TabIcon? FromKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }
        if (VelaTabLogos.TryGet(key, out ColorGlyph? glyph))
        {
            return new() { IconKey = key, Glyph = glyph };
        }
        if (VelaIcons.TryResolveVectorPath(key, out VectorPath? path))
        {
            return new()
            {
                IconKey = key,
                Path = path,
                ViewBoxSize = VelaIcons.DefaultViewBoxSize,
                Fill = VelaIcons.IsFilledIcon(key) ? ThemeBrushes.Get("VelaTextSecondary") : null
            };
        }
        return null;
    }
}
