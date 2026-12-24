using WowUI.Style;

namespace VelaShell.Services;

/// <summary>同步输入频道:同一频道内任意标签的用户输入会实时复制到频道内其他标签。</summary>
public enum SyncInputChannel
{
    /// <summary>频道 A(粉)。</summary>
    A,

    /// <summary>频道 B(蓝)。</summary>
    B,

    /// <summary>频道 C(橙)。</summary>
    C,

    /// <summary>频道 D(绿)。</summary>
    D,

    /// <summary>频道 E(紫)。</summary>
    E,

    /// <summary>频道 F(红)。</summary>
    F
}

/// <summary>
/// 同步输入频道的固定标识色:标签右键菜单的色块、标签头的频道字母与终端上方横条
/// 三处同色联动,让"哪些标签在同一频道"可以靠余光辨认。
/// </summary>
public static class SyncInputChannels
{
    private static readonly ColorRgba FallbackA = new(0xFF, 0x79, 0xC6);
    private static readonly ColorRgba FallbackB = new(0x6F, 0xA8, 0xFF);
    private static readonly ColorRgba FallbackC = new(0xFF, 0xB8, 0x6C);
    private static readonly ColorRgba FallbackD = new(0x50, 0xFA, 0x7B);
    private static readonly ColorRgba FallbackE = new(0xBD, 0x93, 0xF9);
    private static readonly ColorRgba FallbackF = new(0xFF, 0x55, 0x55);

    /// <summary>频道 A 的标识色(粉)。</summary>
    public static ColorRgba ColorA => ThemeBrushes.Resolve("VelaSyncChannelA", FallbackA);

    /// <summary>频道 B 的标识色(蓝)。</summary>
    public static ColorRgba ColorB => ThemeBrushes.Resolve("VelaSyncChannelB", FallbackB);

    /// <summary>频道 C 的标识色(橙)。</summary>
    public static ColorRgba ColorC => ThemeBrushes.Resolve("VelaSyncChannelC", FallbackC);

    /// <summary>频道 D 的标识色(绿)。</summary>
    public static ColorRgba ColorD => ThemeBrushes.Resolve("VelaSyncChannelD", FallbackD);

    /// <summary>频道 E 的标识色(紫)。</summary>
    public static ColorRgba ColorE => ThemeBrushes.Resolve("VelaSyncChannelE", FallbackE);

    /// <summary>频道 F 的标识色(红)。</summary>
    public static ColorRgba ColorF => ThemeBrushes.Resolve("VelaSyncChannelF", FallbackF);

    /// <summary><see cref="ColorA" /> 的兼容别名。</summary>
    public static ColorRgba BrushA => ColorA;

    /// <summary><see cref="ColorB" /> 的兼容别名。</summary>
    public static ColorRgba BrushB => ColorB;

    /// <summary><see cref="ColorC" /> 的兼容别名。</summary>
    public static ColorRgba BrushC => ColorC;

    /// <summary><see cref="ColorD" /> 的兼容别名。</summary>
    public static ColorRgba BrushD => ColorD;

    /// <summary><see cref="ColorE" /> 的兼容别名。</summary>
    public static ColorRgba BrushE => ColorE;

    /// <summary><see cref="ColorF" /> 的兼容别名。</summary>
    public static ColorRgba BrushF => ColorF;

    /// <summary>返回频道的标识色。</summary>
    public static ColorRgba ColorFor(SyncInputChannel channel) =>
        channel switch
        {
            SyncInputChannel.A => ColorA,
            SyncInputChannel.B => ColorB,
            SyncInputChannel.C => ColorC,
            SyncInputChannel.E => ColorE,
            SyncInputChannel.F => ColorF,
            _ => ColorD
        };

    /// <summary><see cref="ColorFor" /> 的兼容别名。</summary>
    public static ColorRgba BrushFor(SyncInputChannel channel) => ColorFor(channel);
}
