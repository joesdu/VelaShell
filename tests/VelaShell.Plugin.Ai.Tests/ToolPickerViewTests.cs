using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Style;
using static VelaShell.Plugin.Ai.Ui.ToolPickerView;

namespace VelaShell.Plugin.Ai.Tests;

[TestClass]
[TestCategory("Plugins")]
public sealed class ToolPickerViewTests
{
    [TestMethod]
    [DataRow(880, 630, "zh-CN")]
    [DataRow(650, 460, "en-US")]
    public void LongCatalog_OnlyListScrollsAndSearchExpandsMatches(int width, int height, string locale) => WowUiHeadlessHost.Run(host =>
    {
        using var context = new TestPluginContext();
        var picker = host.Mount(new ToolPickerView(context, new AiSettings(), new Loc(locale), () => Task.CompletedTask, _ => { }), width, height);
        var arena = host.Arena;
        NodeId Find(string css) => Nodes(arena, picker.RootNode).Single(n => arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern(css)));
        var search = arena.GetBoxModel(Find("ai-tp-search")).BorderBox;
        var scroll = Find("ai-tp-scroll");
        var list = arena.GetBoxModel(scroll).BorderBox;
        Assert.IsTrue(search.Height >= 28 && search.Y >= arena.GetBoxModel(Find("ai-tp-desc")).BorderBox.Bottom);
        Assert.IsTrue(list.Y >= search.Bottom && list.Bottom <= arena.GetBoxModel(Find("ai-tp-status")).BorderBox.Y);
        Assert.IsGreaterThan(0f, LayoutStyleTable.GetScrollState(arena, scroll).MaxScrollY);
        Assert.IsFalse(picker.Rows.Any(r => r.Kind == RowKind.Tool));
        var input = host.Session.Input;
        input.OnPointerDown(search.X + 40, search.Y + 12);
        input.OnPointerUp(search.X + 40, search.Y + 12);
        input.OnTextInput("list_saved_sessions");
        host.Pump(width, height);
        Assert.AreEqual("list_saved_sessions", picker.SearchQuery);
        Assert.AreEqual("list_saved_sessions", picker.Rows.Single(r => r.Kind == RowKind.Tool).Title);
        Assert.IsTrue(picker.Rows.Single(r => r.Kind == RowKind.Group).Expanded);
        Assert.IsTrue(Nodes(arena, picker.RootNode).Any(n => arena.GetText(n) == "list_saved_sessions"));
        Assert.AreEqual(search, arena.GetBoxModel(Find("ai-tp-search")).BorderBox);
        host.UnmountAndAssertZeroLeaks(picker);
    }, width, height);

    [TestMethod]
    public void GroupAndChildSwitches_UpdateCountsWithoutFoldingOrChangingOtherGroups() => WowUiHeadlessHost.Run(host =>
    {
        using var context = new TestPluginContext();
        var settings = new AiSettings();
        int saves = 0;
        int baseline = host.Arena.ActiveCount;
        var picker = host.Mount(new ToolPickerView(context, settings, new Loc("zh-CN"), () => { saves++; return Task.CompletedTask; }, _ => { }));
        var arena = host.Arena;
        void ClickRow(string title, bool toggle)
        {
            var node = Nodes(arena, picker.RootNode).First(n => arena.GetText(n) == title);
            while (!node.IsNone && !arena.GetClassAtoms(node).Contains(CssAtomRegistry.Intern("ai-tp-row")))
                node = arena.GetTopology(node).Parent;
            Assert.IsFalse(node.IsNone);
            var box = arena.GetBoxModel(node).BorderBox;
            float x = toggle ? box.Right - 22 : box.X + 55;
            host.Session.Input.OnPointerDown(x, box.Y + box.Height / 2);
            host.Session.Input.OnPointerUp(x, box.Y + box.Height / 2);
            host.Pump();
        }
        var group = picker.Rows.Single(r => r.Key == "builtin:Session");
        ClickRow(group.Title, false);
        var children = picker.Rows.Where(r => r.Kind == RowKind.Tool).ToArray();
        Assert.IsTrue(children.Length > 1);
        ClickRow("list_sessions", true);
        Assert.AreEqual("list_sessions", settings.DisabledBuiltinTools);
        Assert.IsNull(picker.Rows.Single(r => r.Key == group.Key).Enabled);
        Assert.IsTrue(Nodes(arena, picker.RootNode).Any(n => arena.GetText(n) == $"{children.Length - 1}/{children.Length}"));
        ClickRow(group.Title, true);
        Assert.AreEqual("", settings.DisabledBuiltinTools);
        ClickRow(group.Title, true);
        Assert.IsTrue(ParseNameSet(settings.DisabledBuiltinTools).SetEquals(children.Select(r => r.Title)));
        Assert.AreEqual(3, saves);
        Assert.IsTrue(picker.Rows.Single(r => r.Key == group.Key).Expanded);
        Assert.AreEqual(new Loc("zh-CN").F("ToolsSelected", AgentToolbox.Catalog.Count - children.Length), picker.StatusLine);
        host.UnmountAndAssertZeroLeaks(picker, baseline);
    });

    [TestMethod]
    public void Mcp_SeparateServerAndToolSwitchesAndKeepUnloadedServersVisible() => WowUiHeadlessHost.Run(host =>
    {
        using var context = new TestPluginContext();
        var server = new McpServerConfig { Name = "Alpha", Enabled = false, KnownTools = [new McpToolInfo { Name = "logs", ReadOnly = true }] };
        var settings = new AiSettings { McpServers = [server, new McpServerConfig { Name = "Beta" }] };
        var loc = new Loc("en-US");
        int notifications = 0;
        string? edited = null;
        var picker = host.Mount(new ToolPickerView(context, settings, loc, () => Task.CompletedTask, id => edited = id,
            () => { notifications++; return Task.CompletedTask; }));
        void Click(string label)
        {
            var node = Nodes(host.Arena, picker.RootNode).First(n => host.Arena.GetText(n) == label);
            host.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, node));
            host.Pump();
        }
        Click(loc["ToolsBuiltin"]);
        Click("Beta");
        Assert.AreEqual(loc["ToolsNotLoaded"], picker.Rows.Single(r => r.Kind == RowKind.Hint).Title);
        Click("Alpha");
        var tool = picker.Rows.Single(r => r.Kind == RowKind.Tool);
        Assert.IsTrue(tool.ReadOnly);
        picker.ToggleRow(tool.Key, false);
        picker.ToggleRow("mcp:" + server.Id, true);
        host.Pump();
        Assert.AreEqual("logs", server.DisabledTools);
        Assert.IsTrue(server.Enabled);
        Assert.AreEqual(1, notifications);
        Assert.AreEqual("0/1", picker.Rows.Single(r => r.Title == "Alpha").Count);
        Click(loc["McpServers"]);
        Click("Alpha");
        Assert.AreEqual(server.Id, edited);
        host.UnmountAndAssertZeroLeaks(picker);
    });

    private static IEnumerable<NodeId> Nodes(NodeArena arena, NodeId root)
    {
        for (var n = arena.GetTopology(root).FirstChild; !n.IsNone; n = arena.GetTopology(n).NextSibling)
        {
            yield return n;
            foreach (var child in Nodes(arena, n)) yield return child;
        }
    }
}
