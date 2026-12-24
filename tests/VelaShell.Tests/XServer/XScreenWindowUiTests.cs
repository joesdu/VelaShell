using VelaShell.Core.XServer;
using VelaShell.Services.XServer;
using VelaShell.Ssh.Transport;
using VelaShell.Tests.TestSupport;
using VelaShell.Views.XServer;
using VelaShell.XServer;
using WowUI.Core;

namespace VelaShell.Tests.XServer;

/// <summary>
/// 单窗口(rootful)模式(F13)的宿主一侧:附着时开一个屏幕窗口(标题含 <c>:N</c>),X 程序的顶层拼在里面、不另开原生窗口;
/// 点击按屏幕坐标落到 X 窗口上;改变屏幕窗口尺寸同步到服务端;按会话拆分显示的关闭会按连接数确认。
/// </summary>
[TestClass]
[TestCategory("XServer")]
public sealed class XScreenWindowUiTests
{
    [TestMethod]
    public Task RootfulServer_ShowsOneScreenWindow_ThatComposesXWindows_TakesClicks_AndResizesTheScreen() =>
        HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        host.UseWindowMode(XServerWindowModes.Windowed);
        await using X11Server server = new(new X11ServerOptions
        {
            ListenTcp = false,
            UnixSocketPath = "",
            Rootful = true,
            ScreenWidth = 400,
            ScreenHeight = 300,
        }, host);
        await host.AttachAsync(server, CancellationToken.None);
        XNativeWindow screen = await XTestWire.WaitForAsync(() => host.Windows.SingleOrDefault());
        Assert.IsTrue(screen.IsScreen);
        Assert.AreSame(server.Screen, screen.Handle);
        Assert.Contains(":" + server.DisplayNumber, host.ScreenTitle(server));
        ui.Mount(screen);

        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        Task serve = server.ServeAsync(serverSide, isLocal: true);
        XTestWire wire = await XTestWire.ConnectAsync(client);
        uint window = wire.IdBase | 1;
        // 顶层 (40, 30) 80×60,背景红,选 ButtonPress。
        await wire.SendAsync(1, 24, b => b.U32(window).U32(wire.Root).I16(40).I16(30).U16(80).U16(60).U16(0).U16(1).U32(0)
            .U32(0x2 | 0x800).U32(0xFF0000).U32(0x4));
        await wire.SendAsync(8, 0, b => b.U32(window));
        _ = await wire.SyncAsync();
        XTestWire.PumpUi();
        Assert.HasCount(1, host.Windows, "X 窗口拼在屏幕窗口里,不另开原生窗口");

        ui.Arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, screen.SurfaceNode) { PointerX = 50f, PointerY = 40f, PointerButton = 0 });
        ui.Arena.DispatchEvent(new RoutedEvent(EventKind.PointerUp, screen.SurfaceNode) { PointerX = 50f, PointerY = 40f, PointerButton = 0 });
        byte[] press = await XTestWire.WaitForAsync(() =>
        {
            while (wire.Events.TryDequeue(out byte[]? e))
            {
                if ((e[0] & 0x7F) == 4)
                {
                    return e;
                }
            }
            return null;
        });
        Assert.AreEqual(window, XTestWire.U32(press, 12));
        Assert.AreEqual((10, 10), (BitConverter.ToInt16(press, 24), BitConverter.ToInt16(press, 26)), "屏幕 (50, 40) 落在窗口的 (10, 10)");

        server.ResizeTopLevel(screen.Handle, 500, 350);
        _ = await XTestWire.WaitForAsync(() => server.Screen!.Snapshot.Width == 500 ? screen : null);
        Assert.AreEqual(350, server.Screen!.Snapshot.Height, "修改屏幕窗口尺寸应同步到服务端");

        host.Detach();
        XTestWire.PumpUi();
        Assert.IsEmpty(host.Windows);
        client.Dispose();
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
    });

    /// <summary>
    /// 按会话分出来的显示(F1)关掉屏幕窗口:不停整个 X Server,而是请求只收掉这个会话的显示(SessionDisplayCloseRequested);
    /// 没有程序连着时直接请求,有程序连着时先确认(带会话的来历与程序数),用户取消就什么都不做。
    /// </summary>
    [TestMethod]
    public Task SessionScreenWindow_Close_AsksToCloseOnlyThatSessionsDisplay_ConfirmingWhenProgramsAreConnected() =>
        HeadlessUi.RunOnUiAsync(async ui =>
    {
        WowUIXServerHost host = new();
        host.UseWindowMode(XServerWindowModes.Windowed);
        host.UseSessionLabel("alice@a:22");
        int requested = 0;
        host.SessionDisplayCloseRequested += (_, _) => requested++;
        List<(string Label, int Clients)> asked = [];
        bool answer = false;
        host.ConfirmCloseSessionDisplay = (_, label, clients) =>
        {
            asked.Add((label, clients));
            return Task.FromResult(answer);
        };
        await using X11Server server = new(new X11ServerOptions
        {
            ListenTcp = false,
            UnixSocketPath = "",
            Rootful = true,
            ScreenWidth = 400,
            ScreenHeight = 300,
        }, host);
        await host.AttachAsync(server, CancellationToken.None);
        XNativeWindow screen = await XTestWire.WaitForAsync(() => host.Windows.SingleOrDefault());
        Assert.Contains("alice@a:22", host.ScreenTitle(server), "屏幕窗口的标题写会话的来历");

        await host.CloseScreenAsync(screen.Handle);
        Assert.AreEqual(1, requested);
        Assert.IsEmpty(asked, "没有程序连着:不问");

        (InMemoryDuplexStream serverSide, InMemoryDuplexStream client) = InMemoryTransport.CreatePair();
        Task serve = server.ServeAsync(serverSide, isLocal: true);
        XTestWire wire = await XTestWire.ConnectAsync(client);
        _ = await wire.SyncAsync();

        await host.CloseScreenAsync(screen.Handle);
        Assert.HasCount(1, asked);
        Assert.AreEqual(("alice@a:22", 1), asked[0]);
        Assert.AreEqual(1, requested, "用户取消:不收");

        answer = true;
        await host.CloseScreenAsync(screen.Handle);
        Assert.HasCount(2, asked);
        Assert.AreEqual(2, requested, "用户确认后应发出关闭会话显示请求");

        host.Detach();
        XTestWire.PumpUi();
        client.Dispose();
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
    });
}
