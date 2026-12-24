using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Infrastructure.Persistence;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Hosting;
using WowUI.Desktop;

namespace VelaShell.Services;

/// <summary>
/// 宿主自我登记:每次启动把"我装在哪、什么版本、带的是哪一版 SDK 与 UI 框架"
/// 写进 <c>~/.velashell/host.json</c>,供 <c>vela-plugin</c> 生成 IDE 启动配置、
/// 核对版本兼容性(见 <see cref="HostRegistry" />)。
/// </summary>
internal static class HostRegistrationService
{
    private static readonly ILogger Log = AppLog.For("VelaShell");

    /// <summary>登记本次运行的安装信息。失败只记一行日志。</summary>
    public static void Register(VelaShellStoragePaths paths)
    {
        if (VelaShellStoragePaths.RootDirectoryOverride is not null)
        {
            return;
        }
        try
        {
            if (BuildEntry(paths) is { } entry)
            {
                HostRegistry.Upsert(entry, paths.HostRegistryFile);
            }
        }
        catch (Exception ex)
        {
            Log.LogWarning("Host registration failed: {Error}", ex.Message);
        }
    }

    /// <summary>组装本次运行的登记条目;拿不到自身可执行文件路径时返回 <see langword="null" />。</summary>
    internal static HostRegistryEntry? BuildEntry(VelaShellStoragePaths paths)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
        {
            return null;
        }
        string pluginHost = Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "VelaShell.PluginHost.exe" : "VelaShell.PluginHost");
        return new()
        {
            ExePath = exePath,
            PluginHostPath = File.Exists(pluginHost) ? pluginHost : null,
            Version = InformationalVersion(typeof(HostRegistrationService).Assembly) ?? "0.0.0",
            ApiLevel = VelaPluginApi.Level,
            SdkVersion = VelaPluginApi.SdkVersion,
            AvaloniaVersion = InformationalVersion(typeof(WowUIDesktopApplication).Assembly),
            DataRoot = paths.RootDirectory,
            UserPluginRoot = paths.UserPluginDirectory,
            RuntimeIdentifier = RuntimeInformation.RuntimeIdentifier,
            LastSeen = DateTimeOffset.UtcNow
        };
    }

    /// <summary>取程序集的信息版本,去掉 <c>+sha</c> 之类的构建元数据后缀。</summary>
    private static string? InformationalVersion(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? assembly.GetName().Version?.ToString();
}
