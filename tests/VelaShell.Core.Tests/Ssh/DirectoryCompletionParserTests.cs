using System.Diagnostics;
using System.Text;
using VelaShell.Core.Sftp;
using VelaShell.Core.Ssh;

namespace VelaShell.Core.Tests.Ssh;

[TestClass]
[TestCategory("Ssh")]
public sealed class DirectoryCompletionParserTests
{
    [TestMethod]
    public void TryParse_PosixRelativeAndAbsolutePaths_ResolvesParentAndPrefix()
    {
        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd ", "/home/dev", DirectoryCompletionShell.Posix, false, out DirectoryCompletionQuery root));
        Assert.AreEqual("cd ", root.CommandPrefix);
        Assert.AreEqual("/home/dev", root.TargetDirectory);
        Assert.AreEqual("", root.Prefix);
        Assert.IsFalse(root.IsAbsolutePath);
        Assert.IsTrue(root.IsFirstSegment);

        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd /var/l", "/home/dev", DirectoryCompletionShell.Posix, false, out DirectoryCompletionQuery abs));
        Assert.AreEqual("/var", abs.TargetDirectory);
        Assert.AreEqual("l", abs.Prefix);
        Assert.AreEqual("/var/", abs.DisplayParentPrefix);
        Assert.IsTrue(abs.IsAbsolutePath);
        Assert.IsFalse(abs.IsFirstSegment);

        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd ../sh", "/home/dev/proj", DirectoryCompletionShell.Posix, false, out DirectoryCompletionQuery relUp));
        Assert.AreEqual("/home/dev", relUp.TargetDirectory);
        Assert.AreEqual("sh", relUp.Prefix);
        Assert.AreEqual("../", relUp.DisplayParentPrefix);
    }

    [TestMethod]
    public void TryParse_SkipsKnownCdOptions_AndRejectsDashAndSecondArgument()
    {
        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd -P app", "/srv", DirectoryCompletionShell.Posix, false, out DirectoryCompletionQuery posixOpt));
        Assert.AreEqual("cd -P ", posixOpt.CommandPrefix);
        Assert.AreEqual("app", posixOpt.Prefix);

        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd /d C:\\Pro", @"C:\Users", DirectoryCompletionShell.Cmd, true, out DirectoryCompletionQuery cmdOpt));
        Assert.AreEqual("cd /d ", cmdOpt.CommandPrefix);
        Assert.AreEqual(@"C:\", cmdOpt.TargetDirectory);
        Assert.AreEqual("Pro", cmdOpt.Prefix);

        Assert.IsFalse(DirectoryCompletionParser.TryParse("cd -", "/srv", DirectoryCompletionShell.Posix, false, out _));
        Assert.IsFalse(DirectoryCompletionParser.TryParse("cd -1", "/srv", DirectoryCompletionShell.Posix, false, out _));
        Assert.IsFalse(DirectoryCompletionParser.TryParse("cd foo bar", "/srv", DirectoryCompletionShell.Posix, false, out _));
        Assert.IsFalse(DirectoryCompletionParser.TryParse("cd foo && ls", "/srv", DirectoryCompletionShell.Posix, false, out _));
        Assert.IsFalse(DirectoryCompletionParser.TryParse("cd foo; ls", "/srv", DirectoryCompletionShell.Posix, false, out _));
    }

    [TestMethod]
    public void TryParse_TildeHome_OnlyExpandedWhenUnquotedAndNotCmd()
    {
        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd ~/pr", "/tmp", DirectoryCompletionShell.Posix, false, out DirectoryCompletionQuery unquoted));
        Assert.IsTrue(unquoted.UsesTildeHome);
        Assert.AreEqual("~", unquoted.TargetDirectory);
        Assert.AreEqual("pr", unquoted.Prefix);

        // 引号内的 ~/ 在 shell 里不展开为家目录
        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd \"~/pr", "/tmp", DirectoryCompletionShell.Posix, false, out DirectoryCompletionQuery quoted));
        Assert.IsFalse(quoted.UsesTildeHome);
        Assert.AreEqual("/tmp/~", quoted.TargetDirectory);

        // cmd 不认 ~ 家目录
        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd ~\\pr", @"C:\Work", DirectoryCompletionShell.Cmd, true, out DirectoryCompletionQuery cmdTilde));
        Assert.IsFalse(cmdTilde.UsesTildeHome);
        Assert.AreEqual(@"C:\Work\~", cmdTilde.TargetDirectory);
    }

    [TestMethod]
    public void TryParse_QuotedMultiLevelDrillDown_ContinuesAfterClosedQuoteAndSlash()
    {
        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd \"my dir\"/su", "/work", DirectoryCompletionShell.Posix, false, out DirectoryCompletionQuery afterClosed));
        Assert.AreEqual("/work/my dir", afterClosed.TargetDirectory);
        Assert.AreEqual("su", afterClosed.Prefix);
        Assert.AreEqual("\"my dir\"/", afterClosed.DisplayParentPrefix);
        Assert.AreEqual(DirectoryQuoteStyle.None, afterClosed.QuoteStyle);

        string? candidate = DirectoryCompletionParser.BuildCandidateText(afterClosed, "sub", DirectoryCompletionShell.Posix);
        Assert.AreEqual("cd \"my dir\"/sub/", candidate);
    }

    [TestMethod]
    public void TryParse_RejectsWindowsUncAndDevicePaths()
    {
        Assert.IsFalse(DirectoryCompletionParser.TryParse(@"cd \\attacker\share\", @"C:\Work", DirectoryCompletionShell.PowerShell, true, out _));
        Assert.IsFalse(DirectoryCompletionParser.TryParse(@"cd //attacker/share/", @"C:\Work", DirectoryCompletionShell.PowerShell, true, out _));
        Assert.IsFalse(DirectoryCompletionParser.TryParse(@"cd \\?\C:\", @"C:\Work", DirectoryCompletionShell.PowerShell, true, out _));
    }

    [TestMethod]
    [DataRow(DirectoryCompletionShell.Unknown, "my dir", "未知 shell 拒绝空格")]
    [DataRow(DirectoryCompletionShell.Unknown, "-dash", "未知 shell 拒绝前导连字符")]
    [DataRow(DirectoryCompletionShell.Unknown, "$(id)", "未知 shell 拒绝命令替换")]
    [DataRow(DirectoryCompletionShell.Posix, "a;rm -rf", "POSIX 无引号拒绝分号")]
    [DataRow(DirectoryCompletionShell.Posix, "$(whoami)", "POSIX 无引号拒绝命令替换")]
    [DataRow(DirectoryCompletionShell.Posix, "a`id`b", "POSIX 无引号拒绝反引号")]
    [DataRow(DirectoryCompletionShell.PowerShell, "a\u2019;Write-Output X;\u2019", "PowerShell 拒绝弯引号注入")]
    [DataRow(DirectoryCompletionShell.PowerShell, "dir[0]", "PowerShell 拒绝 [] 通配符")]
    [DataRow(DirectoryCompletionShell.PowerShell, "a,b", "PowerShell 拒绝逗号参数数组")]
    [DataRow(DirectoryCompletionShell.PowerShell, "@splat", "PowerShell 拒绝 @")]
    [DataRow(DirectoryCompletionShell.Cmd, "%USERPROFILE%", "cmd 拒绝 % 环境变量展开")]
    [DataRow(DirectoryCompletionShell.Cmd, "!DELAYED!", "cmd 拒绝 ! 延迟展开")]
    [DataRow(DirectoryCompletionShell.WindowsRemote, "a;b", "WindowsRemote 拒绝分号")]
    [DataRow(DirectoryCompletionShell.WindowsRemote, "my dir", "WindowsRemote 无引号拒绝空格")]
    [DataRow(DirectoryCompletionShell.Posix, "evil\u202Etxt", "通用拒绝 Unicode 双向格式字符")]
    [DataRow(DirectoryCompletionShell.Posix, "line\u2028break", "通用拒绝行分隔符")]
    [DataRow(DirectoryCompletionShell.Posix, "ctrl\x07bell", "通用拒绝控制字符")]
    public void BuildCandidateText_UnsafeNames_AreRejected(DirectoryCompletionShell shell, string name, string because)
    {
        bool win = shell is DirectoryCompletionShell.PowerShell or DirectoryCompletionShell.Cmd or DirectoryCompletionShell.WindowsRemote;
        string cwd = win ? @"C:\Work" : "/work";
        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd ", cwd, shell, win, out DirectoryCompletionQuery query));

        string? encoded = DirectoryCompletionParser.BuildCandidateText(query, name, shell);
        Assert.IsNull(encoded, because);
    }

    [TestMethod]
    public void BuildCandidateText_QuotesSpecificUnsafeChars_AreRejected()
    {
        // Fish 单引号里 \ 是转义符
        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd 'a", "/work", DirectoryCompletionShell.Fish, false, out DirectoryCompletionQuery fishSingle));
        Assert.IsNull(DirectoryCompletionParser.BuildCandidateText(fishSingle, @"a\b", DirectoryCompletionShell.Fish));

        // POSIX 双引号里 ! 触发历史展开,$ 与反引号会展开
        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd \"a", "/work", DirectoryCompletionShell.Posix, false, out DirectoryCompletionQuery posixDouble));
        Assert.IsNull(DirectoryCompletionParser.BuildCandidateText(posixDouble, "a!b", DirectoryCompletionShell.Posix));
        Assert.IsNull(DirectoryCompletionParser.BuildCandidateText(posixDouble, "a$b", DirectoryCompletionShell.Posix));
        Assert.AreEqual("cd \"app dir/", DirectoryCompletionParser.BuildCandidateText(posixDouble, "app dir", DirectoryCompletionShell.Posix));
    }

    [TestMethod]
    public void BuildCandidateText_SafeNames_AreEncodedForImmediateEnterAndDrillDown()
    {
        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd ", "/work", DirectoryCompletionShell.Posix, false, out DirectoryCompletionQuery posix));
        Assert.AreEqual("cd logs/", DirectoryCompletionParser.BuildCandidateText(posix, "logs", DirectoryCompletionShell.Posix));
        Assert.AreEqual(@"cd my\ app/", DirectoryCompletionParser.BuildCandidateText(posix, "my app", DirectoryCompletionShell.Posix));
        Assert.AreEqual("cd ./-build/", DirectoryCompletionParser.BuildCandidateText(posix, "-build", DirectoryCompletionShell.Posix));

        Assert.IsTrue(DirectoryCompletionParser.TryParse("cd ", @"C:\Work", DirectoryCompletionShell.PowerShell, true, out DirectoryCompletionQuery pwsh));
        Assert.AreEqual(@"cd Projects\", DirectoryCompletionParser.BuildCandidateText(pwsh, "Projects", DirectoryCompletionShell.PowerShell));
        Assert.AreEqual("cd \"Program Files\"", DirectoryCompletionParser.BuildCandidateText(pwsh, "Program Files", DirectoryCompletionShell.PowerShell));
    }

    [TestMethod]
    public void CommandClassifiers_IdentifyMutatingAndSessionSwitchingCommands()
    {
        Assert.IsTrue(DirectoryCompletionParser.IsMutatingDirectoryCommand("mkdir newdir"));
        Assert.IsTrue(DirectoryCompletionParser.IsMutatingDirectoryCommand("sudo -u root mv a b"));
        Assert.IsTrue(DirectoryCompletionParser.IsMutatingDirectoryCommand("git clone https://example.com/repo"));
        Assert.IsFalse(DirectoryCompletionParser.IsMutatingDirectoryCommand("ls -la"));

        Assert.IsTrue(DirectoryCompletionParser.IsSessionSwitchingCommand("ssh prod-01"));
        Assert.IsTrue(DirectoryCompletionParser.IsSessionSwitchingCommand("sudo -i"));
        Assert.IsTrue(DirectoryCompletionParser.IsSessionSwitchingCommand("docker exec -it app bash"));
        Assert.IsTrue(DirectoryCompletionParser.IsSessionSwitchingCommand("python3"));
        Assert.IsFalse(DirectoryCompletionParser.IsSessionSwitchingCommand("cd /var/log"));
    }

    [TestMethod]
    public void RemoteShellProbe_ExtractsHostNameFromPosixAndFishOutput()
    {
        RemoteShellProbeResult bash = RemoteShellProbe.ClassifyPosixProbeDetails(
            new("vela-posix-42ok:5.2.21(1)-release::web-01.internal\n", "", 0));
        Assert.AreEqual(RemoteShellKind.Bash, bash.Kind);
        Assert.AreEqual("web-01.internal", bash.HostName);

        RemoteShellProbeResult zsh = RemoteShellProbe.ClassifyPosixProbeDetails(
            new("vela-posix-42ok::5.9:mac-mini\n", "", 0));
        Assert.AreEqual(RemoteShellKind.Zsh, zsh.Kind);
        Assert.AreEqual("mac-mini", zsh.HostName);

        Assert.IsTrue(RemoteShellProbe.TryParseFishProbe(new("vela-fish-3.7.1:fish-box\n", "", 0), out string? fishHost));
        Assert.AreEqual("fish-box", fishHost);

        // PowerShell 展开两个空变量得到 "vela-fish-:" 必须判否
        Assert.IsFalse(RemoteShellProbe.TryParseFishProbe(new("vela-fish-:\n", "", 0), out _));
        // cmd 原样回显必须判否
        Assert.IsFalse(RemoteShellProbe.TryParseFishProbe(new("vela-fish-$FISH_VERSION:$hostname\n", "", 0), out _));
    }

    [TestMethod]
    public async Task RemoteDirectoryListing_RunsOnRealSh_ListsOnlyDirectoriesWithNulDelimiter()
    {
        string? sh = Sftp.RemoteSearchShellTests.FindSh();
        if (sh is null)
        {
            Assert.Inconclusive("[SKIP] 未找到可用 sh，跳过真实 shell 目录列举验证。");
            return;
        }

        string dir = (await RunShAsync(sh, "d=$(mktemp -d) && mkdir -p \"$d/alpha\" \"$d/beta dir\" \"$d/.secret\" && printf 'hi' > \"$d/file.txt\" && echo \"$d\"")).Trim();
        try
        {
            string command = RemoteDirectoryListing.BuildCommand(dir, null, 64, RemoteShellKind.Bash);
            byte[] raw = await RunShBytesAsync(sh, command);
            List<string> parsed = SplitNulRecords(raw);

            CollectionAssert.Contains(parsed, "alpha");
            CollectionAssert.Contains(parsed, "beta dir");
            CollectionAssert.Contains(parsed, ".secret");
            CollectionAssert.DoesNotContain(parsed, "file.txt");

            // 带前缀过滤
            string filteredCmd = RemoteDirectoryListing.BuildCommand(dir, "al", 64, RemoteShellKind.Bash);
            byte[] filteredRaw = await RunShBytesAsync(sh, filteredCmd);
            List<string> filtered = SplitNulRecords(filteredRaw);
            Assert.AreSequenceEqual(["alpha"], filtered);
        }
        finally
        {
            if (dir.StartsWith('/'))
            {
                await RunShAsync(sh, "rm -rf " + RemoteSha256.Quote(dir));
            }
        }
    }

    [TestMethod]
    public void TryExtractWindowsPromptDirectory_ParsesPowerShellAndCmdPrompts_EvenWithEchoLag()
    {
        Assert.IsTrue(DirectoryCompletionParser.TryExtractWindowsPromptDirectory(
            @"PS C:\Users\Joe> cd ", "cd ", out string ps1));
        Assert.AreEqual(@"C:\Users\Joe", ps1);

        // ConPTY 回显滞后:键入了 "cd ",屏幕上还只回显到 "c"
        Assert.IsTrue(DirectoryCompletionParser.TryExtractWindowsPromptDirectory(
            @"PS G:\velashell-labs> c", "cd ", out string psLag));
        Assert.AreEqual(@"G:\velashell-labs", psLag);

        Assert.IsTrue(DirectoryCompletionParser.TryExtractWindowsPromptDirectory(
            @"(venv) PS Microsoft.PowerShell.Core\FileSystem::D:\Work>> cd a", "cd ab", out string psProvider));
        Assert.AreEqual(@"D:\Work", psProvider);

        Assert.IsTrue(DirectoryCompletionParser.TryExtractWindowsPromptDirectory(
            @"C:\Windows\System32>cd ", "cd ", out string cmd));
        Assert.AreEqual(@"C:\Windows\System32", cmd);

        Assert.IsFalse(DirectoryCompletionParser.TryExtractWindowsPromptDirectory(
            "root@ubuntu:~$ cd ", "cd ", out _));
        Assert.IsFalse(DirectoryCompletionParser.TryExtractWindowsPromptDirectory(
            @"PS \\server\share> cd ", "cd ", out _));
        Assert.IsFalse(DirectoryCompletionParser.TryExtractWindowsPromptDirectory(
            @"PS C:\Work> echo hi > out.txt", "cd ", out _));
    }

    [TestMethod]
    public void TryResolveLocalCdTarget_AndGitBashSeparator_WorkOnWindows()
    {
        Assert.IsTrue(DirectoryCompletionParser.TryResolveLocalCdTarget(
            "cd VelaShell", @"G:\velashell-labs", DirectoryCompletionShell.PowerShell, true, out string rel));
        Assert.AreEqual(@"G:\velashell-labs\VelaShell", rel);

        Assert.IsTrue(DirectoryCompletionParser.TryResolveLocalCdTarget(
            "Set-Location ..", @"G:\velashell-labs\VelaShell", DirectoryCompletionShell.PowerShell, true, out string up));
        Assert.AreEqual(@"G:\velashell-labs", up);

        Assert.IsTrue(DirectoryCompletionParser.TryResolveLocalCdTarget(
            "d:", @"C:\Users\Joe", DirectoryCompletionShell.Cmd, true, out string drive));
        Assert.AreEqual(@"D:\", drive);

        // Git Bash 在 Windows 上必须使用 '/' 分隔符,且认 MSYS /g/... 盘符写法
        Assert.IsTrue(DirectoryCompletionParser.TryParse(
            "cd /g/velashell-labs/v", @"C:\Users\Joe", DirectoryCompletionShell.Posix, isWindowsFileSystem: true, out DirectoryCompletionQuery gitBash));
        Assert.AreEqual(@"G:\velashell-labs", gitBash.TargetDirectory);
        Assert.AreEqual('/', gitBash.PathSeparator);
        Assert.AreEqual("cd /g/velashell-labs/VelaShell/",
            DirectoryCompletionParser.BuildCandidateText(gitBash, "VelaShell", DirectoryCompletionShell.Posix));
    }

    private static List<string> SplitNulRecords(byte[] raw)
    {
        List<string> result = [];
        int start = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == 0)
            {
                if (RemoteDirectoryListing.TryParseRecord(raw.AsSpan(start, i - start), null, out string name))
                {
                    result.Add(name);
                }
                start = i + 1;
            }
        }
        return result;
    }

    private static async Task<string> RunShAsync(string sh, string command)
    {
        byte[] bytes = await RunShBytesAsync(sh, command);
        return Encoding.UTF8.GetString(bytes);
    }

    private static async Task<byte[]> RunShBytesAsync(string sh, string command)
    {
        var psi = new ProcessStartInfo(sh)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("PATH=/usr/bin:/bin:$PATH; export PATH; " + command);
        using Process process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start sh.");
        using var ms = new MemoryStream();
        Task copyOut = process.StandardOutput.BaseStream.CopyToAsync(ms);
        Task<string> errTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(copyOut, errTask, process.WaitForExitAsync());
        return ms.ToArray();
    }
}
