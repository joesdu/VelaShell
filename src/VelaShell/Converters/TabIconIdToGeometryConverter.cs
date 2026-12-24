using VelaShell.Core.Models;
using VelaShell.Services;
using WowUI.Style;

namespace VelaShell.Converters;

/// <summary>
/// 把会话自定义的标签页图标 id（<see cref="SessionTabIcons" />）解析为宿主图标集里的 <see cref="VectorPath" />。
/// </summary>
public static class TabIconIdToGeometryConverter
{
    /// <summary>返回 id 对应的单色矢量路径；空、认不出或为多色 logo 时返回 null。</summary>
    public static VectorPath? ToVectorPath(string? iconId) =>
        ConnectionIcon.PathFor(SessionTabIcons.ResourceKey(iconId));

    /// <summary><see cref="ToVectorPath" /> 的兼容别名。</summary>
    public static VectorPath? Convert(string? iconId) => ToVectorPath(iconId);
}
