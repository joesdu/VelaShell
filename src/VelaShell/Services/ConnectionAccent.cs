using VelaShell.Controls.Controls;
using VelaShell.Core.Models;
using WowUI.Style;

namespace VelaShell.Services;

/// <summary>
/// 每个连接配置的稳定标识色:按 Profile.Id 哈希映射到固定色板,同一配置在任何会话、
/// 任何启动中始终得到同一颜色。用于标签页与 SFTP 面板的颜色联动,让"下方文件面板属于
/// 哪台服务器"可以靠余光辨认,防止多标签时误操作别的服务器。
/// </summary>
/// <remarks>
/// 色板取自当前主题的 <c>VelaAccentPalette0..7</c> 令牌（由种子色派生，见 <see cref="ThemeTokenApplier" />）。
/// </remarks>
public static class ConnectionAccent
{
    /// <summary>色板容量;与 <c>VelaAccentPalette0..7</c> 一一对应。</summary>
    private const int PaletteSize = 8;

    private static readonly ColorRgba[] Fallback =
    [
        new(0x8B, 0xE9, 0xFD), // cyan
        new(0x50, 0xFA, 0x7B), // green
        new(0xFF, 0xB8, 0x6C), // orange
        new(0xFF, 0x79, 0xC6), // pink
        new(0xBD, 0x93, 0xF9), // purple
        new(0xF1, 0xFA, 0x8C), // yellow
        new(0xFF, 0x55, 0x55), // red
        new(0x6F, 0xA8, 0xFF), // blue
    ];

    /// <summary>返回该配置的标识色(FNV-1a 哈希 Guid 字节,跨启动稳定)。</summary>
    public static ColorRgba ColorFor(Guid profileId) => ColorForIndex(IndexFor(profileId));

    /// <summary><see cref="ColorFor" /> 的兼容别名。</summary>
    public static ColorRgba BrushFor(Guid profileId) => ColorFor(profileId);

    /// <summary>返回该配置的标识色:用户在配置里指定了颜色就用它,否则按 id 自动配色。</summary>
    /// <param name="profile">连接配置;null 时返回 0 号色。</param>
    public static ColorRgba ColorForProfile(SessionProfile? profile)
    {
        if (profile is null)
        {
            return ColorForIndex(0);
        }
        if (SessionTerminalSettings.TabColor(profile) is { } hex
            && ColorHex.TryParseHex(hex, out ColorRgba chosen))
        {
            return chosen;
        }
        return ColorFor(profile.Id);
    }

    /// <summary><see cref="ColorForProfile" /> 的兼容别名。</summary>
    public static ColorRgba BrushForProfile(SessionProfile? profile) => ColorForProfile(profile);

    /// <summary>返回该配置在色板中的序号(0..7)。</summary>
    public static int IndexFor(Guid profileId)
    {
        uint hash = 2166136261;
        foreach (byte b in profileId.ToByteArray())
        {
            hash = (hash ^ b) * 16777619;
        }
        return (int)(hash % PaletteSize);
    }

    /// <summary>当前主题的整张色板(8 色)。</summary>
    public static IReadOnlyList<ColorRgba> PaletteColors()
    {
        var colors = new ColorRgba[PaletteSize];
        for (int slot = 0; slot < PaletteSize; slot++)
        {
            colors[slot] = ColorForIndex(slot);
        }
        return colors;
    }

    /// <summary>按色板序号取颜色(序号越界时按模回绕)。</summary>
    public static ColorRgba ColorForIndex(int index)
    {
        int slot = ((index % PaletteSize) + PaletteSize) % PaletteSize;
        return ThemeBrushes.Resolve($"VelaAccentPalette{slot}", Fallback[slot]);
    }

    /// <summary><see cref="ColorForIndex" /> 的兼容别名。</summary>
    public static ColorRgba BrushForIndex(int index) => ColorForIndex(index);
}
