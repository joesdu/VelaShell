using Avalonia.Media;
using Avalonia.Metadata;

namespace VelaShell.Controls.Controls;

/// <summary>
/// 多色实心图形(品牌 / 系统 logo):一层层「几何 + 填充色」,外加原稿的视框。由 <see cref="LucideIcon.Glyph" /> 绘制。
/// </summary>
/// <remarks>
/// <para>
/// lucide 字形是一条几何、一种描边色;logo 是好几块各自上色的实心形状(Windows 的四色方块、Ubuntu 的橙底白点),
/// 拆成一条几何就只剩一种颜色了,所以单独一个类型。资源在 <c>Themes/TabLogoIcons.axaml</c>,键名 <c>Icon.logo-&lt;id&gt;</c>。
/// </para>
/// <para>
/// 视框照抄原稿,不要求正方形:绘制时按长边等比缩进控件、居中 —— 拉成正方形会把 logo 压扁。
/// </para>
/// </remarks>
public sealed class ColorGlyph
{
    /// <summary>原稿视框宽度(SVG viewBox 的第三个数)。</summary>
    public double ViewBoxWidth { get; set; } = 1024d;

    /// <summary>原稿视框高度(SVG viewBox 的第四个数)。</summary>
    public double ViewBoxHeight { get; set; } = 1024d;

    /// <summary>按绘制顺序排列的图层(后画的盖在上面)。</summary>
    [Content]
    public List<ColorGlyphLayer> Layers { get; } = [];
}

/// <summary><see cref="ColorGlyph" /> 的一层:一块几何与它的填充色。</summary>
public sealed class ColorGlyphLayer
{
    /// <summary>这一层的几何(原稿视框坐标)。</summary>
    public Geometry? Data { get; set; }

    /// <summary>
    /// 填充色;<c>null</c> 表示随控件的前景色。原稿没写颜色或接近黑色的单色部分走前景 ——
    /// 照抄黑色的话,在深色主题里就看不见了。
    /// </summary>
    public IBrush? Fill { get; set; }
}
