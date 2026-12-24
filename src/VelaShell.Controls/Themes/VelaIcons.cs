using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using WowUI.Lucide.Icons;
using WowUI.Lucide.Icons.Catalog;
using WowUI.Style;

namespace VelaShell.Controls.Themes;

/// <summary>
/// VelaShell 内置矢量图标目录(源自原 <c>Themes/Icons.axaml</c>,24×24 视框)。
/// 零反射静态查找,同时兼容 <c>"Icon.&lt;name&gt;"</c> 与短名 <c>"&lt;name&gt;"</c> 两种键格式,
/// 并可按需回落至 <see cref="LucideIconCatalog" />。
/// </summary>
public static class VelaIcons
{
    /// <summary>图标键的标准前缀(<c>Icon.</c>)。</summary>
    public const string KeyPrefix = "Icon.";

    /// <summary>原生视图框尺寸(24×24)。</summary>
    public const float DefaultViewBoxSize = 24f;

    private static readonly FrozenDictionary<string, string> s_paths = CreatePathMap();
    private static readonly FrozenDictionary<string, string> s_shortToKey = CreateShortNameMap(s_paths);
    private static readonly ConcurrentDictionary<string, VectorPath> s_vectorCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>全部内置图标路径(键为 <c>Icon.&lt;name&gt;</c>,值为 24×24 SVG 路径数据)。</summary>
    public static IReadOnlyDictionary<string, string> Paths => s_paths;

    /// <summary>全部内置图标的规范键集合。</summary>
    public static IReadOnlyCollection<string> Keys => s_paths.Keys;

    /// <summary>内置图标总数。</summary>
    public static int Count => s_paths.Count;

    /// <summary>
    /// 按键名(支持 <c>"Icon.terminal"</c> 或 <c>"terminal"</c>,忽略大小写与首尾空白)获取内置 SVG 路径数据。
    /// </summary>
    public static bool TryGetPathData(string? key, [NotNullWhen(true)] out string? pathData)
    {
        if (!TryNormalizeBuiltInKey(key, out string? canonicalKey))
        {
            pathData = null;
            return false;
        }
        return s_paths.TryGetValue(canonicalKey, out pathData);
    }

    /// <summary>
    /// 按键名获取已解析并缓存的不可变 <see cref="VectorPath" />(仅查 VelaShell 内置目录)。
    /// </summary>
    public static bool TryGetVectorPath(string? key, [NotNullWhen(true)] out VectorPath? path)
    {
        if (!TryNormalizeBuiltInKey(key, out string? canonicalKey))
        {
            path = null;
            return false;
        }
        path = s_vectorCache.GetOrAdd(canonicalKey, static k => ParseSvgPath(s_paths[k], out _));
        return true;
    }

    /// <summary>
    /// 按键名解析 <see cref="VectorPath" />:优先查 VelaShell 内置目录,未命中时回落至 <see cref="LucideIconCatalog" />。
    /// </summary>
    public static bool TryResolveVectorPath(string? key, [NotNullWhen(true)] out VectorPath? path)
    {
        if (TryGetVectorPath(key, out path))
        {
            return true;
        }
        string? shortName = StripKeyPrefix(key);
        if (shortName is not null && LucideIconCatalog.TryGet(shortName, out LucideIconData? lucide))
        {
            path = lucide.StrokePath;
            return path.VerbCount > 0;
        }
        path = null;
        return false;
    }

    /// <summary>返回键名在内置目录中是否已知。</summary>
    public static bool Contains(string? key) => TryNormalizeBuiltInKey(key, out _);

    /// <summary>
    /// 返回指定图标键是否属于实心填充字形(例如 <c>Icon.xorg</c>,非 lucide 描边语言)。
    /// </summary>
    public static bool IsFilledIcon(string? key)
    {
        string? shortName = StripKeyPrefix(key);
        return string.Equals(shortName, "xorg", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 解析 SVG 路径文本为 <see cref="VectorPath" />;兼容原 XAML 路径前缀 <c>F0</c>/<c>F1</c> 并输出对应的填充规则。
    /// </summary>
    public static VectorPath ParseSvgPath(string? pathData, out VectorFillRule fillRule)
    {
        fillRule = VectorFillRule.NonZero;
        if (string.IsNullOrWhiteSpace(pathData))
        {
            return VectorPath.Empty;
        }
        string trimmed = pathData.Trim();
        if (trimmed.Length >= 2 && (trimmed[0] == 'F' || trimmed[0] == 'f') && (trimmed[1] == '0' || trimmed[1] == '1'))
        {
            fillRule = trimmed[1] == '0' ? VectorFillRule.EvenOdd : VectorFillRule.NonZero;
            trimmed = trimmed[2..].TrimStart();
        }
        return VectorPath.ParseSvg(trimmed);
    }

    /// <summary>剥离可选的 <c>Icon.</c> 前缀并裁剪空白;无效时返回 null。</summary>
    public static string? StripKeyPrefix(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }
        string trimmed = key.Trim();
        return trimmed.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[KeyPrefix.Length..]
            : trimmed;
    }

    private static bool TryNormalizeBuiltInKey(string? key, [NotNullWhen(true)] out string? canonicalKey)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            canonicalKey = null;
            return false;
        }
        string trimmed = key.Trim();
        if (s_paths.ContainsKey(trimmed))
        {
            canonicalKey = trimmed;
            return true;
        }
        string shortName = trimmed.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[KeyPrefix.Length..]
            : trimmed;
        return s_shortToKey.TryGetValue(shortName, out canonicalKey);
    }

    private static FrozenDictionary<string, string> CreateShortNameMap(FrozenDictionary<string, string> paths)
    {
        var map = new Dictionary<string, string>(paths.Count, StringComparer.OrdinalIgnoreCase);
        foreach (string key in paths.Keys)
        {
            string shortName = key.StartsWith(KeyPrefix, StringComparison.Ordinal) ? key[KeyPrefix.Length..] : key;
            map[shortName] = key;
        }
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static FrozenDictionary<string, string> CreatePathMap() =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Icon.search"] = "M21 21l-4.34-4.34 M19 11a8 8 0 1 1-16 0 8 8 0 0 1 16 0Z",
            ["Icon.copy"] = "M10 8h10a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H10a2 2 0 0 1-2-2V10a2 2 0 0 1 2-2Z M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2",
            ["Icon.columns-2"] = "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Z M12 3v18",
            ["Icon.route"] = "M6 16a3 3 0 1 0 0 6 3 3 0 0 0 0-6Z M18 2a3 3 0 1 0 0 6 3 3 0 0 0 0-6Z M9 19h8.5a3.5 3.5 0 0 0 0-7h-11a3.5 3.5 0 0 1 0-7H15",
            ["Icon.map-pinned"] = "M18 8c0 4.5-6 9-6 9s-6-4.5-6-9a6 6 0 0 1 12 0Z M14 8a2 2 0 1 1-4 0 2 2 0 0 1 4 0Z M8.835 14H5a1 1 0 0 0-.9.7l-2 6c-.1.1-.1.4-.1.6 0 .4.4.7.9.7h18.2c.5 0 .9-.3.9-.7 0-.2 0-.5-.1-.6l-2-6a1 1 0 0 0-.9-.7h-3.835",
            ["Icon.pin"] = "M12 17v5 M9 10.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.76a2 2 0 0 0-1.11-1.79l-1.78-.9A2 2 0 0 1 15 10.76V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1Z",
            ["Icon.star"] = "M12 3l2.78 5.63 6.22.91-4.5 4.38 1.06 6.2L12 17.2l-5.56 2.92 1.06-6.2L3 9.54l6.22-.91Z",
            ["Icon.zap"] = "M13 2 3 14h9l-1 8 10-12h-9l1-8Z",
            ["Icon.sparkles"] = "M9.94 14.32a1 1 0 0 0-.66-.66l-4.24-1.32a.5.5 0 0 1 0-.96l4.24-1.32a1 1 0 0 0 .66-.66l1.32-4.24a.5.5 0 0 1 .96 0l1.32 4.24a1 1 0 0 0 .66.66l4.24 1.32a.5.5 0 0 1 0 .96l-4.24 1.32a1 1 0 0 0-.66.66l-1.32 4.24a.5.5 0 0 1-.96 0Z M20 3v4 M22 5h-4 M4 17v2 M5 18H3",
            ["Icon.link-2"] = "M9 17H7A5 5 0 0 1 7 7h2 M15 7h2a5 5 0 1 1 0 10h-2 M8 12h8",
            ["Icon.send"] = "M22 2 15 22l-4-9-9-4Z M22 2 11 13",
            ["Icon.plus"] = "M5 12h14 M12 5v14",
            ["Icon.ellipsis"] = "M13 12a1 1 0 1 1-2 0 1 1 0 0 1 2 0Z M20 12a1 1 0 1 1-2 0 1 1 0 0 1 2 0Z M6 12a1 1 0 1 1-2 0 1 1 0 0 1 2 0Z",
            ["Icon.grip-vertical"] = "M10 5a1 1 0 1 1-2 0 1 1 0 0 1 2 0Z M10 12a1 1 0 1 1-2 0 1 1 0 0 1 2 0Z M10 19a1 1 0 1 1-2 0 1 1 0 0 1 2 0Z M16 5a1 1 0 1 1-2 0 1 1 0 0 1 2 0Z M16 12a1 1 0 1 1-2 0 1 1 0 0 1 2 0Z M16 19a1 1 0 1 1-2 0 1 1 0 0 1 2 0Z",
            ["Icon.chevron-left"] = "M15 18l-6-6 6-6",
            ["Icon.chevron-right"] = "M9 18l6-6-6-6",
            ["Icon.chevron-up"] = "M18 15l-6-6-6 6",
            ["Icon.chevron-down"] = "M6 9l6 6 6-6",
            ["Icon.x"] = "M18 6 6 18 M6 6l12 12",
            ["Icon.minus"] = "M5 12h14",
            ["Icon.wifi"] = "M12 20h.01 M2 8.82a15 15 0 0 1 20 0 M5 12.859a10 10 0 0 1 14 0 M8.5 16.429a5 5 0 0 1 7 0",
            ["Icon.wifi-off"] = "M12 20h.01 M8.5 16.429a5 5 0 0 1 7 0 M5 12.859a10 10 0 0 1 5.17-2.69 M19 12.859a10 10 0 0 0-2.007-1.523 M2 8.82a15 15 0 0 1 4.177-2.643 M22 8.82a15 15 0 0 0-11.288-3.764 M2 2l20 20",
            ["Icon.activity"] = "M22 12h-3.86l-2.64 7.92a.5.5 0 0 1-.94 0L9.4 4.08a.5.5 0 0 0-.94 0L5.82 12H2",
            ["Icon.cpu"] = "M6 4h12a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2Z M9 9h6v6H9Z M15 2v2 M15 20v2 M2 15h2 M2 9h2 M20 15h2 M20 9h2 M9 2v2 M9 20v2",
            ["Icon.memory-stick"] = "M6 19v-3 M10 19v-3 M14 19v-3 M18 19v-3 M8 11V9 M16 11V9 M12 11V9 M2 15h20 M2 7a2 2 0 0 1 2-2h16a2 2 0 0 1 2 2v1.1a2 2 0 0 0 0 3.837V17a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2v-5.1a2 2 0 0 0 0-3.837Z",
            ["Icon.arrow-up-down"] = "M21 16l-4 4-4-4 M17 20V4 M3 8l4-4 4 4 M7 4v16",
            ["Icon.arrow-up-half"] = "M3 8l4-4 4 4 M7 4v16",
            ["Icon.arrow-down-half"] = "M21 16l-4 4-4-4 M17 20V4",
            ["Icon.arrow-up"] = "M5 12l7-7 7 7 M12 19V5",
            ["Icon.arrow-down"] = "M12 5v14 M19 12l-7 7-7-7",
            ["Icon.arrow-left"] = "M19 12H5 M12 19l-7-7 7-7",
            ["Icon.arrow-right"] = "M5 12h14 M12 5l7 7-7 7",
            ["Icon.arrow-down-a-z"] = "M3 16l4 4 4-4 M7 20V4 M20 8h-5 M15 10V6.5a2.5 2.5 0 0 1 5 0V10 M15 14h5l-5 6h5",
            ["Icon.list-filter"] = "M3 6h18 M7 12h10 M10 18h4",
            ["Icon.chevrons-down-up"] = "M7 20l5-5 5 5 M7 4l5 5 5-5",
            ["Icon.chevrons-up-down"] = "M7 15l5 5 5-5 M7 9l5-5 5 5",
            ["Icon.file-down"] = "M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7Z M14 2v4a2 2 0 0 0 2 2h4 M12 18v-6 M9 15l3 3 3-3",
            ["Icon.file-up"] = "M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7Z M14 2v4a2 2 0 0 0 2 2h4 M12 12v6 M15 15l-3-3-3 3",
            ["Icon.file-spreadsheet"] = "M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7Z M14 2v4a2 2 0 0 0 2 2h4 M8 13h2 M14 13h2 M8 17h2 M14 17h2",
            ["Icon.folder"] = "M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2Z",
            ["Icon.folder-open"] = "M6 14l1.5-2.9A2 2 0 0 1 9.24 10H20a2 2 0 0 1 1.94 2.5l-1.54 6a2 2 0 0 1-1.95 1.5H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h3.9a2 2 0 0 1 1.69.9l.81 1.2a2 2 0 0 0 1.67.9H18a2 2 0 0 1 2 2v2",
            ["Icon.corner-left-up"] = "M14 9 9 4 4 9 M20 20h-7a4 4 0 0 1-4-4V4",
            ["Icon.upload"] = "M12 3v12 M17 8l-5-5-5 5 M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4",
            ["Icon.refresh-cw"] = "M3 12a9 9 0 0 1 9-9 9.75 9.75 0 0 1 6.74 2.74L21 8 M21 3v5h-5 M21 12a9 9 0 0 1-9 9 9.75 9.75 0 0 1-6.74-2.74L3 16 M8 16H3v5",
            ["Icon.bell"] = "M10.268 21a2 2 0 0 0 3.464 0 M3.262 15.326A1 1 0 0 0 4 17h16a1 1 0 0 0 .74-1.673C19.41 13.956 18 12.499 18 8A6 6 0 0 0 6 8c0 4.499-1.411 5.956-2.738 7.326",
            ["Icon.settings"] = "M12.22 2h-.44a2 2 0 0 0-2 2v.18a2 2 0 0 1-1 1.73l-.43.25a2 2 0 0 1-2 0l-.15-.08a2 2 0 0 0-2.73.73l-.22.38a2 2 0 0 0 .73 2.73l.15.1a2 2 0 0 1 1 1.72v.51a2 2 0 0 1-1 1.74l-.15.09a2 2 0 0 0-.73 2.73l.22.38a2 2 0 0 0 2.73.73l.15-.08a2 2 0 0 1 2 0l.43.25a2 2 0 0 1 1 1.73V20a2 2 0 0 0 2 2h.44a2 2 0 0 0 2-2v-.18a2 2 0 0 1 1-1.73l.43-.25a2 2 0 0 1 2 0l.15.08a2 2 0 0 0 2.73-.73l.22-.39a2 2 0 0 0-.73-2.73l-.15-.08a2 2 0 0 1-1-1.74v-.5a2 2 0 0 1 1-1.74l.15-.09a2 2 0 0 0 .73-2.73l-.22-.38a2 2 0 0 0-2.73-.73l-.15.08a2 2 0 0 1-2 0l-.43-.25a2 2 0 0 1-1-1.73V4a2 2 0 0 0-2-2Z M15 12a3 3 0 1 1-6 0 3 3 0 0 1 6 0Z",
            ["Icon.user"] = "M19 21v-2a4 4 0 0 0-4-4H9a4 4 0 0 0-4 4v2 M16 7a4 4 0 1 1-8 0 4 4 0 0 1 8 0Z",
            ["Icon.terminal"] = "M4 17l6-6-6-6 M12 19h8",
            ["Icon.square-terminal"] = "M7 11l2-2-2-2 M11 13h4 M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Z",
            ["Icon.timer"] = "M10 2h4 M12 14l3-3 M20 14a8 8 0 1 1-16 0 8 8 0 0 1 16 0Z",
            ["Icon.circle-plus"] = "M12 8v8 M8 12h8 M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0Z",
            ["Icon.history"] = "M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8 M3 3v5h5 M12 7v5l4 2",
            ["Icon.rotate-ccw"] = "M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8 M3 3v5h5",
            ["Icon.folder-plus"] = "M12 10v6 M9 13h6 M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2Z",
            ["Icon.file"] = "M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7Z M14 2v4a2 2 0 0 0 2 2h4",
            ["Icon.folder-symlink"] = "M2 9.35V5a2 2 0 0 1 2-2h3.9a2 2 0 0 1 1.66.9l.82 1.2a2 2 0 0 0 1.66.9H20a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H7 M8 16l3-3-3-3 M2 16v-1a2 2 0 0 1 2-2h6",
            ["Icon.file-symlink"] = "M10 18l3-3-3-3 M14 2v4a2 2 0 0 0 2 2h4 M4 11V4a2 2 0 0 1 2-2h9l5 5v13a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2v-3a2 2 0 0 1 2-2h7",
            ["Icon.unplug"] = "M19 5l3-3 M2 22l3-3 M6.3 20.3a2.4 2.4 0 0 0 3.4 0L12 18l-6-6-2.3 2.3a2.4 2.4 0 0 0 0 3.4Z M7.5 13.5 10 11 M13.5 7.5 11 10 M12 6l2.3-2.3a2.4 2.4 0 0 1 3.4 0l2.6 2.6a2.4 2.4 0 0 1 0 3.4L18 12l-6-6Z",
            ["Icon.trash-2"] = "M10 11v6 M14 11v6 M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6 M3 6h18 M8 6V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2",
            ["Icon.play"] = "M6 3 20 12 6 21 6 3Z",
            ["Icon.square"] = "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Z",
            ["Icon.hard-drive"] = "M22 12H2 M5.45 5.11 2 12v6a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-6l-3.45-6.89A2 2 0 0 0 16.76 4H7.24a2 2 0 0 0-1.79 1.11Z M6 16h.01 M10 16h.01",
            ["Icon.arrow-right-left"] = "M8 3 4 7l4 4 M4 7h16 M16 21l4-4-4-4 M20 17H4",
            ["Icon.git-compare"] = "M21 18a3 3 0 1 1-6 0 3 3 0 0 1 6 0Z M9 6a3 3 0 1 1-6 0 3 3 0 0 1 6 0Z M13 6h3a2 2 0 0 1 2 2v7 M11 18H8a2 2 0 0 1-2-2V9",
            ["Icon.folder-sync"] = "M9 20H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h3.9a2 2 0 0 1 1.69.9l.81 1.2a2 2 0 0 0 1.67.9H20a2 2 0 0 1 2 2v.5 M12 10v4h4 M12 14l1.535-1.605a5 5 0 0 1 8 1.5 M22 22v-4h-4 M22 18l-1.535 1.605a5 5 0 0 1-8-1.5",
            ["Icon.eye"] = "M2.062 12.348a1 1 0 0 1 0-.696 10.75 10.75 0 0 1 19.876 0 1 1 0 0 1 0 .696 10.75 10.75 0 0 1-19.876 0 M15 12a3 3 0 1 1-6 0 3 3 0 0 1 6 0Z",
            ["Icon.plug"] = "M12 22v-5 M9 8V2 M15 8V2 M18 8v5a4 4 0 0 1-4 4h-4a4 4 0 0 1-4-4V8Z",
            ["Icon.pencil"] = "M21.174 6.812a1 1 0 0 0-3.986-3.987L3.842 16.174a2 2 0 0 0-.5.83l-1.321 4.352a.5.5 0 0 0 .623.622l4.353-1.32a2 2 0 0 0 .83-.497Z M15 5l4 4",
            ["Icon.sliders-horizontal"] = "M21 4h-7 M10 4H3 M21 12h-9 M8 12H3 M21 20h-5 M12 20H3 M14 2v4 M8 10v4 M16 18v4",
            ["Icon.folder-input"] = "M2 9V5a2 2 0 0 1 2-2h3.9a2 2 0 0 1 1.69.9l.81 1.2a2 2 0 0 0 1.67.9H20a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2v-1 M2 13h10 M9 16l3-3-3-3",
            ["Icon.stethoscope"] = "M11 2v2 M5 2v2 M5 3H4a2 2 0 0 0-2 2v4a6 6 0 0 0 12 0V5a2 2 0 0 0-2-2h-1 M8 15a6 6 0 0 0 12 0v-3 M22 10a2 2 0 1 1-4 0 2 2 0 0 1 4 0Z",
            ["Icon.download"] = "M12 15V3 M7 10l5 5 5-5 M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4",
            ["Icon.clipboard"] = "M9 2h6a1 1 0 0 1 1 1v2a1 1 0 0 1-1 1H9a1 1 0 0 1-1-1V3a1 1 0 0 1 1-1Z M16 4h2a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2h2",
            ["Icon.info"] = "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0Z M12 16v-4 M12 8h.01",
            ["Icon.lock"] = "M5 11h14a2 2 0 0 1 2 2v7a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-7a2 2 0 0 1 2-2Z M7 11V7a5 5 0 0 1 10 0v4",
            ["Icon.lock-open"] = "M5 11h14a2 2 0 0 1 2 2v7a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-7a2 2 0 0 1 2-2Z M7 11V7a5 5 0 0 1 9.9-1",
            ["Icon.shield"] = "M20 13c0 5-3.5 7.5-7.66 8.95a1 1 0 0 1-.67-.01C7.5 20.5 4 18 4 13V6a1 1 0 0 1 1-1c2 0 4.5-1.2 6.24-2.72a1 1 0 0 1 1.52 0C14.51 3.81 17 5 19 5a1 1 0 0 1 1 1Z",
            ["Icon.key-round"] = "M2.586 17.414A2 2 0 0 0 2 18.828V21a1 1 0 0 0 1 1h3a1 1 0 0 0 1-1v-1a1 1 0 0 1 1-1h1a1 1 0 0 0 1-1v-1a1 1 0 0 1 1-1h.172a2 2 0 0 0 1.414-.586l.814-.814a6.5 6.5 0 1 0-4-4Z M17 7.5a.5.5 0 1 1-1 0 .5.5 0 0 1 1 0Z",
            ["Icon.file-plus"] = "M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7Z M14 2v4a2 2 0 0 0 2 2h4 M9 15h6 M12 18v-6",
            ["Icon.rows-2"] = "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Z M3 12h18",
            ["Icon.panel-top"] = "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Z M3 9h18",
            ["Icon.panel-left"] = "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Z M9 3v18",
            ["Icon.triangle-alert"] = "M21.73 18l-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3Z M12 9v4 M12 17h.01",
            ["Icon.circle-alert"] = "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0Z M12 8v4 M12 16h.01",
            ["Icon.circle-help"] = "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0Z M9.09 9a3 3 0 0 1 5.83 1c0 2-3 3-3 3 M12 17h.01",
            ["Icon.check"] = "M20 6 9 17l-5-5",
            ["Icon.circle-check"] = "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0Z M9 12l2 2 4-4",
            ["Icon.circle-dot"] = "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0Z M13 12a1 1 0 1 1-2 0 1 1 0 0 1 2 0Z",
            ["Icon.file-text"] = "M15 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7Z M14 2v4a2 2 0 0 0 2 2h4 M10 9H8 M16 13H8 M16 17H8",
            ["Icon.external-link"] = "M15 3h6v6 M10 14 21 3 M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6",
            ["Icon.save"] = "M15.2 3a2 2 0 0 1 1.4.6l3.8 3.8a2 2 0 0 1 .6 1.4V19a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Z M17 21v-7a1 1 0 0 0-1-1H8a1 1 0 0 0-1 1v7 M7 3v4a1 1 0 0 0 1 1h7",
            ["Icon.maximize"] = "M8 3H5a2 2 0 0 0-2 2v3 M21 8V5a2 2 0 0 0-2-2h-3 M3 16v3a2 2 0 0 0 2 2h3 M16 21h3a2 2 0 0 0 2-2v-3",
            ["Icon.eye-off"] = "M10.733 5.076a10.744 10.744 0 0 1 11.205 6.575 1 1 0 0 1 0 .696 10.747 10.747 0 0 1-1.444 2.49 M14.084 14.158a3 3 0 0 1-4.242-4.242 M17.479 17.499a10.75 10.75 0 0 1-15.417-5.151 1 1 0 0 1 0-.696 10.75 10.75 0 0 1 4.446-5.143 M2 2l20 20",
            ["Icon.square-activity"] = "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Z M17 12h-2l-2 5-2-10-2 5H7",
            ["Icon.microchip"] = "M7 3h10a4 4 0 0 1 4 4v10a4 4 0 0 1-4 4H7a4 4 0 0 1-4-4V7a4 4 0 0 1 4-4Z M9 9h6v6H9Z M9 1v2 M15 1v2 M9 21v2 M15 21v2 M1 9h2 M1 15h2 M21 9h2 M21 15h2",
            ["Icon.grid-3x3"] = "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Z M3 9h18 M3 15h18 M9 3v18 M15 3v18",
            ["Icon.layers"] = "M12.83 2.18a2 2 0 0 0-1.66 0L2.6 6.08a1 1 0 0 0 0 1.83l8.58 3.91a2 2 0 0 0 1.66 0l8.58-3.9a1 1 0 0 0 0-1.83Z M2 12l8.58 3.91a2 2 0 0 0 1.66 0L21 12 M2 17l8.58 3.91a2 2 0 0 0 1.66 0L21 17",
            ["Icon.list"] = "M3 6h.01 M3 12h.01 M3 18h.01 M8 6h13 M8 12h13 M8 18h13",
            ["Icon.list-ordered"] = "M10 6h11 M10 12h11 M10 18h11 M4 6h1v4 M4 10h2 M6 18H4c0-1 2-2 2-3s-1-1.5-2-1",
            ["Icon.network"] = "M9 2h6v6H9Z M2 16h6v6H2Z M16 16h6v6h-6Z M5 16v-3a1 1 0 0 1 1-1h12a1 1 0 0 1 1 1v3 M12 12V8",
            ["Icon.server"] = "M4 2h16a2 2 0 0 1 2 2v4a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2Z M4 14h16a2 2 0 0 1 2 2v4a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2v-4a2 2 0 0 1 2-2Z M6 6h.01 M6 18h.01",
            ["Icon.database"] = "M21 5a9 3 0 1 1-18 0 9 3 0 0 1 18 0Z M3 5v14a9 3 0 0 0 18 0V5 M3 12a9 3 0 0 0 18 0",
            ["Icon.cloud"] = "M17.5 19H9a7 7 0 1 1 6.71-9h1.79a4.5 4.5 0 1 1 0 9Z",
            ["Icon.globe"] = "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0Z M12 2a14.5 14.5 0 0 0 0 20 14.5 14.5 0 0 0 0-20 M2 12h20",
            ["Icon.box"] = "M21 8a2 2 0 0 0-1-1.73l-7-4a2 2 0 0 0-2 0l-7 4A2 2 0 0 0 3 8v8a2 2 0 0 0 1 1.73l7 4a2 2 0 0 0 2 0l7-4A2 2 0 0 0 21 16Z M3.3 7l8.7 5 8.7-5 M12 22V12",
            ["Icon.house"] = "M15 21v-8a1 1 0 0 0-1-1h-4a1 1 0 0 0-1 1v8 M3 10a2 2 0 0 1 .709-1.528l7-5.999a2 2 0 0 1 2.582 0l7 5.999A2 2 0 0 1 21 10v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2Z",
            ["Icon.flame"] = "M8.5 14.5A2.5 2.5 0 0 0 11 12c0-1.38-.5-2-1-3-1.072-2.143-.224-4.054 2-6 .5 2.5 2 4.9 4 6.5 2 1.6 3 3.5 3 5.5a7 7 0 1 1-14 0c0-1.153.433-2.294 1-3a2.5 2.5 0 0 0 2.5 2.5Z",
            ["Icon.pause"] = "M6 4h4v16H6Z M14 4h4v16h-4Z",
            ["Icon.ethernet-port"] = "M15 20l3-3h2a2 2 0 0 0 2-2V6a2 2 0 0 0-2-2H4a2 2 0 0 0-2 2v9a2 2 0 0 0 2 2h2l3 3Z M6 8v2 M10 8v2 M14 8v2 M18 8v2",
            ["Icon.folder-tree"] = "M20 10a1 1 0 0 0 1-1V6a1 1 0 0 0-1-1h-2.5a1 1 0 0 1-.8-.4l-.9-1.2A1 1 0 0 0 15 3h-2a1 1 0 0 0-1 1v5a1 1 0 0 0 1 1Z M20 21a1 1 0 0 0 1-1v-3a1 1 0 0 0-1-1h-2.5a1 1 0 0 1-.8-.4l-.9-1.2a1 1 0 0 0-.8-.4H13a1 1 0 0 0-1 1v5a1 1 0 0 0 1 1Z M3 3v13a2 2 0 0 0 2 2h7 M3 8h9",
            ["Icon.gauge"] = "M12 14l4-4 M21.66 17a10 10 0 1 0-19.32 0",
            ["Icon.layout-grid"] = "M4 3h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1Z M15 3h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1h-5a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1Z M4 14h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1v-5a1 1 0 0 1 1-1Z M15 14h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1h-5a1 1 0 0 1-1-1v-5a1 1 0 0 1 1-1Z",
            ["Icon.layout-template"] = "M4 3h16a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1Z M4 14h7a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1v-5a1 1 0 0 1 1-1Z M17 14h3a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1h-3a1 1 0 0 1-1-1v-5a1 1 0 0 1 1-1Z",
            ["Icon.bug"] = "M8 2l1.88 1.88 M14.12 3.34 16 5 M9 7.13v-1a3.003 3.003 0 1 1 6 0v1 M12 20c-3.3 0-6-2.7-6-6v-3a4 4 0 0 1 4-4h4a4 4 0 0 1 4 4v3c0 3.3-2.7 6-6 6 M12 20v-9 M6.53 9C4.6 8.8 3 7.1 3 5 M6 13H2 M3 21c0-2.1 1.7-3.9 3.8-4 M20.97 5c0 2.1-1.6 3.8-3.5 4 M22 13h-4 M17.2 17c2.1.1 3.8 1.9 3.8 4",
            ["Icon.xorg"] = "M19.976 1.942h1.641l-7.409 9.66 5.158 7.175q1.688-0.985 2.673-2.392t0.985-3.048q0-1.969-1.407-3.634t-3.751-2.556l0.188-0.328q2.72 1.079 4.338 2.907t1.618 3.986q0 1.735-1.055 3.282t-2.978 2.673l1.735 2.438h-4.877q-0.61-0.891-0.656-0.938 -2.016 0.516-4.127 0.516h-0.047q-3.611 0-6.612-1.313l-1.266 1.735H2.438l1.782-2.345q-1.969-1.125-3.095-2.72T0 13.665q0-2.063 1.501-3.869t4.033-2.884l0.656 1.032Q2.72 10.054 2.72 13.29q0 2.767 2.72 4.83l4.361-5.674 -7.55-10.551h4.83l6.096 8.3 -6.565 8.675q2.72 1.547 6.284 1.547 1.313 0 2.579-0.234L10.879 13.758zM12.004 5.787q2.392 0 4.314 0.469l-0.234 0.328q-1.547-0.328-3.189-0.328 -0.797 0-1.125 0.469 -0.188 0.234 0 0.656t0.633 1.102q0.445 0.68 0.633 1.055 -0.281-0.375-1.243-1.641T10.222 5.881q1.079-0.094 1.782-0.094z",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
}
