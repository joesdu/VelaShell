using Avalonia.Headless;
using VelaShell.Core.Layouts;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Docking;
using VelaShell.Services;
using VelaShell.Services.Layouts;
using VelaShell.ViewModels;

namespace VelaShell.Tests.ViewModels;

/// <summary>
/// 提权会话在宿主这一侧的几条保证(#854):管理员终端搬进插件(velashell.elevated-terminal)后,
/// 宿主按协议声明的 <c>ProtocolFeatures.Elevated</c> 调 <see cref="TerminalTabViewModel.MarkElevatedSession" />,
/// 标签从此不进同步输入频道、协议图标让给盾牌、布局还原出来先不连。提权宿主、管道与握手在插件仓库测。
/// </summary>
[TestClass]
[TestCategory("LocalShell")]
public sealed class ElevatedSessionTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Initialize(TestContext _) =>
        // 标签视图模型要用到 Avalonia 的派发器与资源;只有解析图标那一条要派发到 UI 线程。
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(ElevatedSessionTests).Assembly);

    // body 同步 + return Task.CompletedTask:见 SessionTabIconCatalogUiTests。
    private static void OnUi(Action body) =>
        _session.Dispatch(() =>
        {
            body();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();

    private static TerminalTabViewModel PluginTab(string name = "PowerShell") => new(FakeTerminal.Emulator())
    {
        Profile = new SessionProfile
        {
            Name = name,
            Host = "pwsh",
            ConnectionType = ConnectionType.Plugin,
            PluginProtocolId = "velashell.elevated-terminal",
        },
    };

    /// <summary>
    /// 提权会话永远不进同步输入频道:否则在任何一个普通标签里打的字都会被转发进管理员 shell。
    /// 闸门在 SyncChannel 本身,加入与管理窗口的「移动」都过它。
    /// </summary>
    [TestMethod]
    public void ElevatedSession_RefusesEverySyncChannel_NormalTabStillJoins()
    {
        TerminalTabViewModel admin = PluginTab();
        TerminalTabViewModel normal = PluginTab("Telnet");
        admin.MarkElevatedSession();

        admin.JoinSyncChannel(SyncInputChannel.A);
        admin.MoveToSyncChannel(SyncInputChannel.B);
        normal.JoinSyncChannel(SyncInputChannel.A);

        Assert.IsNull(admin.SyncChannel);
        Assert.IsFalse(admin.CanJoinSyncChannel);
        Assert.IsTrue(admin.IsElevatedSession);
        Assert.AreEqual(SyncInputChannel.A, normal.SyncChannel);
        Assert.IsTrue(normal.CanJoinSyncChannel);
        Assert.IsFalse(normal.IsElevatedSession);
    }

    /// <summary>插件升级后才声明 Elevated:重连时置上标记,已经在频道里的标签当场退出 —— 隔离不能只挡「以后加入」。</summary>
    [TestMethod]
    public void MarkElevatedSession_LeavesAChannelItIsAlreadyIn()
    {
        TerminalTabViewModel tab = PluginTab();
        tab.JoinSyncChannel(SyncInputChannel.C);

        tab.MarkElevatedSession();

        Assert.IsNull(tab.SyncChannel);
        Assert.IsFalse(tab.IsInSyncChannel);
    }

    /// <summary>协议图标让给警示色的盾牌:插件自己的图标与盾牌并排,一个标签两个图标。</summary>
    [TestMethod]
    public void ElevatedSession_HidesTheProtocolIcon() =>
        OnUi(() =>
        {
            TerminalTabViewModel tab = PluginTab();
            tab.PluginTabIcon = PluginSdk.PluginIcon.Stroked("M12 2l8 4v6c0 5-3.5 9-8 10-4.5-1-8-5-8-10V6z");
            Assert.IsNotNull(tab.TabIcon, "插件协议终端平时有图标");

            tab.MarkElevatedSession();

            Assert.IsNull(tab.TabIcon);
        });

    /// <summary>
    /// 布局还原出来的提权会话停在「需要管理员授权」:覆盖层说明怎么启动,按 Enter / 重新连接才发起;
    /// 开始连接后这个状态自动清除。普通标签调用它没有任何效果。
    /// </summary>
    [TestMethod]
    public void ElevationPending_ExplainsHowToStart_AndClearsOnceConnecting()
    {
        TerminalTabViewModel admin = PluginTab();
        TerminalTabViewModel normal = PluginTab("Telnet");
        admin.MarkElevatedSession();
        int reconnects = 0;
        admin.ReconnectRequested += (_, _) => reconnects++;

        admin.MarkElevationPending();
        normal.MarkElevationPending();

        Assert.IsTrue(admin.ElevationPending);
        Assert.IsTrue(admin.ShowDisconnectedOverlay);
        Assert.IsFalse(admin.HasConnectionError, "从来没连过,不是失败");
        Assert.AreEqual(Strings.Get("Msg_ElevatedShellPendingTitle"), admin.DisconnectOverlayTitle);
        Assert.AreEqual(Strings.Format("Msg_ElevatedShellPendingDetail", "PowerShell"), admin.DisconnectOverlayDetail);
        Assert.IsFalse(normal.ElevationPending);

        admin.RequestReconnect();
        Assert.AreEqual(1, reconnects, "Enter / 重新连接照常发起(那一刻由插件弹 UAC)");

        admin.ConnectionStatus = SessionStatus.Connecting;
        Assert.IsFalse(admin.ElevationPending);
        Assert.AreEqual(Strings.Format("Msg_ElevatedShellWaitingTitle", "PowerShell"), admin.ConnectingOverlayTitle,
            "连接中这一段是在等 UAC,覆盖层照实说");
    }

    /// <summary>提权会话按配置记进布局(插件协议终端那一类),不再写旧版的本地终端管理员标记。</summary>
    [TestMethod]
    public void Describer_RecordsTheProfile_NotTheLegacyFlag()
    {
        TerminalTabViewModel admin = PluginTab();
        admin.MarkElevatedSession();

        LayoutDocument? recorded = LayoutDocumentDescriber.Describe(new TerminalDocument(admin), _ => false);

        Assert.IsTrue(recorded is { Kind: LayoutDocumentKind.Terminal, Elevated: false });
        Assert.AreEqual(admin.Profile!.Id, recorded!.ProfileId);
    }
}
