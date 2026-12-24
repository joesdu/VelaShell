using System.Text;
using VelaShell.PluginSdk.TerminalView;
using VelaShell.Services.Plugins;
using VelaShell.Tests.TestSupport;

namespace VelaShell.Tests.Services;

/// <summary>
/// 插件终端视图的输入合批。
/// </summary>
/// <remarks>
/// 读循环一次最多读 16KB,一条刷屏命令会在几十毫秒里产出上百块。原先每块都
/// <c>Post</c> 一次 —— 上百次跨线程调度,每次唤醒一轮 UI 调度器。
/// 合批是对的,但合批最容易出的错是<b>顺序</b>:UTF-8 与转义序列都经不起乱序。
/// </remarks>
[TestClass]
[TestCategory("PluginTerminal")]
public sealed class PluginTerminalFeedBatchingTests
{
    /// <summary>后台线程连着喂很多小块,合批之后内容与顺序都要原样。</summary>
    [TestMethod]
    public void ManySmallFeedsFromABackgroundThread_ArriveInOrder()
    {
        HeadlessUi.RunOnUi(_ =>
        {
            using IPluginTerminalView view = CreateView();

            // 200 个小块,合起来是一段可辨认的文本(会在 120 列上回绕成若干行)。
            var expected = new StringBuilder();
            Task.Run(() =>
            {
                for (int i = 0; i < 200; i++)
                {
                    string piece = $"[{i:000}]";
                    expected.Append(piece);
                    view.Feed(Encoding.UTF8.GetBytes(piece));
                }
            }).GetAwaiter().GetResult();

            PumpUntil(() => Flatten(view).Contains("[199]", StringComparison.Ordinal));

            Assert.Contains(expected.ToString(), Flatten(view), "合批之后内容或顺序对不上了。");
        });
    }

    /// <summary>
    /// 后台攒着的还没喂进去,此时在 UI 线程上直接喂 —— 新的这段不能插到前面去。
    /// </summary>
    [TestMethod]
    public void AFeedOnTheUiThread_DoesNotJumpAheadOfQueuedBytes()
    {
        HeadlessUi.RunOnUi(_ =>
        {
            using IPluginTerminalView view = CreateView();

            // 从后台线程入队(此刻只是攒着,Post 还没跑到 —— 我们就在 UI 线程上,没让出去过)。
            Task.Run(() => view.Feed("FIRST"u8.ToArray())).GetAwaiter().GetResult();
            // 紧接着在 UI 线程上直接喂。
            view.Feed("SECOND"u8.ToArray());

            PumpUntil(() => Flatten(view).Contains("SECOND", StringComparison.Ordinal));

            string text = Flatten(view);
            int first = text.IndexOf("FIRST", StringComparison.Ordinal);
            int second = text.IndexOf("SECOND", StringComparison.Ordinal);
            Assert.IsGreaterThanOrEqualTo(0, first, "先入队的那段丢了。");
            Assert.IsLessThan(second, first, "UI 线程上喂的那段插到了先入队的前面。");
        });
    }

    /// <summary>释放之后不再喂进任何东西。</summary>
    [TestMethod]
    public void AfterDispose_NothingMoreIsFed()
    {
        HeadlessUi.RunOnUi(_ =>
        {
            IPluginTerminalView view = CreateView();
            Task.Run(() => view.Feed("queued-but-never-shown"u8.ToArray())).GetAwaiter().GetResult();
            view.Dispose();

            // 泵几轮,让那次可能已经排上的刷新有机会跑。
            for (int i = 0; i < 20; i++)
            {
                XTestWire.PumpUi();
            }
        });
    }

    private static IPluginTerminalView CreateView() =>
        new PluginTerminalViewApi(() => null).Create(new TerminalViewOptions { FollowHostAppearance = false });

    private static string Flatten(IPluginTerminalView view) =>
        view.GetText(200).Replace("\n", "", StringComparison.Ordinal);

    private static void PumpUntil(Func<bool> done)
    {
        for (int i = 0; i < 2_000 && !done(); i++)
        {
            XTestWire.PumpUi();
            if (!done())
            {
                Thread.Sleep(1);
            }
        }
        XTestWire.PumpUi();
        Assert.IsTrue(done(), "等待的条件没能在超时内成立。");
    }
}
