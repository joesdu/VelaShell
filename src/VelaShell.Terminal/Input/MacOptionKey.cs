namespace VelaShell.Terminal.Input;

/// <summary>macOS 上哪只 Option 键作 Meta 键(按下时字符前加 ESC),对应「设置 → 终端 → 输入」。</summary>
public enum MacOptionKeyMode
{
    /// <summary>两只 Option 都用来打字符(∫ ƒ «),与「终端」App 的默认一致。</summary>
    Off,

    /// <summary>左 Option 作 Meta,右 Option 打字符(默认,同 WezTerm)。</summary>
    Left,

    /// <summary>右 Option 作 Meta,左 Option 打字符。</summary>
    Right,

    /// <summary>两只 Option 都作 Meta。</summary>
    Both
}

/// <summary>
/// macOS Option 键的 Meta 判定。Windows / Linux 上 Alt 一律作 Meta,不经这里。
/// </summary>
/// <remarks>
/// Option 在 macOS 上是打字符的键:美式布局 Option+B = ∫,德语布局的 <c>@</c> 是 Option+L。所以不能像 Windows 那样
/// 一律当 Meta,也不能一律当字符(#917:那样 bash 的 Alt+B / Alt+F 就没了)。默认取 WezTerm 的分法 ——
/// 左 Option 作 Meta、右 Option 照常打字符,两种需要都留了一只手。
/// </remarks>
public static class MacOptionKey
{
    /// <summary><c>NX_DEVICELALTKEYMASK</c>:NSEvent.modifierFlags 里「左 Option 按着」的设备位。</summary>
    private const ulong DeviceLeftOption = 0x20;

    /// <summary><c>NX_DEVICERALTKEYMASK</c>:「右 Option 按着」的设备位。</summary>
    private const ulong DeviceRightOption = 0x40;

    /// <summary>出厂值。</summary>
    public const MacOptionKeyMode Default = MacOptionKeyMode.Left;

    /// <summary>设置里存的写法:off / left / right / both;认不出的按出厂值。</summary>
    public static MacOptionKeyMode Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "off" => MacOptionKeyMode.Off,
        "left" => MacOptionKeyMode.Left,
        "right" => MacOptionKeyMode.Right,
        "both" => MacOptionKeyMode.Both,
        _ => Default
    };

    /// <summary><see cref="Parse" /> 的反向。</summary>
    public static string ToStorage(MacOptionKeyMode mode) => mode switch
    {
        MacOptionKeyMode.Off => "off",
        MacOptionKeyMode.Right => "right",
        MacOptionKeyMode.Both => "both",
        _ => "left"
    };

    /// <summary>这一按的 Option 该不该作 Meta。</summary>
    /// <param name="mode">设置。</param>
    /// <param name="nativeModifiers">NSEvent.modifierFlags(<c>PlatformKeyInfo.Modifiers</c>);null = 平台没给。</param>
    /// <remarks>平台没给设备位、分不出左右时,只要设置不是「关」就按 Meta 算 —— 宁可多发一个 ESC,也别让 Alt+B 没反应。</remarks>
    public static bool SendsEscape(MacOptionKeyMode mode, ulong? nativeModifiers)
    {
        if (mode is MacOptionKeyMode.Off)
        {
            return false;
        }
        if (mode is MacOptionKeyMode.Both || nativeModifiers is not { } flags)
        {
            return true;
        }
        bool left = (flags & DeviceLeftOption) != 0;
        bool right = (flags & DeviceRightOption) != 0;
        return (!left && !right) || (mode is MacOptionKeyMode.Left ? left : right);
    }
}