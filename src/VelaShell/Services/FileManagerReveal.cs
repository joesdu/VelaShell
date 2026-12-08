using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace VelaShell.Services;

/// <summary>
/// 在系统文件管理器里定位一个本地文件或文件夹:打开它的父目录并选中它(本地文件栏右键「打开所在位置」)。
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Windows:<c>%WINDIR%\explorer.exe /select,"路径"</c>。资源管理器按逗号拆开关,路径必须整段加引号,
/// 否则 <c>C:\a,b\x.txt</c> 会被截断;<see cref="ProcessStartInfo.ArgumentList" /> 只在含空格时才加引号,所以这里拼
/// <see cref="ProcessStartInfo.Arguments" />(Windows 路径不可能含双引号)。用绝对路径启动,避免 <c>CreateProcess</c>
/// 在应用目录与当前目录里先找到别的 <c>explorer.exe</c>。</item>
/// <item>macOS:<c>/usr/bin/open -R 路径</c>,由 Finder 选中。</item>
/// <item>Linux:经会话总线调 <c>org.freedesktop.FileManager1.ShowItems</c>(Nautilus、Dolphin、Nemo、Caja、Thunar 等实现了它);
/// 没有 <c>dbus-send</c> 或没有文件管理器实现该接口时返回 <see langword="false" />,由调用方退回到打开所在目录。</item>
/// </list>
/// </remarks>
internal static class FileManagerReveal
{
    private static readonly TimeSpan FreedesktopTimeout = TimeSpan.FromSeconds(6);

    /// <summary>
    /// 请求系统文件管理器选中 <paramref name="path" />。Windows 与 macOS 上启动失败会抛出异常;
    /// Linux 上文件管理器不支持选中时返回 <see langword="false" />。
    /// </summary>
    /// <param name="path">要定位的本地绝对路径。</param>
    /// <param name="cancellationToken">取消令牌(只作用于 Linux 上等待会话总线应答)。</param>
    /// <returns>已交给文件管理器选中为 <see langword="true" />。</returns>
    public static async Task<bool> TryRevealAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (OperatingSystem.IsWindows())
        {
            Process.StartAndForget(BuildWindowsStartInfo(path, Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
            return true;
        }
        if (OperatingSystem.IsMacOS())
        {
            Process.StartAndForget("/usr/bin/open", ["-R", path]);
            return true;
        }
        return await TryShowItemsViaFreedesktopAsync(path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>资源管理器的启动参数:绝对路径的 <c>explorer.exe</c>,路径整段加引号。</summary>
    /// <remarks>固定用 <c>\</c> 拼接,不用 <see cref="Path.Combine(string, string)" />:后者按宿主分隔符拼,在 Linux/macOS 上跑测试会得到 <c>C:\Windows/explorer.exe</c>。</remarks>
    internal static ProcessStartInfo BuildWindowsStartInfo(string path, string windowsDirectory) =>
        new(windowsDirectory.TrimEnd('\\', '/') + @"\explorer.exe")
        {
            UseShellExecute = false,
            Arguments = $"/select,\"{path}\"",
        };

    /// <summary><c>dbus-send</c> 调 <c>org.freedesktop.FileManager1.ShowItems</c> 的参数。</summary>
    internal static string[] BuildFreedesktopShowItemsArguments(string path, int replyTimeoutMilliseconds) =>
    [
        "--session",
        "--print-reply",
        $"--reply-timeout={replyTimeoutMilliseconds}",
        "--dest=org.freedesktop.FileManager1",
        "--type=method_call",
        "/org/freedesktop/FileManager1",
        "org.freedesktop.FileManager1.ShowItems",
        // dbus-send 的数组元素以逗号分隔:URI 里的逗号必须已经转义(见 ToFileUri)。
        "array:string:" + ToFileUri(path),
        "string:",
    ];

    /// <summary>
    /// 把绝对路径转成逐段百分号编码的 <c>file://</c> URI。<see cref="Uri.AbsoluteUri" /> 不转义逗号、分号等子分隔符,
    /// 而 <c>dbus-send</c> 会把逗号当成数组分隔符。
    /// </summary>
    internal static string ToFileUri(string path)
    {
        var builder = new StringBuilder("file://");
        foreach (string segment in path.Split('/'))
        {
            if (segment.Length == 0)
            {
                continue;
            }
            builder.Append('/').Append(Uri.EscapeDataString(segment));
        }
        if (builder.Length == "file://".Length)
        {
            builder.Append('/');
        }
        return builder.ToString();
    }

    private static async Task<bool> TryShowItemsViaFreedesktopAsync(string path, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FreedesktopTimeout);
        try
        {
            ProcessExitStatus status = await Process.RunAsync(
                "dbus-send",
                BuildFreedesktopShowItemsArguments(path, (int)FreedesktopTimeout.TotalMilliseconds - 1000),
                silent: true,
                cancellationToken: timeout.Token).ConfigureAwait(false);
            return !status.Canceled && status.ExitCode == 0;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            // 没装 dbus-send(精简发行版)或会话总线不可用:由调用方退回到打开所在目录。
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }
}
