using System.Globalization;
using VelaShell.Core.Resources;

namespace VelaShell.Converters;

/// <summary>UTC 时间 → 本地时间文本（云同步版本历史）。</summary>
public static class UtcToLocalTextConverter
{
    /// <summary>把 UTC 时间转为本地时区的 <c>yyyy-MM-dd HH:mm:ss</c> 文本；最小值返回空串。</summary>
    public static string Format(DateTime utc) =>
        utc != DateTime.MinValue
            ? DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : string.Empty;

    /// <summary>把可空 UTC 时间转为本地时间文本；null 或最小值返回空串。</summary>
    public static string Convert(DateTime? utc) =>
        utc is { } value ? Format(value) : string.Empty;
}

/// <summary>版本历史里的设备名；没记下设备名的旧版本显示本地化的「未知设备」。</summary>
public static class DeviceNameConverter
{
    /// <summary>有设备名原样返回，空值或空串返回本地化的「未知设备」。</summary>
    public static string Format(string? name) =>
        !string.IsNullOrEmpty(name) ? name : Strings.Get("SetSync_UnknownDevice");

    /// <summary><see cref="Format" /> 的兼容别名。</summary>
    public static string Convert(string? name) => Format(name);
}

/// <summary>长版本号（Gist revision SHA）截为前 10 位展示。</summary>
public static class ShortShaConverter
{
    /// <summary>将长版本号截取为前 10 位；null 返回空串，足够短时原样返回。</summary>
    public static string Format(string? sha) =>
        sha is null ? string.Empty : sha.Length > 10 ? sha[..10] : sha;

    /// <summary><see cref="Format" /> 的兼容别名。</summary>
    public static string Convert(string? sha) => Format(sha);
}
