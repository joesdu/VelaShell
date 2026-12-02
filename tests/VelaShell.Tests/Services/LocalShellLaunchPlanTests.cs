using VelaShell.Core.Models;
using VelaShell.Services;

namespace VelaShell.Tests.Services;

/// <summary>
/// 本地终端的启动目录:不再落到 System32 / /mnt/c,并照设置走。
/// </summary>
/// <remarks>
/// 只给 CreateProcess 传 lpCurrentDirectory 不够:Git Bash 的 /etc/profile 会 cd 回 $HOME(除非 CHERE_INVOKING=1),
/// WSL 不带 --cd 时继承 Windows 目录落进 /mnt/c/…,而 wsl --cd 只认 "~"、"/…" 和 Windows 绝对路径,
/// 目标不存在时直接报错退出。这里把每种 shell 的命令行与目录钉住。全部用注入的家目录与存在性判断,不碰真实文件系统。
/// </remarks>
[TestClass]
[TestCategory("LocalShell")]
[OSCondition(OperatingSystems.Windows)] // 本地终端只在 Windows 上有;路径语义也是 Windows 的。
public sealed class LocalShellLaunchPlanTests
{
    private const string Home = @"C:\Users\me";
    private static readonly LocalShellInfo Pwsh = new("pwsh", "PowerShell", @"""C:\Program Files\PowerShell\7\pwsh.exe"" -NoLogo");
    private static readonly LocalShellInfo WinPs = new("powershell", "Windows PowerShell", @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe -NoLogo");
    private static readonly LocalShellInfo Cmd = new("cmd", "CMD", @"C:\Windows\System32\cmd.exe");
    private static readonly LocalShellInfo Wsl = new("wsl", "WSL", @"C:\Windows\System32\wsl.exe");
    private static readonly LocalShellInfo GitBash = new("gitbash", "Git Bash", @"""C:\Program Files\Git\bin\bash.exe"" --login -i");

    private static LocalShellLaunchPlan Plan(
        LocalShellInfo shell,
        string? windowsDir = null,
        string? wslDir = null,
        string? explicitDir = null,
        params string[] existing) =>
        LocalShellCatalog.BuildLaunchPlan(
            shell,
            new TerminalBehaviorOptions
            {
                LocalShellStartupDirectory = windowsDir ?? string.Empty,
                WslStartupDirectory = wslDir ?? string.Empty,
            },
            explicitDir,
            dir => existing.Contains(dir, StringComparer.OrdinalIgnoreCase),
            Home);

    [TestMethod]
    public void UnconfiguredWindowsShellsStartInHome()
    {
        foreach (LocalShellInfo shell in new[] { WinPs, Cmd, GitBash })
        {
            LocalShellLaunchPlan plan = Plan(shell);
            Assert.AreEqual(Home, plan.WorkingDirectory, shell.Id);
            Assert.AreEqual(shell.CommandLine, plan.CommandLine, shell.Id);
            Assert.IsNull(plan.MissingConfiguredDirectory, shell.Id);
        }
    }

    /// <summary>pwsh 额外带 -WorkingDirectory,双保险;含空格的路径要加引号。</summary>
    [TestMethod]
    public void PwshGetsAnExplicitWorkingDirectoryArgument()
    {
        LocalShellLaunchPlan plan = Plan(Pwsh, windowsDir: @"D:\my code\", existing: @"D:\my code");
        Assert.AreEqual(@"D:\my code", plan.WorkingDirectory);
        Assert.AreEqual(Pwsh.CommandLine + @" -WorkingDirectory ""D:\my code""", plan.CommandLine);
    }

    /// <summary>Git Bash 的 /etc/profile 见不到 CHERE_INVOKING=1 就 cd "$HOME",配置的目录等于白设。</summary>
    [TestMethod]
    public void GitBashKeepsTheDirectoryViaChereInvoking()
    {
        LocalShellLaunchPlan plan = Plan(GitBash, windowsDir: @"D:\web", existing: @"D:\web");
        Assert.AreEqual(@"D:\web", plan.WorkingDirectory);
        Assert.IsNotNull(plan.EnvironmentOverrides);
        Assert.AreEqual("1", plan.EnvironmentOverrides["CHERE_INVOKING"]);
    }

    [TestMethod]
    public void TildeAndRelativePathsResolveUnderHome()
    {
        Assert.AreEqual(@"C:\Users\me\src", Plan(Cmd, windowsDir: "~/src", existing: @"C:\Users\me\src").WorkingDirectory);
        Assert.AreEqual(@"C:\Users\me\src", Plan(Cmd, windowsDir: "src", existing: @"C:\Users\me\src").WorkingDirectory);
        Assert.AreEqual(Home, Plan(Cmd, windowsDir: "~").WorkingDirectory);
    }

    /// <summary>移动硬盘拔了、目录删了:CreateProcess 会报 267 打不开,所以回退主目录并回报原值。</summary>
    [TestMethod]
    public void AMissingDirectoryFallsBackToHomeAndIsReported()
    {
        LocalShellLaunchPlan plan = Plan(Pwsh, windowsDir: @"E:\gone");
        Assert.AreEqual(Home, plan.WorkingDirectory);
        Assert.AreEqual(@"E:\gone", plan.MissingConfiguredDirectory);
        StringAssert.EndsWith(plan.CommandLine, @"-WorkingDirectory C:\Users\me");
    }

    /// <summary>「在此处打开本地终端」传的显式目录压过设置。</summary>
    [TestMethod]
    public void AnExplicitDirectoryOverridesTheSetting()
    {
        LocalShellLaunchPlan plan = Plan(Cmd, windowsDir: @"D:\web", explicitDir: @"D:\other", existing: [@"D:\web", @"D:\other"]);
        Assert.AreEqual(@"D:\other", plan.WorkingDirectory);
    }

    /// <summary>不带 --cd 的 WSL 继承 Windows 目录,落进 /mnt/c/Users/… 或 /mnt/c/Windows/System32。</summary>
    [TestMethod]
    public void UnconfiguredWslStartsInTheLinuxHome()
    {
        LocalShellLaunchPlan plan = Plan(Wsl);
        Assert.AreEqual(Wsl.CommandLine + " --cd ~", plan.CommandLine);
        Assert.IsNull(plan.MissingConfiguredDirectory);
    }

    [TestMethod]
    public void WslWindowsFolderUsesCdWhenItExists()
    {
        Assert.AreEqual(Wsl.CommandLine + @" --cd ""D:\my code""", Plan(Wsl, wslDir: @"D:\my code", existing: @"D:\my code").CommandLine);

        LocalShellLaunchPlan missing = Plan(Wsl, wslDir: @"E:\gone");
        Assert.AreEqual(Wsl.CommandLine + " --cd ~", missing.CommandLine);
        Assert.AreEqual(@"E:\gone", missing.MissingConfiguredDirectory);
    }

    /// <summary>
    /// wsl --cd 不认 "~/src",且目标不存在就退出;所以 Linux 路径走「--cd ~ 再由 sh cd 过去」,
    /// cd 失败时 sh 打一行错误、照样 exec 登录 shell。路径按 sh 单引号字面量转义,整段按 Win32 规则加引号。
    /// </summary>
    [TestMethod]
    public void WslLinuxPathsGoThroughAShellCd()
    {
        Assert.AreEqual(
            Wsl.CommandLine + @" --cd ~ -e sh -c ""cd -- \""$HOME\""/'src/my app'; exec \""${SHELL:-/bin/sh}\"" -l""",
            Plan(Wsl, wslDir: "~/src/my app").CommandLine);
        Assert.AreEqual(
            Wsl.CommandLine + @" --cd ~ -e sh -c ""cd -- '/srv/it'\''s'; exec \""${SHELL:-/bin/sh}\"" -l""",
            Plan(Wsl, wslDir: "/srv/it's").CommandLine);
    }

    [TestMethod]
    public void TheDefaultShellFollowsTheSettingAndFallsBackToTheFirst()
    {
        LocalShellInfo[] shells = [Pwsh, Cmd, Wsl];
        Assert.AreSame(Wsl, LocalShellCatalog.ResolveDefaultShell(shells, "WSL"));
        Assert.AreSame(Pwsh, LocalShellCatalog.ResolveDefaultShell(shells, "gitbash"));
        Assert.AreSame(Pwsh, LocalShellCatalog.ResolveDefaultShell(shells, ""));
        Assert.IsNull(LocalShellCatalog.ResolveDefaultShell([], "cmd"));
    }
}
