using System.Globalization;
using Avalonia.Data.Converters;
using VelaShell.Core.Models;
using VelaShell.Services;

namespace VelaShell.Converters;

/// <summary>
/// 把会话自己挑的标签页图标 id(<see cref="SessionTabIcons" />)换成多色 logo(<c>ColorGlyph</c>)。
/// </summary>
/// <remarks>
/// 与 <see cref="TabIconIdToGeometryConverter" /> 成对用在同一个 <c>LucideIcon</c> 上:单色字形给几何、这个给 null;
/// logo 反过来。认不出的 id 两个都给 null,图标不画。
/// </remarks>
public sealed class TabIconIdToGlyphConverter : IValueConverter
{
    /// <summary>供在 XAML 中直接使用的共享单例。</summary>
    public static readonly TabIconIdToGlyphConverter Instance = new();

    /// <summary>返回 id 对应的多色 logo;空、认不出、或那是单色字形时返回 null。</summary>
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        ConnectionIcon.GlyphFor(SessionTabIcons.ResourceKey(value as string));

    /// <summary>反向转换不受支持,始终抛出 <see cref="NotSupportedException" />。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
