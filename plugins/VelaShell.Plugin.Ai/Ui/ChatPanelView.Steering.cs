using System.Text;
using Microsoft.Extensions.AI;
using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Configuration;
using WowUI.ArcDesign;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Reactive;

namespace VelaShell.Plugin.Ai.Ui;

public partial class ChatPanelView
{
    private const int MaxQueuedMessages = 10;
    private const int MaxQueuedChipChars = 42;
    private const int MaxAttachedFiles = 5;
    private const int MaxAttachBytes = 128 * 1024;

    private ArcTextarea? _composer;
    private NodeId _sendButton = NodeId.None;
    private NodeId _collaborationButton = NodeId.None;

    private void BindComposer(NodeArena arena, NodeId root, ref DisposableBag disposables)
    {
        // ArcChatComposer treats Enter as Stop while generating. Capture only the editor's Enter,
        // before ArcTextarea inserts a newline. The button remains Stop, even with a draft.
        void OnKeyDown(RoutedEvent evt)
        {
            if (_composer is not { } editor || evt.Target != editor.InputNode)
                return;
            if (!editor.EditModel.IsComposing)
            {
                if (HandleReferenceBlockDelete(evt)) return;
                if (HandleCompletionPickerKey(evt)) return;
                VirtualKey key = (VirtualKey)evt.KeyCode;
                if (key == VirtualKey.Enter && (evt.Modifiers & KeyModifiers.Shift) == 0)
                {
                    evt.PreventDefault();
                    evt.StopPropagation();
                    _ = SendAsync(_inputText.Peek());
                    return;
                }
                if (key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Home or VirtualKey.End or VirtualKey.Up or VirtualKey.Down)
                {
                    ReactiveScheduler.Current.PostToFrame(() => TriggerCompletionRefresh());
                }
            }
        }

        void OnPointerDown(RoutedEvent evt)
        {
            if (_composer is { } editor && evt.Target == editor.InputNode)
            {
                ReactiveScheduler.Current.PostToFrame(() => TriggerCompletionRefresh());
                return;
            }
            if (_pickerOpen.Peek()
                && !IsDescendantOf(arena, evt.Target, _pickerNode)
                && !IsDescendantOf(arena, evt.Target, _inputWrapNode))
            {
                CloseCompletionPicker();
            }
        }

        arena.AddEventListener(root, EventKind.KeyDown, OnKeyDown, useCapture: true);
        arena.AddEventListener(root, EventKind.PointerDown, OnPointerDown, useCapture: true);
        disposables.Add(new ActionDisposable(() =>
        {
            if (arena.IsAlive(root))
            {
                arena.RemoveEventListener(root, EventKind.KeyDown, OnKeyDown, useCapture: true);
                arena.RemoveEventListener(root, EventKind.PointerDown, OnPointerDown, useCapture: true);
            }
        }));
        disposables.Add(new ReactiveEffect(() =>
        {
            string tip = SendTip;
            if (arena.IsAlive(_sendButton))
                SemanticsTree.SetSemantics(arena, _sendButton, role: SemanticsRole.Button, name: tip, isFocusable: true);
        }, ReactiveScheduler.Current));
        if (arena.IsAlive(_collaborationButton))
            SemanticsTree.SetSemantics(arena, _collaborationButton, role: SemanticsRole.Button, name: CollaborationTip, isFocusable: true);
    }

    private void HandleComposerAction()
    {
        if (IsBusy) CancelCurrentTurn();
        else _ = SendAsync(_inputText.Peek());
    }

    internal sealed class QueuedDraft(string text, LocalAttachment[] attachments, bool fromUser)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string Text { get; } = text;
        public LocalAttachment[] Attachments { get; } = attachments;
        public bool FromUser { get; } = fromUser;
        public SteeringMessage? Prepared { get; set; }
        public string DisplayText { get; } = attachments.Length == 0 ? text
            : (text.Length == 0 ? "" : text + "\n") + string.Join(" ", attachments.Select(a => $"[{a.Name}]"));

        public string Label
        {
            get
            {
                string label = FileReference.Shorten(Text.Length > 0 ? Text : DisplayText).ReplaceLineEndings(" ");
                if (label.Length <= MaxQueuedChipChars) return label;
                int end = char.IsHighSurrogate(label[MaxQueuedChipChars - 1]) ? MaxQueuedChipChars - 1 : MaxQueuedChipChars;
                return label[..end] + "…";
            }
        }
    }

    internal IReadOnlyList<QueuedDraft> QueuedDrafts
    {
        get { _ = _revision.Value; return ActiveConversation.Queued; }
    }

    private string QueuedTip(QueuedDraft draft) => $"{draft.DisplayText}\n\n{_loc["QueuedTip"]}";

    private List<ResponseStep> StepsFor(MessageItem bubble)
    {
        _ = _revision.Value;
        return bubble.Steps;
    }

    private async Task EnqueueAsync(Conversation conv, QueuedDraft draft, Task preceding, CancellationToken ct)
    {
        // Start reading at submission, but never let a fast second draft overtake an SFTP read.
        SteeringMessage? prepared = null;
        try
        {
            prepared = await PrepareAsync(conv, draft, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _context.Log.Warn($"Queueing a follow-up message failed: {ex.Message}");
        }
        await preceding;
        if (!conv.Queued.Contains(draft) || ct.IsCancellationRequested) return;
        if (prepared is null)
        {
            conv.Queued.Remove(draft);
            ReturnToComposer(conv, [draft]);
            return;
        }
        draft.Prepared = prepared;
        conv.SteeringQueue.Enqueue(prepared);
        NotifyUiChanged();
    }

    private async Task<SteeringMessage> PrepareAsync(Conversation conv, QueuedDraft draft, CancellationToken ct)
    {
        string body = draft.FromUser ? ExpandPromptDirectives(draft.Text) : draft.Text;
        var prompt = new StringBuilder(body);
        if (draft.FromUser && FileReference.Parse(draft.Text) is { Count: > 0 } paths)
            await AppendReferencesAsync(conv, prompt, paths, ct);
        return new SteeringMessage(draft.DisplayText, draft.Text, BuildUserMessage(prompt, draft.Attachments), draft.FromUser);
    }

    private async Task AppendReferencesAsync(Conversation conv, StringBuilder prompt, List<string> paths, CancellationToken ct)
    {
        string session = conv.SessionKey;
        IReadOnlyList<LocalWorkspace> roots = LocalPathScope.ActiveWorkspaces(_settings.LocalWorkspaces, _settings.LocalDefaultWorkspaceId);
        var local = new FileTextStore(_context, () => roots, Math.Clamp(_settings.LocalMaxFileBytes, 1, MaxAttachBytes));
        List<string> failed = [];
        prompt.Append("\n\n").Append(_loc["AttachIntro"]);
        foreach (string reference in paths.Take(MaxAttachedFiles))
        {
            ct.ThrowIfCancellationRequested();
            string path = reference;
            string? body = null;
            string failure = _loc["AttachFailed"];
            try
            {
                if (FileReference.IsLocal(reference))
                {
                    string payload = reference["local://".Length..];
                    int slash = payload.IndexOf('/');
                    if (slash > 0)
                    {
                        FileTextReadResult result = await local.ReadAsync("local:" + payload[..slash], payload[(slash + 1)..], ct);
                        body = result.Text;
                    }
                }
                else if (session.Length > 0)
                {
                    if (reference.StartsWith('~'))
                    {
                        string cwd = await _context.RemoteFs.GetWorkingDirectoryAsync(session, ct);
                        path = FileReference.Expand(reference, cwd);
                    }
                    byte[] bytes = await _context.RemoteFs.ReadAllBytesAsync(session, path, MaxAttachBytes, ct);
                    if (FileReference.LooksBinary(bytes)) failure = _loc["AttachBinary"];
                    else body = Encoding.UTF8.GetString(bytes);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _context.Log.Warn($"Reading chat reference failed: {ex.Message}"); }
            prompt.Append($"\n\n===== {path} =====\n");
            if (body is null)
            {
                prompt.Append('[').Append(failure).Append(']');
                failed.Add(reference);
            }
            else prompt.Append("```\n").Append(body).Append("\n```");
        }
        if (paths.Count > MaxAttachedFiles)
        {
            prompt.Append("\n\n").Append(_loc.F("AttachLimit", MaxAttachedFiles));
            failed.AddRange(paths.Skip(MaxAttachedFiles));
        }
        if (failed.Count > 0)
        {
            conv.Status = _loc.F("AttachFailedList", string.Join(", ", failed.Select(FileReference.DisplayName)));
            NotifyUiChanged();
        }
    }

    private void RecallQueued(QueuedDraft draft)
    {
        Conversation conv = ActiveConversation;
        // The request thread may have drained the queue before its UI callback arrived.
        if (draft.Prepared is { } item && !conv.SteeringQueue.Remove(item)) return;
        if (!conv.Queued.Remove(draft)) return;
        RefreshQueueStatus(conv);
        ReturnToComposer(conv, [draft]);
    }

    private void RefreshQueueStatus(Conversation conv)
    {
        if (conv.Status == _loc["Queued"] || conv.Status == _loc.F("QueueFull", MaxQueuedMessages))
            conv.Status = conv.Queued.Count == 0 ? "" : _loc["Queued"];
    }

    private void ReturnToComposer(Conversation conv, IReadOnlyList<QueuedDraft> drafts)
    {
        bool foreground = ReferenceEquals(ActiveConversation, conv);
        string current = foreground ? _inputText.Peek() : conv.Draft;
        conv.Draft = string.Join("\n\n", drafts.Select(d => d.Text).Prepend(current).Where(t => t.Length > 0));
        // A stopped queue and a newer draft can each be full. Never silently truncate on recall;
        // keep all removable chips and enforce the per-message limit at the next submission.
        conv.Attachments.AddRange(drafts.SelectMany(d => d.Attachments));
        if (!foreground) return;
        _inputText.Value = conv.Draft;
        if (MountedArena is { } arena && _composer is { } editor && arena.IsAlive(editor.InputNode))
            PortalOverlayManager.TryGetForArena(arena)?.FocusManager?.Focus(editor.InputNode);
        NotifyUiChanged();
    }

    private static void DiscardTurn(Conversation conv)
    {
        conv.Queued.Clear();
        conv.SteeringQueue.DrainAll();
        conv.Cts?.Cancel();
        conv.PendingApproval?.Decision.TrySetResult(false);
        conv.PendingApproval = null;
    }

    private async Task RunWithSteeringAsync(Conversation conv, ResolvedModel model, MessageItem bubble,
        bool userInitiated, CancellationToken ct)
    {
        IChatClient raw = await _store.CreateClientAsync(model, cancellationToken: ct);
        int committed = 0;
        List<Task> writes = [];
        SteeringChatClient channel = null!;
        channel = new SteeringChatClient(raw, conv.SteeringQueue, () => UiThreadDispatcher.RunOnUi(CommitDelivered),
            beforeRequest: token => { token.ThrowIfCancellationRequested(); return Task.CompletedTask; });
        using (channel)
        {
            try
            {
                // Inside the function loop: each request, not just the first, must see new instructions.
                await RunModelTurnAsync(conv, model, bubble, channel, userInitiated, ct);
            }
            finally
            {
                // A delivery Post can still be pending. Commit before failover rebuilds context or the
                // assistant takes its history sequence number. Each callback closes over just this channel.
                CommitDelivered();
                await Task.WhenAll(writes);
            }
        }

        void CommitDelivered()
        {
            IReadOnlyList<SteeringMessage> delivered = channel.Delivered;
            if (committed == delivered.Count) return;
            while (committed < delivered.Count)
            {
                SteeringMessage item = delivered[committed++];
                conv.Queued.RemoveAll(d => ReferenceEquals(d.Prepared, item));
                AddAssistantSteering(bubble, FileReference.Shorten(item.DisplayText));
                writes.Add(CommitUserMessageAsync(conv, item));
            }
            RefreshQueueStatus(conv);
            NotifyUiChanged();
        }
    }
}
