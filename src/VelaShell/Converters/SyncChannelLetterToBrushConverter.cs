using VelaShell.Services;
using VelaShell.Themes;
using WowUI.Style;

namespace VelaShell.Converters;

/// <summary>
/// 把同步输入频道字母（A–F）或 <see cref="SyncInputChannel" /> 映射为频道标识色（<see cref="ColorRgba" />）。
/// </summary>
public static class SyncChannelLetterToBrushConverter
{
    /// <summary>按频道字母返回当前主题的标识色；未知字母或空串返回透明色。</summary>
    public static ColorRgba ToColor(string? letter) =>
        letter switch
        {
            nameof(SyncInputChannel.A) => SyncInputChannels.ColorA,
            nameof(SyncInputChannel.B) => SyncInputChannels.ColorB,
            nameof(SyncInputChannel.C) => SyncInputChannels.ColorC,
            nameof(SyncInputChannel.D) => SyncInputChannels.ColorD,
            nameof(SyncInputChannel.E) => SyncInputChannels.ColorE,
            nameof(SyncInputChannel.F) => SyncInputChannels.ColorF,
            _ => VelaShellDesignTokens.Transparent
        };

    /// <summary>按强类型频道枚举返回当前主题的标识色；null 返回透明色。</summary>
    public static ColorRgba ToColor(SyncInputChannel? channel) =>
        channel is { } ch ? SyncInputChannels.ColorFor(ch) : VelaShellDesignTokens.Transparent;

    /// <summary><see cref="ToColor(string?)" /> 的兼容别名。</summary>
    public static ColorRgba Convert(string? letter) => ToColor(letter);
}
