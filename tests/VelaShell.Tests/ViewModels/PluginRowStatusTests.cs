using VelaShell.Infrastructure.Plugins;
using VelaShell.PluginSdk.Ui;
using VelaShell.ViewModels;

namespace VelaShell.Tests.ViewModels;

/// <summary>插件管理页一行上的「插件自己报的状态」:着色只看此刻还作数的那句,上次留下的一律灰显、没有按钮。</summary>
[TestClass]
[TestCategory("Plugins")]
public class PluginRowStatusTests
{
    private static PluginRowViewModel Row(PluginStatusSnapshot? status) =>
        new(new PluginDescriptor { Directory = "plugin" }, false) { PluginStatus = status };

    [TestMethod]
    [DataRow(PluginStatusLevel.Normal, true, false, false, false)]
    [DataRow(PluginStatusLevel.Warning, true, true, false, false)]
    [DataRow(PluginStatusLevel.Error, true, false, true, false)]
    [DataRow(PluginStatusLevel.Error, false, false, false, true)]
    public void ColourFollowsTheLevelOnlyWhileLive(PluginStatusLevel level, bool live, bool warning, bool error, bool stale)
    {
        PluginRowViewModel row = Row(new("索引 80%", level, live));

        Assert.IsTrue(row.HasPluginStatus);
        Assert.AreEqual("索引 80%", row.PluginStatusText);
        Assert.AreEqual(warning, row.IsPluginStatusWarning);
        Assert.AreEqual(error, row.IsPluginStatusError);
        Assert.AreEqual(stale, row.IsPluginStatusStale);
        Assert.IsFalse(row.HasPluginStatusAction);
        Assert.IsFalse(row.CanRunPluginStatusAction);
    }

    [TestMethod]
    public void ButtonIsDisabledWhileItsActionRuns_AndUnchangedStatusesRaiseNothing()
    {
        PluginRowViewModel row = Row(null);
        Assert.IsFalse(row.HasPluginStatus);
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        row.PluginStatus = new("未登录", PluginStatusLevel.Normal, true, "登录", Revision: 1);
        Assert.IsTrue(row.HasPluginStatusAction);
        Assert.IsTrue(row.CanRunPluginStatusAction);
        Assert.AreEqual("登录", row.PluginStatusActionText);
        Assert.Contains(nameof(PluginRowViewModel.PluginStatusText), raised);

        row.PluginStatus = new("未登录", PluginStatusLevel.Normal, true, "登录", IsActionRunning: true, Revision: 1);
        Assert.IsTrue(row.HasPluginStatusAction);
        Assert.IsFalse(row.CanRunPluginStatusAction);

        raised.Clear();
        row.PluginStatus = new("未登录", PluginStatusLevel.Normal, true, "登录", IsActionRunning: true, Revision: 1);
        Assert.IsEmpty(raised);
    }
}
