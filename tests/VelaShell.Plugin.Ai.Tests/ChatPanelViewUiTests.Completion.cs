using System.Text;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Sessions;
using VelaShell.PluginSdk.Testing;
using WowUI.Controls;
using WowUI.Core;

namespace VelaShell.Plugin.Ai.Tests;

public sealed partial class ChatPanelViewUiTests
{
    private static void TypeIntoInput(WowUiHeadlessHost host, NodeId inputNode, string text, float width = 440f, float height = 760f)
    {
        PortalOverlayManager.TryGetForArena(host.Arena)?.FocusManager?.Focus(inputNode);
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.TextInput, inputNode) { Text = text });
        host.Pump(width, height);
    }

    private static void PressKeyOnInput(WowUiHeadlessHost host, NodeId inputNode, VirtualKey key, KeyModifiers modifiers = KeyModifiers.None, float width = 440f, float height = 760f)
    {
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, inputNode)
        {
            KeyCode = (ushort)key,
            Modifiers = modifiers
        });
        host.Pump(width, height);
    }

    [TestMethod]
    public Task ChatPanelView_AtMentionPickerOpensNavigatesAcceptsAndBlockDeletes() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        int baseline = host.Arena.ActiveCount;
        host.Mount(panel, 440, 760);
        host.Pump(440, 760);

        NodeId inputNode = Nodes(host.Arena, panel.RootNode).Single(n => host.Arena.GetTag(n) == ElementTag.Input);

        // Typing '@' opens the image tools mention picker immediately
        TypeIntoInput(host, inputNode, "@");
        Assert.IsTrue(panel.IsCompletionPickerOpen, "Typing '@' must open the completion picker.");
        Assert.HasCount(2, panel.CompletionRows, "Agent mode '@' picker must list @imagegen and @imageedit.");
        Assert.AreEqual(1, CountNodesByClass(host.Arena, panel.RootNode, "ai-chat-picker"));
        Assert.AreEqual(2, CountNodesByClass(host.Arena, panel.RootNode, "ai-chat-picker-row"));
        Assert.AreEqual(0, panel.CompletionSelectedIndex);

        // Down arrow moves selection to @imageedit; Enter accepts and inserts "@imageedit "
        PressKeyOnInput(host, inputNode, VirtualKey.Down);
        Assert.AreEqual(1, panel.CompletionSelectedIndex);
        PressKeyOnInput(host, inputNode, VirtualKey.Enter);
        Assert.IsFalse(panel.IsCompletionPickerOpen, "Accepting an '@' mention must close the picker.");
        Assert.AreEqual("@imageedit ", panel.InputText);

        // Atomic Backspace deletes the completed "@imageedit " block in a single keypress
        PressKeyOnInput(host, inputNode, VirtualKey.Backspace);
        Assert.AreEqual("", panel.InputText, "Backspace after completed @imageedit must delete the entire mention atomically.");

        // Typing '@gen' filters to @imagegen and Escape dismisses without clearing text
        TypeIntoInput(host, inputNode, "@gen");
        Assert.IsTrue(panel.IsCompletionPickerOpen);
        Assert.HasCount(1, panel.CompletionRows);
        Assert.Contains("@imagegen", panel.CompletionRows[0].Label);
        PressKeyOnInput(host, inputNode, VirtualKey.Escape);
        Assert.IsFalse(panel.IsCompletionPickerOpen, "Escape must dismiss the completion picker.");
        Assert.AreEqual("@gen", panel.InputText);

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel, baseline);
    }, 440, 760);

    [TestMethod]
    public Task ChatPanelView_HashRemoteFilePickerListsDrillsDownAndBlockDeletes() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        SessionInfo session = context.FakeSessions.AddConnected(host: "10.0.0.10", username: "root");
        string cwd = (await context.RemoteFs.GetWorkingDirectoryAsync(session.SessionId)).TrimEnd('/');
        context.FakeRemoteFs.AddDirectory(session.SessionId, $"{cwd}/configs");
        context.FakeRemoteFs.AddFile(session.SessionId, $"{cwd}/deploy.sh", Encoding.UTF8.GetBytes("#!/bin/sh\n"));
        context.FakeRemoteFs.AddFile(session.SessionId, $"{cwd}/configs/app.conf", Encoding.UTF8.GetBytes("port=8080\n"));

        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        int baseline = host.Arena.ActiveCount;
        host.Mount(panel, 440, 760);
        await host.PumpUntilAsync(() => panel.SessionNavItems.Any(s => s.SessionId == session.SessionId));
        panel.SwitchConversation(session.SessionId);
        host.Pump(440, 760);

        NodeId inputNode = Nodes(host.Arena, panel.RootNode).Single(n => host.Arena.GetTag(n) == ElementTag.Input);

        // Typing '#' in a connected SSH session lists remote working directory entries (directories first)
        TypeIntoInput(host, inputNode, "#");
        await host.PumpUntilAsync(() => panel.IsCompletionPickerOpen && panel.CompletionRows.Count >= 2, timeoutMs: 3000);
        Assert.AreEqual("configs/", panel.CompletionRows[0].Label);
        Assert.AreEqual("deploy.sh", panel.CompletionRows[1].Label);

        // Accepting a directory drills down immediately without waiting for debounce
        PressKeyOnInput(host, inputNode, VirtualKey.Tab);
        await host.PumpUntilAsync(() => panel.CompletionRows.Any(r => r.Label == "app.conf"), timeoutMs: 3000);
        Assert.AreEqual($"#{cwd}/configs/", panel.InputText);
        Assert.IsTrue(panel.IsCompletionPickerOpen, "Drilling into a directory must keep the file picker open.");

        // Clicking the file row inserts the full path with trailing space and closes the picker
        NodeId rowNode = FindNodeByClass(host.Arena, panel.RootNode, "ai-chat-picker-row");
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, rowNode));
        host.Pump(440, 760);
        Assert.IsFalse(panel.IsCompletionPickerOpen);
        Assert.AreEqual($"#{cwd}/configs/app.conf ", panel.InputText);

        // Atomic Backspace removes the whole completed file reference in one keystroke
        PressKeyOnInput(host, inputNode, VirtualKey.Backspace);
        Assert.AreEqual("", panel.InputText);

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel, baseline);
    }, 440, 760);

    [TestMethod]
    public Task ChatPanelView_HashLocalWorkspacePickerDrillsDownAndQuotesSpaces() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        string wsDir = Path.Combine(context.DataDirectory, "demo-ws");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "notes file.md"), "# demo");

        var store = new AiSettingsStore(context);
        var ws = new LocalWorkspace { Id = "ws1", Name = "DemoWS", RootPath = wsDir, AllowRead = true, AllowWrite = true };
        await store.SaveAsync(new AiSettings
        {
            LocalWorkspaces = [ws],
            LocalDefaultWorkspaceId = ws.Id
        });

        var panel = new ChatPanelView(context, store);
        int baseline = host.Arena.ActiveCount;
        host.Mount(panel, 440, 760);
        await host.PumpUntilAsync(() => panel.Settings.LocalDefaultWorkspaceId == ws.Id);

        NodeId inputNode = Nodes(host.Arena, panel.RootNode).Single(n => host.Arena.GetTag(n) == ElementTag.Input);
        TypeIntoInput(host, inputNode, "#");
        await host.PumpUntilAsync(() => panel.IsCompletionPickerOpen && panel.CompletionRows.Count == 1, timeoutMs: 2000);
        Assert.AreEqual("DemoWS/", panel.CompletionRows[0].Label);

        // Accept workspace root -> drills down to list "notes file.md"
        PressKeyOnInput(host, inputNode, VirtualKey.Enter);
        await host.PumpUntilAsync(() => panel.CompletionRows.Any(r => r.Label == "notes file.md"), timeoutMs: 2000);
        Assert.AreEqual("#local://ws1/", panel.InputText);

        // Accept filename with space -> quotes as #"local://ws1/notes file.md" 
        PressKeyOnInput(host, inputNode, VirtualKey.Enter);
        Assert.IsFalse(panel.IsCompletionPickerOpen);
        Assert.AreEqual("#\"local://ws1/notes file.md\" ", panel.InputText);

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel, baseline);
    }, 440, 760);

    [TestMethod]
    public Task ChatPanelView_SlashCommandPickerCompletesAndExecutesLocalCommands() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        int baseline = host.Arena.ActiveCount;
        host.Mount(panel, 440, 760);
        host.Pump(440, 760);

        NodeId inputNode = Nodes(host.Arena, panel.RootNode).Single(n => host.Arena.GetTag(n) == ElementTag.Input);

        // Typing '/' opens slash command picker with /clear, /resume, /help
        TypeIntoInput(host, inputNode, "/");
        Assert.IsTrue(panel.IsCompletionPickerOpen);
        Assert.IsTrue(panel.CompletionRows.Any(r => r.Label == "/clear"));
        Assert.IsTrue(panel.CompletionRows.Any(r => r.Label == "/resume"));
        Assert.IsTrue(panel.CompletionRows.Any(r => r.Label == "/help"));

        // Filter to '/he' and accept with Tab
        TypeIntoInput(host, inputNode, "he");
        Assert.HasCount(1, panel.CompletionRows);
        Assert.AreEqual("/help", panel.CompletionRows[0].Label);
        PressKeyOnInput(host, inputNode, VirtualKey.Tab);
        Assert.IsFalse(panel.IsCompletionPickerOpen);
        Assert.AreEqual("/help ", panel.InputText);

        // Running /help executes locally and shows supported commands in StatusText
        await panel.SendAsync(panel.InputText);
        host.Pump(440, 760);
        Assert.AreEqual("", panel.InputText);
        Assert.Contains("/clear", panel.StatusText);
        Assert.Contains("/resume", panel.StatusText);

        // Running /clear clears current conversation locally
        panel.ActiveConversation.Messages.Add(new ChatPanelView.MessageItem
        {
            Id = "u1",
            IsUser = true,
            Author = "You",
            Content = "hi"
        });
        await panel.SendAsync("/clear");
        host.Pump(440, 760);
        Assert.IsEmpty(panel.VisibleMessages);

        // Expanding @imagegen directive works for model prompt
        string expanded = ChatPanelView.ExpandImageMentions("Draw a diagram @imagegen", out bool mentioned);
        Assert.IsTrue(mentioned);
        Assert.Contains("generate_image", expanded);

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel, baseline);
    }, 440, 760);
}
