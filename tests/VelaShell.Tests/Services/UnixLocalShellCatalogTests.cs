using VelaShell.Core.Models;
using VelaShell.Services;

namespace VelaShell.Tests.Services;

/// <summary>
/// Linux / macOS 的本地 shell 列表与启动计划。全部用注入的登录 shell、<c>/etc/shells</c>、存在性判断与环境变量,
/// 不碰真实文件系统,所以在任何系统上都跑(真正拉起 PTY 的用例在 Infrastructure.Tests 的 <c>UnixPtyShellStreamTests</c>)。
/// </summary>
[TestClass]
[TestCategory("LocalShell")]
public sealed class UnixLocalShellCatalogTests
{
    private const string Home = "/home/me";

    private static readonly LocalShellInfo Zsh = new("zsh", "Zsh", "/bin/zsh");

    private static IReadOnlyList<LocalShellInfo> Detect(string? login, string[] etcShells, params string[] existing) =>
        LocalShellCatalog.DetectUnixShells(login, etcShells, existing.Contains);

    private static LocalShellLaunchPlan Plan(
        LocalShellInfo shell,
        string? startupDir = null,
        string? explicitDir = null,
        Dictionary<string, string>? environment = null,
        params string[] existing) =>
        LocalShellCatalog.BuildLaunchPlan(
            shell,
            new TerminalBehaviorOptions { LocalShellStartupDirectory = startupDir ?? string.Empty },
            explicitDir,
            existing.Contains,
            Home,
            unix: true,
            environment: name => environment?.GetValueOrDefault(name) ?? (name == "LANG" ? "zh_CN.UTF-8" : null));

    /// <summary>登录 shell 排第一(「自动」就取它,和系统终端打开的是同一个),其余按固定顺序,每种只列一次。</summary>
    [TestMethod]
    public void TheLoginShellComesFirstAndEachShellIsListedOnce()
    {
        IReadOnlyList<LocalShellInfo> shells = Detect(
            "/usr/bin/fish",
            ["# /etc/shells", "/bin/sh", "/bin/bash", "/usr/bin/bash", "/bin/zsh", "/usr/bin/fish", "/usr/bin/tmux"],
            "/bin/sh", "/bin/bash", "/usr/bin/bash", "/bin/zsh", "/usr/bin/fish", "/usr/bin/tmux");

        Assert.AreSequenceEqual(["fish", "zsh", "bash"], [.. shells.Select(s => s.Id)]);
        Assert.AreEqual("/usr/bin/fish", shells[0].CommandLine);
        Assert.AreEqual("Fish", shells[0].Name);
        Assert.AreEqual("/bin/bash", shells[2].CommandLine, "/etc/shells 里先登记的那个");
        Assert.IsTrue(shells.All(s => !s.Elevated));
    }

    /// <summary>Homebrew 装的 shell 一般不在 /etc/shells 里,也不在 Finder 启动的程序的 PATH 里:到固定目录里找。</summary>
    [TestMethod]
    public void ShellsMissingFromEtcShellsAreFoundInWellKnownDirectories()
    {
        IReadOnlyList<LocalShellInfo> shells = Detect(
            "/bin/zsh",
            ["/bin/zsh", "/bin/bash", "/bin/sh", "/bin/csh", "/bin/dash", "/bin/ksh", "/bin/tcsh"],
            "/bin/zsh", "/bin/bash", "/bin/sh", "/bin/csh", "/bin/dash", "/bin/ksh", "/bin/tcsh",
            "/opt/homebrew/bin/fish", "/opt/homebrew/bin/pwsh", "/usr/local/bin/pwsh");

        Assert.AreSequenceEqual(["zsh", "bash", "fish", "pwsh"], [.. shells.Select(s => s.Id)], "老 shell 只在它是登录 shell 时出现");
        Assert.AreEqual("/opt/homebrew/bin/pwsh", shells.Single(s => s.Id == "pwsh").CommandLine);
        Assert.AreEqual("PowerShell", shells.Single(s => s.Id == "pwsh").Name, "与 Windows 上的 pwsh 同一个 Id 与显示名");
    }

    /// <summary>登录 shell 是 sh / dash 之类时照样列出来,显示名取对照表。</summary>
    [TestMethod]
    public void AnUncommonLoginShellIsStillListed()
    {
        IReadOnlyList<LocalShellInfo> shells = Detect("/bin/dash", ["/bin/dash", "/bin/bash"], "/bin/dash", "/bin/bash");

        Assert.AreSequenceEqual(["dash", "bash"], [.. shells.Select(s => s.Id)]);
        Assert.AreEqual("Dash", shells[0].Name);
    }

    /// <summary>nologin、不存在的、相对路径的登录 shell 都不算;什么都没有时退回 /bin/sh,保证至少能开一个。</summary>
    [TestMethod]
    public void UnusableLoginShellsAreSkippedAndShFillsAnEmptyList()
    {
        Assert.AreSequenceEqual(["bash"], [.. Detect("/usr/sbin/nologin", ["/bin/bash"], "/usr/sbin/nologin", "/bin/bash").Select(s => s.Id)]);
        Assert.AreSequenceEqual(["bash"], [.. Detect("/opt/gone/zsh", ["/bin/bash"], "/bin/bash").Select(s => s.Id)]);
        Assert.AreSequenceEqual(["bash"], [.. Detect("zsh", ["/bin/bash"], "/bin/bash", "zsh").Select(s => s.Id)]);

        IReadOnlyList<LocalShellInfo> fallback = Detect(null, [], "/bin/sh");
        Assert.HasCount(1, fallback);
        Assert.AreEqual("/bin/sh", fallback[0].CommandLine);

        Assert.IsEmpty(Detect(null, []));
    }

    /// <summary>以登录 shell 启动:Finder / 桌面启动的程序 PATH 里没有 Homebrew 之类,要靠登录 shell 的 profile 加进来。</summary>
    [TestMethod]
    public void KnownShellsStartAsLoginShellsInTheHomeDirectory()
    {
        LocalShellLaunchPlan plan = Plan(Zsh);

        Assert.AreEqual("/bin/zsh", plan.CommandLine);
        Assert.AreSequenceEqual(["-l"], plan.Arguments!);
        Assert.AreEqual(Home, plan.WorkingDirectory);
        Assert.IsNull(plan.MissingConfiguredDirectory);

        LocalShellLaunchPlan unknown = Plan(new LocalShellInfo("rc", "rc", "/usr/bin/rc"));
        Assert.IsEmpty(unknown.Arguments!, "不认得 -l 的 shell 不带参数");
    }

    [TestMethod]
    public void TerminalIdentityVariablesAreSet()
    {
        IReadOnlyDictionary<string, string> env = Plan(Zsh).EnvironmentOverrides!;

        Assert.AreEqual("xterm-256color", env["TERM"]);
        Assert.AreEqual("truecolor", env["COLORTERM"]);
        Assert.AreEqual("VelaShell", env["TERM_PROGRAM"]);
        Assert.IsFalse(env.ContainsKey("LANG"), "已有 LANG 时不动");
    }

    /// <summary>从 Finder 启动的 macOS 程序没有 LANG:补一个 UTF-8 的,不然中文按 C 区域设置成了乱码字节。</summary>
    [TestMethod]
    public void AUtf8LangIsAddedOnlyWhenNoLocaleIsSet()
    {
        Dictionary<string, string> none = new() { ["LANG"] = string.Empty };
        Assert.EndsWith(".UTF-8", Plan(Zsh, environment: none).EnvironmentOverrides!["LANG"]);

        Dictionary<string, string> lcAll = new() { ["LANG"] = string.Empty, ["LC_ALL"] = "de_DE.UTF-8" };
        Assert.IsFalse(Plan(Zsh, environment: lcAll).EnvironmentOverrides!.ContainsKey("LANG"));

        Dictionary<string, string> lcCtype = new() { ["LANG"] = string.Empty, ["LC_CTYPE"] = "UTF-8" };
        Assert.IsFalse(Plan(Zsh, environment: lcCtype).EnvironmentOverrides!.ContainsKey("LANG"));
    }

    [TestMethod]
    public void StartupDirectoriesResolveUnderHome()
    {
        Assert.AreEqual("/srv/app", Plan(Zsh, "/srv/app/", existing: "/srv/app").WorkingDirectory);
        Assert.AreEqual("/home/me/src/my app", Plan(Zsh, "~/src/my app", existing: "/home/me/src/my app").WorkingDirectory);
        Assert.AreEqual("/home/me/src", Plan(Zsh, "src", existing: "/home/me/src").WorkingDirectory);
        Assert.AreEqual(Home, Plan(Zsh, "~").WorkingDirectory);
        Assert.AreEqual("/", Plan(Zsh, "/", existing: "/").WorkingDirectory);
    }

    /// <summary>目录删了、移动硬盘拔了:回退主目录并回报原值(宿主据此提示一句)。</summary>
    [TestMethod]
    public void AMissingDirectoryFallsBackToHomeAndIsReported()
    {
        LocalShellLaunchPlan plan = Plan(Zsh, "/Volumes/gone");

        Assert.AreEqual(Home, plan.WorkingDirectory);
        Assert.AreEqual("/Volumes/gone", plan.MissingConfiguredDirectory);
    }

    /// <summary>
    /// 从 Windows 机器同步来的启动目录在这里没有意义:当作没配,也不提示 —— 否则每开一个本地终端都弹一次「目录不存在」。
    /// </summary>
    [TestMethod]
    public void WindowsStyleStartupDirectoriesAreIgnoredSilently()
    {
        foreach (string windowsPath in new[] { @"D:\work", "D:/work", @"\\server\share", @"%USERPROFILE%\code" })
        {
            LocalShellLaunchPlan plan = Plan(Zsh, windowsPath);
            Assert.AreEqual(Home, plan.WorkingDirectory, windowsPath);
            Assert.IsNull(plan.MissingConfiguredDirectory, windowsPath);
        }
    }

    /// <summary>「在此处打开本地终端」传的显式目录压过设置。</summary>
    [TestMethod]
    public void AnExplicitDirectoryOverridesTheSetting()
    {
        LocalShellLaunchPlan plan = Plan(Zsh, "/srv/app", explicitDir: "/tmp/other", existing: ["/srv/app", "/tmp/other"]);

        Assert.AreEqual("/tmp/other", plan.WorkingDirectory);
    }
}
