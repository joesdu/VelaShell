using Avalonia.Input;

namespace VelaShell.Terminal.Emulation;

/// <summary>
/// 平台随一次按下附带的文本(Avalonia <see cref="KeyEventArgs" /> 的同名属性),
/// 让 Alt 组合按真实键盘布局编码,并认出 AltGr 打出的字符。
/// </summary>
/// <param name="KeyText">带上全部修饰键之后的文本(AltGr+Q 在德语布局上是 <c>@</c>);null = 平台没给。</param>
/// <param name="AlternateKeyText">忽略 Ctrl / Alt / Meta、保留 Shift 与 AltGr 之后的字符(Alt+B 是 <c>b</c>);null = 平台没给。</param>
/// <param name="ConsumedModifiers">布局拿来出字的修饰键;null = 平台没报。</param>
public readonly record struct KeyChordText(
    string? KeyText = null,
    string? AlternateKeyText = null,
    KeyModifiers? ConsumedModifiers = null)
{
    /// <summary>从一次 KeyDown 取出。</summary>
    public static KeyChordText From(KeyEventArgs e) => new(e.KeyText, e.AlternateKeyText, e.ConsumedModifiers);
}