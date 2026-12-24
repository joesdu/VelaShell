using VelaShell.Services.XServer;
using VelaShell.Ssh.Transport;
using VelaShell.Tests.TestSupport;
using VelaShell.XServer;

namespace VelaShell.Tests.XServer;

/// <summary>
/// X 程序的托盘图标(F12):停靠进来时由 <see cref="WowUIXServerHost" /> 与 <see cref="XTrayIcons" />
/// 登记图标、标题与渲染像素;图标窗口销毁后随之移除。
/// </summary>
[TestClass]
[TestCategory("XServer")]
public sealed class XTrayIconsUiTests
{
    [TestMethod]
    public Task DockedIcon_IsTrackedByHost_AndRemovedWhenTheWindowIsDestroyed() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        await using X11Server server = new(new X11ServerOptions { ListenTcp = false, UnixSocketPath = "", SystemTray = true }, host);
        await host.AttachAsync(server, CancellationToken.None);
        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        Task serve = server.ServeAsync(serverSide, isLocal: true);
        XTestWire wire = await XTestWire.ConnectAsync(client);

        uint trayAtom = await wire.InternAsync("_NET_SYSTEM_TRAY_S0");
        byte[] ownerReply = await wire.RequestAsync(23, 0, b => b.U32(trayAtom));
        uint owner = XTestWire.U32(ownerReply, 8);
        uint icon = wire.IdBase | 1;
        await wire.SendAsync(1, 24, b => b.U32(icon).U32(wire.Root).I16(0).I16(0).U16(10).U16(10).U16(0).U16(1).U32(0).U32(0));
        uint netName = await wire.InternAsync("_NET_WM_NAME"), utf8 = await wire.InternAsync("UTF8_STRING");
        byte[] title = "备份工具"u8.ToArray();
        await wire.SendAsync(18, 0, b => b.U32(icon).U32(netName).U32(utf8).U8(8).Zero(3).U32((uint)title.Length).Bytes(title).Pad());
        uint opcode = await wire.InternAsync("_NET_SYSTEM_TRAY_OPCODE");
        await wire.SendAsync(25, 0, b => b.U32(owner).U32(0)
            .U8(33).U8(32).U16(0).U32(icon).U32(opcode).U32(0).U32(0).U32(icon).U32(0).U32(0));

        _ = await XTestWire.WaitForAsync(() => host.TrayIconCount == 1 ? host : null);
        Assert.AreEqual(1, host.TrayIconCount);

        await wire.SendAsync(4, 0, b => b.U32(icon));   // DestroyWindow
        _ = await XTestWire.WaitForAsync(() => host.TrayIconCount == 0 ? host : null);
        Assert.AreEqual(0, host.TrayIconCount);

        host.Detach();
        XTestWire.PumpUi();
        client.Dispose();
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
    });
}
