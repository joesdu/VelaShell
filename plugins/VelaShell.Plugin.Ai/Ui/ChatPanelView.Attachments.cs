using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using VelaShell.Plugin.Ai.Chat;
using WowUI.Core;
using WowUI.Platform.Abstractions;

namespace VelaShell.Plugin.Ai.Ui;

public partial class ChatPanelView
{
    private const int MaxAttachmentBytes = 5 * 1024 * 1024;
    // A single merged turn must fit the history image metadata limit, even if every file is an image.
    private const int AttachmentLimit = MaxLocalAttachments;
    private static readonly UTF8Encoding AttachmentEncoding = new(false, true);
    private readonly ConditionalWeakTable<Conversation, ConversationImages> _conversationImages = [];

    private void HandleAttachLocal() => _ = PickFilesAsync();

    private string AttachmentTip(string id)
    {
        string? text = Attachments.Find(a => a.Id == id)?.InlineText;
        if (string.IsNullOrEmpty(text)) return RemoveAttachmentTip;
        // Don't split a multi-MiB attachment to display a few lines in a tooltip.
        int end = Math.Min(text.Length, 600);
        int lines = 0;
        for (int i = 0; i < end; i++)
            if (text[i] == '\n' && ++lines == 12) end = i;
        if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end].TrimEnd() + (end < text.Length ? "\n…" : "") + "\n\n" + RemoveAttachmentTip;
    }

    private void BindAttachmentDrop(NodeArena arena, NodeId root, ref DisposableBag disposables)
    {
        void OnFiles(RoutedEvent evt)
        {
            if (_detached || evt.DataTransfer is not { Origin: DragDropOrigin.ExternalOs, HasFiles: true } data
                || (data.AllowedEffects & DragDropEffect.Copy) == 0) return;
            data.DropEffect = DragDropEffect.Copy;
            evt.PreventDefault();
            evt.StopPropagation();
            if (evt.Kind == EventKind.Drop)
            {
                SelectedFileInfo[] files = [.. data.Files.Take(MaxLocalAttachments + 1)
                    .Select(f => new SelectedFileInfo(f.Path, f.Name, f.SizeBytes, f.ContentBytes))];
                _ = AddFilesAsync(ActiveConversation, files);
            }
        }

        arena.AddEventListener(root, EventKind.DragEnter, OnFiles, useCapture: true);
        arena.AddEventListener(root, EventKind.DragOver, OnFiles, useCapture: true);
        arena.AddEventListener(root, EventKind.Drop, OnFiles, useCapture: true);
        disposables.Add(new ActionDisposable(() =>
        {
            if (!arena.IsAlive(root)) return;
            arena.RemoveEventListener(root, EventKind.DragEnter, OnFiles, useCapture: true);
            arena.RemoveEventListener(root, EventKind.DragOver, OnFiles, useCapture: true);
            arena.RemoveEventListener(root, EventKind.Drop, OnFiles, useCapture: true);
        }));
    }

    internal async Task PickFilesAsync()
    {
        Conversation conv = ActiveConversation;
        if (!CanAttach(conv)) return;
        try
        {
            if (FileDialogs is not { IsSupported: true } dialogs)
            {
                SetStatusSafe(_loc["AttachFailed"]);
                return;
            }
            IReadOnlyList<SelectedFileInfo> picked = await dialogs.ShowOpenFileDialogAsync(new OpenFileDialogOptions
            {
                Title = AttachTip,
                AllowMultiple = true
            });
            await AddFilesAsync(conv, picked);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _context.Log.Warn($"Opening attachment picker failed: {ex.Message}");
            if (!_detached && ReferenceEquals(conv, ActiveConversation)) SetStatusSafe(_loc["AttachFailed"]);
        }
    }

    private bool CanAttach(Conversation conv)
    {
        if (_detached || !_conversations.TryGetValue(conv.SessionKey, out Conversation? current) || !ReferenceEquals(current, conv))
            return false;
        if (conv.Attachments.Count < AttachmentLimit) return true;
        conv.Status = _loc.F("AttachLimit", AttachmentLimit);
        NotifyUiChanged();
        return false;
    }

    private async Task AddFilesAsync(Conversation conv, IReadOnlyList<SelectedFileInfo> files)
    {
        foreach (SelectedFileInfo file in files)
        {
            if (!CanAttach(conv)) return;
            string name = Path.GetFileName((string.IsNullOrEmpty(file.Name) ? file.Path : file.Name).Replace('\\', '/')).ReplaceLineEndings(" ");
            try
            {
                // Store a snapshot, not a path to reopen in a later turn. A picker/drop may supply only bytes.
                byte[]? bytes = await ReadAttachmentAsync(file);
                if (!CanAttach(conv)) return;
                if (bytes is null)
                    conv.Status = $"{name}: {_loc.F("AttachTooBig", MaxAttachmentBytes / 1024 / 1024)}";
                else if (ImageMediaType(name) is { } type)
                {
                    if (HasImageSignature(bytes, type))
                        conv.Attachments.Add(new LocalAttachment(Guid.NewGuid().ToString("N"), name, "", bytes));
                    else conv.Status = $"{name}: {_loc["AttachFailed"]}";
                }
                else if (bytes.Contains((byte)0))
                    conv.Status = $"{name}: {_loc["AttachBinary"]}";
                else
                {
                    string text = AttachmentEncoding.GetString(bytes).TrimStart('\uFEFF');
                    conv.Attachments.Add(new LocalAttachment(Guid.NewGuid().ToString("N"), name, "", [], text));
                }
            }
            catch (DecoderFallbackException) { conv.Status = $"{name}: {_loc["AttachBinary"]}"; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                _context.Log.Warn($"Reading local attachment failed: {ex.Message}");
                conv.Status = $"{name}: {_loc["AttachFailed"]}";
            }
            if (ReferenceEquals(conv, ActiveConversation)) NotifyUiChanged();
        }
    }

    private static async Task<byte[]?> ReadAttachmentAsync(SelectedFileInfo file)
    {
        if (file.SizeBytes > MaxAttachmentBytes) return null;
        if (file.ContentBytes is { } content) return content.Length > MaxAttachmentBytes ? null : content.ToArray();
        if (!Path.IsPathFullyQualified(file.Path)) throw new IOException();
        await using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        long length = input.Length;
        if (length > MaxAttachmentBytes) return null;
        byte[] bytes = new byte[(int)length];
        await input.ReadExactlyAsync(bytes);
        return bytes;
    }

    private static string? ImageMediaType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        _ => null
    };

    private static bool HasImageSignature(ReadOnlySpan<byte> data, string type) => type switch
    {
        "image/png" => data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        "image/jpeg" => data.StartsWith(new byte[] { 255, 216, 255 }),
        "image/webp" => data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8),
        "image/gif" => data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8),
        "image/bmp" => data.StartsWith("BM"u8),
        _ => false
    };

    private static ChatMessage BuildUserMessage(StringBuilder prompt, LocalAttachment[] attachments)
    {
        foreach (LocalAttachment attachment in attachments)
        {
            if (attachment.InlineText is { } text)
                prompt.AppendLine().AppendLine().AppendLine($"--- {attachment.Name} ---").Append(text);
        }
        List<AIContent> contents = [];
        if (prompt.Length > 0) contents.Add(new TextContent(prompt.ToString()));
        foreach (LocalAttachment attachment in attachments)
        {
            if (attachment.InlineText is null && ImageMediaType(attachment.Name) is { } type)
                contents.Add(new DataContent(attachment.Bytes, type));
        }
        return new ChatMessage(ChatRole.User, contents);
    }

    private ConversationImages ImagesFor(Conversation conv)
        => _conversationImages.GetValue(conv, _ => new ConversationImages(_generatedImages));

    private Task CommitUserMessageAsync(Conversation conv, SteeringMessage input)
    {
        List<ChatGeneratedImage> references = [];
        foreach (DataContent image in input.Message.Contents.OfType<DataContent>())
        {
            if (!ImageGenerationService.IsEditableInput(image.MediaType)) continue;
            try
            {
                ChatGeneratedImage reference = _generatedImages.Save(image);
                ImagesFor(conv).Register(reference);
                references.Add(reference);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _context.Log.Warn($"Saving input image for future edits failed: {ex.Message}");
            }
        }
        // The steering channel can still be enumerating its original message on the request thread.
        conv.History.Add(references.Count == 0 ? input.Message : new ChatMessage(ChatRole.User,
            [.. input.Message.Contents, new TextContent(ImageReferenceNote(references))]));
        return PersistMessageAsync(conv, "user", input.DisplayText, references);
    }

    private static string ImageReferenceNote(IEnumerable<ChatGeneratedImage> images)
        => "\nAttached image IDs (use only these exact IDs for edits): " + string.Join(", ", images.Select(image => image.FileName));

    private ChatMessage RestoreHistoryMessage(Conversation conv, ChatEntry row)
    {
        bool user = string.Equals(row.Role, "user", StringComparison.OrdinalIgnoreCase);
        string text = row.Text;
        if (row.Meta?.Images is { Count: > 0 } images)
        {
            ChatGeneratedImage[] editable = [.. images.Where(image => ImageGenerationService.IsEditableInput(image.MediaType))];
            foreach (ChatGeneratedImage image in editable) ImagesFor(conv).Register(image);
            if (user && editable.Length > 0) text += ImageReferenceNote(editable);
        }
        return new ChatMessage(user ? ChatRole.User : ChatRole.Assistant, text);
    }

    private HashSet<string> LiveImageFiles() => _conversations.Values
        .SelectMany(conv => _conversationImages.TryGetValue(conv, out ConversationImages? images) ? images.Files : [])
        .ToHashSet(StringComparer.Ordinal);

    private async Task DeleteHistoryWithImagesAsync(string conversationId)
    {
        DateTime cutoff = DateTime.UtcNow;
        IReadOnlyList<string> files = await _historyStore.ImageFilesAsync(conversationId);
        await _historyStore.DeleteAsync(conversationId);
        await _historyStore.ReleaseImagesAsync(_generatedImages, files, LiveImageFiles(), cutoff);
    }

    private async Task ClearHistoryWithImagesAsync()
    {
        DateTime cutoff = DateTime.UtcNow;
        await _historyStore.ClearAsync();
        await _historyStore.ReleaseImagesAsync(_generatedImages, null, LiveImageFiles(), cutoff);
    }
}
