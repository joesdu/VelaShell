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

        string[] numbers = [.. output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries).Where(line => line.All(char.IsAsciiDigit))];
        Assert.HasCount(20000, numbers);
        Assert.AreEqual("1", numbers[0]);
        Assert.AreEqual("20000", numbers[^1]);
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
