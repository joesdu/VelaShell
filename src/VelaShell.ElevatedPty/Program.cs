using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using VelaShell.Infrastructure.Pty;
using static VelaShell.Infrastructure.Pty.ElevatedPtyProtocol;

namespace VelaShell.ElevatedPty;

/// <summary>
/// 提权终端宿主的入口(#854):连主程序建好的管道 → 认人 → 握手 → 启动 shell → 转发字节 → 收场。
/// </summary>
/// <remarks>
/// 这个进程以管理员身份运行,所以它刻意什么都不多做:不写文件、不写日志(提权进程在用户目录里建的文件归
/// Administrators 所有,普通权限的主程序随后就写不动了)、不读配置。出了问题只有两种出口:
/// 握手之后经 <see cref="FrameType.Failed" /> 把英文原因告诉主程序(主程序写日志、弹提示);
/// 握手之前只能靠退出码(主程序在「宿主没连上」时把退出码写进日志)。
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class Program
{
    /// <summary>退出码。主程序只在宿主没能连上管道时看得到它们,所以每种都要能分辨。</summary>
    internal static class ExitCodes
    {
        public const int Ok = 0;
        public const int ShellFailed = 1;
        public const int BadArguments = 2;
        public const int CannotConnect = 3;
        public const int PeerRejected = 4;
        public const int HandshakeFailed = 5;
    }

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AcceptTimeout = TimeSpan.FromSeconds(15);

    private static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || !ElevatedPtyHostArguments.TryParse(args, out ElevatedPtyHostArguments? arguments))
        {
            return ExitCodes.BadArguments;
        }

        // Identification:主程序(普通权限)只能「认出」我们是谁,不能拿我们的令牌模拟管理员。
        // 不加 CurrentUserOnly:标准用户输入另一个管理员的凭据提权时,本进程以那个管理员身份运行,
        // 管道的属主是原来那个用户 —— CurrentUserOnly 会把这种合法的提权拒掉。认人改由下面的进程核对来做。
        await using var pipe = new NamedPipeClientStream(".", arguments.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            using var connect = new CancellationTokenSource(ConnectTimeout);
            await pipe.ConnectAsync(connect.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            return ExitCodes.CannotConnect;
        }

        if (!IsTrustedServer(pipe, arguments.ParentProcessId))
        {
            return ExitCodes.PeerRejected;
        }

        try
        {
            await pipe.WriteAsync(Encode(FrameType.Hello, EncodeHello(arguments.Nonce))).ConfigureAwait(false);
            await pipe.FlushAsync().ConfigureAwait(false);
            using var accept = new CancellationTokenSource(AcceptTimeout);
            Frame? reply = await ReadFrameAsync(pipe, accept.Token).ConfigureAwait(false);
            if (reply is not { Type: FrameType.Accept })
            {
                return ExitCodes.HandshakeFailed;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or ObjectDisposedException)
        {
            return ExitCodes.HandshakeFailed;
        }

        return await new ElevatedPtySession(pipe, arguments).RunAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 管道那头必须是命令行里的父进程,而且它的映像与本程序在同一个目录。
    /// </summary>
    /// <remarks>
    /// 「同一目录」是这里能给出的最硬的判据:安装在 Program Files 里时那个目录只有管理员写得了,
    /// 能出现在里面的程序与本宿主同属一次安装。(测试里服务端是测试进程,它与宿主同在测试输出目录,判据同样成立。)
    /// </remarks>
    private static bool IsTrustedServer(NamedPipeClientStream pipe, int expectedParent)
    {
        if (PipePeer.GetServerProcessId(pipe) is not { } serverPid || serverPid != expectedParent)
        {
            return false;
        }
        string? image = PipePeer.GetProcessImagePath(serverPid);
        return image is not null && PipePeer.IsSameDirectory(Path.GetDirectoryName(image), AppContext.BaseDirectory);
    }
}
