using System.Globalization;
using Avalonia;
using VelaShell.Converters;
using VelaShell.Docking.Model;

namespace VelaShell.Tests.Docking;

/// <summary>
/// 标签条的工作区级开关:默认标签栏位置(顶部 / 底部 / 左侧 / 右侧)。
/// 停靠层负责通知并同步到未单独覆写的窗格(含新拆分出的窗格),摆法由 <c>DockGroupControl</c>
/// 按各组生效位置重排(见 <c>DockTabStripPlacementUiTests</c>)。
/// 另有溢出判定的取轴:横排(顶 / 底)比宽度、纵排(左 / 右)比高度。
/// </summary>
[TestClass]
[TestCategory("Docking")]
public sealed class DockTabStripOptionsTests
{
    [TestMethod]
    public void DefaultTabsPosition_DefaultsTop_AndNotifiesOnlyOnRealChanges()
    {
        var workspace = new DockWorkspace();
        Assert.AreEqual(DockTabsPosition.Top, workspace.DefaultTabsPosition, "出厂在顶部");
        Assert.AreEqual(DockTabsPosition.Top, workspace.PrimaryGroup.TabsPosition);
        Assert.IsFalse(workspace.PrimaryGroup.HasCustomTabsPosition);
        List<string?> workspaceChanged = [];
        List<string?> groupChanged = [];
        workspace.PropertyChanged += (_, e) => workspaceChanged.Add(e.PropertyName);
        workspace.PrimaryGroup.PropertyChanged += (_, e) => groupChanged.Add(e.PropertyName);

        workspace.DefaultTabsPosition = DockTabsPosition.Left;
        workspace.DefaultTabsPosition = DockTabsPosition.Left;

        Assert.AreSequenceEqual([nameof(DockWorkspace.DefaultTabsPosition)], workspaceChanged.ToArray(), "只在值真的变了时通知一次");
        Assert.AreSequenceEqual([nameof(DockGroup.TabsPosition)], groupChanged.ToArray(), "未单独覆写的窗格同步收到 TabsPosition 变更");
        Assert.AreEqual(DockTabsPosition.Left, workspace.PrimaryGroup.TabsPosition);
        Assert.IsFalse(workspace.PrimaryGroup.HasCustomTabsPosition);
    }

    [TestMethod]
    public void OverflowConverter_MeasuresAlongTheAxisTheTabsRunOn()
    {
        // 横排(顶部 / 底部):内容比视口宽才算溢出;同样的尺寸放到纵排条上,比的是高度。
        Assert.IsTrue(Overflowing(new Size(900, 35), new Size(600, 35), DockTabsPosition.Top));
        Assert.IsTrue(Overflowing(new Size(900, 35), new Size(600, 35), DockTabsPosition.Bottom));
        Assert.IsFalse(Overflowing(new Size(900, 35), new Size(600, 35), DockTabsPosition.Left));
        // 纵排(左侧 / 右侧):内容宽度永远等于视口宽度 —— 只比宽度的旧判定在这里永远是 false。
        Assert.IsTrue(Overflowing(new Size(150, 800), new Size(150, 300), DockTabsPosition.Left));
        Assert.IsTrue(Overflowing(new Size(150, 800), new Size(150, 300), DockTabsPosition.Right));
        Assert.IsFalse(Overflowing(new Size(150, 800), new Size(150, 300), DockTabsPosition.Top));
        Assert.IsFalse(Overflowing(new Size(150, 800), new Size(150, 300), DockTabsPosition.Bottom));
        Assert.IsFalse(Overflowing(new Size(600.4, 35), new Size(600, 35), DockTabsPosition.Top), "0.5px 容差");
        Assert.IsFalse((bool)TabStripOverflowConverter.Instance.Convert(
                           [new Size(900, 35), new Size(600, 35)], typeof(bool), null, CultureInfo.InvariantCulture),
                       "输入不全(绑定还没就位)时不出现");
    }

    private static bool Overflowing(Size extent, Size viewport, DockTabsPosition position) =>
        (bool)TabStripOverflowConverter.Instance.Convert([extent, viewport, position], typeof(bool), null,
                                                        CultureInfo.InvariantCulture);

    [TestMethod]
    public void DefaultTabsPosition_DoesNotTouchPerPaneOverrides_AndClearsMatchingOverrideOnCommit()
    {
        var workspace = new DockWorkspace();
        var doc1 = new StubDoc("a");
        var doc2 = new StubDoc("b");
        workspace.AddDocument(doc1);
        workspace.AddDocument(doc2);
        workspace.SplitDocument(doc2, DockOrientation.Horizontal);
        DockGroup first = workspace.FindGroup(doc1)!;
        DockGroup second = workspace.FindGroup(doc2)!;
        first.TabsPosition = DockTabsPosition.Left;

        // 预览切换经过 Left 与 Right,不能抹掉按窗格单独挑的 Left(取消时才能原样回滚)。
        workspace.SetDefaultTabsPosition(DockTabsPosition.Left, clearMatchingOverrides: false);
        Assert.IsTrue(first.HasCustomTabsPosition, "预览阶段不清理按窗格覆写");
        Assert.AreEqual(DockTabsPosition.Left, second.TabsPosition, "未覆写的窗格随预览一起变");

        workspace.SetDefaultTabsPosition(DockTabsPosition.Right, clearMatchingOverrides: false);
        Assert.AreEqual(DockTabsPosition.Left, first.TabsPosition, "单独覆写的窗格保持 Left,不被全局默认改写");
        Assert.AreEqual(DockTabsPosition.Right, second.TabsPosition);

        // 保存设置并确认新默认就是 Left:与新默认重合的覆写恢复为跟随默认,此后改默认会一起动。
        workspace.SetDefaultTabsPosition(DockTabsPosition.Left, clearMatchingOverrides: true);
        Assert.IsFalse(first.HasCustomTabsPosition, "保存时与新默认一致的冗余覆写应归零");
        workspace.SetDefaultTabsPosition(DockTabsPosition.Bottom, clearMatchingOverrides: false);
        Assert.AreEqual(DockTabsPosition.Bottom, first.TabsPosition);
        Assert.AreEqual(DockTabsPosition.Bottom, second.TabsPosition);
    }

    [TestMethod]
    public void SplitPane_InheritsWorkspaceDefaultTabsPosition()
    {
        var workspace = new DockWorkspace { DefaultTabsPosition = DockTabsPosition.Left };
        var doc1 = new StubDoc("a");
        var doc2 = new StubDoc("b");
        workspace.AddDocument(doc1);
        workspace.AddDocument(doc2);

        workspace.SplitDocument(doc2, DockOrientation.Horizontal);

        DockGroup splitGroup = workspace.FindGroup(doc2)!;
        Assert.AreEqual(DockTabsPosition.Left, splitGroup.TabsPosition, "新拆分出来的窗格沿用工作区默认标签栏位置");
        Assert.IsFalse(splitGroup.HasCustomTabsPosition);

        workspace.DefaultTabsPosition = DockTabsPosition.Right;
        Assert.AreEqual(DockTabsPosition.Right, splitGroup.TabsPosition, "新窗格未覆写,随后仍跟随工作区默认");
    }

    private sealed class StubDoc : DockDocument
    {
        public StubDoc(string title) => Title = title;
    }
}
