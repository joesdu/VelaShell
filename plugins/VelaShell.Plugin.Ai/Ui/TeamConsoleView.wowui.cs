using System.Globalization;
using System.Text.RegularExpressions;
using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk.Theming;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>团队控制台向聊天面板要的那几样东西:文案、模型配置、链接怎么开。</summary>
internal interface ITeamConsoleHost
{
    Loc Loc { get; }
    ResolvedModel? FindModel(string? modelId);
    string ReasoningLabel(ResolvedModel model);
    void OpenLink(Uri uri);
}

/// <summary>
/// Live and historical team snapshots share the same topology, task timeline and drill-down views.
/// </summary>
public sealed partial class TeamConsoleView
{
    private sealed record MemberRow(string Id, string Name, string Role, string Model, string State, string Activity,
        TeamMemberUsage? Usage, string Context, string Total, IReadOnlyList<double> Rate);
    private sealed record TaskRow(string Id, string Title, string Label, string Owner, string Note, string Timing, CssLength BeforeWidth, CssLength LengthWidth, CssLength AfterWidth, ColorRgba Color);
    private sealed record ModelRow(string Key, string Name, string Detail, float Tokens);

    internal const double WideBreakpoint = 1150;
    private static readonly double[] SpanSteps = [60, 90, 120, 180, 240, 300, 420, 600, 900, 1200, 1800, 2700, 3600, 5400, 7200, 10800, 14400, 21600];

    private readonly TeamConsoleSession _session;
    private readonly ITeamConsoleHost _host;
    private readonly Loc _loc;
    private readonly ArcScopedState<int> _revision = new(0);
    private readonly ArcScopedState<bool> _labels = new(true);
    private List<MemberRow>? _members;
    private bool _disposed;
    private NodeId _graphCanvasNode = NodeId.None;
    private IDisposable? _themeSub;
    private ArcGlobalToken? _resolvedToken;

    internal string TeamId => _session.Team.TeamId;
    private TeamBoardSnapshot Team { get { _ = _revision.Value; return _session.Team; } }
    private IReadOnlyList<SubagentSnapshot> Runs => _session.Runs;

    internal TeamConsoleView(TeamConsoleSession session, ITeamConsoleHost host, IHostThemeApi? themeApi = null)
    {
        _session = session;
        _host = host;
        _loc = host.Loc;
        if (themeApi is not null)
        {
            _themeSub = AiThemeBridge.Attach(this, themeApi, out _);
        }
    }

    public string HeaderTitle => _loc["TeamConsoleTitle"];
    public string GoalText => Team.Goal;
    public string SubtitleText => $"{Team.Goal} · {ChatFormatting.Duration(Team.Elapsed)}";
    public string TopologyTitle => _loc["TeamGraph"];
    public string PlanTitle => _loc["TeamGantt"];
    public string TimelineTitle => _loc["TeamFeed"];
    public string MembersStatLabel => _loc["TeamStatActive"];
    public string TasksStatLabel => _loc["TeamStatTasks"];
    public string MessagesStatLabel => _loc["TeamStatMessages"];
    public string TokensStatLabel => _loc["TeamStatTokens"];
    public static float GraphCanvasWidthPx => 520f;
    public static float GraphCanvasHeightPx => 312f;

    public string PhaseLabel => Team.Phase switch
    {
        "completed" => _loc["TeamPhaseCompleted"],
        "failed" => _loc["TeamPhaseFailed"],
        "cancelled" => _loc["Cancelled"],
        _ => _loc["TeamConsoleLive"]
    };

    public ArcStatus PhaseStatus => Team.Phase switch
    {
        "completed" => ArcStatus.Success,
        "failed" or "cancelled" => ArcStatus.Warning,
        _ => ArcStatus.Info
    };

    public string MembersCountText
    {
        get { _ = _revision.Value; return Team.Members.Count.ToString(CultureInfo.InvariantCulture); }
    }

    public string TasksProgressText
    {
        get
        {
            _ = _revision.Value;
            int done = Team.Tasks.Count(t => t.Status == "completed");
            return $"{done}/{Team.Tasks.Count}";
        }
    }

    public string MessagesCountText
    {
        get { _ = _revision.Value; return Team.Messages.Count.ToString(CultureInfo.InvariantCulture); }
    }

    public string TotalTokensLabel
    {
        get
        {
            _ = _revision.Value;
            long total = Team.Members.Sum(m => TeamConsoleModel.UsageOf(m, Team, Runs).Total);
            return ChatFormatting.Compact(total);
        }
    }

    private bool HasTelemetry { get { _ = _revision.Value; return _session.Telemetry.Team.Count >= 2; } }
    public IReadOnlyList<double> TeamTelemetryValues => HasTelemetry ? [.. _session.Telemetry.Team] : [0, 0];

    private string ModelLine(string? id)
    {
        if (id is null) return "";
        if (_host.FindModel(id) is not { } model) return id;
        string reasoning = _host.ReasoningLabel(model);
        return reasoning.Length == 0 ? model.Name : $"{model.Name} · {reasoning}";
    }
    private string TokenLine(long input, long cache, long output) =>
        $"{_loc["TeamTokenInput"]} {ChatFormatting.Compact(input)} · {_loc["TeamTokenCached"]} {ChatFormatting.Compact(cache)} · {_loc["TeamTokenOutput"]} {ChatFormatting.Compact(output)}";
    private string Activity(TeamMemberInfo member)
    {
        TeamTaskInfo? task = Team.Tasks.FirstOrDefault(t => t.Assignee == member.Name && t.Status == "running");
        if (task is not null)
        {
            string activity = TeamConsoleModel.RunOf(task, Runs)?.Activity switch
            {
                SubagentOrchestrator.WaitingForApproval => _loc["SubagentWaitingApproval"],
                SubagentOrchestrator.WaitingForFileLock => _loc["SubagentWaitingLock"],
                { Length: > 0 } action => action,
                _ => _loc["TeamStateThinking"]
            };
            return $"{task.Title} · {activity}";
        }
        if (Team.Tasks.FirstOrDefault(t => t.Assignee == member.Name && t.Status == "pending") is { } pending)
            return TaskNote(pending) is { Length: > 0 } note ? note : _loc["TeamTaskPending"];
        return ChatFormatting.OneLine(Team.Messages.LastOrDefault(m => TeamConsoleModel.Involves(m, member.Name))?.Text, 90);
    }
    private static string Percent(double value) => value.ToString("0.#%", CultureInfo.InvariantCulture);
    private double ContextFraction(TeamMemberUsage? usage) => usage is { Context: > 0 } && _host.FindModel(usage.ModelId)?.MaxInputTokens is > 0 and int max
        ? Math.Min(1, (double)usage.Context / max) : 0;
    private List<MemberRow> Members
    {
        get
        {
            _ = _revision.Value;
            if (_members is not null) return _members;
            List<MemberRow> rows = [new("lead", Party("lead"), _loc["TeamLeadRole"], ModelLine(Team.LeadModelId),
                _loc["TeamState" + TeamConsoleModel.LeadState(Team)], _loc["TeamLeadAbout"], null, "", "", [])];
            foreach (TeamMemberInfo member in Team.Members)
            {
                TeamMemberUsage u = TeamConsoleModel.UsageOf(member, Team, Runs);
                double fraction = ContextFraction(u);
                string role = member.Role + " · " + _loc[member.AllowWrites ? "SubagentWritable" : "TeamMemberReadOnly"];
                if (member.AllowCommands) role += " · " + _loc["SubagentCommands"];
                rows.Add(new(member.Name, member.Name, role, ModelLine(u.ModelId), _loc["TeamState" + TeamConsoleModel.StateOf(member, Team, Runs)],
                    Activity(member), u, fraction > 0 ? _loc.F("TeamContextUse", Percent(fraction)) : "", ChatFormatting.Compact(u.Total),
                    [.. _session.Telemetry.Member(member.Name)]));
            }
            return _members = rows;
        }
    }
    private string ActiveText => $"{Team.Members.Count(m => TeamConsoleModel.StateOf(m, Team, Runs) is TeamMemberState.Working or TeamMemberState.Thinking)}/{MembersCountText}";
    private string StalledText => _loc.F("TeamStatStalled", Team.Members.Count(m => TeamConsoleModel.StateOf(m, Team, Runs) is TeamMemberState.Waiting or TeamMemberState.Blocked));
    private string Progress => Percent(Team.Tasks.Count == 0 ? 0 : (double)Team.Tasks.Count(t => t.Status == "completed") / Team.Tasks.Count);
    private string? RunModel(SubagentSnapshot run) => run.ModelId ?? Team.Members.FirstOrDefault(m => m.Name == FindTask(run.TeamTaskId)?.Assignee)?.ModelId;
    private string EstimatedCost
    {
        get
        {
            _ = _revision.Value;
            double? total = null;
            foreach (SubagentSnapshot run in Runs)
            {
                if (FindTask(run.TeamTaskId) is not null && _host.FindModel(RunModel(run)) is { } model
                    && ChatPanelView.EstimateCost(model, run.InputTokens, run.CachedInputTokens, run.OutputTokens) is { } cost)
                    total = (total ?? 0) + cost;
            }
            return total is { } value ? ChatPanelView.FormatCost(value) : "—";
        }
    }
    private List<ModelRow> ModelUsage
    {
        get
        {
            _ = _revision.Value;
            return [.. Runs.Where(r => FindTask(r.TeamTaskId) is not null).GroupBy(r => RunModel(r) ?? "")
                .Select(g => new ModelRow("m:" + g.Key, g.Key.Length == 0 ? _loc["TeamNone"] : ModelLine(g.Key),
                    TokenLine(g.Sum(r => r.InputTokens), g.Sum(r => r.CachedInputTokens), g.Sum(r => r.OutputTokens)),
                    g.Sum(r => r.InputTokens + r.OutputTokens))).OrderByDescending(row => row.Tokens)];
        }
    }
    private string RateText
    {
        get
        {
            _ = _revision.Value;
            var rate = _session.Telemetry.Team;
            if (rate.Count < 2) return _loc[Team.Phase == "running" ? "TeamRateWarming" : "TeamRateNone"];
            return _loc.F("TeamStatRate", ChatFormatting.Compact((long)rate[^1]), TeamTelemetry.Interval.TotalSeconds)
                + " · " + _loc.F("TeamRatePeak", ChatFormatting.Compact((long)rate.Max()));
        }
    }
    private string TaskLabel(TeamTaskInfo task) => _loc[task.Status switch
    {
        "completed" when task.Verdict == "FAIL" => "TeamVerdictFail", "completed" when task.Verdict == "PASS" => "TeamVerdictPass",
        "completed" => "SubagentCompleted", "running" => "SubagentRunning", "failed" or "timed_out" => "SubagentFailed",
        "blocked" => "TeamBlocked", "cancelled" => "Cancelled", _ => "TeamTaskPending"
    }];
    private string Timing(TeamTaskInfo task) => task.Elapsed > TimeSpan.Zero || task.Status == "running"
        ? _loc.F("TeamBarTip", ChatFormatting.Duration(task.StartOffset ?? TimeSpan.Zero), ChatFormatting.Duration(task.Elapsed)) : _loc["TeamTaskPending"];
    private string TaskNote(TeamTaskInfo t)
    {
        List<string> parts = [];
        if (t.Verifies is { } id) parts.Add(_loc.F("TeamReviews", Refer(id)));
        else if (t.DependsOn.Count > 0) parts.Add(_loc.F("TeamDependsOn", string.Join(", ", t.DependsOn.Select(Refer))));
        if (t.Retries > 0) parts.Add(_loc.F("TeamRetries", t.Retries));
        int reworks = t.Attempts - 1 - t.Retries;
        if (reworks > 0) parts.Add(_loc.F("TeamRework", reworks));
        if (TeamNotes.Localize(t.Note, _loc, Refer) is { Length: > 0 } note) parts.Add(note);
        return string.Join(" · ", parts);
    }
    private List<TaskRow> Timeline
    {
        get
        {
            float span = (float)SpanFor(Team.Elapsed);
            List<TaskRow> rows = [];
            foreach (TeamTaskInfo t in Team.Tasks)
            {
                float offset = Math.Clamp((float)(t.StartOffset ?? TimeSpan.Zero).TotalSeconds, 0, span);
                float length = Math.Clamp((float)t.Elapsed.TotalSeconds, 0, span - offset);
                float safeSpan = MathF.Max(0.001f, span);
                float beforePct = offset * 100f / safeSpan;
                float lengthPct = length * 100f / safeSpan;
                float afterPct = MathF.Max(0f, 100f - beforePct - lengthPct);
                rows.Add(new(t.Id, t.Title, TaskLabel(t), t.Assignee, TaskNote(t), Timing(t),
                    CssLength.Percent(beforePct), CssLength.Percent(lengthPct), CssLength.Percent(afterPct), MemberColor(t.Assignee)));
            }
            return rows;
        }
    }
    private ColorRgba MemberColor(string name)
    {
        ArcGlobalToken token = _resolvedToken ?? CurrentArcToken;
        return (Team.Members.FirstOrDefault(m => m.Name == name)?.Color % 5) switch
        {
            0 => token.Info, 1 => token.Success, 2 => token.Warning, 3 => token.AccentStrong, _ => token.Accent
        };
    }
    private void SetLabels(bool value) => _labels.Value = value;
    private sealed record GraphLink(TeamEdge Edge, string Label, float X, float Y);
    private sealed record GraphPoint(string Id, string Label, float X, float Y);
    private List<GraphPoint> Points
    {
        get
        {
            var positions = TeamConsoleModel.Layout(Team, out double width, out double height);
            double scale = Math.Min(GraphCanvasWidthPx / width, GraphCanvasHeightPx / height);
            return [.. positions.Select(kv => new GraphPoint(kv.Key, ChatFormatting.OneLine(Party(kv.Key), 11),
                (float)((kv.Value.X - width / 2) * scale + GraphCanvasWidthPx / 2 - 38),
                (float)((kv.Value.Y - height / 2) * scale + GraphCanvasHeightPx / 2 - 11)))];
        }
    }
    private List<GraphLink> Links
    {
        get
        {
            var positions = TeamConsoleModel.Layout(Team, out double width, out double height);
            double scale = Math.Min(GraphCanvasWidthPx / width, GraphCanvasHeightPx / height);
            var edges = TeamConsoleModel.Edges(Team);
            var labels = TeamConsoleModel.PlaceLabels([.. edges.Select(e => (TeamConsoleModel.Geometry(e, positions), 98 / scale, e.Kind == "assign"))], positions.Values);
            List<GraphLink> links = [];
            for (int i = 0; i < edges.Count; i++)
            {
                if (labels[i] is not { } p) continue;
                TeamEdge edge = edges[i];
                string label = _loc[edge.Kind switch { "review" => "TeamEdgeReview", "handoff" => "TeamEdgeHandoff", "collab" => "TeamEdgeCollab", _ => "TeamEdgeAssign" }];
                links.Add(new(edge, label, (float)((p.X - width / 2) * scale + GraphCanvasWidthPx / 2 - 49),
                    (float)((p.Y - height / 2) * scale + GraphCanvasHeightPx / 2 - 9)));
            }
            return links;
        }
    }

    internal static double SpanFor(TimeSpan elapsed)
    {
        double needed = elapsed.TotalSeconds * 1.1;
        foreach (double step in SpanSteps)
        {
            if (step >= needed) return step;
        }
        return Math.Ceiling(needed / 3600) * 3600;
    }

    internal void Refresh() => UiThreadDispatcher.RunOnUi(() =>
    {
        if (_disposed) return;
        _members = null;
        _revision.Value = _revision.Peek() + 1;
        if (MountedArena is { } arena)
        {
            SyncTopologyVector(arena);
        }
    });

    private void SyncTopologyVector(NodeArena arena, ArcGlobalToken? explicitToken = null)
    {
        if (_graphCanvasNode.IsNone || !arena.IsAlive(_graphCanvasNode)) return;
        Dictionary<string, UiPoint> positions = TeamConsoleModel.Layout(Team, out double layoutW, out double layoutH);
        IReadOnlyList<TeamEdge> edges = TeamConsoleModel.Edges(Team);

        float w = GraphCanvasWidthPx;
        float h = GraphCanvasHeightPx;
        float sx = layoutW > 0 ? w / (float)layoutW : 1f;
        float sy = layoutH > 0 ? h / (float)layoutH : 1f;
        float scale = MathF.Min(sx, sy);
        float ox = (w - ((float)layoutW * scale)) * 0.5f;
        float oy = (h - ((float)layoutH * scale)) * 0.5f;

        ArcGlobalToken token = explicitToken ?? _resolvedToken ?? CurrentArcToken;
        var layers = new List<VectorPathLayer>(edges.Count + positions.Count);

        foreach (TeamEdge edge in edges)
        {
            if (!positions.ContainsKey(edge.From) || !positions.ContainsKey(edge.To)) continue;
            TeamEdgeGeometry g = TeamConsoleModel.Geometry(edge, positions);
            var pb = new VectorPathBuilder(4);
            pb.MoveTo(ox + ((float)g.Start.X * scale), oy + ((float)g.Start.Y * scale));
            pb.QuadTo(
                ox + ((float)g.Control.X * scale), oy + ((float)g.Control.Y * scale),
                ox + ((float)g.End.X * scale), oy + ((float)g.End.Y * scale));
            ColorRgba stroke = edge.Kind == "review" ? token.Warning : edge.Kind == "handoff" ? token.Accent : token.BorderStrong;
            layers.Add(new VectorPathLayer(pb.Build(), w, h, FillRgba: 0u, UseCurrentColorForFill: false, StrokeRgba: stroke.Packed, StrokeWidth: 1.5f));
        }

        foreach ((string name, UiPoint p) in positions)
        {
            float cx = ox + ((float)p.X * scale);
            float cy = oy + ((float)p.Y * scale);
            float r = MathF.Max(8f, (float)TeamConsoleModel.NodeRadius * scale);
            var nb = new VectorPathBuilder(12);
            AppendCircle(nb, cx, cy, r);
            ColorRgba fill = token.SurfaceRaised;
            ColorRgba stroke = MemberColor(name);
            layers.Add(new VectorPathLayer(nb.Build(), w, h, FillRgba: fill.Packed, UseCurrentColorForFill: false, StrokeRgba: stroke.Packed, StrokeWidth: 1.8f));
            double share = ContextFraction(Members.Find(m => m.Id == name)?.Usage);
            if (share <= 0) continue;
            var ring = new VectorPathBuilder(50);
            ring.MoveTo(cx, cy - r);
            for (int i = 1; i <= 48; i++)
            {
                double angle = 2 * Math.PI * share * i / 48;
                ring.LineTo(cx + (float)Math.Sin(angle) * r, cy - (float)Math.Cos(angle) * r);
            }
            layers.Add(new VectorPathLayer(ring.Build(), w, h, FillRgba: 0u, UseCurrentColorForFill: false, StrokeRgba: stroke.Packed, StrokeWidth: 3f));
        }

        VectorPathTable.For(arena).Set(arena, _graphCanvasNode, new NodeVectorPathSpec(layers.ToArray()));
    }

    private static void AppendCircle(VectorPathBuilder b, float cx, float cy, float r)
    {
        const float k = 0.55228475f;
        float kr = k * r;
        b.MoveTo(cx + r, cy);
        b.CubicTo(cx + r, cy + kr, cx + kr, cy + r, cx, cy + r);
        b.CubicTo(cx - kr, cy + r, cx - r, cy + kr, cx - r, cy);
        b.CubicTo(cx - r, cy - kr, cx - kr, cy - r, cx, cy - r);
        b.CubicTo(cx + kr, cy - r, cx + r, cy - kr, cx + r, cy);
        b.Close();
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        AiThemeBridge.UseWindowTheme(this, ctx.Arena, ref _themeSub);
        _revision.Attach(ref disposables);
        _detail.Attach(ref disposables);
        _actionResult.Attach(ref disposables);
        _party.Attach(ref disposables);
        _kind.Attach(ref disposables);
        _query.Attach(ref disposables);
        _rail.Attach(ref disposables);
        _labels.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        NodeId canvas = _graphCanvasNode;
        _session.Changed += Refresh;
        disposables.Add(new ActionDisposable(() =>
        {
            _session.Changed -= Refresh;
            if (!canvas.IsNone && arena.IsAlive(canvas))
            {
                VectorPathTable.TryGetFor(arena)?.Clear(arena, canvas);
            }
            _graphCanvasNode = NodeId.None;
        }));
        BindConfigThemeIfPresent(arena, rootNode, ref disposables);
        SyncTopologyVector(arena);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            _themeSub?.Dispose();
            _themeSub = null;
        }
        base.Dispose(disposing);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        _resolvedToken = token;
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
        SyncTopologyVector(arena, token);
    }
}

/// <summary>引擎状态说明本地化。</summary>
internal static partial class TeamNotes
{
    [GeneratedRegex(@"^waiting for (\S+) to finish #(\S+)$")]
    private static partial Regex Busy();

    [GeneratedRegex(@"^re-review after #(\S+) rework$")]
    private static partial Regex ReReview();

    [GeneratedRegex(@"^#(\S+) (failed|cancelled|blocked)$")]
    private static partial Regex Blocked();

    public static string Localize(string note, Loc loc, Func<string, string> refer)
    {
        if (note.Length == 0 || note.StartsWith("waiting for #", StringComparison.Ordinal)
            || note.StartsWith("rework ", StringComparison.Ordinal))
        {
            return "";
        }
        if (Busy().Match(note) is { Success: true } busy)
            return loc.F("TeamWaitMember", busy.Groups[1].Value, refer(busy.Groups[2].Value));
        if (ReReview().Match(note) is { Success: true } again)
            return loc.F("TeamReReview", refer(again.Groups[1].Value));
        if (Blocked().Match(note) is { Success: true } blocked)
            return loc.F("TeamBlockedBy", refer(blocked.Groups[1].Value));
        return note == "team cancelled" ? loc["Cancelled"] : note;
    }
}
