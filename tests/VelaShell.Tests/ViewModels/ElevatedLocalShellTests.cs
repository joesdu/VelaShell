using Avalonia.Headless;
using VelaShell.Core.Layouts;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Docking;
using VelaShell.Infrastructure.Pty;
using VelaShell.Services;
using VelaShell.Services.Layouts;
using VelaShell.ViewModels;

namespace VelaShell.Tests.ViewModels;

/// <summary>
/// 以管理员身份运行的本地终端在宿主这一侧的几条保证(#854):哪些 shell 有管理员版本、标签不进同步输入频道、
/// 布局还原出来先不提权、模板里记下管理员标记。传输层(提权宿主、管道、握手)见
/// <c>VelaShell.Infrastructure.Tests.ElevatedShellStreamTests</c>。
/// </summary>
[TestClass]
[TestCategory("LocalShell")]
public sealed class ElevatedLocalShellTests
{
    private static readonly LocalShellInfo Pwsh = new("pwsh", "PowerShell", @"""C:\Users\me\scoop\shims\pwsh.exe"" -NoLogo");
    private static readonly LocalShellInfo WinPs = new("powershell", "Windows PowerShell", @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe -NoLogo");
    private static readonly LocalShellInfo Cmd = new("cmd", "CMD", @"C:\Windows\System32\cmd.exe");
    private static readonly LocalShellInfo Wsl = new("wsl", "WSL", @"C:\Windows\System32\wsl.exe");
    private static readonly LocalShellInfo GitBash = new("gitbash", "Git Bash", @"""C:\Program Files\Git\bin\bash.exe"" --login -i");

    [ClassInitialize]
    public static void Initialize(TestContext _) =>
        // 标签视图模型要用到 Avalonia 的派发器与资源:只要会话起来,不需要往里派发什么。
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(ElevatedLocalShellTests).Assembly);

    private static TerminalTabViewModel Tab(LocalShellInfo shell) => new(FakeTerminal.Emulator()) { LocalShell = shell };

    private static LocalShellInfo Elevated(LocalShellInfo shell) =>
        new(shell.Id, Strings.Format("LocalShell_ElevatedName", shell.Name), shell.CommandLine, Elevated: true);

    /// <summary>
    /// 商店版(MSIX 包身份)整个关掉管理员终端,与关闭自更新同一个判据:包清单不声明 allowElevation,
    /// 入口、设置开关与布局还原都以这个可用性为准。包身份判在策略、宿主是否在场之前 —— 商店包里本来就没有宿主,
    /// 报「宿主缺失」会误导排障。
    /// </summary>
    [TestMethod]
    public void Availability_PackagedApp_TurnsTheFeatureOffBeforeAnyOtherCheck()
    {
        ElevatedShellAvailability packaged = LocalShellCatalog.ElevatedAvailability(isPackagedApp: true);
        ElevatedShellAvailability portable = LocalShellCatalog.ElevatedAvailability(isPackagedApp: false);
        if (!OperatingSystem.IsWindows())
        {
            Assert.AreEqual(ElevatedShellAvailability.NotWindows, packaged);
            Assert.AreEqual(ElevatedShellAvailability.NotWindows, portable);
            return;
        }
        Assert.AreEqual(ElevatedShellAvailability.PackagedApp, packaged);
        Assert.AreNotEqual(ElevatedShellAvailability.PackagedApp, portable, "便携版与 exe 安装版照旧按策略、权限与宿主判定");
    }

    [TestMethod]
    public void ElevatedVariants_OnlyPowerShellAndCmd_InTheSameOrder_WithTheTrustedPath()
    {
        IReadOnlyList<LocalShellInfo> variants = LocalShellCatalog.ElevatedVariants(
            [Pwsh, WinPs, Cmd, Wsl, GitBash],
            id => $@"C:\trusted\{id}.exe");

        Assert.AreSequenceEqual(["pwsh", "powershell", "cmd"], [.. variants.Select(v => v.Id)], "WSL 与 Git Bash 没有管理员版本");
        Assert.IsTrue(variants.All(v => v.Elevated));
        Assert.AreEqual(Strings.Format("LocalShell_ElevatedName", "PowerShell"), variants[0].Name);
        Assert.AreEqual(@"C:\trusted\pwsh.exe", variants[0].CommandLine,
            "管理员版本记的是可信位置里的那个可执行文件,不是普通版本经 PATH 找到的那个");
    }

    /// <summary>shell 不在只有管理员写得了的位置(比如 Scoop 装在用户目录的 pwsh):不给管理员入口,免得点了宿主却拒绝启动。</summary>
    [TestMethod]
    public void ElevatedVariants_SkipShellsWithoutATrustedPath()
    {
        IReadOnlyList<LocalShellInfo> variants = LocalShellCatalog.ElevatedVariants(
            [Pwsh, Cmd],
            id => id == "cmd" ? @"C:\Windows\System32\cmd.exe" : null);

        Assert.AreSequenceEqual(["cmd"], [.. variants.Select(v => v.Id)]);
    }

    [TestMethod]
    public void ElevatedVariants_NeverStackOnAnAlreadyElevatedShell() =>
        Assert.IsEmpty(LocalShellCatalog.ElevatedVariants([Elevated(Cmd)], _ => @"C:\Windows\System32\cmd.exe"));

    /// <summary>默认 shell 只从普通列表里挑:设置里的默认 shell 永远不会让「+」或 Ctrl+T 弹 UAC。</summary>
    [TestMethod]
    public void DefaultShell_IsNeverAnElevatedVariant()
    {
        LocalShellInfo? resolved = LocalShellCatalog.ResolveDefaultShell([Pwsh, Cmd], "cmd");

        Assert.IsFalse(resolved?.Elevated ?? true);
    }

    /// <summary>
    /// 管理员终端永远不进同步输入频道:否则在任何一个普通标签里打的字都会被转发进管理员 shell。
    /// 闸门在 SyncChannel 本身,加入与管理窗口的「移动」都过它。
    /// </summary>
    [TestMethod]
    public void ElevatedTab_RefusesEverySyncChannel_NormalTabStillJoins()
    {
        TerminalTabViewModel admin = Tab(Elevated(Cmd));
        TerminalTabViewModel normal = Tab(Cmd);

        admin.JoinSyncChannel(SyncInputChannel.A);
        admin.MoveToSyncChannel(SyncInputChannel.B);
        normal.JoinSyncChannel(SyncInputChannel.A);

        Assert.IsNull(admin.SyncChannel);
        Assert.IsFalse(admin.CanJoinSyncChannel);
        Assert.IsTrue(admin.IsElevatedLocalShell);
        Assert.AreEqual(SyncInputChannel.A, normal.SyncChannel);
        Assert.IsTrue(normal.CanJoinSyncChannel);
        Assert.IsFalse(normal.IsElevatedLocalShell);
    }

    /// <summary>
    /// 布局还原出来的管理员标签停在「需要管理员授权」:覆盖层说明怎么启动,按 Enter / 重新连接才发起;
    /// 开始连接后这个状态自动清除。普通标签调用它没有任何效果。
    /// </summary>
    [TestMethod]
    public void ElevationPending_ExplainsHowToStart_AndClearsOnceConnecting()
    {
        LocalShellInfo shell = Elevated(WinPs);
        TerminalTabViewModel admin = Tab(shell);
        TerminalTabViewModel normal = Tab(WinPs);
        int reconnects = 0;
        admin.ReconnectRequested += (_, _) => reconnects++;

        admin.MarkElevationPending();
        normal.MarkElevationPending();

        Assert.IsTrue(admin.ElevationPending);
        Assert.IsTrue(admin.ShowDisconnectedOverlay);
        Assert.IsFalse(admin.HasConnectionError, "从来没连过,不是失败");
        Assert.AreEqual(Strings.Get("Msg_ElevatedShellPendingTitle"), admin.DisconnectOverlayTitle);
        Assert.AreEqual(Strings.Format("Msg_ElevatedShellPendingDetail", shell.Name), admin.DisconnectOverlayDetail);
        Assert.IsFalse(normal.ElevationPending);

        admin.RequestReconnect();
        Assert.AreEqual(1, reconnects, "Enter / 重新连接照常发起(由宿主弹 UAC)");

        admin.ConnectionStatus = SessionStatus.Connecting;
        Assert.IsFalse(admin.ElevationPending);
        Assert.AreEqual(Strings.Format("Msg_ElevatedShellWaitingTitle", shell.Name), admin.ConnectingOverlayTitle,
            "连接中这一段是在等 UAC,覆盖层照实说");
    }

    [TestMethod]
    public void Describer_RecordsTheElevatedFlag()
    {
        var admin = new TerminalDocument(Tab(Elevated(Cmd)));
        var normal = new TerminalDocument(Tab(Cmd));

        LayoutDocument? recordedAdmin = LayoutDocumentDescriber.Describe(admin, _ => false);
        LayoutDocument? recordedNormal = LayoutDocumentDescriber.Describe(normal, _ => false);

        Assert.IsTrue(recordedAdmin is { Kind: LayoutDocumentKind.LocalShell, ShellId: "cmd", Elevated: true });
        Assert.IsTrue(recordedNormal is { Kind: LayoutDocumentKind.LocalShell, ShellId: "cmd", Elevated: false });
    }
}
