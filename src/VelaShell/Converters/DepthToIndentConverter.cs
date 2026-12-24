using System.Globalization;
using WowUI.Core;

namespace VelaShell.Converters;

/// <summary>把分组深度转换为树行左内边距（<see cref="EdgeInsets" />）。</summary>
public static class DepthToIndentConverter
{
    /// <summary>计算分组树行的左缩进内边距。</summary>
    public static EdgeInsets ForGroup(int depth, float step = 16f) =>
        new(0f, 0f, 0f, 11f + (Math.Max(0, depth) * step));

    /// <summary>计算会话树行的内边距。</summary>
    public static EdgeInsets ForSession(int level)
    {
        float left = level > 0 ? 36f + ((level - 1) * 16f) : 12f;
        return new EdgeInsets(0f, 20f, 0f, left);
    }

    /// <summary>按模式参数计算树行内边距（<c>"session"</c> 表示会话行，数字字符串表示分组步长）。</summary>
    public static EdgeInsets Convert(int depth, string? parameter = null)
    {
        if (string.Equals(parameter, "session", StringComparison.OrdinalIgnoreCase))
        {
            return ForSession(depth);
        }
        float step = parameter is not null
            && float.TryParse(parameter, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
            ? parsed
            : 16f;
        return ForGroup(depth, step);
    }
}
