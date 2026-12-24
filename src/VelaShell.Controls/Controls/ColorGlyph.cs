using WowUI.Style;

namespace VelaShell.Controls.Controls;

/// <summary>
/// 多色实心图形(品牌 / 系统 logo):一层层「矢量路径 + 填充色」,外加原稿的视框。由 <see cref="LucideIcon.Glyph" /> 绘制。
/// </summary>
/// <remarks>
/// <para>
/// lucide 字形是一条几何、一种描边色;logo 是好几块各自上色的实心形状(Windows 的四色方块、Ubuntu 的橙底白点),
/// 拆成一条几何就只剩一种颜色了,所以单独一个类型。内置目录见 <c>VelaTabLogos</c>,键名 <c>Icon.logo-&lt;id&gt;</c>。
/// </para>
/// <para>
/// 视框照抄原稿,不要求正方形:生成 <see cref="NodeVectorPathSpec" /> 时按长边补齐为居中视框,防止宽幅 logo 被压扁。
/// </para>
/// </remarks>
public sealed class ColorGlyph
{
    /// <summary>原稿视框宽度(SVG viewBox 的第三个数)。</summary>
    public float ViewBoxWidth { get; set; } = 1024f;

    /// <summary>原稿视框高度(SVG viewBox 的第四个数)。</summary>
    public float ViewBoxHeight { get; set; } = 1024f;

    /// <summary>按绘制顺序排列的图层(后画的盖在上面)。</summary>
    public List<ColorGlyphLayer> Layers { get; } = [];

    /// <summary>
    /// 将全部可见图层编译为不可变的 <see cref="NodeVectorPathSpec" />,按目标宽高比居中适配原稿视框。
    /// </summary>
    /// <param name="foreground">无固定填充色图层使用的前景色;为 <c>null</c> 时继承节点的 CSS <c>color</c>。</param>
    /// <param name="targetWidth">目标绘制宽度(用于非正方形视框的等比居中);&lt;= 0 时按正方形适配。</param>
    /// <param name="targetHeight">目标绘制高度;&lt;= 0 时按正方形适配。</param>
    public NodeVectorPathSpec ToVectorPathSpec(
        ColorRgba? foreground = null,
        float targetWidth = 1f,
        float targetHeight = 1f)
    {
        if (Layers.Count == 0
            || !(ViewBoxWidth > 0f) || !(ViewBoxHeight > 0f)
            || !float.IsFinite(ViewBoxWidth) || !float.IsFinite(ViewBoxHeight))
        {
            return new NodeVectorPathSpec([]);
        }

        float boxW = ViewBoxWidth;
        float boxH = ViewBoxHeight;
        float aspect = targetWidth > 0f && targetHeight > 0f && float.IsFinite(targetWidth) && float.IsFinite(targetHeight)
            ? targetWidth / targetHeight
            : 1f;

        // 保持长边等比缩放并居中:将 viewBox 扩成与目标框同宽高比的逻辑画布,避免渲染端非等比拉伸。
        float fittedW;
        float fittedH;
        if (boxW / boxH >= aspect)
        {
            fittedW = boxW;
            fittedH = boxW / aspect;
        }
        else
        {
            fittedH = boxH;
            fittedW = boxH * aspect;
        }
        float offsetX = -(fittedW - boxW) * 0.5f;
        float offsetY = -(fittedH - boxH) * 0.5f;

        var layers = new List<VectorPathLayer>(Layers.Count);
        for (int i = 0; i < Layers.Count; i++)
        {
            ColorGlyphLayer layer = Layers[i];
            if (layer.Data is not { VerbCount: > 0 } path)
            {
                continue;
            }
            bool useCurrentColor = !layer.Fill.HasValue && !foreground.HasValue;
            uint fillRgba = layer.Fill?.Packed ?? foreground?.Packed ?? 0u;
            layers.Add(new VectorPathLayer(
                Path: path,
                ViewBoxWidth: fittedW,
                ViewBoxHeight: fittedH,
                FillRgba: fillRgba,
                UseCurrentColorForFill: useCurrentColor,
                StrokeRgba: 0u,
                UseCurrentColorForStroke: false,
                StrokeWidth: 0f,
                FillRule: layer.FillRule,
                ViewBoxX: offsetX,
                ViewBoxY: offsetY));
        }

        return new NodeVectorPathSpec(layers.ToArray());
    }
}

/// <summary><see cref="ColorGlyph" /> 的一层:一块矢量路径与它的填充色。</summary>
public sealed class ColorGlyphLayer
{
    /// <summary>这一层的不可变矢量路径(原稿视框坐标)。</summary>
    public VectorPath? Data { get; set; }

    /// <summary>
    /// 填充色;<c>null</c> 表示随控件前景色 / CSS <c>color</c>。原稿没写颜色或接近黑色的单色部分走前景 ——
    /// 照抄黑色的话,在深色主题里就看不见了。
    /// </summary>
    public ColorRgba? Fill { get; set; }

    /// <summary>路径填充规则,默认 <see cref="VectorFillRule.NonZero" />(SVG 默认规则)。</summary>
    public VectorFillRule FillRule { get; set; } = VectorFillRule.NonZero;
}
