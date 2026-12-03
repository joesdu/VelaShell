using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using VelaShell.Infrastructure.Pty;

namespace VelaShell.Infrastructure.Tests;

/// <summary>
/// ConPTY 传输层的端到端冒烟。
/// </summary>
/// <remarks>
/// 测试宿主的 stdio 是重定向过的管道。早先这里记的「无头宿主下 conhost 不驱动客户端」(交互式 cmd 无输出、
/// 不响应输入、不退出,连 `cmd /c echo x` 的 x 都收不到)其实不是环境问题,而是 #847:子进程接过了测试宿主的
/// 标准句柄,读写根本没经过伪控制台。设了 <c>STARTF_USESTDHANDLES</c> 之后输出与输入通路都能在这里断言。
/// </remarks>
[TestClass]
[TestCategory("ConPty")]
[SupportedOSPlatform(nameof(OSPlatform.Windows))]
[OSCondition(OperatingSystems.Windows)]
public class ConPtyShellStreamTests
{
    [TestMethod]
    public void ConPty_StartFailureDoesNotExposeCommandArguments()
    {
        const string marker = "vela-private-argument";
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.exe");
        InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(() =>
            ConPtyShellStream.Start($"\"{missing}\" {marker}", null, 80, 25));

        Assert.Contains("CreateProcess failed", error.Message);
        Assert.DoesNotContain(marker, error.ToString());
    }

    /// <summary>挂载正常:conhost 的 VT 握手序列经输出管道到达我们这侧。</summary>
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ConPty_SpawnsShell_DeliversConhostHandshake()
    {
        await using var stream = ConPtyShellStream.Start("cmd.exe", workingDirectory: null, columns: 80, rows: 25);

        string output = await ReadUntilAsync(stream, s => s.Contains('\x1b'), TimeSpan.FromSeconds(15));

        Assert.Contains("\x1b[", output, "应收到 conhost 的 VT 握手序列(伪控制台与管道已挂上)。");
    }

    /// <summary>
    /// 生命周期契约:子进程退出后读端归一化为 EOF(返回 0),桥的读循环据此走远端关闭路径
    /// (标签变为已断开,可重开)。
    /// </summary>
    /// <remarks>
    /// 用自行退出的 `cmd /c exit`,而不是「向交互式 cmd 写 exit 让它退出」—— 后者要 conhost
    /// 真正驱动交互式客户端,而无头宿主下它不驱动(见类注释),那样测的其实是环境而不是本类。
    /// EOF 这条链(进程退出 → 关伪控制台 → conhost 那侧写端关闭 → 读端断管)与输入通路无关,
    /// 自退出足以完整覆盖。
    /// </remarks>
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ConPty_WhenChildExitsOnItsOwn_ReadSideSignalsEof()
    {
        await using var stream = ConPtyShellStream.Start("cmd.exe /c exit", workingDirectory: null, columns: 80, rows: 25);

        bool sawEof = await ReadToEofAsync(stream, TimeSpan.FromSeconds(20));

        Assert.IsTrue(sawEof, "子进程退出后,读端应给出 EOF。");
        Assert.IsFalse(stream.CanRead, "子进程退出应关闭伪控制台,流不再可读。");
    }

    /// <summary>
    /// 子进程的标准句柄必须是伪控制台,而不是继承宿主进程的(#847)。测试宿主的 stdio 是重定向过的管道,
    /// 正好复现「宿主带着重定向的标准句柄启动」:没设 <c>STARTF_USESTDHANDLES</c> 时 cmd 的输出写进宿主的 stdout,
    /// 伪控制台一个字也收不到;宿主 stdin 若是 NUL / 已关闭的管道,交互式 shell 一启动就读到 EOF 退出。
    /// </summary>
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ConPty_ChildOutput_GoesThroughPseudoConsole_NotHostStdio()
    {
        await using var stream = ConPtyShellStream.Start("cmd.exe /c echo vela-847-marker", workingDirectory: null, columns: 80, rows: 25);

        string output = await ReadUntilAsync(stream, s => s.Contains("vela-847-marker"), TimeSpan.FromSeconds(15));

        Assert.Contains("vela-847-marker", output, "子进程输出应经伪控制台到达我们这侧,而不是落进宿主进程的标准句柄。");
    }

    /// <summary>交互式 shell 的输入也走伪控制台:写进去的命令能执行、能回显,写 exit 能让它退出(#847)。</summary>
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ConPty_InteractiveShell_ReceivesInput_AndExitsOnExit()
    {
        await using var stream = ConPtyShellStream.Start("cmd.exe /q /k", workingDirectory: null, columns: 80, rows: 25);

        stream.WriteLine("echo vela-847-%COMSPEC:~-7%");
        string output = await ReadUntilAsync(stream, s => s.Contains("vela-847-cmd.exe", StringComparison.OrdinalIgnoreCase), TimeSpan.FromSeconds(15));
        Assert.Contains("vela-847-cmd.exe", output, StringComparison.OrdinalIgnoreCase, "写进伪控制台的命令应被交互式 cmd 执行。");

        stream.WriteLine("exit");
        Assert.IsTrue(await ReadToEofAsync(stream, TimeSpan.FromSeconds(15)), "交互式 cmd 收到 exit 后应退出,读端给出 EOF。");
    }

    [TestMethod]
    public async Task ConPty_Dispose_KillsProcess_AndIsIdempotent()
    {
        var stream = ConPtyShellStream.Start("cmd.exe", workingDirectory: null, columns: 80, rows: 25);
        Assert.IsTrue(stream.CanRead);

        await stream.DisposeAsync();
        await stream.DisposeAsync(); // 幂等

        Assert.IsFalse(stream.CanRead);
        Assert.IsFalse(stream.CanWrite);
    }

    /// <summary>读到满足条件或超时为止;超时即让调用方的断言给出有意义的失败信息。</summary>
    private static async Task<string> ReadUntilAsync(ConPtyShellStream stream, Func<string, bool> satisfied, TimeSpan timeout)
    {
        var collected = new StringBuilder();
        byte[] buffer = new byte[4096];
        var sw = Stopwatch.StartNew();

        while (sw.Elapsed < timeout)
        {
            Task<int> read = stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None);
            // 超时定时器随本轮结束一起取消,否则每读一次都留下一个跑满 timeout 的计时器。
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
                break; // EOF
            }
            collected.Append(Encoding.UTF8.GetString(buffer, 0, n));
            if (satisfied(collected.ToString()))
            {
                break;
            }
        }
        return collected.ToString();
    }

    /// <summary>一路读到 EOF;超时返回 false。</summary>
    private static async Task<bool> ReadToEofAsync(ConPtyShellStream stream, TimeSpan timeout)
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
