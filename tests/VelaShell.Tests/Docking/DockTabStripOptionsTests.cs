using VelaShell.Converters;
using VelaShell.Docking.Model;

namespace VelaShell.Tests.Docking;

/// <summary>
/// 标签条默认位置与按窗格覆写。控件布局见 <c>DockWorkspaceWowUiTests</c>。
/// 另有溢出判定的取轴:横排比宽度、纵排比高度。
/// </summary>
[TestClass]
[TestCategory("Docking")]
public sealed class DockTabStripOptionsTests
{
    [TestMethod]
    public void DefaultTabsPosition_DefaultsTop_AndNotifiesOnlyOnRealChanges()
    {
        var workspace = new DockWorkspace();
        Assert.AreEqual(DockTabsPosition.Top, workspace.DefaultTabsPosition);
        Assert.AreEqual(DockTabsPosition.Top, workspace.PrimaryGroup.TabsPosition);
        Assert.IsFalse(workspace.PrimaryGroup.HasCustomTabsPosition);
        List<string?> changed = [];
        List<string?> groupChanged = [];
        workspace.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        workspace.PrimaryGroup.PropertyChanged += (_, e) => groupChanged.Add(e.PropertyName);

        workspace.DefaultTabsPosition = DockTabsPosition.Left;
        workspace.DefaultTabsPosition = DockTabsPosition.Left;

        Assert.AreSequenceEqual([nameof(DockWorkspace.DefaultTabsPosition)], changed.ToArray());
        Assert.AreSequenceEqual([nameof(DockGroup.TabsPosition)], groupChanged.ToArray());
        Assert.AreEqual(DockTabsPosition.Left, workspace.PrimaryGroup.TabsPosition);
        Assert.IsFalse(workspace.PrimaryGroup.HasCustomTabsPosition);
    }

    [TestMethod]
    public void OverflowConverter_MeasuresAlongTheAxisTheTabsRunOn()
    {
        // 横排:内容比视口宽才算溢出;同样的尺寸放到纵排条上,比的是高度。
        Assert.IsTrue(TabStripOverflowConverter.IsOverflowing(900, 35, 600, 35, DockTabsPosition.Top));
        Assert.IsTrue(TabStripOverflowConverter.IsOverflowing(900, 35, 600, 35, DockTabsPosition.Bottom));
        Assert.IsFalse(TabStripOverflowConverter.IsOverflowing(150, 800, 150, 300, DockTabsPosition.Bottom));
        Assert.IsFalse(TabStripOverflowConverter.IsOverflowing(900, 35, 600, 35, DockTabsPosition.Left));
        // 纵排:内容宽度永远等于视口宽度 —— 只比宽度的旧判定在这里永远是 false。
        Assert.IsTrue(TabStripOverflowConverter.IsOverflowing(150, 800, 150, 300, DockTabsPosition.Left));
        Assert.IsTrue(TabStripOverflowConverter.IsOverflowing(150, 800, 150, 300, DockTabsPosition.Right));
        Assert.IsFalse(TabStripOverflowConverter.IsOverflowing(150, 800, 150, 300, DockTabsPosition.Top));
        Assert.IsFalse(TabStripOverflowConverter.IsOverflowing(600.4, 35, 600, 35, DockTabsPosition.Top), "0.5px 容差");
        Assert.IsTrue(TabStripOverflowConverter.IsOverflowing(601, 600));
        Assert.IsFalse(TabStripOverflowConverter.IsOverflowing(600.4, 600), "单轴重载同样保留 0.5px 容差");
    }

    [TestMethod]
    public void SplitPane_InheritsDefault_AndPreviewPreservesOverridesUntilMatchingCommit()
    {
        var workspace = new DockWorkspace { DefaultTabsPosition = DockTabsPosition.Right };
        var a = new StubDoc("a");
        var b = new StubDoc("b");
        workspace.AddDocument(a);
        workspace.AddDocument(b);
        DockGroup first = workspace.PrimaryGroup;
        first.TabsPosition = DockTabsPosition.Left;
        workspace.SplitDocument(b, DockOrientation.Horizontal);
        DockGroup second = workspace.FindGroup(b)!;
        Assert.AreEqual(DockTabsPosition.Right, second.TabsPosition);
        Assert.IsFalse(second.HasCustomTabsPosition);

        workspace.SetDefaultTabsPosition(DockTabsPosition.Left);
        Assert.IsTrue(first.HasCustomTabsPosition, "预览经过同一边时不清理按窗格覆写");
        Assert.AreEqual(DockTabsPosition.Left, second.TabsPosition);
        workspace.SetDefaultTabsPosition(DockTabsPosition.Bottom);
        Assert.AreEqual(DockTabsPosition.Left, first.TabsPosition);
        Assert.AreEqual(DockTabsPosition.Bottom, second.TabsPosition);

        workspace.SetDefaultTabsPosition(DockTabsPosition.Left);
        workspace.SetDefaultTabsPosition(DockTabsPosition.Left, clearMatchingOverrides: true);
        Assert.IsFalse(first.HasCustomTabsPosition);
        workspace.DefaultTabsPosition = DockTabsPosition.Top;
        Assert.AreEqual(DockTabsPosition.Top, first.TabsPosition);
        Assert.AreEqual(DockTabsPosition.Top, second.TabsPosition);
    }

    private sealed class StubDoc : DockDocument
    {
        public StubDoc(string title) => Title = title;
    }
}
