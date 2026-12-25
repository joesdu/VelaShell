using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.PluginSdk.Ui;
using WowUI.ArcDesign;

namespace VelaShell.Plugin.Ai.Ui;

public partial class ChatPanelView
{
    private const int CommandTailMaxLines = 3;
    private const int CommandTailMaxChars = 200;
    private const int ToolDetailsMaxChars = 8000;

    [GeneratedRegex(@"^Local command exit code: (-?\d+)\r?\n(?:Elapsed: ([0-9.]+)s)?", RegexOptions.CultureInvariant)]
    private static partial Regex LocalExitPattern();

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B\][^\x07]*\x07", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscapePattern();

    private UiTimer? _commandClockTimer;

    internal Loc LocInstance => _loc;
    internal int UiRevision => _revision.Value;

    /// <summary>不进组的工具:传输卡带进度条与取消按钮,折起来就看不到进度了。</summary>
    internal static bool IsStandaloneTool(string name)
        => name is "upload_local_file" or "download_remote_file" or "transfer_status" or "transfer_wait"
            or "transfer_resume" or "transfer_cancel";

    internal static bool IsCommandTool(string name) => name is "run_command" or "run_local_command";
    internal static bool IsTaskTool(string name) => name is "task_status" or "task_wait";

    /// <summary>工具结果是不是失败 / 被拒 / 参数错 / 被取消的那几句固定话术。</summary>
    internal static bool IsFailedToolResult(string result)
        => result.StartsWith("Tool failed", StringComparison.Ordinal)
           || result.StartsWith("Invalid arguments for ", StringComparison.Ordinal)
           || result.StartsWith("Execution was cancelled", StringComparison.Ordinal)
           || SubagentOrchestrator.IsDenialResult(result);

    internal string MessageHeaderTitle(MessageItem msg)
    {
        _ = _revision.Value;
        if (msg.IsUser) return msg.Author;
        int steps = Math.Max(msg.StepCount, msg.Steps.Count(s => s.Tool is not null));
        var sb = new StringBuilder(_loc["AssistantRole"]);
        if (steps > 0)
        {
            sb.Append(" · ").Append(_loc.F("Steps", steps));
        }
        if (msg.Cancelled)
        {
            sb.Append(" · ").Append(_loc["Cancelled"]);
        }
        return sb.ToString();
    }

    internal ProcessFoldState? ProcessFoldFor(MessageItem msg)
    {
        _ = _revision.Value;
        return msg.ProcessFold;
    }

    internal bool IsProcessFoldExpanded(MessageItem msg)
    {
        _ = _revision.Value;
        return msg.ProcessFold?.Expanded == true;
    }

    internal string ProcessFoldTitle(ProcessFoldState fold)
    {
        _ = _revision.Value;
        return _loc.F("ProcessFold", fold.Actions)
            + (fold.Elapsed is { } span ? " · " + ChatFormatting.Duration(span) : "");
    }

    internal static IReadOnlyList<string> UserReferencesFor(MessageItem msg)
        => string.IsNullOrEmpty(msg.Content)
            ? []
            : [.. FileReference.Parse(msg.Content).Distinct(StringComparer.Ordinal)];

    internal static string FileReferenceDisplayName(string path) => FileReference.DisplayName(path);

    internal static string UserMessageMarkdown(MessageItem msg)
        => string.IsNullOrEmpty(msg.Content) ? "" : FileReference.Shorten(msg.Content);

    internal IReadOnlyList<TimelineEntry> TimelineFor(MessageItem msg)
    {
        _ = _revision.Value;
        if (msg.Timeline.Count > 0 || msg.ProcessFold is not null)
        {
            return msg.Timeline;
        }
        return SynthesizeFallbackTimeline(msg);
    }

    private static List<TimelineEntry> SynthesizeFallbackTimeline(MessageItem msg)
    {
        var list = new List<TimelineEntry>();
        if (!string.IsNullOrEmpty(msg.Reasoning))
        {
            list.Add(new TimelineEntry { Id = msg.Id + ":thinking", Kind = TimelineEntryKind.Thinking });
        }
        ToolGroupItem? currentGroup = null;
        foreach (ResponseStep step in msg.Steps)
        {
            if (step.Tool is { } tool)
            {
                if (IsStandaloneTool(tool.Name))
                {
                    if (currentGroup is not null)
                    {
                        currentGroup.Sealed = true;
                        currentGroup = null;
                    }
                    list.Add(new TimelineEntry { Id = "tool:" + tool.Id, Kind = TimelineEntryKind.StandaloneTool, Tool = tool });
                }
                else
                {
                    if (currentGroup is null)
                    {
                        currentGroup = new ToolGroupItem();
                        list.Add(new TimelineEntry { Id = "grp:" + step.Id, Kind = TimelineEntryKind.ToolGroup, Group = currentGroup });
                    }
                    currentGroup.Cards.Add(tool);
                }
            }
            else if (step.SteeringText is { Length: > 0 } steer)
            {
                if (currentGroup is not null)
                {
                    currentGroup.Sealed = true;
                    currentGroup = null;
                }
                list.Add(new TimelineEntry { Id = "steer:" + step.Id, Kind = TimelineEntryKind.Steering, SteeringText = steer });
            }
        }
        if (currentGroup is not null && !msg.IsStreaming)
        {
            currentGroup.Sealed = true;
        }
        if (!string.IsNullOrEmpty(msg.Content))
        {
            var prose = new TimelineEntry { Id = msg.Id + ":prose", Kind = TimelineEntryKind.Prose };
            prose.ProseBuffer.Append(msg.Content);
            list.Add(prose);
        }
        return list;
    }

    // ───────────────────────── 流式与回放时间线写入 ─────────────────────────

    internal static void AppendAssistantReasoning(MessageItem msg, string text)
    {
        if (text.Length == 0) return;
        if (msg.ThinkingStartedAtMs == 0)
        {
            msg.ThinkingStartedAtMs = Environment.TickCount64;
        }
        msg.Reasoning += text;
        msg.ReasoningSeconds = Math.Max(0, (Environment.TickCount64 - msg.ThinkingStartedAtMs) / 1000.0);
        if (!msg.Timeline.Any(e => e.Kind == TimelineEntryKind.Thinking))
        {
            msg.Timeline.Insert(0, new TimelineEntry { Id = msg.Id + ":thinking", Kind = TimelineEntryKind.Thinking });
        }
    }

    internal static void MarkAssistantThinkingDone(MessageItem msg)
    {
        if (msg.Reasoning.Length == 0 || msg.ThinkingElapsed is not null) return;
        msg.ThinkingElapsed = msg.ThinkingStartedAtMs > 0
            ? TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - msg.ThinkingStartedAtMs))
            : TimeSpan.FromSeconds(msg.ReasoningSeconds);
        msg.ReasoningSeconds = msg.ThinkingElapsed.Value.TotalSeconds;
    }

    internal static void AppendAssistantText(MessageItem msg, string text)
    {
        if (text.Length == 0) return;
        bool openingProse = msg.Timeline.Count == 0 || msg.Timeline[^1].Kind != TimelineEntryKind.Prose;
        if (openingProse)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                msg.LeadingWhitespace.Append(text);
                return;
            }
            if (msg.LeadingWhitespace.Length > 0)
            {
                string pending = msg.LeadingWhitespace.ToString();
                string indent = pending[(pending.LastIndexOf('\n') + 1)..];
                if (indent.Contains('\t') || indent.Length >= 4)
                {
                    text = indent + text;
                }
                msg.LeadingWhitespace.Clear();
            }
        }

        MarkAssistantThinkingDone(msg);
        if (openingProse && msg.Content.Length > 0 && !msg.Content.EndsWith('\n') && !text.StartsWith('\n'))
        {
            msg.Content += "\n\n";
        }
        msg.Content += text;

        if (openingProse)
        {
            SealActiveToolGroup(msg);
            msg.Timeline.Add(new TimelineEntry
            {
                Id = $"{msg.Id}:prose:{msg.Timeline.Count}",
                Kind = TimelineEntryKind.Prose
            });
        }
        msg.Timeline[^1].ProseBuffer.Append(text);
    }

    internal ToolCallItem? AddAssistantToolCall(MessageItem msg, string callId, string name, string argumentsJson, bool isHistoryReplay = false)
    {
        if (msg.ToolCalls.Any(t => t.Id == callId) || !msg.SeenToolCalls.Add(callId))
        {
            return null;
        }
        msg.LeadingWhitespace.Clear();
        MarkAssistantThinkingDone(msg);
        msg.StepCount++;

        if (name == ConversationNotes.ToolName)
        {
            return null;
        }
        if (name is "subagent_wait" or "subagent_status" && ActiveConversation.Subagents.Count > 0)
        {
            return null;
        }

        bool standalone = IsStandaloneTool(name);
        var tool = new ToolCallItem
        {
            Id = callId,
            Name = name,
            Arguments = argumentsJson,
            Status = ArcAgentStepStatus.Running,
            StatusIcon = ToolStatusKind.Running,
            StatusTooltip = _loc["ToolRunning"],
            IsStandalone = standalone,
            CommandRun = isHistoryReplay ? null : msg.CommandRun
        };
        tool.Diff = ToolDiff.FromArguments(name, argumentsJson);
        if (!isHistoryReplay && IsCommandTool(name))
        {
            tool.ForegroundRunning = true;
            UpdateForegroundClock(tool, running: true);
            EnsureCommandClockRunning();
        }

        msg.Steps.Add(new ResponseStep(callId, tool));
        PlaceToolCard(msg, tool);
        return tool;
    }

    internal void CompleteAssistantToolCall(MessageItem msg, string? callId, string rawResult, Exception? exception = null, bool isHistoryReplay = false)
    {
        ToolCallItem? tool = !string.IsNullOrEmpty(callId)
            ? msg.ToolCalls.FirstOrDefault(t => t.Id == callId)
            : msg.ToolCalls.LastOrDefault(t => t.Status == ArcAgentStepStatus.Running);
        if (tool is null) return;

        tool.Result = rawResult;
        tool.CommandRun ??= isHistoryReplay ? null : msg.CommandRun;
        var wall = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - tool.CreatedAtMs));
        tool.DurationMs = (int)Math.Clamp(wall.TotalMilliseconds, 0, int.MaxValue);

        if (exception is not null)
        {
            tool.ForegroundRunning = false;
            tool.IsFailed = true;
            tool.Status = ArcAgentStepStatus.Failed;
            tool.StatusIcon = ToolStatusKind.Warn;
            tool.StatusTooltip = ChatFormatting.OneLine(exception.Message, 200);
            return;
        }

        if (IsStandaloneTool(tool.Name))
        {
            tool.ForegroundRunning = false;
            tool.Status = ArcAgentStepStatus.Done;
            if (rawResult.Contains("\"state\":\"Unknown\"", StringComparison.OrdinalIgnoreCase)
                || IsFailedToolResult(rawResult))
            {
                tool.IsFailed = true;
                tool.Status = ArcAgentStepStatus.Failed;
                tool.StatusIcon = ToolStatusKind.Warn;
                tool.StatusTooltip = _loc["TransferUnknown"];
            }
            else
            {
                tool.StatusIcon = ToolStatusKind.Ok;
                tool.StatusTooltip = _loc["ToolDone"];
            }
            return;
        }

        if (CompleteCommandTool(tool, rawResult, wall, isHistoryReplay))
        {
            return;
        }

        if (IsFailedToolResult(rawResult))
        {
            tool.IsFailed = true;
            tool.Status = ArcAgentStepStatus.Failed;
            tool.StatusIcon = ToolStatusKind.Warn;
            tool.StatusTooltip = ChatFormatting.OneLine(rawResult, 200);
            return;
        }

        tool.Status = ArcAgentStepStatus.Done;
        tool.StatusIcon = ToolStatusKind.Ok;
        tool.StatusTooltip = _loc["ToolDone"];
    }

    internal static void AddAssistantSteering(MessageItem msg, string displayText)
    {
        SealActiveToolGroup(msg);
        string id = Guid.NewGuid().ToString("N");
        msg.Steps.Add(new ResponseStep(id, null, displayText));
        msg.Timeline.Add(new TimelineEntry
        {
            Id = "steer:" + id,
            Kind = TimelineEntryKind.Steering,
            SteeringText = displayText
        });
    }

    internal static void AttachAssistantFileChange(MessageItem msg, FileChange change)
    {
        ToolCallItem? fallback = null;
        foreach (ToolCallItem tool in msg.ToolCalls.Reverse())
        {
            if (tool.Name != change.ToolName || tool.FileChange is not null) continue;
            if (tool.MatchesPath(change.Path, change.OldPath))
            {
                ApplyFileChangeToTool(tool, change);
                return;
            }
            fallback ??= tool;
        }
        if (fallback is not null)
        {
            ApplyFileChangeToTool(fallback, change);
        }
    }

    private static void ApplyFileChangeToTool(ToolCallItem tool, FileChange change)
    {
        tool.FileChange = change;
        if (ToolDiff.FromChange(change) is { } diff)
        {
            tool.Diff = diff;
        }
        tool.DiffPath = change.Path;
        tool.DiffBefore = change.Before ?? "";
        tool.DiffAfter = change.After ?? "";
    }

    internal void FinishAssistantMessage(MessageItem msg, bool cancelled, TimeSpan? elapsed)
    {
        MarkAssistantThinkingDone(msg);
        foreach (ToolCallItem tool in msg.ToolCalls)
        {
            SettleForegroundClock(tool);
        }
        msg.Cancelled = cancelled;
        SealActiveToolGroup(msg);
        FoldProcess(msg, cancelled, elapsed);
        StopCommandClockIfIdle();
    }

    internal static void ResetAssistantAttempt(MessageItem msg)
    {
        msg.Content = "";
        msg.Reasoning = "";
        msg.ReasoningSeconds = 0;
        msg.ThinkingStartedAtMs = 0;
        msg.ThinkingElapsed = null;
        msg.LeadingWhitespace.Clear();
        msg.Timeline.RemoveAll(e => e.Kind is TimelineEntryKind.Prose or TimelineEntryKind.Thinking);
    }

    private static void PlaceToolCard(MessageItem msg, ToolCallItem tool)
    {
        if (tool.IsStandalone)
        {
            SealActiveToolGroup(msg);
            msg.Timeline.Add(new TimelineEntry
            {
                Id = "tool:" + tool.Id,
                Kind = TimelineEntryKind.StandaloneTool,
                Tool = tool
            });
            return;
        }

        if (msg.Timeline.Count > 0
            && msg.Timeline[^1].Kind == TimelineEntryKind.ToolGroup
            && msg.Timeline[^1].Group is { Sealed: false } activeGroup)
        {
            activeGroup.Cards.Add(tool);
            return;
        }

        SealActiveToolGroup(msg);
        var group = new ToolGroupItem();
        group.Cards.Add(tool);
        msg.Timeline.Add(new TimelineEntry
        {
            Id = "grp:" + group.Id,
            Kind = TimelineEntryKind.ToolGroup,
            Group = group
        });
    }

    private static void SealActiveToolGroup(MessageItem msg)
    {
        for (int i = msg.Timeline.Count - 1; i >= 0; i--)
        {
            if (msg.Timeline[i].Group is { Sealed: false } g)
            {
                g.Sealed = true;
            }
        }
    }

    /// <summary>
    /// 整轮收尾时把过程收进一行「工作过程」:从第一块过程内容到最后一个工具组为止,
    /// 其间的思考、工具组/卡与过渡正文挪进 <see cref="ProcessFoldState" />。
    /// 被停下、没有结论正文、或工具调用不到两次时不收。
    /// </summary>
    private static void FoldProcess(MessageItem msg, bool cancelled, TimeSpan? elapsed)
    {
        if (cancelled || msg.ProcessFold is not null) return;
        int totalTools = msg.ToolCalls.Count(t => !t.IsStandalone);
        if (totalTools < 2) return;

        int lastToolIndex = -1;
        for (int i = msg.Timeline.Count - 1; i >= 0; i--)
        {
            if (msg.Timeline[i].Kind == TimelineEntryKind.ToolGroup)
            {
                lastToolIndex = i;
                break;
            }
        }
        if (lastToolIndex < 0) return;

        bool hasConclusion = false;
        for (int i = lastToolIndex + 1; i < msg.Timeline.Count; i++)
        {
            if (msg.Timeline[i].Kind == TimelineEntryKind.Prose && !string.IsNullOrWhiteSpace(msg.Timeline[i].ProseText))
            {
                hasConclusion = true;
                break;
            }
        }
        if (!hasConclusion) return;

        var fold = new ProcessFoldState
        {
            Actions = totalTools,
            Elapsed = elapsed,
            Expanded = false
        };
        var remaining = new List<TimelineEntry>(msg.Timeline.Count);
        for (int i = 0; i < msg.Timeline.Count; i++)
        {
            TimelineEntry entry = msg.Timeline[i];
            bool foldable = i <= lastToolIndex
                && entry.Kind is TimelineEntryKind.Thinking or TimelineEntryKind.Prose or TimelineEntryKind.ToolGroup or TimelineEntryKind.Compaction;
            if (foldable)
            {
                fold.Entries.Add(entry);
            }
            else
            {
                remaining.Add(entry);
            }
        }
        if (fold.Entries.Count == 0) return;
        msg.Timeline.Clear();
        msg.Timeline.AddRange(remaining);
        msg.ProcessFold = fold;
    }

    // ───────────────────────── 命令状态与后台跟踪 ─────────────────────────

    private bool CompleteCommandTool(ToolCallItem tool, string result, TimeSpan wall, bool isHistoryReplay)
    {
        if (!IsCommandTool(tool.Name) && !IsTaskTool(tool.Name))
        {
            return false;
        }
        tool.ForegroundRunning = false;

        if (tool.Name == "run_local_command" && LocalExitPattern().Match(result) is { Success: true } match)
        {
            int exit = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            TimeSpan elapsed = match.Groups[2].Success
                && double.TryParse(match.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
                    ? TimeSpan.FromSeconds(seconds) : wall;
            ShowCommandExit(tool, exit, elapsed);
            return true;
        }

        if (!CommandJobView.TryParse(result, out CommandJobView job))
        {
            if (IsCommandTool(tool.Name) && !isHistoryReplay)
            {
                tool.CommandMeta = ChatFormatting.Duration(wall);
                tool.CommandMetaTone = CommandMetaTone.Muted;
            }
            else
            {
                tool.CommandMeta = "";
                tool.CommandMetaTone = CommandMetaTone.None;
            }
            return false;
        }

        if (job.IsTerminal)
        {
            ShowCommandTerminal(tool, job.State, job.ExitCode, job.Duration ?? (IsCommandTool(tool.Name) && !isHistoryReplay ? wall : null));
            return true;
        }

        if (!IsCommandTool(tool.Name))
        {
            tool.CommandMeta = _loc.F("CommandRunning", ChatFormatting.Duration(job.RunningFor));
            tool.CommandMetaTone = CommandMetaTone.Accent;
            tool.Status = ArcAgentStepStatus.Done;
            tool.StatusIcon = ToolStatusKind.Running;
            tool.StatusTooltip = _loc["ToolRunning"];
            return true;
        }

        BeginBackgroundCommand(tool, job, isHistoryReplay);
        return true;
    }

    private void BeginBackgroundCommand(ToolCallItem tool, CommandJobView job, bool isHistoryReplay)
    {
        tool.CommandTaskId = job.TaskId;
        tool.CommandCursor = job.NextCursor;
        tool.BackgroundSince = job.StartedAt ?? job.CreatedAt ?? DateTimeOffset.UtcNow;
        if (isHistoryReplay || tool.CommandRun is null || job.TaskId.Length == 0)
        {
            tool.Status = ArcAgentStepStatus.Done;
            tool.CommandMeta = _loc["CommandHistorical"];
            tool.CommandMetaTone = CommandMetaTone.Muted;
            tool.StatusIcon = ToolStatusKind.MutedAlert;
            tool.StatusTooltip = _loc["CommandHistoricalTip"];
            return;
        }

        tool.IsTrackingBackgroundCommand = true;
        tool.Status = ArcAgentStepStatus.Running;
        tool.StatusIcon = ToolStatusKind.Running;
        tool.StatusTooltip = _loc["CommandBackgroundTip"];
        AppendCommandTail(tool, job.Output);
        UpdateBackgroundClock(tool);
        EnsureCommandClockRunning();
        _ = PollBackgroundCommandAsync(tool);
    }

    private async Task PollBackgroundCommandAsync(ToolCallItem tool)
    {
        if (tool.BackgroundPolling || !tool.IsTrackingBackgroundCommand || tool.CommandRun is not { } run)
        {
            return;
        }
        tool.BackgroundPolling = true;
        try
        {
            CommandJobSnapshot snapshot = await run.PeekAsync(tool.CommandTaskId, tool.CommandCursor);
            if (!tool.IsTrackingBackgroundCommand) return;
            tool.CommandCursor = snapshot.NextCursor;
            AppendCommandTail(tool, snapshot.Output.Select(item => item.Text));
            if (snapshot.IsTerminal)
            {
                tool.IsTrackingBackgroundCommand = false;
                tool.StoppingBackground = false;
                TimeSpan? duration = snapshot.CompletedAt is { } done
                    ? done - (snapshot.StartedAt ?? snapshot.CreatedAt)
                    : null;
                ShowCommandTerminal(tool, snapshot.State.ToString(), snapshot.ExitCode, duration);
                StopCommandClockIfIdle();
            }
            NotifyUiChanged();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (tool.IsTrackingBackgroundCommand)
            {
                tool.IsTrackingBackgroundCommand = false;
                tool.StoppingBackground = false;
                tool.Status = ArcAgentStepStatus.Done;
                tool.CommandMeta = _loc.F("CommandUntracked", ChatFormatting.Duration(DateTimeOffset.UtcNow - tool.BackgroundSince));
                tool.CommandMetaTone = CommandMetaTone.Muted;
                tool.StatusIcon = ToolStatusKind.MutedAlert;
                tool.StatusTooltip = _loc["CommandUntrackedTip"];
                StopCommandClockIfIdle();
                NotifyUiChanged();
            }
        }
        finally
        {
            tool.BackgroundPolling = false;
        }
    }

    internal async Task StopBackgroundCommandAsync(ToolCallItem tool)
    {
        if (!tool.IsTrackingBackgroundCommand || tool.StoppingBackground || tool.CommandRun is not { } run)
        {
            return;
        }
        tool.StoppingBackground = true;
        NotifyUiChanged();
        try
        {
            await run.CancelJobAsync(tool.CommandTaskId);
            await PollBackgroundCommandAsync(tool);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            tool.StoppingBackground = false;
            tool.StatusTooltip = _loc["CommandStopFailed"];
            NotifyUiChanged();
        }
    }

    private void SettleForegroundClock(ToolCallItem tool)
    {
        if (!tool.ForegroundRunning) return;
        tool.ForegroundRunning = false;
        UpdateForegroundClock(tool, running: false);
    }

    private void UpdateForegroundClock(ToolCallItem tool, bool running)
    {
        var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - tool.CreatedAtMs));
        tool.CommandMeta = running
            ? _loc.F("CommandRunning", ChatFormatting.Duration(elapsed))
            : ChatFormatting.Duration(elapsed);
        tool.CommandMetaTone = running ? CommandMetaTone.Accent : CommandMetaTone.Muted;
    }

    private void UpdateBackgroundClock(ToolCallItem tool)
    {
        tool.CommandMeta = _loc.F("CommandBackground", ChatFormatting.Duration(DateTimeOffset.UtcNow - tool.BackgroundSince));
        tool.CommandMetaTone = CommandMetaTone.Accent;
    }

    private void ShowCommandExit(ToolCallItem tool, int exit, TimeSpan elapsed)
    {
        bool ok = exit == 0;
        string meta = _loc.F("CommandExit", exit, ChatFormatting.Duration(elapsed));
        tool.CommandMeta = meta;
        tool.CommandMetaTone = ok ? CommandMetaTone.Muted : CommandMetaTone.Warning;
        tool.Status = ok ? ArcAgentStepStatus.Done : ArcAgentStepStatus.Failed;
        tool.StatusIcon = ok ? ToolStatusKind.Ok : ToolStatusKind.Warn;
        tool.StatusTooltip = ok ? _loc["ToolDone"] : meta;
        tool.IsFailed = !ok;
    }

    private void ShowCommandTerminal(ToolCallItem tool, string state, int? exitCode, TimeSpan? duration)
    {
        string time = duration is { } span && span >= TimeSpan.Zero ? ChatFormatting.Duration(span) : "";
        if (exitCode is { } exit && state is nameof(CommandJobState.Succeeded) or nameof(CommandJobState.Failed))
        {
            ShowCommandExit(tool, exit, duration ?? TimeSpan.Zero);
            if (time.Length == 0)
            {
                tool.CommandMeta = _loc.F("CommandExit", exit, "-");
                tool.CommandMetaTone = exit == 0 ? CommandMetaTone.Muted : CommandMetaTone.Warning;
            }
            return;
        }

        string label = _loc[state switch
        {
            nameof(CommandJobState.Succeeded) => "ToolDone",
            nameof(CommandJobState.Cancelled) => "CommandCancelled",
            nameof(CommandJobState.TimedOut) => "CommandTimedOut",
            nameof(CommandJobState.Failed) => "CommandFailed",
            _ => "CommandOutcomeUnknown"
        }];
        bool ok = state == nameof(CommandJobState.Succeeded);
        tool.CommandMeta = time.Length == 0 ? label : _loc.F("CommandEnded", label, time);
        tool.CommandMetaTone = ok ? CommandMetaTone.Muted : CommandMetaTone.Warning;
        tool.Status = ok ? ArcAgentStepStatus.Done : ArcAgentStepStatus.Failed;
        tool.StatusIcon = ok ? ToolStatusKind.Ok : ToolStatusKind.Warn;
        tool.StatusTooltip = label;
        tool.IsFailed = !ok;
    }

    private static void AppendCommandTail(ToolCallItem tool, IEnumerable<string> chunks)
    {
        foreach (string chunk in chunks)
        {
            string clean = AnsiEscapePattern().Replace(chunk, "");
            foreach (string line in clean.Split('\n'))
            {
                string trimmed = line.TrimEnd('\r');
                int carriage = trimmed.LastIndexOf('\r');
                if (carriage >= 0) trimmed = trimmed[(carriage + 1)..];
                if (string.IsNullOrWhiteSpace(trimmed)) continue;
                string safe = new([.. trimmed.Where(c => c == '\t' || !char.IsControl(c))]);
                if (safe.Length > CommandTailMaxChars) safe = safe[..CommandTailMaxChars] + "…";
                tool.BackgroundTailLines.Add(safe);
            }
        }
        if (tool.BackgroundTailLines.Count > CommandTailMaxLines)
        {
            tool.BackgroundTailLines.RemoveRange(0, tool.BackgroundTailLines.Count - CommandTailMaxLines);
        }
    }

    private void EnsureCommandClockRunning()
    {
        if (_detached) return;
        _commandClockTimer ??= new UiTimer(TimeSpan.FromSeconds(1), OnCommandClockTick);
        if (!_commandClockTimer.IsEnabled)
        {
            _commandClockTimer.Start();
        }
    }

    private void OnCommandClockTick()
    {
        if (_detached)
        {
            DisposeCommandClock();
            return;
        }
        bool anyActive = false;
        foreach (Conversation conv in _conversations.Values)
        {
            foreach (MessageItem msg in conv.Messages)
            {
                foreach (ToolCallItem tool in msg.ToolCalls)
                {
                    if (tool.ForegroundRunning)
                    {
                        UpdateForegroundClock(tool, running: true);
                        anyActive = true;
                    }
                    else if (tool.IsTrackingBackgroundCommand)
                    {
                        UpdateBackgroundClock(tool);
                        _ = PollBackgroundCommandAsync(tool);
                        anyActive = true;
                    }
                }
            }
        }
        if (!anyActive)
        {
            _commandClockTimer?.Stop();
            return;
        }
        NotifyUiChanged();
    }

    private void StopCommandClockIfIdle()
    {
        if (_commandClockTimer is null) return;
        bool anyActive = _conversations.Values
            .SelectMany(c => c.Messages)
            .SelectMany(m => m.ToolCalls)
            .Any(t => t.ForegroundRunning || t.IsTrackingBackgroundCommand);
        if (!anyActive)
        {
            _commandClockTimer.Stop();
        }
    }

    private void DisposeCommandClock()
    {
        _commandClockTimer?.Dispose();
        _commandClockTimer = null;
    }

    // ───────────────────────── 折叠交互与差异打开 ─────────────────────────

    internal void ToggleProcessFold(MessageItem msg)
    {
        if (msg.ProcessFold is not { } fold) return;
        fold.Expanded = !fold.Expanded;
        NotifyUiChanged();
    }

    internal void ToggleToolGroup(ToolGroupItem group)
    {
        group.Expanded = !group.Expanded;
        NotifyUiChanged();
    }

    internal void ToggleToolExpanded(ToolCallItem tool) => SetToolExpanded(tool, !tool.Expanded);

    /// <summary>Persists the tool card expansion choice across reactive and streaming renders.</summary>
    internal void SetToolExpanded(ToolCallItem tool, bool expanded)
    {
        if (tool.Expanded == expanded) return;
        tool.Expanded = expanded;
        NotifyUiChanged();
    }

    internal void ToggleThinking(MessageItem msg)
    {
        msg.ThinkingUserToggled = true;
        msg.ReasoningExpanded = !msg.ReasoningExpanded;
        NotifyUiChanged();
    }

    internal void ToggleCompaction(TimelineEntry entry)
    {
        entry.CompactionExpanded = !entry.CompactionExpanded;
        NotifyUiChanged();
    }

    internal string ThinkingHeaderTitle(MessageItem msg)
    {
        _ = _revision.Value;
        if (msg.ThinkingElapsed is { } done)
        {
            return _loc.F("ThinkingDone", ChatFormatting.Duration(done));
        }
        if (!msg.IsStreaming && msg.ReasoningSeconds > 0)
        {
            return _loc.F("ThinkingDone", ChatFormatting.Duration(TimeSpan.FromSeconds(msg.ReasoningSeconds)));
        }
        return _loc["ThinkingActive"];
    }

    internal string ToolGroupTitle(ToolGroupItem group)
    {
        _ = _revision.Value;
        bool running = !group.Sealed && group.Cards.Any(c => c.Status == ArcAgentStepStatus.Running);
        return _loc.F(running ? "ToolGroupRunning" : "ToolGroupDone", group.Cards.Count);
    }

    internal string ToolGroupDetail(ToolGroupItem group)
    {
        _ = _revision.Value;
        var sb = new StringBuilder();
        foreach (IGrouping<string, ToolCallItem> g in group.Cards.GroupBy(c => c.Name).OrderByDescending(g => g.Count()).Take(3))
        {
            if (sb.Length > 0) sb.Append(" · ");
            sb.Append(g.Key).Append(" ×").Append(g.Count());
        }
        int failed = group.Cards.Count(c => c.IsFailed || c.Status == ArcAgentStepStatus.Failed);
        if (failed > 0)
        {
            sb.Append(" · ").Append(_loc.F("ToolGroupFailed", failed));
        }
        return sb.ToString();
    }

    internal static string TruncateToolText(string text)
        => text.Length <= ToolDetailsMaxChars ? text : text[..ToolDetailsMaxChars] + "\n…";

    internal void OpenToolDiffDocument(ToolCallItem tool)
    {
        if (tool.ResolveDiff() is not { } diff) return;
        if (tool.FileChange is { } change)
        {
            ChangedFileEntry? entry = ActiveConversation.ChangedFiles.Find(change.Location, change.Path);
            if (entry is not null)
            {
                _ = OpenFileDiffAsync(entry);
                return;
            }
            var doc = new FileDiffDocument(change.Path, change.Location, change.OldPath, diff)
            {
                RawLocation = change.Location,
                Before = change.Before,
                After = change.After,
                HasFullText = change.Before is not null || change.After is not null,
                Kind = change.Kind
            };
            _ = ShowToolDiffTabAsync(doc);
            return;
        }

        string path = diff.Path ?? tool.Name;
        string? location = GuessToolLocation(tool);
        var fragmentDoc = new FileDiffDocument(path, location, null, diff)
        {
            RawLocation = location
        };
        _ = ShowToolDiffTabAsync(fragmentDoc);
    }

    private async Task ShowToolDiffTabAsync(FileDiffDocument doc)
    {
        await _context.Ui.ShowPanelAsync(
            new PanelOptions
            {
                Title = Path.GetFileName(doc.Path.Replace('\\', '/')),
                Icon = AiIcon.Panel,
                DisplayMode = PanelDisplayMode.Document,
                Placement = PanelPlacement.Tabs
            },
            () => new FileDiffDocumentView(doc, _loc, themeApi: _context.Theme));
    }

    private string? GuessToolLocation(ToolCallItem tool)
    {
        Dictionary<string, string> args = ScalarArguments(tool.Arguments);
        if (tool.Name.EndsWith("_local_file", StringComparison.Ordinal))
        {
            string? ws = args.GetValueOrDefault("workspaceId") is { Length: > 0 } w ? w : _settings.LocalDefaultWorkspaceId;
            return string.IsNullOrEmpty(ws) ? null : "local:" + ws;
        }
        if (tool.Name.EndsWith("_remote_file", StringComparison.Ordinal))
        {
            string? session = args.GetValueOrDefault("sessionId") is { Length: > 0 } s ? s : ActiveConversation.SessionKey;
            return string.IsNullOrEmpty(session) ? null : "remote:" + session;
        }
        return null;
    }

    private static Dictionary<string, string> ScalarArguments(string json)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return result;
            foreach (JsonProperty prop in document.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { } val)
                {
                    result[prop.Name] = val;
                }
            }
        }
        catch (JsonException) { }
        return result;
    }

    /// <summary>run_command / task_status / task_wait 结果 JSON 里界面关心的那几项。</summary>
    private readonly record struct CommandJobView(
        string TaskId, string State, int? ExitCode,
        DateTimeOffset? CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt,
        IReadOnlyList<string> Output, long NextCursor)
    {
        public bool IsTerminal => State is nameof(CommandJobState.Succeeded) or nameof(CommandJobState.Failed)
            or nameof(CommandJobState.Cancelled) or nameof(CommandJobState.TimedOut) or nameof(CommandJobState.Unknown);

        public TimeSpan? Duration => CompletedAt is { } done && (StartedAt ?? CreatedAt) is { } start ? done - start : null;

        public TimeSpan RunningFor => (StartedAt ?? CreatedAt) is { } start
            ? DateTimeOffset.UtcNow - start
            : TimeSpan.Zero;

        public static bool TryParse(string json, out CommandJobView view)
        {
            view = default;
            if (json.Length == 0 || json[0] != '{') return false;
            try
            {
                using var document = JsonDocument.Parse(json);
                JsonElement root = document.RootElement;
                if (Get(root, "state") is not { ValueKind: JsonValueKind.String } state
                    || Get(root, "taskId") is not { ValueKind: JsonValueKind.String } taskId)
                {
                    return false;
                }
                var output = new List<string>();
                if (Get(root, "output") is { ValueKind: JsonValueKind.Array } items)
                {
                    foreach (JsonElement item in items.EnumerateArray())
                    {
                        if (Get(item, "Text") is { ValueKind: JsonValueKind.String } text)
                        {
                            output.Add(text.GetString()!);
                        }
                    }
                }
                view = new CommandJobView(
                    taskId.GetString()!,
                    state.GetString()!,
                    Get(root, "exitCode") is { ValueKind: JsonValueKind.Number } exit && exit.TryGetInt32(out int code) ? code : null,
                    Time(root, "CreatedAt"),
                    Time(root, "StartedAt"),
                    Time(root, "CompletedAt"),
                    output,
                    Get(root, "nextCursor") is { ValueKind: JsonValueKind.Number } next && next.TryGetInt64(out long cursor) ? cursor : 0);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static JsonElement? Get(JsonElement element, string name)
        {
            if (element.ValueKind != JsonValueKind.Object) return null;
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value;
                }
            }
            return null;
        }

        private static DateTimeOffset? Time(JsonElement root, string name) =>
            Get(root, name) is { ValueKind: JsonValueKind.String } value && value.TryGetDateTimeOffset(out DateTimeOffset time)
                ? time : null;
    }
}
