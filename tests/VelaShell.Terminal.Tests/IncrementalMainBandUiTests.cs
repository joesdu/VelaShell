using System.Text;
using VelaShell.Terminal.Rendering;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 主屏 4 行 <see cref="NodeBoundaryFlags.RepaintBoundary" /> 增量分带、选区局部更新、
/// 焦点仅刷新叠加层以及 <see cref="NodeBoundaryFlags.RelayoutBoundary" /> 宿主布局隔离回归。
/// </summary>
[TestClass]
[TestCategory("IncrementalMainBands")]
public class IncrementalMainBandUiTests
{
    [TestMethod]
    public void MainScreen_SingleLineKeystroke_ReusesUnchangedMainBands_AndIsolatesHostLayout()
    {
        var arena = new NodeArena();
        var scheduler = new ReactiveScheduler();
        var layout = new FlexLayoutEngine();
        var backend = new HeadlessRenderBackend();
        var pipeline = new RenderFramePipeline(arena, scheduler, layout, backend);

        NodeId desktopRoot = arena.CreateNode(ElementTag.Root, "DesktopRoot");
        StyleResolver.SetInlineStyle(arena, desktopRoot, new StyleDeclaration { Width = 960f, Height = 540f });

        // 在宿主窗口中添加若干外围兄弟容器，验证终端打字不会把 DirtyFlags.Layout 冒泡到外围窗口。
        for (int i = 0; i < 20; i++)
        {
            NodeId chrome = arena.CreateNode(ElementTag.Div, $"Chrome_{i}");
            StyleResolver.SetInlineStyle(arena, chrome, new StyleDeclaration { Width = 960f, Height = 2f });
            arena.AppendChild(desktopRoot, chrome);
        }

        NodeId termHost = arena.CreateNode(ElementTag.Div, "TermHost");
        StyleResolver.SetInlineStyle(arena, termHost, new StyleDeclaration { Width = 960f, Height = 500f, FlexGrow = 1f });
        arena.AppendChild(desktopRoot, termHost);
        pipeline.StyleRecalcHook = () => StyleResolver.ResolveDirtyTree(arena, desktopRoot);

        using var terminal = new VelaTerminalControl
        {
            ShowLineNumber = true,
            ShowLineTimestamp = true,
            CursorBlink = false,
        };
        terminal.Mount(arena, termHost);
        terminal.AttachPipeline(pipeline, scalingProvider: () => 1.0);

        _ = pipeline.TickFrame(desktopRoot, 960f, 540f, 1f);
        if (pipeline.NeedsFrame(desktopRoot, 960f, 540f, 1f))
        {
            _ = pipeline.TickFrame(desktopRoot, 960f, 540f, 1f);
        }

        Assert.AreNotEqual(
            NodeBoundaryFlags.None,
            arena.GetBoundaries(terminal.RootNode) & NodeBoundaryFlags.RelayoutBoundary,
            "终端根节点必须具备 RelayoutBoundary 以阻断内部更新冒泡到主窗口。");

        var sb = new StringBuilder();
        for (int r = 0; r < 20; r++)
        {
            sb.Append($"\e[32mhost-{r:D2}\e[0m:~$ echo row-{r}\r\n");
        }
        sb.Append("prompt$ ");
        terminal.Feed(Encoding.UTF8.GetBytes(sb.ToString()));
        _ = pipeline.TickFrame(desktopRoot, 960f, 540f, 1f);
        if (pipeline.NeedsFrame(desktopRoot, 960f, 540f, 1f))
        {
            _ = pipeline.TickFrame(desktopRoot, 960f, 540f, 1f);
        }

        int syncBefore = terminal.MainRowSyncCountForTest;
        terminal.Feed("x"u8);
        FrameMetrics keystrokeMetrics = pipeline.TickFrame(desktopRoot, 960f, 540f, 1f);
        int syncDelta = terminal.MainRowSyncCountForTest - syncBefore;

        Assert.AreEqual(1, syncDelta, "单行输入应当仅重建发生变化的 1 行，其余 20+ 行全部经快照命中跳过。");
        Assert.IsLessThan(15, keystrokeMetrics.NodesLaidOut, "终端单字更新不得触发外围窗口整树重排。");
    }

    [TestMethod]
    public void FocusChange_RefreshesCursorOverlayOnly_WithoutRebuildingBody()
    {
        using TerminalTestHost host = TerminalTestHost.Create(new VelaTerminalControl(), 640f, 360f);
        host.FeedText("hello world\r\nsecond line");

        int bodyBefore = host.Control.BodyRenderCountForTest;
        int overlayBefore = host.Control.OverlayRenderCountForTest;

        host.Control.Focus();
        host.TickSingleFrame();

        Assert.AreEqual(bodyBefore, host.Control.BodyRenderCountForTest, "聚焦终端只需刷新光标叠加层，不应重绘全部正文行。");
        Assert.IsGreaterThan(overlayBefore, host.Control.OverlayRenderCountForTest);

        int overlayFocused = host.Control.OverlayRenderCountForTest;
        host.Control.Blur();
        host.TickSingleFrame();

        Assert.AreEqual(bodyBefore, host.Control.BodyRenderCountForTest, "失焦终端同样不应重绘全部正文行。");
        Assert.IsGreaterThan(overlayFocused, host.Control.OverlayRenderCountForTest);
    }

    [TestMethod]
    public void SelectionDrag_IncrementallyUpdatesChangedBand_AndPreservesExactBackgroundRectCount()
    {
        var control = new VelaTerminalControl
        {
            ShowLineNumber = false,
            ShowLineTimestamp = false,
            ShowFoldMarker = false,
            CursorBlink = false,
        };
        using TerminalTestHost host = TerminalTestHost.Create(control, 640f, 360f);
        host.FeedText("\e[41mheader\e[0m\r\nline1\r\nline2\r\nline3\r\nline4\r\nline5 select target text\r\nline6");

        Assert.AreEqual(1, control.BackgroundRectCountForTest);

        (float startX, float startY) = host.CellPoint(5, 2);
        (float midX, float midY) = host.CellPoint(5, 8);
        (float endX, float endY) = host.CellPoint(5, 14);

        host.PointerDown(startX, startY);
        host.PointerMove(midX, midY);
        host.RenderFrame();
        Assert.AreEqual(2, control.BackgroundRectCountForTest, "第 0 行红底 + 第 5 行选区应合计 2 个背景矩形。");

        int syncBefore = control.MainRowSyncCountForTest;
        host.PointerMove(endX, endY);
        host.TickSingleFrame();
        int syncDelta = control.MainRowSyncCountForTest - syncBefore;

        Assert.AreEqual(1, syncDelta, "同行选区拖拽应当仅重建选区所在的 1 行，跳过所有未受影响行。");
        Assert.AreEqual(2, control.BackgroundRectCountForTest, "跳过未变化行后仍须精确累计其已缓存的背景矩形数。");
        host.PointerUp(endX, endY);
    }
}
