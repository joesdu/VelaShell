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

    /// <summary>Windows 上应优先装载随包分发的 conpty.dll + OpenConsole.exe,而不是静默退回系统 conhost.exe。</summary>
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ConPty_UsesBundledOpenConsole_OnWindows()
    {
        await using var stream = ConPtyShellStream.Start("cmd.exe /c exit", workingDirectory: null, columns: 80, rows: 25);

        Assert.IsTrue(stream.UsesBundledConPty, "测试与发布输出目录均应带齐 conpty.dll 与匹配的 OpenConsole.exe。");
        Assert.IsTrue(await ReadToEofAsync(stream, TimeSpan.FromSeconds(15)));
    }

    /// <summary>
    /// 端到端验证 OSC 10 / 11 / 4 颜色查询与应答穿过 ConPTY(OpenConsole.exe)完整往返:
    /// 系统自带的 conhost.exe 会吞掉 OSC 10/11 查询并在输入侧丢弃 OSC 4 应答,导致 Copilot CLI 等 TUI
    /// 探测不到终端配色而退回基础样式。
    /// </summary>
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ConPty_OscColorQueries_RoundTripThroughOpenConsole()
    {
        const string fgReply = "\e]10;rgb:e0e0/e6e6/eded\e\\";
        const string bgReply = "\e]11;rgb:0808/0c0c/1212\e\\";
        const string paletteReply = "\e]4;0;rgb:1111/2222/3333\e\\";

        // 不依赖 node/bun 或 DllImport:只用系统自带 Windows PowerShell 写查询并经 Console.ReadKey 读回 stdin。
        const string childScript = """
            $e = [char]27
            [Console]::Out.Write("${e}]10;?${e}\${e}]11;?${e}\${e}]4;0;?${e}\")
            [Console]::Out.Flush()
            $sb = New-Object System.Text.StringBuilder
            $deadline = [DateTime]::UtcNow.AddSeconds(5)
            while ([DateTime]::UtcNow -lt $deadline) {
                if ([Console]::KeyAvailable) {
                    $k = [Console]::ReadKey($true)
                    if ($k.KeyChar -ne [char]0) { [void]$sb.Append($k.KeyChar) }
                    $s = $sb.ToString()
                    if ($s.Contains('e0e0/e6e6/eded') -and $s.Contains('0808/0c0c/1212') -and $s.Contains('1111/2222/3333')) { break }
                } else {
                    Start-Sleep -Milliseconds 20
                }
            }
            $escaped = $sb.ToString().Replace([string][char]27, '<ESC>')
            [Console]::Out.WriteLine("OSC_GOT=$escaped|END")
            """;
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(childScript));
        string powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");

        await using var stream = ConPtyShellStream.Start(
            $"\"{powershell}\" -NoLogo -NoProfile -NonInteractive -EncodedCommand {encoded}",
            workingDirectory: null,
            columns: 120,
            rows: 30);

        Assert.IsTrue(stream.UsesBundledConPty);

        bool replied10 = false, replied11 = false, replied4 = false;
        var collected = new StringBuilder();
        byte[] buffer = new byte[4096];
        var sw = Stopwatch.StartNew();
        TimeSpan timeout = TimeSpan.FromSeconds(20);

        while (sw.Elapsed < timeout)
        {
            Task<int> read = stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None);
            using var timeoutCts = new CancellationTokenSource();
            Task delay = Task.Delay(timeout - sw.Elapsed, timeoutCts.Token);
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
            string soFar = collected.ToString();
            if (!replied10 && soFar.Contains("\e]10;?", StringComparison.Ordinal))
            {
                replied10 = true;
                byte[] replyBytes = Encoding.ASCII.GetBytes(fgReply);
                await stream.WriteAsync(replyBytes, 0, replyBytes.Length, CancellationToken.None);
            }
            if (!replied11 && soFar.Contains("\e]11;?", StringComparison.Ordinal))
            {
                replied11 = true;
                byte[] replyBytes = Encoding.ASCII.GetBytes(bgReply);
                await stream.WriteAsync(replyBytes, 0, replyBytes.Length, CancellationToken.None);
            }
            if (!replied4 && soFar.Contains("\e]4;0;?", StringComparison.Ordinal))
            {
                replied4 = true;
                byte[] replyBytes = Encoding.ASCII.GetBytes(paletteReply);
                await stream.WriteAsync(replyBytes, 0, replyBytes.Length, CancellationToken.None);
            }
            if (soFar.Contains("|END", StringComparison.Ordinal))
            {
                break;
            }
        }

        string output = collected.ToString();
        Assert.IsTrue(replied10, "OpenConsole 应将 OSC 10 查询透传给宿主。");
        Assert.IsTrue(replied11, "OpenConsole 应将 OSC 11 查询透传给宿主。");
        Assert.IsTrue(replied4, "OpenConsole 应将 OSC 4 查询透传给宿主。");
        Assert.Contains("e0e0/e6e6/eded", output, "子进程应收到宿主返回的 OSC 10 前景色应答。");
        Assert.Contains("0808/0c0c/1212", output, "子进程应收到宿主返回的 OSC 11 背景色应答。");
        Assert.Contains("1111/2222/3333", output, "子进程应收到宿主返回的 OSC 4 调色板应答。");
    }

    [TestMethod]
    public void ResolveBundledConPtyCandidate_RequiresMatchingOpenConsole()
    {
        string root = Directory.CreateTempSubdirectory("vela-conpty-layout-").FullName;
        try
        {
            string dll = Path.Combine(root, "conpty.dll");
            Assert.IsNull(PseudoConsoleProcess.ResolveBundledConPtyCandidate(dll, "x64", "x64"), "缺 conpty.dll 时应返回 null。");

            File.WriteAllBytes(dll, []);
            Assert.IsNull(PseudoConsoleProcess.ResolveBundledConPtyCandidate(dll, "x64", "x64"), "只有 conpty.dll 没有 OpenConsole.exe 时必须拒绝。");

            string siblingHost = Path.Combine(root, "OpenConsole.exe");
            File.WriteAllBytes(siblingHost, []);
            Assert.AreEqual(dll, PseudoConsoleProcess.ResolveBundledConPtyCandidate(dll, "x64", "x64"), "进程与系统原生架构一致时认可同目录 OpenConsole.exe。");
            Assert.IsNull(PseudoConsoleProcess.ResolveBundledConPtyCandidate(dll, "x64", "arm64"), "ARM64 系统跑 x64 进程时不得误用同目录的 x64 OpenConsole.exe。");

            File.Delete(siblingHost);
            string arm64Dir = Path.Combine(root, "arm64");
            Directory.CreateDirectory(arm64Dir);
            File.WriteAllBytes(Path.Combine(arm64Dir, "OpenConsole.exe"), []);
            Assert.AreEqual(dll, PseudoConsoleProcess.ResolveBundledConPtyCandidate(dll, "x64", "arm64"), "存在 {osArch}\\OpenConsole.exe 时应命中。");
            Assert.IsNull(PseudoConsoleProcess.ResolveBundledConPtyCandidate(dll, "x64", "x64"), "只有 arm64 子目录时不应命中 x64 系统。");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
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

    /// <summary>真实 ConPTY 下校验本地进程探针:空闲 cmd 提示符无前台子进程,启动子命令后能检出前台子进程。</summary>
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ConPty_TryQueryLocalProcessContext_DetectsIdleVsRunningChild()
    {
        await using var stream = ConPtyShellStream.Start("cmd.exe", workingDirectory: null, columns: 80, rows: 25);
        _ = await ReadUntilAsync(stream, s => s.Contains('>'), TimeSpan.FromSeconds(15));

        Core.Ssh.LocalProcessContext? idle = stream.TryQueryLocalProcessContext();
        Assert.IsNotNull(idle);
        Assert.IsFalse(idle.Value.HasForegroundChild, "空闲 cmd.exe 提示符下不应误判有前台子进程");

        // 启动一个持久几秒的子进程(ping 本机),期间应检出 HasForegroundChild == true
        stream.WriteLine("ping -n 6 127.0.0.1");
        bool sawChild = false;
        for (int i = 0; i < 60; i++)
        {
            Core.Ssh.LocalProcessContext? running = stream.TryQueryLocalProcessContext();
            if (running is { HasForegroundChild: true })
            {
                sawChild = true;
                break;
            }
            await Task.Delay(50);
        }
        Assert.IsTrue(sawChild, "cmd.exe 运行子进程期间应检出 HasForegroundChild == true");
    }
}
