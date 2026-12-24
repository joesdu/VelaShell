namespace VelaShell.Converters;

/// <summary>
/// 比例（0–1）→ Flex 增长权重换算辅助（资源监视窗口“内存组合”分段条用）。
/// 比例为 0 时保留极小权重，防止该段完全塌陷后相邻圆角挤在一起。
/// </summary>
public static class StarLengthConverter
{
    /// <summary>最小非零权重下限。</summary>
    public const float MinWeight = 0.0001f;

    /// <summary>把比例转换为非零的 <c>flex-grow</c> 浮点权重。</summary>
    public static float ToFlexGrow(double ratio) =>
        double.IsFinite(ratio) ? MathF.Max(MinWeight, (float)ratio) : MinWeight;

    /// <summary>把比例转换为非零的双精度权重。</summary>
    public static double ToWeight(double ratio) =>
        double.IsFinite(ratio) ? Math.Max(MinWeight, ratio) : MinWeight;

    /// <summary><see cref="ToFlexGrow" /> 的兼容别名。</summary>
    public static float Convert(double ratio) => ToFlexGrow(ratio);
}
