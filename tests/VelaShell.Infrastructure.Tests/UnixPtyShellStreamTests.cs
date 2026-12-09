using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using VelaShell.Core.Ssh;
using VelaShell.Infrastructure.Pty;

namespace VelaShell.Infrastructure.Tests;

/// <summary>
/// Linux / macOS 本地终端的 PTY 层:真的建伪终端、真的拉起 <c>/bin/sh</c>。
/// 钉住的是 Windows 上 ConPTY 白给、Unix 上要自己做对的几件事:控制终端、窗口尺寸、起始目录、
/// 被 .NET 忽略的 SIGPIPE 不能传给 shell、继承来的环境变量清理、退出后读端 EOF、关标签时进程组一起结束。
/// </summary>
[TestClass]
[TestCategory("LocalShell")]
[OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
public sealed class UnixPtyShellStreamTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static UnixPtyShellStream StartSh(string script, string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null, int columns = 80, int rows = 24, params string[] extra) =>
        UnixPtyShellStream.Start("/bin/sh", ["-c", script, .. extra], workingDirectory ?? Path.GetTempPath(), columns, rows, environment);

    /// <summary>读到 <paramref name="marker" /> 出现、读端 EOF 或者超时为止,返回读到的全部文本。</summary>
    private static async Task<string> ReadUntilAsync(UnixPtyShellStream stream, string? marker)
    {
        var text = new StringBuilder();
        byte[] buffer = new byte[8192];
        using var timeout = new CancellationTokenSource(Timeout);
        while (marker is null || !text.ToString().Contains(marker, StringComparison.Ordinal))
        {
            int count = await stream.ReadAsync(buffer, 0, buffer.Length, timeout.Token);
            if (count == 0)
            {
                break;
            }
            text.Append(Encoding.UTF8.GetString(buffer, 0, count));
        }
        return text.ToString();
    }

    /// <summary>
    /// shell 是会话首进程、从端是它的控制终端:没有控制终端时 <c>/dev/tty</c> 打不开,交互 shell 报「no job control」,
    /// Ctrl+C 也到不了前台作业。
    /// </summary>
    [TestMethod]
    public async Task TheShellGetsAControllingTerminalTheSizeAndTheWorkingDirectory()
    {
        string directory = Directory.CreateTempSubdirectory("vela pty ").FullName;
        try
        {
            await using UnixPtyShellStream stream = StartSh(
                "pwd; stty size; tty; : </dev/tty && echo CTTY-OK; echo \"TERM=$TERM\"; echo DONE",
                directory,
                new Dictionary<string, string> { ["TERM"] = "xterm-256color" },
                columns: 100,
                rows: 30);

            string output = await ReadUntilAsync(stream, "DONE");

            StringAssert.Contains(output, directory);
            StringAssert.Contains(output, "30 100");
            StringAssert.Contains(output, "/dev/");
            StringAssert.Contains(output, "CTTY-OK");
            StringAssert.Contains(output, "TERM=xterm-256color");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task ResizeReachesTheTerminal()
    {
        await using UnixPtyShellStream stream = StartSh("echo READY; read line; stty size; echo DONE");
        await ReadUntilAsync(stream, "READY");

        stream.Resize(new PtySize(120, 40, 1200, 800));
        stream.WriteLine("go");

        StringAssert.Contains(await ReadUntilAsync(stream, "DONE"), "40 120");
    }

    /// <summary>跳板把参数原样交给 shell:空格、引号、美元符都不能被再解释一遍。</summary>
    [TestMethod]
    public async Task ArgumentsReachTheShellUnchanged()
    {
        await using UnixPtyShellStream stream = StartSh("printf '[%s]' \"$@\"; echo; echo DONE", extra: ["zero", "a b", "it's", "$HOME", "*"]);

        StringAssert.Contains(await ReadUntilAsync(stream, "DONE"), "[a b][it's][$HOME][*]");
    }

    /// <summary>
    /// .NET 运行时忽略 SIGPIPE,被忽略的信号会穿过 exec 传下去:不恢复默认的话 `yes | head` 里的 yes
    /// 就报「Broken pipe」而不是被信号悄悄结束。
    /// </summary>
    [TestMethod]
    public async Task SignalsIgnoredByDotNetAreNotPassedToTheShell()
    {
        string script = OperatingSystem.IsLinux()
            ? "yes | head -n 1 >/dev/null; grep SigIgn /proc/self/status; echo DONE"
            : "yes | head -n 1 >/dev/null; echo DONE";
        await using UnixPtyShellStream stream = StartSh(script);

        string output = await ReadUntilAsync(stream, "DONE");

        Assert.IsFalse(output.Contains("Broken pipe", StringComparison.Ordinal), output);
        if (OperatingSystem.IsLinux())
        {
            // 只看 1–31 号标准信号。32、33 号是 glibc 保留给线程取消与 setxid 的实时信号:程序改不了(sigaddset 直接拒绝),
            // 新进程的 glibc 用到时会自己装处理函数,继承下来的「忽略」没有影响。
            string line = output.Split(["\r\n", "\n"], StringSplitOptions.None).Single(l => l.StartsWith("SigIgn:", StringComparison.Ordinal));
            ulong ignored = ulong.Parse(line["SigIgn:".Length..].Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
            Assert.AreEqual(0UL, ignored & 0x7FFF_FFFFUL, line);
        }
    }

    /// <summary>AppImage 运行时、启动 VelaShell 的那个终端留下的变量不进用户的 shell;调用方给的变量照常生效。</summary>
    [TestMethod]
    public async Task InheritedVariablesAreDroppedAndOverridesApplied()
    {
        string?[] saved = [Environment.GetEnvironmentVariable("APPIMAGE"), Environment.GetEnvironmentVariable("COLUMNS")];
        Environment.SetEnvironmentVariable("APPIMAGE", "/tmp/VelaShell.AppImage");
        Environment.SetEnvironmentVariable("COLUMNS", "10");
        try
        {
            await using UnixPtyShellStream stream = StartSh(
                "echo \"A=${APPIMAGE-unset} C=${COLUMNS-unset} O=${OLDPWD-unset} F=$FOO\"; echo DONE",
                environment: new Dictionary<string, string> { ["FOO"] = "bar baz" });

            StringAssert.Contains(await ReadUntilAsync(stream, "DONE"), "A=unset C=unset O=unset F=bar baz");
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPIMAGE", saved[0]);
            Environment.SetEnvironmentVariable("COLUMNS", saved[1]);
        }
    }

    /// <summary>大量输出经过有界队列:一个字节都不能丢,顺序不能乱。</summary>
    [TestMethod]
    public async Task LargeOutputArrivesCompletelyAndInOrder()
    {
        await using UnixPtyShellStream stream = StartSh("seq 1 20000; echo DONE");

        string output = await ReadUntilAsync(stream, "DONE");

        // 行尾可能是 "\r\r\n":XNU 开着 ONLCR 时,输出队列恰好在 CR 之后写满,重试那个 LF 会再补一个 CR
        // (CI 的 macOS 作业里约每 3.5 KB 一次)。终端里显示与 "\r\n" 完全一样,不是丢数据。
        string[] lines = [.. System.Text.RegularExpressions.Regex.Split(output, "\r*\n").Where(line => line.Length > 0)];
        string[] numbers = [.. lines.Where(line => line.All(char.IsAsciiDigit))];
        string[] expected = [.. Enumerable.Range(1, 20000).Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture))];
        if (!numbers.SequenceEqual(expected))
        {
            // 失败时把现场带出来:缺了哪些、多了哪些、有哪些不是纯数字的行(控制字符转义),以及第一处错位前后的原文。
            var seen = numbers.ToHashSet();
            string missing = string.Join(",", expected.Where(n => !seen.Contains(n)).Take(40));
            string odd = string.Join(" | ", lines.Where(line => !line.All(char.IsAsciiDigit) && line != "DONE").Take(20).Select(Escape));
            int firstMismatch = Enumerable.Range(0, Math.Min(numbers.Length, expected.Length)).FirstOrDefault(i => numbers[i] != expected[i], -1);
            string around = firstMismatch < 0 ? string.Empty : Escape(Excerpt(output, expected[firstMismatch]));
            Assert.Fail($"got {numbers.Length} numbers; missing: [{missing}]; non-numeric lines: [{odd}]; first mismatch at #{firstMismatch + 1}: {around}");
        }

        static string Escape(string text) =>
            string.Concat(text.Select(c => c < ' ' || c == '\x7f' ? $"\\x{(int)c:x2}" : c.ToString()));

        static string Excerpt(string text, string number)
        {
            int index = text.IndexOf("\n" + (int.Parse(number, System.Globalization.CultureInfo.InvariantCulture) - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + "\r", StringComparison.Ordinal);
            return index < 0 ? "(previous line not found)" : text.Substring(index, Math.Min(160, text.Length - index));
        }
    }

    /// <summary>
    /// shell 已经退出、消费方还没读完(界面忙着画、或者读得慢):剩下的输出照样送到,读完才 EOF。
    /// 之前 shell 退出 300 ms 后直接关会话,读线程立刻停下,还在队列外面、内核缓冲里的那一截就丢了。
    /// </summary>
    [TestMethod]
    public async Task OutputStillQueuedWhenTheShellExitsIsDelivered()
    {
        await using UnixPtyShellStream stream = StartSh("seq 1 30000; exit 0");

        var text = new StringBuilder();
        byte[] buffer = new byte[4096];
        using var timeout = new CancellationTokenSource(Timeout);
        while (true)
        {
            int count = await stream.ReadAsync(buffer, 0, buffer.Length, timeout.Token);
            if (count == 0)
            {
                break;
            }
            text.Append(Encoding.ASCII.GetString(buffer, 0, count));
            await Task.Delay(50); // 一次一块(Linux 上约 4 KB):shell 退出时队列里压着的 16 块要读近一秒,远超过去那 300 ms
        }

        string output = text.ToString();
        StringAssert.EndsWith(output.TrimEnd(), "30000", $"got {output.Length} chars, ends with: {output[Math.Max(0, output.Length - 80)..]}");
    }

    /// <summary>shell 自己退出:读端在剩下的输出读完之后 EOF,标签据此显示「已断开」。</summary>
    [TestMethod]
    public async Task ExitingTheShellEndsTheStream()
    {
        await using UnixPtyShellStream stream = StartSh("echo bye; exit 3");

        string output = await ReadUntilAsync(stream, marker: null);

        StringAssert.Contains(output, "bye");
        Assert.IsFalse(stream.CanRead);
    }

    /// <summary>
    /// shell 退出了、它带走的后台进程还拿着从端(这里让它忽略 SIGHUP,shell 退出时内核发的那个信号就杀不掉它):
    /// 从端没有全部关闭,读端不会自己 EOF,靠「进程退出后稍等关闭会话」收场,标签不至于一直挂在「已连接」。
    /// </summary>
    [TestMethod]
    public async Task TheStreamEndsWhenTheShellExitsEvenIfABackgroundJobKeepsTheTerminal()
    {
        await using UnixPtyShellStream stream = StartSh("(trap '' HUP; exec sleep 5) & echo bye; exit 0");

        string output = await ReadUntilAsync(stream, marker: null);

        StringAssert.Contains(output, "bye");
        Assert.IsFalse(stream.CanRead);
    }

    /// <summary>关标签:shell 与它的前台作业一起结束(Windows 上是 Job Object,这里是给进程组发 SIGHUP)。</summary>
    [TestMethod]
    public async Task DisposingEndsTheShellAndItsJobs()
    {
        UnixPtyShellStream stream = StartSh("sleep 600 & echo \"JOB=$!\"; echo READY; wait");
        string output = await ReadUntilAsync(stream, "READY");
        int shell = stream.ProcessId;
        int job = int.Parse(output[(output.IndexOf("JOB=", StringComparison.Ordinal) + 4)..].Split('\r', '\n')[0], System.Globalization.CultureInfo.InvariantCulture);

        await stream.DisposeAsync();

        Assert.IsTrue(await WaitUntilGoneAsync(shell), "shell 还活着");
        Assert.IsTrue(await WaitUntilGoneAsync(job), "后台作业还活着");
    }

    private static async Task<bool> WaitUntilGoneAsync(int pid)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < Timeout)
        {
            if (!IsAlive(pid))
            {
                return true;
            }
            await Task.Delay(100);
        }
        return false;
    }

    /// <summary>进程还在跑(僵尸不算:它已经死了,只是还没被谁回收 —— 容器里的 1 号进程未必回收孤儿)。</summary>
    private static bool IsAlive(int pid)
    {
        if (OperatingSystem.IsLinux())
        {
            string stat = $"/proc/{pid}/stat";
            try
            {
                string text = File.ReadAllText(stat);
                return text[(text.LastIndexOf(')') + 2)] != 'Z';
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
