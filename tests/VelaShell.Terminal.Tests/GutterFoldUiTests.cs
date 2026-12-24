using VelaShell.Terminal.Rendering;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 侧栏折叠与右键菜单的 WowUI 端到端测试。
/// </summary>
[TestClass]
[TestCategory("GutterFoldUi")]
public class GutterFoldUiTests
{
    [TestMethod]
    public void RealPointerClick_InFoldColumn_FoldsAndExpands()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { ShowFoldMarker = true }, 480f, 320f);
        host.FeedText("L0\r\nL1\r\nL2\r\nL3\r\nL4\r\nL5");

        Assert.IsGreaterThan(0, host.Control.CellHeightForTest, "渲染后应有有效的单元格高度。");
        Assert.AreEqual(0, host.Control.FoldCountForTest);

        GutterLayout gutter = host.Control.GutterForTest;
        float x = (float)(gutter.FoldLeft + 2);
        float y = (float)(3 * host.Control.CellHeightForTest + 2);
        Assert.IsTrue(gutter.IsFoldColumnHit(x));

        host.Click(x, y);
        Assert.AreEqual(1, host.Control.FoldCountForTest, "在折叠列点击应产生一个折叠区域。");

        host.RenderFrame();
        host.Click(x, 2f);
        Assert.AreEqual(0, host.Control.FoldCountForTest, "点击折叠头应展开（折叠数归零）。");
    }

    [TestMethod]
    public void RealPointerClick_OnBlankRowBelowOutput_DoesNotFold()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { ShowFoldMarker = true }, 480f, 320f);
        host.FeedText("L0\r\nL1\r\nL2\r\nL3\r\nL4\r\nL5");

        GutterLayout gutter = host.Control.GutterForTest;
        Assert.IsTrue(host.Control.IsFoldTargetRow(3), "有内容的行应可作为折叠目标。");
        Assert.IsFalse(host.Control.IsFoldTargetRow(10), "输出之下的空白行不得作为折叠目标。");

        float x = (float)(gutter.FoldLeft + 2);
        float y = (float)(10 * host.Control.CellHeightForTest + 2);
        Assert.IsTrue(gutter.IsFoldColumnHit(x));
        host.Click(x, y);

        Assert.AreEqual(0, host.Control.FoldCountForTest, "点击空白行的折叠列不得产生折叠。");
    }

    [TestMethod]
    public void GutterContextMenu_HasFiveToggles_ReflectingCurrentState()
    {
        using var control = new VelaTerminalControl { ShowLineNumber = true, ShowFoldGuideLine = true };
        GutterContextMenuModel menu = control.BuildGutterContextMenu();
        Assert.HasCount(5, menu.Items, "菜单应含 5 个部件开关（行号/时间戳/分隔线/折叠标记/空白）。");

        Assert.IsTrue(menu.Items[0].IsChecked, "行号已开，菜单项应为勾选态。");
        Assert.IsFalse(menu.Items[1].IsChecked, "时间戳未开，菜单项应为未勾选态。");
        Assert.IsTrue(menu.Items[2].IsChecked, "分隔线已开，菜单项应为勾选态。");
        Assert.IsFalse(menu.Items[3].IsChecked, "分隔线与折叠是两个开关：只开线时折叠项不勾。");
    }

    [TestMethod]
    public void GutterContextMenu_ClickingGuideLine_TogglesOnlyGuideLine_AndReportsIt()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { ShowFoldMarker = true }, 480f, 320f);
        bool? reportedFold = null, reportedLine = null;
        host.Control.GutterOptionsChanged += (_, _, fold, _, line) =>
        {
            reportedFold = fold;
            reportedLine = line;
        };

        GutterContextMenuModel menu = host.Control.BuildGutterContextMenu();
        menu.Items[2].Invoke();

        Assert.IsTrue(host.Control.ShowFoldGuideLine, "点「分隔线」应打开分隔线。");
        Assert.IsTrue(host.Control.ShowFoldMarker, "折叠开关不受影响。");
        Assert.IsTrue(reportedLine, "上报的分隔线状态应为开。");
        Assert.IsTrue(reportedFold, "上报的折叠状态应保持原样。");
    }

    [TestMethod]
    public void GutterContextMenu_ClickingItem_TogglesOption()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { ShowLineNumber = true }, 480f, 320f);
        GutterContextMenuModel menu = host.Control.BuildGutterContextMenu();
        menu.Items[0].Invoke();

        Assert.IsFalse(host.Control.ShowLineNumber, "点击「行号」菜单项应关闭行号。");
    }

    [TestMethod]
    public void GutterContextMenu_RendersCheckInToggleColumn_NotAsHeaderText()
    {
        using var control = new VelaTerminalControl { ShowLineNumber = true };
        GutterContextMenuModel menu = control.BuildGutterContextMenu();

        foreach (GutterMenuItem item in menu.Items)
        {
            Assert.AreEqual(GutterMenuItemKind.Toggle, item.Kind, "菜单项应是复选型。");
            Assert.AreEqual(item.Header.Trim(), item.Header, "Header 不应含用于占位/勾号的空白前缀。");
            Assert.IsFalse(item.Header.Contains('✔'), "勾号应由勾选列渲染，不应拼进 Header。");
        }
    }

    [TestMethod]
    public void GutterContextMenu_ClickingSameItemTwice_TogglesOptionBackAndForth()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { ShowLineNumber = true }, 480f, 320f);
        GutterContextMenuModel menu = host.Control.BuildGutterContextMenu();
        GutterMenuItem item = menu.Items[0];
        Assert.IsTrue(item.StaysOpenOnClick);

        item.Invoke();
        Assert.IsFalse(host.Control.ShowLineNumber, "第一次点击应关闭行号。");

        item.Invoke();
        Assert.IsTrue(host.Control.ShowLineNumber, "菜单不关闭，再点同一项应重新打开行号。");
    }

    [TestMethod]
    public void RightClickInGutter_RaisesGutterContextMenuRequested()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { ShowLineNumber = true }, 480f, 320f);
        host.FeedText("L0\r\nL1\r\n");
        GutterContextMenuModel? raised = null;
        host.Control.GutterContextMenuRequested += model => raised = model;

        host.PointerDown(4f, 4f, button: 2);

        Assert.IsNotNull(raised);
        Assert.HasCount(5, raised.Items);
    }

    [TestMethod]
    public void RealPointerClick_OutsideFoldColumn_DoesNotFold()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { ShowFoldMarker = true }, 480f, 320f);
        host.FeedText("L0\r\nL1\r\nL2\r\nL3");

        GutterLayout gutter = host.Control.GutterForTest;
        host.Click((float)(gutter.TotalWidth + 40), (float)(2 * host.Control.CellHeightForTest + 2));

        Assert.AreEqual(0, host.Control.FoldCountForTest, "正文区域点击不应折叠。");
    }

    [TestMethod]
    public void RealPointerClick_InBlankGap_DoesNotFold()
    {
        using var host = TerminalTestHost.Create(
            new VelaTerminalControl { ShowFoldMarker = true, ShowFoldGuideLine = true, GutterBlank = true }, 480f, 320f);
        host.FeedText("L0\r\nL1\r\nL2\r\nL3\r\nL4\r\nL5");

        GutterLayout gutter = host.Control.GutterForTest;
        float x = (float)(gutter.FoldLeft + gutter.FoldWidth + GutterLayout.BlankPixels / 2);
        Assert.IsTrue(gutter.ContainsX(x), "点在侧栏的空白里。");
        host.Click(x, (float)(3 * host.Control.CellHeightForTest + 2));

        Assert.AreEqual(0, host.Control.FoldCountForTest, "空白不是折叠列，点它不应折叠。");
    }

    [TestMethod]
    public void RealPointerClick_GuideLineOnly_DoesNotFold()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { ShowFoldGuideLine = true }, 480f, 320f);
        host.FeedText("L0\r\nL1\r\nL2\r\nL3\r\nL4\r\nL5");

        GutterLayout gutter = host.Control.GutterForTest;
        Assert.IsGreaterThan(0, gutter.FoldWidth, "只开分隔线，这一列照样占位。");
        host.Click((float)(gutter.FoldLeft + gutter.FoldWidth / 2), (float)(3 * host.Control.CellHeightForTest + 2));

        Assert.AreEqual(0, host.Control.FoldCountForTest, "没开折叠，点分隔线不应折叠。");
    }

    [TestMethod]
    public void TurningFoldOff_WithGuideLineOn_ExpandsExistingFolds()
    {
        using var host = TerminalTestHost.Create(
            new VelaTerminalControl { ShowFoldMarker = true, ShowFoldGuideLine = true }, 480f, 320f);
        host.FeedText("L0\r\nL1\r\nL2\r\nL3\r\nL4\r\nL5");

        GutterLayout gutter = host.Control.GutterForTest;
        host.Click((float)(gutter.FoldLeft + 2), (float)(3 * host.Control.CellHeightForTest + 2));
        Assert.AreEqual(1, host.Control.FoldCountForTest, "前提：先折出一个区域。");

        double widthBefore = host.Control.GutterForTest.TotalWidth;
        host.Control.ShowFoldMarker = false;
        host.RenderFrame();

        Assert.AreEqual(widthBefore, host.Control.GutterForTest.TotalWidth, "分隔线开着，关折叠不改侧栏宽度。");
        Assert.AreEqual(0, host.Control.FoldCountForTest, "关掉折叠应展开已有的折叠。");
    }
}
