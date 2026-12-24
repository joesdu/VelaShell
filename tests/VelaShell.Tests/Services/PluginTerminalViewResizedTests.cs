using VelaShell.PluginSdk.TerminalView;
using VelaShell.Services.Plugins;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;

namespace VelaShell.Tests.Services;

/// <summary>
/// 插件终端视图的 <see cref="IPluginTerminalView.Resized" />。
/// </summary>
/// <remarks>
/// 控件事件改成带像素的 <c>PtySize</c> 之后,SDK 的契约仍是 <c>Action&lt;int, int&gt;</c>(不动 SDK),
/// 中间隔着一层适配。适配最容易坏的是<b>退订</b>:每次现包一个 lambda 挂上去,<c>-=</c> 就永远摘不掉,
/// 插件关了面板还在收回调。
/// </remarks>
[TestClass]
[TestCategory("PluginTerminal")]
public sealed class PluginTerminalViewResizedTests
{
    [TestMethod]
    public void Resized_ReportsColumnsAndRows_AndStopsAfterUnsubscribe()
    {
        HeadlessUi.RunOnUi(ui =>
        {
            using IPluginTerminalView view = new PluginTerminalViewApi(() => null)
                .Create(new TerminalViewOptions { FollowHostAppearance = false });
            var control = (VelaTerminalControl)view.Control;
            ui.Mount(control);
            control.SetSize(900f, 400f);
            _ = ui.RenderFrame();

            var reported = new List<(int Columns, int Rows)>();
            void OnResized(int columns, int rows) => reported.Add((columns, rows));
            view.Resized += OnResized;

            control.SetSize(1300f, 400f);
            _ = ui.RenderFrame();

            Assert.IsNotEmpty(reported, "窗口变宽后插件应当收到新尺寸。");
            Assert.AreEqual((view.Columns, view.Rows), reported[^1]);

            view.Resized -= OnResized;
            int before = reported.Count;
            control.SetSize(700f, 400f);
            _ = ui.RenderFrame();

            Assert.HasCount(before, reported, "退订之后不该再收到回调。");
        }, width: 1400, height: 600);
    }
}
