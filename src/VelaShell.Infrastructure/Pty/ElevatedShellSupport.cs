using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32;

namespace VelaShell.Infrastructure.Pty;

/// <summary>「以管理员身份打开本地终端」此刻能不能用、为什么不能用(#854)。</summary>
public enum ElevatedShellAvailability
{
    /// <summary>可以用:入口照常显示。</summary>
    Available,

    /// <summary>不是 Windows。</summary>
    NotWindows,

    /// <summary>
    /// 以 MSIX 包身份运行(Microsoft Store 版):包清单不声明受限能力 <c>allowElevation</c>(商店不批),
    /// 包里也不带提权宿主,这项功能整个关闭 —— 与商店版关闭应用内自更新是同一种按运行时包身份的判断。
    /// </summary>
    PackagedApp,

    /// <summary>VelaShell 自己已经以管理员身份运行(或者机器关了 UAC):普通入口开出来的就是管理员 shell,不需要另一套入口。</summary>
    AlreadyElevated,

    /// <summary>组策略 / 注册表策略禁用了这项功能(企业环境)。</summary>
    DisabledByPolicy,

    /// <summary>安装目录里没有提权宿主 <c>VelaShell.ElevatedPty.exe</c>(残缺的安装、或者被安全软件删了)。</summary>
    HostMissing,
}

/// <summary>
/// 判断「以管理员身份打开本地终端」的可用性,以及企业策略开关(#854)。
/// </summary>
/// <remarks>
/// 策略写在 <c>HKLM\SOFTWARE\Policies\VelaShell</c>(或用户级的 <c>HKCU\SOFTWARE\Policies\VelaShell</c>)下的 DWORD
/// <see cref="PolicyValueName" />,非 0 即禁用。<c>Policies</c> 这一支只有管理员写得了(用户级的也一样),
/// 普通用户和普通权限的程序都改不回来 —— 这正是企业管理员要的。禁用后所有提权入口都不出现,
/// 布局里记着的提权标签也不再还原。
/// </remarks>
public static class ElevatedShellSupport
{
    /// <summary>策略所在的注册表路径(相对 HKLM / HKCU)。</summary>
    public const string PolicyKeyPath = @"SOFTWARE\Policies\VelaShell";

    /// <summary>策略值名:DWORD,非 0 = 禁用以管理员身份打开本地终端。</summary>
    public const string PolicyValueName = "DisableElevatedLocalShell";

    /// <summary>能以管理员身份运行的 shell 标识(与提权宿主的白名单是同一份)。</summary>
    public static IReadOnlyList<string> ElevatableShellIds => ElevatedPtyProtocol.AllowedShellIds;

    /// <summary>
    /// 在只有管理员写得了的位置(System32、Program Files、受保护的 WindowsApps 包目录)里找 shell 的可执行文件;找不到为 null。
    /// 与提权宿主用的是同一个函数,主程序据此决定显示哪些管理员入口。
    /// </summary>
    /// <param name="shellId">shell 标识。</param>
    /// <returns>可执行文件的绝对路径,或 null。</returns>
    public static string? ResolveTrustedShellPath(string shellId) =>
        OperatingSystem.IsWindows() ? ElevatedPtyProtocol.ResolveTrustedShellPath(shellId) : null;

    /// <summary>此刻的可用性。每次调用都现查(只读一个文件存在性与两处注册表,足够便宜)。</summary>
    /// <param name="isPackagedApp">
    /// 本进程是否以 MSIX 包身份运行(商店版)。包身份由主程序判定(<c>AppPackaging.IsPackaged</c>),
    /// 本程序集引用不到它,所以由调用方传进来;传 true 时直接判为 <see cref="ElevatedShellAvailability.PackagedApp" />。
    /// </param>
    public static ElevatedShellAvailability GetAvailability(bool isPackagedApp)
    {
        if (!OperatingSystem.IsWindows())
        {
            return ElevatedShellAvailability.NotWindows;
        }
        if (isPackagedApp)
        {
            return ElevatedShellAvailability.PackagedApp;
        }
        if (IsDisabledByPolicy())
        {
            return ElevatedShellAvailability.DisabledByPolicy;
        }
        if (IsCurrentProcessElevated())
        {
            return ElevatedShellAvailability.AlreadyElevated;
        }
        return File.Exists(Path.Combine(AppContext.BaseDirectory, ElevatedPtyProtocol.HostExecutableName))
            ? ElevatedShellAvailability.Available
            : ElevatedShellAvailability.HostMissing;
    }

    /// <summary>
    /// 本进程是否已经拿着完整的管理员令牌。UAC 下普通启动的管理员账户拿的是过滤后的令牌,这里为 false;
    /// 「以管理员身份运行」启动的、或机器关了 UAC 的,为 true。
    /// </summary>
    [SupportedOSPlatform(nameof(OSPlatform.Windows))]
    public static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>机器级或用户级策略是否禁用了这项功能。读不到(没有这个键)= 没禁用。</summary>
    [SupportedOSPlatform(nameof(OSPlatform.Windows))]
    public static bool IsDisabledByPolicy() =>
        ReadPolicy(Registry.LocalMachine) || ReadPolicy(Registry.CurrentUser);

    [SupportedOSPlatform(nameof(OSPlatform.Windows))]
    private static bool ReadPolicy(RegistryKey hive)
    {
        try
        {
            using RegistryKey? key = hive.OpenSubKey(PolicyKeyPath);
            return key?.GetValue(PolicyValueName) is int value && value != 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
