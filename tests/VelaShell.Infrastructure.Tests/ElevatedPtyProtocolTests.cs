using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using VelaShell.Infrastructure.Pty;
using static VelaShell.Infrastructure.Pty.ElevatedPtyProtocol;

namespace VelaShell.Infrastructure.Tests;

/// <summary>
/// 主程序与提权终端宿主之间的帧格式、参数解析与可信 shell 解析(#854)。
/// 这些代码同时编进宿主,宿主那一侧没有单独的测试工程 —— 在这里钉住就是在两边钉住。
/// </summary>
[TestClass]
public class ElevatedPtyProtocolTests
{
    [TestMethod]
    public async Task Frame_RoundTrips_EvenWhenTheStreamDeliversOneByteAtATime()
    {
        var buffer = new MemoryStream();
        buffer.Write(Encode(FrameType.Output, "héllo"u8));
        buffer.Write(Encode(FrameType.Accept, []));
        buffer.Position = 0;
        using var trickle = new OneByteStream(buffer);

        Frame? first = await ReadFrameAsync(trickle, CancellationToken.None);
        Frame? second = await ReadFrameAsync(trickle, CancellationToken.None);
        Frame? end = await ReadFrameAsync(trickle, CancellationToken.None);

        Assert.AreEqual(FrameType.Output, first?.Type);
        Assert.AreSequenceEqual("héllo"u8.ToArray(), first!.Value.Payload);
        Assert.AreEqual(FrameType.Accept, second?.Type);
        Assert.IsEmpty(second!.Value.Payload);
        Assert.IsNull(end, "帧边界上读到 EOF 表示对端正常关闭。");
    }

    [TestMethod]
    public async Task Frame_TruncatedHeaderOrPayload_IsAProtocolError()
    {
        byte[] frame = Encode(FrameType.Output, [1, 2, 3, 4]);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            async () => await ReadFrameAsync(new MemoryStream(frame[..3]), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            async () => await ReadFrameAsync(new MemoryStream(frame[..^1]), CancellationToken.None));
    }

    [TestMethod]
    public async Task Frame_OversizedOrNegativeLength_IsRejectedBeforeAllocating()
    {
        byte[] oversized = [(byte)FrameType.Output, 0xFF, 0xFF, 0xFF, 0x7F];
        byte[] negative = [(byte)FrameType.Output, 0xFF, 0xFF, 0xFF, 0xFF];

        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            async () => await ReadFrameAsync(new MemoryStream(oversized), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            async () => await ReadFrameAsync(new MemoryStream(negative), CancellationToken.None));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Encode(FrameType.Input, new byte[MaxPayload + 1]));
    }

    [TestMethod]
    public void Payloads_RoundTrip()
    {
        Assert.IsTrue(TryDecodeHello(EncodeHello("abc123"), out byte version, out byte[] nonce));
        Assert.AreEqual(ElevatedPtyProtocol.Version, version);
        Assert.AreSequenceEqual("abc123"u8.ToArray(), nonce);

        Assert.IsTrue(TryDecodeInt32(EncodeInt32(-1073741502), out int code));
        Assert.AreEqual(-1073741502, code);
        Assert.IsFalse(TryDecodeInt32([1, 2, 3], out _));

        Assert.IsTrue(TryDecodeResize(EncodeResize(120, 40), out int columns, out int rows));
        Assert.AreEqual((120, 40), (columns, rows));
        Assert.IsTrue(TryDecodeResize(EncodeResize(0, 9999), out columns, out rows));
        Assert.AreEqual((2, 500), (columns, rows), "尺寸钳制在 ConPTY 接受的 2–500。");
    }

    [TestMethod]
    public void ShellCommandLine_FollowsTheSameConventionsAsTheNormalLocalTerminal()
    {
        Assert.AreEqual(
            @"""C:\Program Files\PowerShell\7\pwsh.exe"" -NoLogo -WorkingDirectory ""C:\My Work""",
            BuildShellCommandLine("pwsh", @"C:\Program Files\PowerShell\7\pwsh.exe", @"C:\My Work"));
        Assert.AreEqual(
            @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe -NoLogo",
            BuildShellCommandLine("powershell", @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", @"C:\x"));
        Assert.AreEqual(@"C:\Windows\System32\cmd.exe", BuildShellCommandLine("cmd", @"C:\Windows\System32\cmd.exe", @"C:\x"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => BuildShellCommandLine("wsl", @"C:\Windows\System32\wsl.exe", @"C:\x"));
    }

    [TestMethod]
    public void QuoteArgument_EscapesQuotesAndTrailingBackslashes()
    {
        Assert.AreEqual("plain", QuoteArgument("plain"));
        Assert.AreEqual("\"\"", QuoteArgument(string.Empty));
        Assert.AreEqual(@"""C:\My Dir\\""", QuoteArgument(@"C:\My Dir\"));
        Assert.AreEqual(@"""a \""b\""""", QuoteArgument("a \"b\""));
    }

    [TestMethod]
    public void HostArguments_ParseTheFullSet()
    {
        Assert.IsTrue(ElevatedPtyHostArguments.TryParse(
            ["--shell", "pwsh", "--cwd", @"C:\My Work", "--cols", "132", "--rows", "43", "--pipe", "vse-abc123", "--parent", "4242", "--nonce", "ABCDEF"],
            out ElevatedPtyHostArguments? parsed));

        Assert.AreEqual(new ElevatedPtyHostArguments("vse-abc123", 4242, "pwsh", @"C:\My Work", 132, 43, "ABCDEF"), parsed);
    }

    [TestMethod]
    public void HostArguments_DefaultsSizeAndDirectory()
    {
        Assert.IsTrue(ElevatedPtyHostArguments.TryParse(
            ["--shell", "cmd", "--pipe", "vse-1", "--parent", "7", "--nonce", "n"], out ElevatedPtyHostArguments? parsed));

        Assert.AreEqual((80, 25), (parsed.Columns, parsed.Rows));
        Assert.IsNull(parsed.WorkingDirectory);
    }

    /// <summary>宿主以管理员身份运行:参数里任何一处可疑都不启动,而不是「尽量理解」。</summary>
    [TestMethod]
    [DataRow("--shell", "wsl", DisplayName = "shell 不在白名单")]
    [DataRow("--shell", "cmd.exe", DisplayName = "shell 写成可执行文件名")]
    [DataRow("--pipe", @"\\server\pipe\x", DisplayName = "管道名指向别的机器")]
    [DataRow("--parent", "-1", DisplayName = "父进程 Id 为负")]
    [DataRow("--cols", "abc", DisplayName = "列数不是数字")]
    [DataRow("--nonce", "", DisplayName = "随机数为空")]
    public void HostArguments_RejectSuspiciousValues(string name, string value)
    {
        var args = new Dictionary<string, string>
        {
            ["--shell"] = "cmd",
            ["--pipe"] = "vse-1",
            ["--parent"] = "7",
            ["--nonce"] = "n",
        };
        args[name] = value;

        Assert.IsFalse(ElevatedPtyHostArguments.TryParse([.. args.SelectMany(kv => new[] { kv.Key, kv.Value })], out _));
    }

    [TestMethod]
    public void HostArguments_RejectUnknownDuplicateMissingOrDanglingArguments()
    {
        string[] valid = ["--shell", "cmd", "--pipe", "vse-1", "--parent", "7", "--nonce", "n"];

        Assert.IsFalse(ElevatedPtyHostArguments.TryParse([.. valid, "--command", "calc.exe"], out _), "未知参数");
        Assert.IsFalse(ElevatedPtyHostArguments.TryParse([.. valid, "--shell", "pwsh"], out _), "重复参数");
        Assert.IsFalse(ElevatedPtyHostArguments.TryParse(valid[2..], out _), "缺 --shell");
        Assert.IsFalse(ElevatedPtyHostArguments.TryParse([.. valid, "--cwd"], out _), "参数缺值");
    }

    [TestMethod]
    public void HostArguments_WorkingDirectory_FallsBackToHomeWhenMissingOrRelative()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string existing = Path.GetTempPath();

        Assert.AreEqual(home, Make(null).ResolveWorkingDirectory());
        Assert.AreEqual(home, Make("relative\\dir").ResolveWorkingDirectory());
        Assert.AreEqual(home, Make(Path.Combine(existing, Guid.NewGuid().ToString("N"))).ResolveWorkingDirectory());
        Assert.AreEqual(Path.TrimEndingDirectorySeparator(existing), Make(existing).ResolveWorkingDirectory());

        static ElevatedPtyHostArguments Make(string? cwd) => new("vse-1", 7, "cmd", cwd, 80, 25, "n");
    }

    /// <summary>
    /// 可信位置只有 System32 与 Program Files:与 PATH、ComSpec 无关(用户级环境变量普通程序就改得了)。
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform(nameof(OSPlatform.Windows))]
    public void TrustedShellPath_ComesFromProtectedFolders_NotFromEnvironment()
    {
        string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string? comSpec = Environment.GetEnvironmentVariable("ComSpec");
        try
        {
            Environment.SetEnvironmentVariable("ComSpec", @"C:\Users\Public\evil.exe");

            Assert.AreEqual(Path.Combine(system32, "cmd.exe"), ResolveTrustedShellPath("cmd"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ComSpec", comSpec);
        }

        if (ResolveTrustedShellPath("pwsh") is { } pwsh)
        {
            string package = Path.GetDirectoryName(pwsh)!;
            Assert.IsTrue(
                pwsh.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase)
                || IsRelocatedWindowsAppsLayout(package, Path.GetFileName(package)),
                pwsh);
        }
        Assert.IsNull(ResolveTrustedShellPath("wsl"));
        Assert.IsNull(ResolveTrustedShellPath("gitbash"));
    }

    [TestMethod]
    public void StorePowerShellPath_UsesTheHighestMatchingPackageAndIgnoresAliases()
    {
        string root = Path.Combine(Path.GetTempPath(), "VelaShell-StoreShell-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string oldPackage = Path.Combine(root, "Microsoft.PowerShell_7.6.0.0_x64__8wekyb3d8bbwe");
            string newPackage = Path.Combine(root, "Microsoft.PowerShell_7.7.0.0_x64__8wekyb3d8bbwe");
            string neutralPackage = Path.Combine(root, "Microsoft.PowerShell_2026.1110.418.0_neutral_~_8wekyb3d8bbwe");
            string malformedPackage = Path.Combine(root, "Microsoft.PowerShell_not-a-version_x64__8wekyb3d8bbwe");
            Directory.CreateDirectory(oldPackage);
            Directory.CreateDirectory(newPackage);
            Directory.CreateDirectory(neutralPackage);
            Directory.CreateDirectory(malformedPackage);
            File.WriteAllText(Path.Combine(oldPackage, "pwsh.exe"), "old");
            File.WriteAllText(Path.Combine(newPackage, "pwsh.exe"), "new");
            File.WriteAllText(Path.Combine(neutralPackage, "pwsh.exe"), "neutral");
            File.WriteAllText(Path.Combine(root, "pwsh.exe"), "execution alias");

            string[] registered = [Path.GetFileName(oldPackage), Path.GetFileName(neutralPackage), Path.GetFileName(malformedPackage)];
            Assert.AreEqual(Path.Combine(oldPackage, "pwsh.exe"), Resolve(root, registered));
            string? resolved = Resolve(root, [.. registered, Path.GetFileName(newPackage)]);

            Assert.AreEqual(Path.Combine(newPackage, "pwsh.exe"), resolved);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void StorePowerShellPath_DoesNotUsePathOrUnrelatedPackageNames()
    {
        string root = Path.Combine(Path.GetTempPath(), "VelaShell-StoreShell-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string unrelated = Path.Combine(root, "Other.PowerShell_99.0.0.0_x64__8wekyb3d8bbwe");
            Directory.CreateDirectory(unrelated);
            File.WriteAllText(Path.Combine(unrelated, "pwsh.exe"), "not PowerShell package");

            Assert.IsNull(Resolve(root, [Path.GetFileName(unrelated)]));
            Assert.IsNull(Resolve(root, [@"..\" + Path.GetFileName(unrelated)]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// 换另一个管理员账号过 UAC 时,包没有注册给宿主所在的账号:宿主自己列举出来的包名同样可用。
    /// </summary>
    [TestMethod]
    public void StorePowerShellPath_AcceptsPackagesTheElevatedHostListedItself()
    {
        string root = Path.Combine(Path.GetTempPath(), "VelaShell-StoreShell-" + Guid.NewGuid().ToString("N"));
        string package = Path.Combine(root, "Microsoft.PowerShell_7.7.0.0_x64__8wekyb3d8bbwe");
        Directory.CreateDirectory(package);
        try
        {
            File.WriteAllText(Path.Combine(package, "pwsh.exe"), "staged");

            string? resolved = ResolveStorePowerShellPath(LocateStorePowerShellPackages(
                root, [], [Path.GetFileName(package)], _ => null, (_, _) => false));

            Assert.AreEqual(Path.Combine(package, "pwsh.exe"), resolved);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// 商店把 7.7.1 暂存进 WindowsApps、要等 PowerShell 全部退出才注册:宿主列举得到它,版本也更高,
    /// 但当前账号启动它会被拒绝(CreateProcess 报 5)。注册给当前账号的 7.7.0 必须优先。
    /// </summary>
    [TestMethod]
    public void StorePowerShellPath_PrefersTheRegisteredPackageOverANewerStagedUpdate()
    {
        string root = Path.Combine(Path.GetTempPath(), "VelaShell-StoreShell-" + Guid.NewGuid().ToString("N"));
        string registered = Path.Combine(root, "Microsoft.PowerShell_7.7.0.0_x64__8wekyb3d8bbwe");
        string staged = Path.Combine(root, "Microsoft.PowerShell_7.7.1.0_x64__8wekyb3d8bbwe");
        Directory.CreateDirectory(registered);
        Directory.CreateDirectory(staged);
        try
        {
            File.WriteAllText(Path.Combine(registered, "pwsh.exe"), "registered");
            File.WriteAllText(Path.Combine(staged, "pwsh.exe"), "staged update");

            string? resolved = ResolveStorePowerShellPath(LocateStorePowerShellPackages(
                root,
                [Path.GetFileName(registered)],
                [Path.GetFileName(registered), Path.GetFileName(staged)],
                _ => null,
                (_, _) => false));

            Assert.AreEqual(Path.Combine(registered, "pwsh.exe"), resolved);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// 装到其它盘的包只经系统接口查到安装目录,而且必须通过布局、来源与所有者核验才算数。
    /// </summary>
    [TestMethod]
    public void StorePowerShellPath_UsesARelocatedPackageOnlyWhenItIsTrusted()
    {
        string root = Path.Combine(Path.GetTempPath(), "VelaShell-StoreShell-" + Guid.NewGuid().ToString("N"));
        string name = "Microsoft.PowerShell_7.7.0.0_x64__8wekyb3d8bbwe";
        string relocated = Path.Combine(root, "other-volume", "WindowsApps", name);
        Directory.CreateDirectory(relocated);
        try
        {
            File.WriteAllText(Path.Combine(relocated, "pwsh.exe"), "relocated");
            List<(string Name, string Directory)> asked = [];

            string? trusted = ResolveStorePowerShellPath(LocateStorePowerShellPackages(
                Path.Combine(root, "WindowsApps"), [name], [], _ => relocated + Path.DirectorySeparatorChar,
                (fullName, directory) =>
                {
                    asked.Add((fullName, directory));
                    return true;
                }));
            string? untrusted = ResolveStorePowerShellPath(LocateStorePowerShellPackages(
                Path.Combine(root, "WindowsApps"), [name], [], _ => relocated, (_, _) => false));

            Assert.AreEqual(Path.Combine(relocated, "pwsh.exe"), trusted);
            Assert.IsNull(untrusted);
            Assert.HasCount(1, asked);
            Assert.AreEqual((name, relocated), asked[0]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void RelocatedWindowsAppsLayout_RequiresTheVolumeRootAndThePackageName()
    {
        const string name = "Microsoft.PowerShell_7.7.0.0_x64__8wekyb3d8bbwe";

        Assert.IsTrue(IsRelocatedWindowsAppsLayout(@"D:\WindowsApps\" + name, name));
        Assert.IsTrue(IsRelocatedWindowsAppsLayout(@"D:\WindowsApps\" + name + @"\", name));
        Assert.IsFalse(IsRelocatedWindowsAppsLayout(@"D:\Users\x\WindowsApps\" + name, name));
        Assert.IsFalse(IsRelocatedWindowsAppsLayout(@"D:\WindowsApps\Other_1.0.0.0_x64__8wekyb3d8bbwe", name));
        Assert.IsFalse(IsRelocatedWindowsAppsLayout(@"\\server\share\WindowsApps\" + name, name));
        Assert.IsFalse(IsRelocatedWindowsAppsLayout(@"WindowsApps\" + name, name));
    }

    private static string? Resolve(string root, IEnumerable<string> registered) =>
        ResolveStorePowerShellPath(LocateStorePowerShellPackages(root, registered, [], _ => null, (_, _) => false));
    /// <summary>每次只吐一个字节的流:钉住「一帧可能分好几次读到」的处理。</summary>
    private sealed class OneByteStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(count, 1));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
