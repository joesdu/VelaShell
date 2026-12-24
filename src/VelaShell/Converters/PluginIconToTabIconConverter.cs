using VelaShell.PluginSdk;
using VelaShell.Services;

namespace VelaShell.Converters;

/// <summary>
/// 把插件自报的图标（<see cref="PluginIcon" />）转换为可绘制的 <see cref="TabIcon" />；
/// 未提供或路径无法解析时回退为协议栏通用插头（<see cref="ConnectionIcon.PluginKey" />）。
/// </summary>
public static class PluginIconToTabIconConverter
{
    /// <summary>返回可绘制的 <see cref="TabIcon" />，直接委托给 <see cref="ConnectionIcon.ForPanel" />。</summary>
    public static TabIcon? Convert(PluginIcon? icon) => ConnectionIcon.ForPanel(icon);
}
