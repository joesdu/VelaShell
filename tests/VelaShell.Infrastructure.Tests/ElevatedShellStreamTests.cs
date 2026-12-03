using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using VelaShell.Infrastructure.Pty;

namespace VelaShell.Infrastructure.Tests;

/// <summary>
/// 提权本地终端的端到端(#854):真实的 <c>VelaShell.ElevatedPty.exe</c>、真实的命名管道、真实的握手与 cmd。
/// </summary>
/// <remarks>
/// 只有一处与生产不同:启动方式。生产走 <c>ShellExecuteEx(runas)</c> 弹 UAC,测试里没人点「是」,
/// 所以换成普通的 <see cref="Process.Start(ProcessStartInfo)" />,宿主以普通权限运行。
/// 管道 ACL、双方认人、随机数、帧格式、shell 启动与收场走的都是同一套代码。
/// 宿主认人时要求管道服务端的映像与它在同一目录 —— 测试进程与宿主都在测试输出目录里,判据照常成立。
/// </remarks>
[TestClass]
[TestCategory("ConPty")]
[SupportedOSPlatform(nameof(OSPlatform.Windows))]
[OSCondition(OperatingSystems.Windows)]
public class ElevatedShellStreamTests
{
    private static readonly string HostDirectory = AppContext.BaseDirectory;

    private static Process? LaunchWithoutUac(ProcessStartInfo startInfo)
    {
        startInfo.UseShellExecute = false;
        startInfo.Verb = string.Empty;
        startInfo.CreateNoWindow = true;
        return Process.Start(startInfo);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Elevated_Cmd_RunsInRequestedDirectory_EchoesInput_AndReportsExitCode()
    {
        string cwd = Directory.CreateTempSubdirectory("vela elevated ").FullName;
        try
        {
            await using ElevatedShellStream stream = await ElevatedShellStream.StartAsync(
                "cmd", cwd, 80, 25, LaunchWithoutUac, HostDirectory, CancellationToken.None);
            Assert.IsTrue(stream.CanRead);
            Assert.IsGreaterThan(0, stream.ShellProcessId);

            stream.WriteLine("echo vela-854-[%CD%]");
            string output = await ReadUntilAsync(stream, s => s.Contains($"vela-854-[{cwd}]", StringComparison.OrdinalIgnoreCase), TimeSpan.FromSeconds(20));
            Assert.Contains($"vela-854-[{cwd}]", output, StringComparison.OrdinalIgnoreCase,
                "命令应经管道写进宿主里的 cmd 执行,且 cmd 起在请求的目录(带空格的路径经命令行原样传到宿主)。");

            stream.WriteLine("exit 7");
            Assert.IsTrue(await ReadToEofAsync(stream, TimeSpan.FromSeconds(20)), "cmd 退出后读端应给出 EOF。");
            Assert.AreEqual(7, stream.ExitCode, "宿主应把 shell 的退出码报回来。");
            Assert.IsFalse(stream.CanWrite);
        }
        finally
        {
            Directory.Delete(cwd, recursive: true);
        }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Elevated_Resize_ReachesThePseudoConsoleInTheHost()
    {
        await using ElevatedShellStream stream = await ElevatedShellStream.StartAsync(
            "cmd", null, 80, 25, LaunchWithoutUac, HostDirectory, CancellationToken.None);

        stream.Resize(new(117, 33, 0, 0));
        stream.WriteLine("mode con");

        string output = await ReadUntilAsync(stream, s => s.Contains("117"), TimeSpan.FromSeconds(20));
        Assert.Contains("117", output, "Resize 帧应送到宿主,并改掉它那边伪控制台的列数。");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Elevated_Dispose_TerminatesTheShellTree()
    {
        ElevatedShellStream stream = await ElevatedShellStream.StartAsync(
            "cmd", null, 80, 25, LaunchWithoutUac, HostDirectory, CancellationToken.None);
        using var shell = Process.GetProcessById(stream.ShellProcessId);

        await stream.DisposeAsync();
        await stream.DisposeAsync(); // 幂等

        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await shell.WaitForExitAsync(wait.Token);
        Assert.IsTrue(shell.HasExited, "关标签(Terminate)后宿主应经 Job 终止 shell。");
        Assert.IsFalse(stream.CanRead);
    }

    [TestMethod]
    public async Task Elevated_RejectsShellsOutsideTheWhitelist()
    {
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => ElevatedShellStream.StartAsync(
            "wsl", null, 80, 25, LaunchWithoutUac, HostDirectory, CancellationToken.None));
    }

    [TestMethod]
    public async Task Elevated_MissingHost_FailsBeforeLaunchingAnything()
    {
        bool launched = false;
        string empty = Directory.CreateTempSubdirectory("vela-nohost-").FullName;
        try
        {
            await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => ElevatedShellStream.StartAsync(
                "cmd", null, 80, 25, _ => { launched = true; return null; }, empty, CancellationToken.None));
            Assert.IsFalse(launched);
        }
        finally
        {
            Directory.Delete(empty);
        }
    }

    /// <summary>UAC 上点「否」:ShellExecuteEx 报 ERROR_CANCELLED,转成专门的取消异常(界面据此安静收场)。</summary>
    [TestMethod]
    public async Task Elevated_DeclinedUac_SurfacesAsElevationCanceled()
    {
        await Assert.ThrowsExactlyAsync<ElevationCanceledException>(() => ElevatedShellStream.StartAsync(
            "cmd", null, 80, 25, _ => throw new System.ComponentModel.Win32Exception(1223), HostDirectory, CancellationToken.None));
    }

    /// <summary>
    /// 宿主只认命令行里的那个父进程:管道服务端不是它,就不发 Hello、不启动 shell,直接以 PeerRejected(4)退出。
    /// 这是「同用户下别的程序抢先建同名管道、等着宿主来连」那条路被堵住的证据。
    /// </summary>
    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task Host_RefusesAPipeServerThatIsNotItsParent()
    {
        string pipeName = "vse-test" + Guid.NewGuid().ToString("N")[..12];
        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        int notUs = Environment.ProcessId + 100_003; // 声称的父进程不是本进程

        using Process host = StartHostDirectly($"--shell cmd --pipe {pipeName} --parent {notUs} --nonce abc");
        await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(20));
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await host.WaitForExitAsync(exit.Token);

        Assert.AreEqual(4, host.ExitCode, "服务端进程与 --parent 不符时宿主应拒绝。");
        byte[] probe = new byte[1];
        Assert.AreEqual(0, await server.ReadAsync(probe), "宿主不应发出任何字节(没有 Hello)。");
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task Host_WithBadArguments_ExitsWithoutTouchingAnything()
    {
        using Process host = StartHostDirectly("--shell wsl --pipe x --parent 1 --nonce n");
        using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await host.WaitForExitAsync(exit.Token);

        Assert.AreEqual(2, host.ExitCode);
    }

    private static Process StartHostDirectly(string arguments) =>
        Process.Start(new ProcessStartInfo(Path.Combine(HostDirectory, ElevatedPtyProtocol.HostExecutableName), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("host did not start");

    private static async Task<string> ReadUntilAsync(ElevatedShellStream stream, Func<string, bool> satisfied, TimeSpan timeout)
    {
        var collected = new StringBuilder();
        byte[] buffer = new byte[4096];
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            Task<int> read = stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None);
            using var timeoutCts = new CancellationTokenSource();
            var delay = Task.Delay(timeout - sw.Elapsed, timeoutCts.Token);
            Task winner = await Task.WhenAny(read, delay);
            await timeoutCts.CancelAsync();
            if (winner != read)
            {
                break;
            }
            int n = await read;
            if (n == 0)
            {
                break;
            }
            collected.Append(Encoding.UTF8.GetString(buffer, 0, n));
            if (satisfied(collected.ToString()))
            {
                break;
            }
        }
        return collected.ToString();
    }

    private static async Task<bool> ReadToEofAsync(ElevatedShellStream stream, TimeSpan timeout)
    {
        byte[] buffer = new byte[4096];
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            Task<int> read = stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None);
            using var timeoutCts = new CancellationTokenSource();
            var delay = Task.Delay(timeout - sw.Elapsed, timeoutCts.Token);
            Task winner = await Task.WhenAny(read, delay);
            await timeoutCts.CancelAsync();
            if (winner != read)
            {
                return false;
            }
            if (await read == 0)
            {
                return true;
            }
        }
        return false;
    }
}
