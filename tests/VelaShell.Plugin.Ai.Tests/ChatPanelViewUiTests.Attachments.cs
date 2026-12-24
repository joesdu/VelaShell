using System.Text.Json;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;
using WowUI.Core;
using WowUI.Platform.Abstractions;

namespace VelaShell.Plugin.Ai.Tests;

public sealed partial class ChatPanelViewUiTests
{
    private const string PixelPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    private static void DropFiles(WowUiHeadlessHost host, ChatPanelView panel, params DroppedFile[] files)
    {
        NodeId input = Nodes(host.Arena, panel.RootNode).Single(id => host.Arena.GetTag(id) == ElementTag.Input);
        var data = DragDataTransfer.CreateExternalFiles(files);
        var over = new RoutedEvent(EventKind.DragOver, input) { DataTransfer = data };
        host.Arena.DispatchEvent(over);
        Assert.IsTrue(over.IsDefaultPrevented);
        Assert.AreEqual(DragDropEffect.Copy, data.DropEffect);
        host.Arena.DispatchEvent(new RoutedEvent(EventKind.Drop, input) { DataTransfer = data });
        host.Pump();
    }

    private static string[] SentImageUrls(string json)
    {
        using JsonDocument request = JsonDocument.Parse(json);
        return [.. request.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "user" && m.GetProperty("content").ValueKind == JsonValueKind.Array)
            .SelectMany(m => m.GetProperty("content").EnumerateArray())
            .Where(c => c.GetProperty("type").GetString() == "image_url")
            .Select(c => c.GetProperty("image_url").GetProperty("url").GetString() ?? "")];
    }

    [TestMethod]
    public Task Attachments_PickerFreezesFilesAndOnlyExplicitSendIncludesBytes() => WowUiHeadlessHost.RunAsync(async host =>
    {
        await using var stub = new SseStub(SimpleAnswerSse);
        using var context = new TestPluginContext();
        var dialogs = new InMemoryFileDialogService();
        using var registration = FileDialogAmbient.Register(host.Arena, dialogs);
        ChatPanelView panel = await MountForSteeringAsync(host, context, stub.BaseUrl);
        string path = Path.Combine(context.DataDirectory, "note.txt");
        await File.WriteAllTextAsync(path, "ORIGINAL_TEXT #/must-not-be-expanded");
        byte[] png = Convert.FromBase64String(PixelPng);
        byte[] gif = "GIF89a"u8.ToArray();
        dialogs.EnqueueOpenFiles(SelectedFileInfo.FromLocalPath(path), new("", "snapshot.PNG", ContentBytes: png),
            new("", "animation.gif", ContentBytes: gif));
        await panel.PickFilesAsync();
        Assert.IsTrue(dialogs.OpenFileRequests.Single().AllowMultiple);
        Assert.HasCount(3, panel.ComposerAttachments);
        Assert.IsEmpty(stub.Requests);
        File.Delete(path);
        Array.Clear(png);
        await panel.SendAsync("external", fromUser: false);
        Assert.HasCount(3, panel.ComposerAttachments);
        Assert.DoesNotContain("ORIGINAL_TEXT", stub.Requests.Single());
        Assert.IsEmpty(SentImageUrls(stub.Requests.Single()));

        await panel.SendAsync("");
        Assert.IsEmpty(panel.ComposerAttachments);
        Assert.HasCount(2, stub.Requests);
        Assert.Contains("ORIGINAL_TEXT #/must-not-be-expanded", stub.Requests[1]);
        Assert.DoesNotContain(context.DataDirectory, stub.Requests[1]);
        Assert.AreSequenceEqual(new[] { "data:image/png;base64," + PixelPng, "data:image/gif;base64," + Convert.ToBase64String(gif) },
            SentImageUrls(stub.Requests[1]));
        var history = new ChatHistoryStore(context);
        await history.InitAsync();
        IReadOnlyList<ChatEntry> rows = await history.LoadAsync(panel.ActiveConversation.ConversationId);
        Assert.AreEqual("[note.txt] [snapshot.PNG] [animation.gif]", rows[2].Text);
        Assert.IsNotNull(rows[2].Meta?.Images);
        ChatGeneratedImage saved = rows[2].Meta.Images.Single();
        Assert.Contains(saved.FileName, stub.Requests[1]);
        var images = new GeneratedImageStore(context.DataDirectory);
        Assert.AreEqual(PixelPng, Convert.ToBase64String(images.Load(saved).Data.Span));

        string conversation = panel.ActiveConversation.ConversationId;
        panel.StartNewChat();
        await panel.LoadHistoryAsync(conversation);
        Assert.Contains(saved.FileName, panel.ActiveConversation.History[2].Text);
        Assert.DoesNotContain("ORIGINAL_TEXT", panel.ActiveConversation.History[2].Text);
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });

    [TestMethod]
    public Task Attachments_DropRejectsBinaryOversizeAndBadImageAndSharesCommandBlockLimit() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        ChatPanelView panel = host.Mount(new ChatPanelView(context, new AiSettingsStore(context)));
        var loc = new Loc(context.Host.Locale);
        DropFiles(host, panel, new DroppedFile("", "bad.png", ContentBytes: "not PNG"u8.ToArray()),
            new DroppedFile("", "invalid.txt", ContentBytes: [0xff]), new DroppedFile("", "file.bin", ContentBytes: [1, 0, 2]));
        Assert.IsEmpty(panel.ComposerAttachments);
        Assert.Contains(loc["AttachBinary"], panel.StatusText);
        DropFiles(host, panel, new DroppedFile("", "large.jpg", ContentBytes: new byte[5 * 1024 * 1024 + 1]));
        Assert.IsEmpty(panel.ComposerAttachments);
        Assert.Contains(loc.F("AttachTooBig", 5), panel.StatusText);
        panel.AttachCommandBlock("logs", "command", "question");
        host.Pump();
        DropFiles(host, panel, [.. Enumerable.Range(1, 4).Select(i => new DroppedFile("", $"{i}.txt", ContentBytes: [65]))]);
        Assert.AreSequenceEqual(new[] { "logs", "1.txt", "2.txt", "3.txt" }, panel.ComposerAttachments.Select(a => a.Name));
        Assert.AreEqual(loc.F("AttachLimit", 4), panel.StatusText);
        panel.RemoveAttachment(panel.ComposerAttachments[1].Id);
        Assert.AreSequenceEqual(new[] { "logs", "2.txt", "3.txt" }, panel.ComposerAttachments.Select(a => a.Name));
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task Attachments_ImageOnlyFollowUpSurvivesMergeOrToolSteering(bool tools) => WowUiHeadlessHost.RunAsync(async host =>
    {
        await using var stub = new SseStub(SimpleAnswerSse, hold: true,
            streamingReply: i => tools && i == 1 ? ListSessionsSse : SimpleAnswerSse);
        using var context = new TestPluginContext();
        ChatPanelView panel = await MountForSteeringAsync(host, context, stub.BaseUrl, tools ? ChatMode.Agent : ChatMode.Chat);
        Task run = panel.SendAsync("first");
        await stub.RequestBodyAsync.WaitAsync(TimeSpan.FromSeconds(15));
        DropFiles(host, panel, new DroppedFile("", "queued.png", ContentBytes: Convert.FromBase64String(PixelPng)));
        PressEnter(host, panel);
        Assert.IsEmpty(panel.ComposerAttachments);
        Assert.AreEqual("[queued.png]", panel.QueuedDrafts.Single().DisplayText);
        Assert.IsFalse(Directory.Exists(Path.Combine(context.DataDirectory, "generated-images")));
        await panel.SendAsync("next");
        panel.SwitchConversation("other");
        DropFiles(host, panel, new DroppedFile("", "unsent.txt", ContentBytes: "UNSENT"u8.ToArray()));
        stub.Release();
        await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.HasCount(2, stub.Requests);
        Assert.AreEqual("data:image/png;base64," + PixelPng, SentImageUrls(stub.Requests[1]).Single());
        Assert.DoesNotContain("UNSENT", stub.Requests[1]);
        Assert.AreEqual("unsent.txt", panel.ComposerAttachments.Single().Name);
        panel.SwitchConversation("");
        Assert.IsEmpty(panel.QueuedDrafts);
        Assert.IsEmpty(panel.ComposerAttachments);
        var history = new ChatHistoryStore(context);
        await history.InitAsync();
        IReadOnlyList<ChatEntry> rows = await history.LoadAsync(panel.ActiveConversation.ConversationId);
        ChatEntry delivered = rows.Single(row => row.Text.Contains("[queued.png]", StringComparison.Ordinal));
        Assert.HasCount(1, delivered.Meta?.Images);
        Assert.HasCount(tools ? 2 : 4, panel.VisibleMessages);
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });

    [TestMethod]
    public Task Attachments_StopRestoresAllChipsAndBlocksOverLimitResend() => WowUiHeadlessHost.RunAsync(async host =>
    {
        await using var stub = new SseStub(SimpleAnswerSse, holdFirstStream: true);
        using var context = new TestPluginContext();
        ChatPanelView panel = await MountForSteeringAsync(host, context, stub.BaseUrl);
        Task run = panel.SendAsync("first");
        await stub.RequestBodyAsync.WaitAsync(TimeSpan.FromSeconds(15));
        DropFiles(host, panel, new DroppedFile("", "queued.png", ContentBytes: Convert.FromBase64String(PixelPng)));
        PressEnter(host, panel);
        DropFiles(host, panel, [.. Enumerable.Range(1, 4).Select(i => new DroppedFile("", $"{i}.txt", ContentBytes: [65]))]);
        panel.CancelCurrentTurn();
        stub.Release();
        await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.AreSequenceEqual(new[] { "1.txt", "2.txt", "3.txt", "4.txt", "queued.png" }, panel.ComposerAttachments.Select(a => a.Name));
        await panel.SendAsync("");
        Assert.HasCount(5, panel.ComposerAttachments);
        Assert.HasCount(1, stub.Requests);
        Assert.IsFalse(Directory.Exists(Path.Combine(context.DataDirectory, "generated-images")));
        foreach (var chip in panel.ComposerAttachments.Take(4)) panel.RemoveAttachment(chip.Id);
        await panel.SendAsync("");
        Assert.HasCount(2, stub.Requests);
        Assert.AreEqual("data:image/png;base64," + PixelPng, SentImageUrls(stub.Requests[1]).Single());
        await panel.DetachAsync();
        host.UnmountAndAssertZeroLeaks(panel);
    });
}
