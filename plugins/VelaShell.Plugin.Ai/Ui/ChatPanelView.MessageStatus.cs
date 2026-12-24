using Microsoft.Extensions.AI;
using VelaShell.Plugin.Ai.Configuration;
using WowUI.ArcDesign;

namespace VelaShell.Plugin.Ai.Ui;

public partial class ChatPanelView
{
    private const int MaxFollowUpSuggestions = 3;
    private const int MaxSuggestionCharacters = 42;
    private CancellationTokenSource? _followUpCts;

    internal Task? SuggestionTask { get; private set; }

    internal IReadOnlyList<string> FollowUpSuggestions
    {
        get
        {
            _ = _revision.Value;
            return ActiveConversation.FollowUpSuggestions;
        }
    }

    internal string FollowUpSuggestionsTitle => _loc["FollowUpSuggestions"];

    internal static string SuggestionLabel(string suggestion)
    {
        string text = suggestion.Trim();
        if (text.Length <= MaxSuggestionCharacters) return text;
        return text[..MaxSuggestionCharacters] + "…";
    }

    internal bool ShowActivityRegion
    {
        get
        {
            _ = _revision.Value;
            return ActiveConversation.Busy
                || (ActiveConversation.RuntimeStatus.Length > 0
                    && (_settings.Mode != ChatMode.Chat || ActiveConversation.RuntimeToolCalls > 0));
        }
    }

    internal string ActivitySummary
    {
        get
        {
            _ = _revision.Value;
            MessageItem? latest = ActiveConversation.Messages.LastOrDefault(message => !message.IsUser);
            if (ActiveConversation.Busy)
            {
                return latest is null ? _loc["PhaseThinking"] : PhaseLabel(latest);
            }

            Conversation conversation = ActiveConversation;
            return _loc.F("AgentRuntime", conversation.RuntimeStatus, conversation.RuntimeToolCalls,
                conversation.RuntimeSuccessfulToolCalls, conversation.RuntimeFailedToolCalls,
                conversation.RuntimeElapsed.TotalSeconds);
        }
    }

    internal string ActivityDetail
    {
        get
        {
            _ = _revision.Value;
            MessageItem? latest = ActiveConversation.Messages.LastOrDefault(message => !message.IsUser);
            ToolCallItem? running = latest?.ToolCalls.LastOrDefault(tool => tool.Status == ArcAgentStepStatus.Running);
            if (running is not null)
            {
                string summary = ToolDisplay.Summary(running.Arguments, 120);
                return summary.Length == 0 ? running.Name : $"{running.Name} · {summary}";
            }

            if (PendingApproval is not null)
            {
                return _loc["PhaseWaiting"];
            }

            return StatusText;
        }
    }

    internal string ToolArgumentsText(ToolCallItem tool)
    {
        string readable = ToolDisplay.Readable(tool.Arguments);
        return readable.Length == 0 ? _loc["ToolNoArguments"] : readable;
    }

    internal static string ToolResultText(ToolCallItem tool)
        => ToolDisplay.Readable(tool.Result);

    internal string ToolStatusText(ToolCallItem tool) => tool.Status switch
    {
        ArcAgentStepStatus.Running => _loc["ToolRunning"],
        ArcAgentStepStatus.Failed => _loc["ToolFailed"],
        _ => _loc["ToolDone"]
    };

    internal void HandleSuggestionSelected(string suggestion)
    {
        string text = suggestion.Trim();
        if (text.Length == 0) return;
        ClearFollowUpSuggestions();
        _ = SendAsync(text);
    }

    internal Task StartFollowUpSuggestionsAsync(Conversation conversation, string userText, string replyText,
        ResolvedModel provider, CancellationToken cancellationToken)
    {
        ClearFollowUpSuggestions();
        if (_detached || !_settings.SuggestFollowUps || AiSettingsStore.IsImageModel(provider)
            || replyText.Trim().Length == 0 || !ReferenceEquals(conversation, ActiveConversation))
        {
            SuggestionTask = Task.CompletedTask;
            return SuggestionTask;
        }

        _followUpCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = _followUpCts.Token;
        SuggestionTask = GenerateFollowUpSuggestionsAsync(conversation, userText, replyText, provider, token);
        return SuggestionTask;
    }

    private async Task GenerateFollowUpSuggestionsAsync(Conversation conversation, string userText, string replyText,
        ResolvedModel provider, CancellationToken cancellationToken)
    {
        try
        {
            ChatOptions options = new() { MaxOutputTokens = 120 };
            if (provider.Reasoning is not ReasoningLevel.Default)
            {
                options.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None, Output = ReasoningOutput.None };
            }
            AiSettingsStore.ApplyEndpointQuirks(options, provider);
            using IChatClient client = await _store.CreateClientAsync(provider, cancellationToken: cancellationToken);
            ChatResponse response = await client.GetResponseAsync(
                BuildFollowUpPrompt(userText, replyText), options, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            List<string> suggestions = ParseSuggestions(response.Text);
            await UiThreadDispatcher.InvokeAsync(() =>
            {
                if (_detached || !ReferenceEquals(conversation, ActiveConversation)) return;
                conversation.FollowUpSuggestions.Clear();
                conversation.FollowUpSuggestions.AddRange(suggestions);
                if (response.Usage is { } usage)
                {
                    conversation.TotalInputTokens += usage.InputTokenCount ?? 0;
                    conversation.TotalOutputTokens += usage.OutputTokenCount ?? 0;
                }
                NotifyUiChanged();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Follow-up suggestions unavailable: {ex.Message}");
        }
    }

    private string BuildFollowUpPrompt(string userText, string replyText) => $"""
        Suggest {MaxFollowUpSuggestions} short follow-up questions the user might ask next, based on the exchange below.
        Rules: one per line, no numbering, no bullets, no quotes, at most 8 words each,
        phrased as the user would type them, written in the user's language (UI locale: {_context.Host.Locale}).

        --- user ---
        {ChatFormatting.OneLine(userText.Trim(), 400)}

        --- assistant ---
        {ChatFormatting.OneLine(replyText.Trim(), 1200)}
        """;

    internal static List<string> ParseSuggestions(string text)
    {
        var result = new List<string>(MaxFollowUpSuggestions);
        foreach (string rawLine in text.ReplaceLineEndings("\n").Split('\n'))
        {
            string line = rawLine.Trim().TrimStart('-', '*', '•', '·', ' ');
            int marker = line.IndexOfAny(['.', ')', '、']);
            if (marker is > 0 and <= 2 && line[..marker].All(char.IsDigit))
            {
                line = line[(marker + 1)..];
            }
            line = line.Trim().Trim('"', '\'', '「', '」', '“', '”').Trim();
            if (line.Length is 0 or > 120) continue;
            result.Add(line);
            if (result.Count == MaxFollowUpSuggestions) break;
        }
        return result;
    }

    private void ClearFollowUpSuggestions()
    {
        _followUpCts?.Cancel();
        _followUpCts?.Dispose();
        _followUpCts = null;
        if (ActiveConversation.FollowUpSuggestions.Count == 0) return;
        ActiveConversation.FollowUpSuggestions.Clear();
        NotifyUiChanged();
    }

    private void DisposeFollowUpSuggestions()
    {
        _followUpCts?.Cancel();
        _followUpCts?.Dispose();
        _followUpCts = null;
    }
}
