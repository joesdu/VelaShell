using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Tests;

public sealed partial class ChatPanelViewUiTests
{
    private static string CommandJobJson(string taskId, string state, int exitCode, double durationSeconds, string outputText = "")
    {
        DateTimeOffset started = new(2026, 12, 25, 15, 0, 0, TimeSpan.Zero);
        DateTimeOffset completed = started.AddSeconds(durationSeconds);
        string escaped = outputText.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
        return $$"""
        {"taskId":"{{taskId}}","sessionId":"s1","state":"{{state}}","exitCode":{{exitCode}},"CreatedAt":"{{started:O}}","StartedAt":"{{started:O}}","CompletedAt":"{{completed:O}}","output":[{"Text":"{{escaped}}"}],"nextCursor":1}
        """;
    }

    [TestMethod]
    public Task ChatPanelView_ToolGroupsInterleavedProseAndProcessFoldMatchAvalonia() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        int baseline = host.Arena.ActiveCount;
        host.Mount(panel, 440, 760);

        var msg = new ChatPanelView.MessageItem
        {
            Id = "assistant-9steps",
            IsUser = false,
            Author = "gpt-6.2",
            IsStreaming = true
        };
        panel.ActiveConversation.Messages.Add(msg);

        // Step 0: Narrative 1
        ChatPanelView.AppendAssistantText(msg, "Checking server-side SSH disconnect mechanisms.");

        // Step 1..4: Four consecutive run_command calls with stray whitespace between calls
        panel.AddAssistantToolCall(msg, "c1", "run_command", """{"command":"sshd -T -C user=root,addr=192.168.124.1,host=demo,lport=22 | grep -i timeout"}""");
        panel.CompleteAssistantToolCall(msg, "c1", CommandJobJson("t1", "Failed", 1, 0.3, "no match"));
        ChatPanelView.AppendAssistantText(msg, "\n  "); // Must NOT split tool group!
        panel.AddAssistantToolCall(msg, "c2", "run_command", """{"command":"grep -RInE 'TMOUT|ClientAlive|ChannelTimeout' /etc/profile /etc/ssh"}""");
        panel.CompleteAssistantToolCall(msg, "c2", CommandJobJson("t2", "Succeeded", 0, 0.7, "/etc/profile:88:TMOUT=180"));
        panel.AddAssistantToolCall(msg, "c3", "run_command", """{"command":"systemctl --no-pager --full status fail2ban"}""");
        panel.AddAssistantToolCall(msg, "c4", "run_command", """{"command":"firewall-cmd --list-all --zone=public 2>&1"}""");
        panel.SetMode(ChatMode.Agent);
        host.Pump(440, 760);

        // While running & unsealed: group shows header + Peek=2 latest cards (c3 & c4)
        Assert.AreEqual(1, CountNodesByClass(host.Arena, panel.RootNode, "ai-tool-group-head"),
            "4 consecutive tool calls must be grouped into a single ToolGroup despite stray whitespace.");
        Assert.AreEqual(2, CountNodesByClass(host.Arena, panel.RootNode, "arc-toolcall-header"),
            "Running unsealed ToolGroup must peek only the latest 2 cards.");

        panel.CompleteAssistantToolCall(msg, "c3", CommandJobJson("t3", "Succeeded", 0, 0.5, "inactive"));
        panel.CompleteAssistantToolCall(msg, "c4", CommandJobJson("t4", "Succeeded", 0, 1.1, "public"));

        // Narrative 2 seals Tool Group 1
        ChatPanelView.AppendAssistantText(msg, "Found TMOUT=180 in /etc/profile. Inspecting surrounding lines.");
        panel.SetMode(ChatMode.Agent);
        host.Pump(440, 760);
        Assert.AreEqual(0, CountNodesByClass(host.Arena, panel.RootNode, "arc-toolcall-header"),
            "Once prose starts, the previous ToolGroup must seal and collapse to its header row.");

        // Step 5: Single read_remote_file (not grouped -> no group header)
        string longFile = string.Join('\n', Enumerable.Range(70, 40).Select(i => $"{i}  line content {i}"));
        panel.AddAssistantToolCall(msg, "c5", "read_remote_file", """{"path":"/etc/profile","offset":78,"limit":18,"sessionId":"38c4f42a-24e1"}""");
        panel.CompleteAssistantToolCall(msg, "c5", longFile);

        // Narrative 3
        ChatPanelView.AppendAssistantText(msg, "Confirmed TMOUT=180. Updating /etc/profile to TMOUT=0.");

        // Step 6..8: Tool Group 2 (2 run_command + 1 patch_remote_file with diff)
        panel.AddAssistantToolCall(msg, "c6", "run_command", """{"command":"cp /etc/profile /etc/profile.bak"}""");
        panel.CompleteAssistantToolCall(msg, "c6", CommandJobJson("t6", "Succeeded", 0, 0.2));
        panel.AddAssistantToolCall(msg, "c7", "patch_remote_file", """{"path":"/etc/profile","oldText":"TMOUT=180\nexport TMOUT","newText":"TMOUT=0\nexport TMOUT"}""");
        panel.CompleteAssistantToolCall(msg, "c7", "Patched /etc/profile");
        panel.AddAssistantToolCall(msg, "c8", "run_command", """{"command":"grep TMOUT /etc/profile"}""");
        panel.CompleteAssistantToolCall(msg, "c8", CommandJobJson("t8", "Succeeded", 0, 0.2, "TMOUT=0"));

        // Narrative 4 + Step 9 single write_terminal
        ChatPanelView.AppendAssistantText(msg, "Unsetting TMOUT in the current interactive shell.");
        panel.AddAssistantToolCall(msg, "c9", "write_terminal", """{"sessionId":"38c4f42a-24e1","text":"unset TMOUT\n"}""");
        panel.CompleteAssistantToolCall(msg, "c9", "Sent");

        // Final conclusion prose outside ProcessFold
        ChatPanelView.AppendAssistantText(msg, "Root cause confirmed and fixed: TMOUT=180 in /etc/profile has been changed to TMOUT=0.");

        // Finish turn -> must fold all 9 operations + intermediate prose into ProcessFold!
        panel.FinishAssistantMessage(msg, cancelled: false, TimeSpan.FromSeconds(197));
        msg.IsStreaming = false;
        panel.SetMode(ChatMode.Agent);
        host.Pump(440, 760);

        Assert.IsNotNull(msg.ProcessFold, "Completed multi-tool turn with conclusion must fold into ProcessFold.");
        Assert.AreEqual(9, msg.ProcessFold!.Actions);
        Assert.IsFalse(msg.ProcessFold.Expanded, "ProcessFold must start collapsed by default.");
        Assert.AreEqual(1, CountNodesByClass(host.Arena, panel.RootNode, "ai-proc-head"));
        Assert.AreEqual(0, CountNodesByClass(host.Arena, panel.RootNode, "ai-proc-body"),
            "Collapsed ProcessFold must hide its body.");
        Assert.AreEqual(0, CountNodesByClass(host.Arena, panel.RootNode, "ai-tool-group-head"),
            "Tool groups inside collapsed ProcessFold must not render until expanded.");

        string headerText = host.Arena.GetText(FindNodeByClass(host.Arena, panel.RootNode, "ai-chat-msg-author")) ?? "";
        Assert.Contains("9", headerText, "Assistant header must display total step count.");
        string procText = host.Arena.GetText(FindNodeByClass(host.Arena, panel.RootNode, "ai-proc-title")) ?? "";
        Assert.Contains("9", procText);
        Assert.Contains("3m 17s", procText);

        // Expand ProcessFold
        NodeId procHead = FindNodeByClass(host.Arena, panel.RootNode, "ai-proc-head");
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, procHead));
        host.Pump(440, 760);

        Assert.IsTrue(msg.ProcessFold.Expanded);
        Assert.AreEqual(1, CountNodesByClass(host.Arena, panel.RootNode, "ai-proc-body"));
        List<NodeId> groupHeads = [.. Nodes(host.Arena, panel.RootNode)
            .Where(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-tool-group-head")))];
        Assert.HasCount(2, groupHeads, "Expanded ProcessFold must contain the two grouped tool blocks.");
        // Single cards read_remote_file and write_terminal render directly without group headers
        Assert.AreEqual(2, CountNodesByClass(host.Arena, panel.RootNode, "arc-toolcall-header"));

        // Expand Tool Group 1 (4 run_command calls)
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, groupHeads[0]));
        host.Pump(440, 760);
        Assert.AreEqual(6, CountNodesByClass(host.Arena, panel.RootNode, "arc-toolcall-header"),
            "Expanding 4-item group must show its 4 sub-rows plus the 2 standalone cards.");

        // Verify warning exit code metadata and zero right-edge overflow inside narrow 440px panel
        string[] allTexts = [.. Nodes(host.Arena, panel.RootNode).Select(n => host.Arena.GetText(n) ?? "").Where(s => s.Length > 0)];
        Assert.IsTrue(allTexts.Any(t => t.Contains("1 · 0.3s", StringComparison.Ordinal)), "Failed command must display exit code 1 and elapsed time.");
        Assert.IsTrue(allTexts.Any(t => t.Contains("0 · 0.7s", StringComparison.Ordinal)), "Succeeded command must display exit code 0 and elapsed time.");

        NodeId firstCardHeader = Nodes(host.Arena, panel.RootNode)
            .First(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("arc-toolcall-header")));
        LayoutRect cardHeadBox = host.Arena.GetBoxModel(firstCardHeader).BorderBox;
        NodeId firstChevron = Nodes(host.Arena, firstCardHeader)
            .First(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-tool-chevron")));
        LayoutRect chevronBox = host.Arena.GetBoxModel(firstChevron).BorderBox;
        Assert.IsLessThanOrEqualTo(cardHeadBox.X + cardHeadBox.Width + 1f, chevronBox.X + chevronBox.Width,
            "Long command summary must truncate cleanly without pushing status/chevron outside the card.");

        // Expand read_remote_file (5th visible card header: 4 from group1 + read_remote_file)
        NodeId readFileHeader = Nodes(host.Arena, panel.RootNode)
            .Where(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("arc-toolcall-header")))
            .ElementAt(4);
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, readFileHeader));
        host.Pump(440, 760);
        NodeId detailsBody = FindNodeByClass(host.Arena, panel.RootNode, "arc-toolcall-body");
        Assert.IsFalse(detailsBody.IsNone);
        Assert.IsLessThanOrEqualTo(240f, host.Arena.GetBoxModel(detailsBody).BorderBox.Height,
            "Expanded long tool output must cap cleanly via ArcScrollArea MaxHeightPx=220.");
        Assert.AreEqual(1, CountNodesByClass(host.Arena, detailsBody, "ai-tool-sep"),
            "Expanded card with both args and result must render divider between them.");

        // Expand Tool Group 2 and expand patch_remote_file to verify inline diff + open-in-tab button
        groupHeads = [.. Nodes(host.Arena, panel.RootNode)
            .Where(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-tool-group-head")))];
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, groupHeads[1]));
        host.Pump(440, 760);
        ChatPanelView.ToolCallItem patchTool = msg.ToolCalls.Single(t => t.Name == "patch_remote_file");
        panel.ToggleToolExpanded(patchTool);
        host.Pump(440, 760);
        Assert.IsGreaterThan(0, CountNodesByClass(host.Arena, panel.RootNode, "ai-tool-diff-line-add"));
        Assert.IsGreaterThan(0, CountNodesByClass(host.Arena, panel.RootNode, "ai-tool-diff-line-rem"));
        Assert.AreEqual(1, CountNodesByClass(host.Arena, panel.RootNode, "ai-tool-open-tab"));

        // Collapse ProcessFold back to 1 line
        procHead = FindNodeByClass(host.Arena, panel.RootNode, "ai-proc-head");
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, procHead));
        host.Pump(440, 760);
        Assert.IsFalse(msg.ProcessFold.Expanded);
        Assert.AreEqual(0, CountNodesByClass(host.Arena, panel.RootNode, "ai-proc-body"));

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel, baseline);
    }, 440, 760);

    [TestMethod]
    public Task ChatPanelView_ProcessFoldEdgeCasesAndStandaloneTools() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        host.Mount(panel, 440, 720);

        // 1. Cancelled turn must NOT fold
        var cancelledMsg = new ChatPanelView.MessageItem { Id = "m-cancel", IsUser = false, Author = "m" };
        panel.AddAssistantToolCall(cancelledMsg, "a1", "run_command", """{"command":"ls"}""");
        panel.CompleteAssistantToolCall(cancelledMsg, "a1", CommandJobJson("x1", "Succeeded", 0, 0.1));
        panel.AddAssistantToolCall(cancelledMsg, "a2", "run_command", """{"command":"pwd"}""");
        panel.CompleteAssistantToolCall(cancelledMsg, "a2", CommandJobJson("x2", "Succeeded", 0, 0.1));
        ChatPanelView.AppendAssistantText(cancelledMsg, "Partial answer.");
        panel.FinishAssistantMessage(cancelledMsg, cancelled: true, TimeSpan.FromSeconds(2));
        Assert.IsNull(cancelledMsg.ProcessFold, "Cancelled turns must remain unfolded.");
        Assert.IsTrue(cancelledMsg.Cancelled);

        // 2. Single tool call must NOT fold
        var singleMsg = new ChatPanelView.MessageItem { Id = "m-single", IsUser = false, Author = "m" };
        panel.AddAssistantToolCall(singleMsg, "b1", "read_remote_file", """{"path":"/etc/hosts"}""");
        panel.CompleteAssistantToolCall(singleMsg, "b1", "127.0.0.1 localhost");
        ChatPanelView.AppendAssistantText(singleMsg, "Done reading.");
        panel.FinishAssistantMessage(singleMsg, cancelled: false, TimeSpan.FromSeconds(1));
        Assert.IsNull(singleMsg.ProcessFold, "Single tool call must not fold into ProcessFold.");

        // 3. Multi-tool without trailing conclusion must NOT fold
        var noConclusion = new ChatPanelView.MessageItem { Id = "m-noconc", IsUser = false, Author = "m" };
        panel.AddAssistantToolCall(noConclusion, "d1", "run_command", """{"command":"a"}""");
        panel.CompleteAssistantToolCall(noConclusion, "d1", CommandJobJson("y1", "Succeeded", 0, 0.1));
        panel.AddAssistantToolCall(noConclusion, "d2", "run_command", """{"command":"b"}""");
        panel.CompleteAssistantToolCall(noConclusion, "d2", CommandJobJson("y2", "Succeeded", 0, 0.1));
        panel.FinishAssistantMessage(noConclusion, cancelled: false, TimeSpan.FromSeconds(1));
        Assert.IsNull(noConclusion.ProcessFold, "Turn without conclusion text after tools must not fold.");

        // 4. Standalone transfer tool never enters ToolGroup
        var transferMsg = new ChatPanelView.MessageItem { Id = "m-xfer", IsUser = false, Author = "m" };
        panel.AddAssistantToolCall(transferMsg, "e1", "run_command", """{"command":"ls"}""");
        panel.AddAssistantToolCall(transferMsg, "e2", "upload_local_file", """{"localPath":"a.bin","remotePath":"/tmp/a.bin"}""");
        panel.AddAssistantToolCall(transferMsg, "e3", "run_command", """{"command":"stat /tmp/a.bin"}""");
        Assert.AreEqual(ChatPanelView.TimelineEntryKind.StandaloneTool, transferMsg.Timeline[1].Kind);
        Assert.IsTrue(transferMsg.Timeline[0].Group!.Sealed, "Standalone tool must seal preceding ToolGroup.");

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    }, 440, 720);

    [TestMethod]
    public Task ChatPanelView_HistoryReloadRestoresToolGroupsCommandExitAndProcessFold() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var history = new ChatHistoryStore(context);
        await history.InitAsync();
        string convId = ChatHistoryStore.NewConversationId();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await history.AppendAsync(convId, now, 0, "user", "Check SSH timeout");
        await history.AppendAsync(convId, now, 1, "assistant", "Updated TMOUT to 0.");
        var meta = new ChatTurnMeta(
            "gpt-6.2",
            ElapsedMs: 12_500,
            Thinking: "Let me check /etc/profile and sshd config.",
            ThinkingMs: 1_800,
            Tools:
            [
                new ChatToolCall("run_command", """{"command":"sshd -T"}""", CommandJobJson("h1", "Failed", 1, 0.4, "err")),
                new ChatToolCall("patch_local_file", """{"path":"a.conf","oldText":"A=1","newText":"A=0"}""", "ok")
            ]);
        await history.AppendMetaAsync(convId, 1, meta);

        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        host.Mount(panel, 440, 720);
        await panel.LoadHistoryAsync(convId);
        host.Pump(440, 720);

        Assert.HasCount(2, panel.VisibleMessages);
        ChatPanelView.MessageItem restored = panel.VisibleMessages[1];
        Assert.IsNotNull(restored.ProcessFold, "Reloaded multi-tool turn must restore ProcessFold.");
        Assert.AreEqual(2, restored.ProcessFold!.Actions);
        Assert.IsFalse(restored.ProcessFold.Expanded);
        Assert.IsTrue(restored.ToolCalls.First().IsFailed, "Exit code 1 must be restored as failed/attention.");
        Assert.IsNotNull(restored.ToolCalls.Last().ResolveDiff(), "Patch tool arguments must restore inline diff.");

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    }, 440, 720);

    [TestMethod]
    public Task ChatPanelView_UserBubbleRendersMarkdownAndFileReferenceChip() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var panel = new ChatPanelView(context, new AiSettingsStore(context));
        int baseline = host.Arena.ActiveCount;

        string userMarkdown = """
            Check #/etc/profile and this unit:
            ```conf
            [Unit]
            Description=PolarDB-X
            ```
            Why does `TMOUT=180` fail?
            """;
        panel.ActiveConversation.Messages.Add(new ChatPanelView.MessageItem
        {
            Id = "user-md-1",
            IsUser = true,
            Author = "You",
            Content = userMarkdown
        });

        host.Mount(panel, 440, 760);
        host.Pump(440, 760);

        // User bubble renders file reference chip + Markdown codeblock card (not raw ```conf text)
        Assert.AreEqual(1, CountNodesByClass(host.Arena, panel.RootNode, "ai-chat-ref-chip"),
            "User message with #/etc/profile must render a file reference chip.");
        NodeId userMsg = FindNodeByClass(host.Arena, panel.RootNode, "ai-chat-msg-user");
        Assert.IsFalse(userMsg.IsNone);
        NodeId userCodeBlock = FindNodeByClass(host.Arena, userMsg, "md-codeblock");
        Assert.IsFalse(userCodeBlock.IsNone, "User message fenced code block must render as a Markdown codeblock card.");
        Assert.AreEqual(1f, host.Arena.GetLayoutSpec(userCodeBlock).Border.Top, 0.1f);
        NodeId userCodeHeader = FindNodeByClass(host.Arena, userCodeBlock, "md-codeblock-header");
        Assert.IsTrue(host.Arena.GetLayoutSpec(userCodeHeader).IsFlexRow, "User code block header must stay horizontal.");

        // Composer delegates Markdown highlighting to WowUI 0.1.12 ArcTextarea + VelaShell reference decorator
        NodeId inputNode = Nodes(host.Arena, panel.RootNode).Single(n => host.Arena.GetTag(n) == ElementTag.Input);
        panel.OnInputChanged("# Question\nCheck `mysqld_safe` in #/etc/profile with @imagegen \n```bash\necho hi\n```");
        host.Pump(440, 760);

        WowUI.Rendering.Abstractions.TextParagraphStyle? inputTs = host.Session.Pipeline.GetNodeTextStyle(inputNode);
        Assert.IsNotNull(inputTs?.Spans);
        Assert.IsTrue(inputTs!.Spans!.Any(s => s.Text == "# Question" && s.FontWeight == 700));
        Assert.IsTrue(inputTs.Spans.Any(s => s.Text == "`mysqld_safe`" && s.BackgroundRgba != 0u));
        Assert.IsTrue(inputTs.Spans.Any(s => s.Text == "#/etc/profile" && s.BackgroundRgba != 0u));
        Assert.IsTrue(inputTs.Spans.Any(s => s.Text == "@imagegen" && s.BackgroundRgba != 0u));
        Assert.IsTrue(inputTs.Spans.Any(s => s.Text == "echo hi"));

        panel.OnInputChanged("");
        host.Pump(440, 760);
        Assert.IsNull(host.Session.Pipeline.GetNodeTextStyle(inputNode));

        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel, baseline);
    }, 440, 760);
}
