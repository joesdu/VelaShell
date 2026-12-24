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
/// Multi-agent team console built with <see cref="ArcAgentStatus"/>, <see cref="ArcAgentPlan"/>,
/// <see cref="ArcAgentTimeline"/>, <see cref="ArcSparkline"/>, <see cref="ArcMarkdown"/>, and GPU <see cref="VectorPath"/> topology.
/// </summary>
public sealed partial class TeamConsoleView
{
    internal sealed record MemberStatusRow(string Name, ArcAgentPhase Phase, string Activity);

    internal const double WideBreakpoint = 1150;
    private static readonly double[] SpanSteps = [60, 90, 120, 180, 240, 300, 420, 600, 900, 1200, 1800, 2700, 3600, 5400, 7200, 10800, 14400, 21600];

    private readonly TeamConsoleSession _session;
    private readonly ITeamConsoleHost _host;
    private readonly Loc _loc;
    private readonly ArcScopedState<int> _revision = new(0);
    private readonly ArcScopedState<string?> _selectedMember = new(null);
    private NodeId _graphCanvasNode = NodeId.None;
    private IDisposable? _themeSub;

    internal string TeamId => _session.Team.TeamId;
    private TeamBoardSnapshot Team => _session.Team;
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
    public string TopologyTitle => _loc["TeamConsoleTitle"];
    public string PlanTitle => _loc["TeamTasks"];
    public string TimelineTitle => _loc["TeamMessages"];
    public string MembersStatLabel => _loc["TeamMembers"];
    public string TasksStatLabel => _loc["TeamTasks"];
    public string MessagesStatLabel => _loc["TeamMessages"];
    public string TokensStatLabel => _loc["UsageInput"];
    public static float GraphCanvasWidthPx => 440f;
    public static float GraphCanvasHeightPx => 220f;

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

    public IReadOnlyList<double> TeamTelemetryValues
    {
        get
        {
            _ = _revision.Value;
            return _session.Telemetry.Team.Count >= 2 ? _session.Telemetry.Team : [0, 0];
        }
    }

    internal IReadOnlyList<MemberStatusRow> MemberCards
    {
        get
        {
            _ = _revision.Value;
            var rows = new List<MemberStatusRow>(Team.Members.Count);
            foreach (TeamMemberInfo member in Team.Members)
            {
                TeamMemberState state = TeamConsoleModel.StateOf(member, Team, Runs);
                ArcAgentPhase phase = state switch
                {
                    TeamMemberState.Working => ArcAgentPhase.Running,
                    TeamMemberState.Thinking => ArcAgentPhase.Thinking,
                    TeamMemberState.Waiting => ArcAgentPhase.Waiting,
                    TeamMemberState.Blocked => ArcAgentPhase.Error,
                    _ => ArcAgentPhase.Idle
                };
                TeamMemberUsage usage = TeamConsoleModel.UsageOf(member, Team, Runs);
                rows.Add(new MemberStatusRow(member.Name, phase, $"{member.Role} · {ChatFormatting.Compact(usage.Total)}"));
            }
            return rows;
        }
    }

    public IReadOnlyList<ArcAgentPlanStep> PlanSteps
    {
        get
        {
            _ = _revision.Value;
            var steps = new List<ArcAgentPlanStep>(Team.Tasks.Count);
            foreach (TeamTaskInfo task in Team.Tasks)
            {
                ArcAgentStepStatus status = task.Status switch
                {
                    "completed" => ArcAgentStepStatus.Done,
                    "running" => ArcAgentStepStatus.Running,
                    "failed" or "blocked" => ArcAgentStepStatus.Failed,
                    _ => ArcAgentStepStatus.Pending
                };
                string note = TeamNotes.Localize(task.Note, _loc, id => Team.Tasks.FirstOrDefault(t => t.Id == id)?.Title ?? id);
                string detail = string.IsNullOrEmpty(note) ? task.Assignee : $"{task.Assignee} · {note}";
                steps.Add(new ArcAgentPlanStep(task.Id, task.Title, status, detail));
            }
            return steps;
        }
    }

    public IReadOnlyList<ArcAgentTraceEvent> TraceEvents
    {
        get
        {
            _ = _revision.Value;
            var events = new List<ArcAgentTraceEvent>(Team.Messages.Count);
            for (int i = 0; i < Team.Messages.Count; i++)
            {
                TeamMessageInfo msg = Team.Messages[i];
                ArcAgentTraceKind kind = msg.Kind switch
                {
                    "peer" => ArcAgentTraceKind.Handoff,
                    "result" => ArcAgentTraceKind.ToolResult,
                    _ => ArcAgentTraceKind.Thought
                };
                events.Add(new ArcAgentTraceEvent(
                    $"msg-{i}",
                    kind,
                    $"{msg.From} → {msg.To}",
                    msg.Text,
                    msg.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)));
            }
            return events;
        }
    }

    public string SelectedMemberTitle => _selectedMember.Value ?? "";

    public string SelectedMemberSummary
    {
        get
        {
            _ = _revision.Value;
            if (_selectedMember.Value is not { } name) return "";
            SubagentSnapshot? run = Runs.LastOrDefault(r => r.Role == name);
            return run?.Summary ?? "";
        }
    }

    public void SelectMember(string name) => _selectedMember.Value = name;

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
        _revision.Value = _revision.Peek() + 1;
        if (MountedArena is { } arena)
        {
            SyncTopologyVector(arena);
        }
    });

    private void SyncTopologyVector(NodeArena arena)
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

        ArcGlobalToken token = CurrentArcToken;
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
            layers.Add(new VectorPathLayer(pb.Build(), w, h, FillRgba: 0u, StrokeRgba: stroke.Packed, StrokeWidth: 1.5f));
        }

        foreach ((string name, UiPoint p) in positions)
        {
            float cx = ox + ((float)p.X * scale);
            float cy = oy + ((float)p.Y * scale);
            float r = MathF.Max(8f, (float)TeamConsoleModel.NodeRadius * scale * 0.65f);
            var nb = new VectorPathBuilder(12);
            AppendCircle(nb, cx, cy, r);
            ColorRgba fill = name == TeamConsoleModel.Lead ? token.Accent : token.SurfaceRaised;
            ColorRgba stroke = name == TeamConsoleModel.Lead ? token.AccentStrong : token.Info;
            layers.Add(new VectorPathLayer(nb.Build(), w, h, FillRgba: fill.Packed, StrokeRgba: stroke.Packed, StrokeWidth: 1.5f));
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
        _revision.Attach(ref disposables);
        _selectedMember.Attach(ref disposables);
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
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
        SyncTopologyVector(arena);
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
