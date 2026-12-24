using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.AI;
using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Configuration;
using WowUI.ArcDesign;

namespace VelaShell.Plugin.Ai.Ui;

public partial class ChatPanelView
{
    public async Task SendAsync(string text, bool fromUser = true)
    {
        Conversation conv = ActiveConversation;
        string inputAtSubmit = _inputText.Peek();
        LocalAttachment[] attachments = fromUser ? [.. conv.Attachments] : [];
        text = text.Trim();
        if (text.Length == 0 && attachments.Length == 0) return;
        await _initTask;
        if (_detached || !ReferenceEquals(conv, _conversations[conv.SessionKey])) return;
        _turnScope.Value = conv;
        // Initialization may have yielded while the user changed the draft or removed an attachment.
        if (fromUser && (inputAtSubmit != (IsForeground ? _inputText.Peek() : conv.Draft)
            || !conv.Attachments.SequenceEqual(attachments))) return;
        if (conv.Queued.Count >= MaxQueuedMessages)
        {
            SetStatusSafe(_loc.F("QueueFull", MaxQueuedMessages));
            return;
        }
        if (!conv.Busy && ActiveProvider is null)
        {
            SetStatusSafe(_loc["NoProvider"]);
            if (fromUser && IsForeground) await OpenSettingsDialogAsync();
            return;
        }

        // Freeze the user input before any file I/O. External injections and automatic follow-ups
        // must neither consume a later draft nor acquire its attachments or user-initiated privileges.
        if (attachments.Length > 0 && attachments.Length + conv.Queued.Sum(d => d.Attachments.Length) > AttachmentLimit)
        {
            // Undelivered drafts can be merged into a single model message when this turn ends.
            SetStatusSafe(_loc.F("CommandBlockFull", AttachmentLimit));
            return;
        }
        var draft = new QueuedDraft(text, attachments, fromUser);
        if (fromUser)
        {
            conv.Attachments.Clear();
            conv.Draft = "";
            if (IsForeground) _inputText.Value = "";
        }
        if (fromUser && IsForeground)
            ClearFollowUpSuggestions();

        if (conv.Cts is { } running)
        {
            conv.Queued.Add(draft);
            SetStatusSafe(_loc["Queued"]);
            conv.Preparing = EnqueueAsync(conv, draft, conv.Preparing, running.Token);
            await conv.Preparing;
            return;
        }

        using var cts = new CancellationTokenSource();
        conv.Cts = cts;
        CancellationToken ct = cts.Token;
        SetStatusSafe("");
        bool preparingInput = fromUser;
        try
        {
            SteeringMessage? next = await PrepareAsync(conv, draft, ct);
            while (next is not null)
            {
                ct.ThrowIfCancellationRequested();
                ResolvedModel initialModel = ProviderForRequest(conv) ?? throw new InvalidOperationException(_loc["NoProvider"]);
                preparingInput = false;
                bool succeeded = await SendTurnAsync(conv, next, initialModel, ct);
                if (!succeeded) break;

                // A reference may still be resolving when the last model request completes.
                while (!conv.Preparing.IsCompleted) await conv.Preparing;
                ct.ThrowIfCancellationRequested();
                if (conv.Queued.Count > 0 && ActiveProvider is null)
                {
                    SetStatusSafe(_loc["NoProvider"]);
                    break;
                }
                next = conv.SteeringQueue.DrainMerged();
                conv.Queued.Clear();
                RefreshQueueStatus(conv);
            }
        }
        catch (OperationCanceledException)
        {
            SetStatusSafe(_loc["Cancelled"]);
        }
        catch (Exception ex)
        {
            SetStatusSafe($"{_loc["Error"]}: {ex.Message}");
        }
        finally
        {
            conv.Cts = null;
            conv.Preparing = Task.CompletedTask;
            if (preparingInput && !_detached && ReferenceEquals(conv, _conversations[conv.SessionKey]))
                ReturnToComposer(conv, [draft]);
            if (conv.Queued.Count > 0)
            {
                cts.Cancel();
                conv.SteeringQueue.DrainAll();
                conv.Status = _loc["QueueReturned"];
                ReturnToComposer(conv, conv.Queued);
                conv.Queued.Clear();
            }
            NotifyUiChanged();
        }
    }

    private async Task<bool> SendTurnAsync(Conversation conv, SteeringMessage input, ResolvedModel initialModel, CancellationToken ct)
    {
        var userMsg = new MessageItem
        {
            Id = Guid.NewGuid().ToString("N"),
            IsUser = true,
            Author = _loc["You"],
            Content = input.DisplayText,
            MetaText = DateTime.Now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
        };
        conv.Messages.Add(userMsg);
        await CommitUserMessageAsync(conv, input);

        var assistantMsg = new MessageItem
        {
            Id = Guid.NewGuid().ToString("N"),
            IsUser = false,
            Author = initialModel.Name,
            ProviderHint = _loc.F("ProviderModelHint", initialModel.ProviderName, initialModel.Name),
            ModeHint = CurrentModeLabel,
            StatusHint = _loc["PhaseThinking"],
            IsStreaming = true
        };
        conv.Messages.Add(assistantMsg);
        NotifyUiChanged();

        var sw = Stopwatch.StartNew();
        try
        {
            List<ResolvedModel> candidates = [initialModel, .. _settings.FailoverCandidates(initialModel)];
            Exception? lastError = null;
            ResolvedModel? answeredModel = null;
            bool succeeded = false;

            foreach (ResolvedModel candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                assistantMsg.Author = candidate.Name;
                assistantMsg.ProviderHint = _loc.F("ProviderModelHint", candidate.ProviderName, candidate.Name);
                try
                {
                    for (int retry = 0; ; retry++)
                    {
                        try
                        {
                            await RunWithSteeringAsync(conv, candidate, assistantMsg, input.UserInitiated, ct);
                            break;
                        }
                        catch (HealthProbe.EmptyReplyException) when (retry < 2 && !assistantMsg.ToolCalls.Any())
                        {
                            ct.ThrowIfCancellationRequested();
                            assistantMsg.Content = "";
                            assistantMsg.Reasoning = "";
                        }
                    }
                    ct.ThrowIfCancellationRequested();
                    _health.Record(candidate.Id, ok: true);
                    answeredModel = candidate;
                    succeeded = true;
                    break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    _health.Record(candidate.Id, ok: false);
                    if (assistantMsg.ToolCalls.Any() || !TransientFailure.IsWorthSwitching(ex))
                    {
                        break;
                    }
                    if (RetryDelayOverride is { } delay)
                    {
                        await delay(TimeSpan.FromMilliseconds(200), ct);
                    }
                }
            }

            if (!succeeded && lastError is not null)
            {
                assistantMsg.ErrorText = lastError.Message;
                assistantMsg.StatusHint = _loc["AgentFailed"];
                SetStatusSafe($"{_loc["Error"]}: {lastError.Message}");
            }
            else if (!string.IsNullOrEmpty(assistantMsg.Content))
            {
                assistantMsg.StatusHint = _loc["AgentCompleted"];
                conv.History.Add(new ChatMessage(ChatRole.Assistant, assistantMsg.Content));
                var meta = new ChatTurnMeta(assistantMsg.Author, sw.ElapsedMilliseconds, assistantMsg.Reasoning,
                    (long)(assistantMsg.ReasoningSeconds * 1000),
                    [.. assistantMsg.ToolCalls.Select(t => new ChatToolCall(t.Name, t.Arguments, t.Result ?? ""))]);
                await PersistMessageAsync(conv, "assistant", assistantMsg.Content, meta: meta);
            }
            else if (succeeded)
            {
                assistantMsg.StatusHint = _loc["AgentCompleted"];
            }

            conv.RuntimeStatus = succeeded ? _loc["AgentCompleted"] : _loc["AgentFailed"];
            conv.RuntimeElapsed = sw.Elapsed;
            conv.RuntimeToolCalls = assistantMsg.ToolCalls.Count();
            conv.RuntimeSuccessfulToolCalls = assistantMsg.ToolCalls.Count(t => t.Status == ArcAgentStepStatus.Done);
            conv.RuntimeFailedToolCalls = assistantMsg.ToolCalls.Count(t => t.Status == ArcAgentStepStatus.Failed);
            if (succeeded && answeredModel is { } provider && assistantMsg.Content.Trim().Length > 0 && IsForeground)
                await StartFollowUpSuggestionsAsync(conv, input.DisplayText, assistantMsg.Content, provider, ct);
            return succeeded;
        }
        finally
        {
            sw.Stop();
            assistantMsg.IsStreaming = false;
            assistantMsg.MetaText = $"{DateTime.Now:HH:mm} · {assistantMsg.Author} · {ChatFormatting.Duration(sw.Elapsed)}";
            NotifyUiChanged();
        }
    }

    private async Task RunModelTurnAsync(Conversation conv, ResolvedModel model, MessageItem bubble,
        SteeringChatClient channel, bool userInitiated, CancellationToken ct)
    {
        ChatMode mode = _settings.Mode;
        IChatClient client = mode == ChatMode.Chat
            ? channel
            : new ChatClientBuilder(channel).UseFunctionInvocation().Build();

        ChatOptions options = CreateRequestOptions(model, conv.ConversationId);
        // Simultaneous SSH conversations must not overwrite each other's workspace and approval scope.
        await using AgentToolbox? toolbox = mode == ChatMode.Chat ? null : new AgentToolbox(_context)
        {
            SessionIdProvider = () => string.IsNullOrEmpty(conv.SessionKey) ? null : conv.SessionKey,
            UseOpenedSessionAsDefault = false,
            ApprovalHandler = RequestApprovalAsync,
            Approval = _settings.Approval,
            FileChanged = OnToolFileChanged,
            LocalWorkspaces = LocalPathScope.ActiveWorkspaces(_settings.LocalWorkspaces, _settings.LocalDefaultWorkspaceId),
            LocalDefaultWorkspaceId = _settings.LocalDefaultWorkspaceId,
            LocalMaxFileBytes = _settings.LocalMaxFileBytes,
            LocalMaxDirectoryEntries = _settings.LocalMaxDirectoryEntries,
            DisabledTools = ToolPickerView.ParseNameSet(_settings.DisabledBuiltinTools)
        };
        await using var run = toolbox?.BeginRun(conv.ConversationId, bubble.Id, cancellationToken: ct);
        var mcp = new McpToolSource(_mcp, _settings.McpServers, new McpApproval(RequestApprovalAsync, _settings.Approval),
            toolbox?.LocalWorkspaces)
        {
            Connecting = () => SetStatusSafe(_loc["McpConnecting"]),
            Connected = errors => SetStatusSafe(string.Join("; ", errors))
        };
        if (toolbox is not null)
        {
            try
            {
                options.Tools = await new TurnToolAssembly(mode, toolbox.DisabledTools)
                    .Add(_ => true, () => toolbox.CreateTools(mode, runScope: run, interactiveLocal: userInitiated))
                    .Add(mcp).BuildAsync(ct);
            }
            catch
            {
                if (mcp.Lease is { } acquired) await acquired.DisposeAsync();
                throw;
            }
        }
        await using var lease = mcp.Lease;

        string systemPrompt = string.IsNullOrWhiteSpace(_settings.SystemPrompt)
            ? $"You are VelaShell AI assistant operating in {mode} mode."
            : _settings.SystemPrompt;
        RequestContext reqCtx = ContextBuilder.Build(systemPrompt, conv.History, model.MaxInputTokens, model.MaxTokens);
        conv.DroppedFromContext = reqCtx.DroppedMessages;
        conv.Breakdown = ContextBreakdown.Analyze(reqCtx.Messages, options, conv.ContextSummary, McpManager.ServerOf);

        var updates = new List<ChatResponseUpdate>();
        var textBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        var thinkWatch = Stopwatch.StartNew();

        await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(reqCtx.Messages, options, ct))
        {
            updates.Add(update);
            foreach (AIContent content in update.Contents)
            {
                if (content is TextReasoningContent reasoning && !string.IsNullOrEmpty(reasoning.Text))
                {
                    reasoningBuilder.Append(reasoning.Text);
                    bubble.Reasoning = reasoningBuilder.ToString();
                    bubble.ReasoningSeconds = thinkWatch.Elapsed.TotalSeconds;
                }
                else if (content is TextContent textContent && !string.IsNullOrEmpty(textContent.Text))
                {
                    textBuilder.Append(textContent.Text);
                    bubble.Content = textBuilder.ToString();
                }
                else if (content is FunctionCallContent call)
                {
                    string callId = call.CallId ?? Guid.NewGuid().ToString("N");
                    ToolCallItem? existing = bubble.ToolCalls.FirstOrDefault(t => t.Id == callId);
                    if (existing is null)
                    {
                        bubble.Steps.Add(new ResponseStep(callId, new ToolCallItem
                        {
                            Id = callId,
                            Name = call.Name,
                            Arguments = ToolDisplay.SerializeArguments(call.Arguments),
                            Status = ArcAgentStepStatus.Running
                        }));
                    }
                }
                else if (content is FunctionResultContent result)
                {
                    ToolCallItem? existing = bubble.ToolCalls.FirstOrDefault(t => t.Id == result.CallId);
                    if (existing is not null)
                    {
                        existing.Result = ToolDisplay.Readable(result.Result?.ToString());
                        existing.Status = result.Exception is null ? ArcAgentStepStatus.Done : ArcAgentStepStatus.Failed;
                    }
                }
            }
            NotifyUiChanged();
        }

        ct.ThrowIfCancellationRequested();
        if (TransientFailure.TerminalFailure(updates) is { } failure
            && (failure is not ModelResponseTerminatedException || !TransientFailure.IsTruncatedAnswer(updates))) throw failure;
        if (!TransientFailure.HasMeaningfulOutput(updates)) throw new HealthProbe.EmptyReplyException();
        ChatResponse finalResponse = updates.ToChatResponse();
        if (finalResponse.Usage is { } usage)
        {
            long input = usage.InputTokenCount ?? 0;
            long output = usage.OutputTokenCount ?? 0;
            conv.TotalInputTokens += input;
            conv.TotalOutputTokens += output;
            conv.TotalCachedInputTokens += usage.CachedInputTokenCount ?? 0;
            conv.TotalCacheWriteTokens += usage.AdditionalCounts?.GetValueOrDefault(CacheUsageChatClient.CacheWriteKey) ?? 0;
            conv.TotalReasoningTokens += usage.ReasoningTokenCount ?? 0;
        }
        if (ChatFormatting.LastRequestUsage(updates) is { } lastReq && lastReq.InputTokenCount is { } lastIn)
        {
            conv.LastInputTokens = lastIn;
            conv.LastCachedInputTokens = lastReq.CachedInputTokenCount ?? 0;
            conv.LastCacheWriteTokens = lastReq.AdditionalCounts?.GetValueOrDefault(CacheUsageChatClient.CacheWriteKey) ?? 0;
        }
    }

    public void CancelCurrentTurn()
    {
        ActiveConversation.Cts?.Cancel();
        RejectPending();
    }

    private async Task PersistMessageAsync(Conversation conv, string role, string content,
        IReadOnlyList<ChatGeneratedImage>? images = null, ChatTurnMeta? meta = null)
    {
        try
        {
            int seq = conv.PersistedCount++;
            await _historyStore.AppendAsync(conv.ConversationId, conv.StartedAt, seq, role, content);
            if (images is { Count: > 0 }) meta = (meta ?? new ChatTurnMeta()) with { Images = images };
            if (meta is not null) await _historyStore.AppendMetaAsync(conv.ConversationId, seq, meta);
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Persisting chat message failed: {ex.Message}");
        }
    }

    private Task<bool> RequestApprovalAsync(ApprovalRequest request)
    {
        Conversation conv = Cur;
        if (_settings.Approval == ApprovalMode.Bypass || (request.RepeatKey is { Length: > 0 } key && conv.AlwaysApproved.Contains(key)))
        {
            return Task.FromResult(true);
        }
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = conv.Cts?.Token ?? CancellationToken.None;
        UiThreadDispatcher.Post(() =>
        {
            if (_detached || token.IsCancellationRequested || conv.PendingApproval is not null)
            {
                tcs.TrySetResult(false);
                return;
            }
            conv.PendingApproval = new PendingApprovalItem(request, tcs);
            NotifyUiChanged();
        });
        return tcs.Task;
    }

    public void ApprovePending() => ResolveApproval(true);
    public void ApproveAlwaysPending() => ResolveApproval(true, remember: true);
    public void RejectPending() => ResolveApproval(false);

    private void ResolveApproval(bool approve, bool remember = false)
    {
        Conversation conv = ActiveConversation;
        if (conv.PendingApproval is not { } item) return;
        if (remember && item.Request.RepeatKey is { } key) conv.AlwaysApproved.Add(key);
        conv.PendingApproval = null;
        item.Decision.TrySetResult(approve);
        NotifyUiChanged();
    }

    private void OnToolFileChanged(FileChange change)
    {
        Conversation conv = Cur;
        UiThreadDispatcher.Post(() =>
        {
            conv.ChangedFiles.Add(change);
            if (conv.Messages.LastOrDefault(m => !m.IsUser) is { } bubble
                && bubble.ToolCalls.LastOrDefault() is { } tc)
            {
                tc.DiffPath = change.Path;
                tc.DiffBefore = change.Before ?? "";
                tc.DiffAfter = change.After ?? "";
            }
            if (IsForeground) NotifyUiChanged();
        });
    }

    private void HandleContinueResume()
    {
        if (ActiveConversation.ResumeCheckpoint is not { } cp) return;
        bool inject = ActiveConversation.ResumeInjectSteps;
        ActiveConversation.ResumeCheckpoint = null;
        new RunCheckpointStore(_context.DataDirectory).Delete(cp.ConversationId);
        string earlier = "";
        if (inject)
        {
            (List<ChatMessage> restored, earlier) = RunCheckpointStore.Restore(cp);
            ActiveConversation.History.AddRange(restored);
        }
        string prompt = BuildResumePrompt(cp, earlier);
        _ = SendAsync(prompt, fromUser: false);
    }

    private void HandleDismissResume()
    {
        if (ActiveConversation.ResumeCheckpoint is not { } cp) return;
        ActiveConversation.ResumeCheckpoint = null;
        new RunCheckpointStore(_context.DataDirectory).Delete(cp.ConversationId);
        NotifyUiChanged();
    }

    internal async Task<(ResolvedModel Model, ProviderCredential Credential)> ResolveSubagentModelAsync(
        string? requestedModelId, CancellationToken ct)
    {
        ResolvedModel model = (!string.IsNullOrWhiteSpace(requestedModelId) ? _settings.FindModel(requestedModelId) : null)
            ?? ActiveProvider
            ?? throw new InvalidOperationException(_loc["NoProvider"]);
        ProviderCredential credential = await _store.ResolveCredentialAsync(model, ct);
        return (model, credential);
    }
}
