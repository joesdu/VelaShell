using System.Globalization;
using System.Text;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary><see cref="DiffView" /> 的摆放方式。</summary>
internal enum DiffViewMode
{
    Inline,
    Window
}

/// <summary>
/// Compact unified diff viewer backed by <see cref="ArcDiffEditor"/> and <see cref="LineDiffResult"/> folding.
/// </summary>
public sealed partial class DiffView
{
    internal const int MaxRenderedLines = 1500;

    internal sealed record DiffDisplayRow(
        string Key,
        bool IsGap,
        int Section,
        int HiddenStart,
        int HiddenCount,
        DiffLineKind Kind,
        string OldNumText,
        string NewNumText,
        string Prefix,
        string Text);

    private readonly Loc _loc;
    private readonly ToolFileDiff _diff;
    private readonly DiffViewMode _mode;
    private readonly string? _title;
    private readonly string? _actionLabel;
    private readonly Action? _onAction;
    private readonly string? _languagePath;
    private readonly IReadOnlyList<DiffLine>[] _collapsed;
    private readonly Dictionary<(int Section, int Start), int> _expanded = [];
    private readonly ArcScopedState<int> _revision = new(0);

    internal event Action? RowsChanged;

    internal bool IsHighlighted => SyntaxHighlighter.LanguageForPath(_languagePath ?? _diff.Path) is not null;

    internal DiffView(ToolFileDiff diff, Loc loc, DiffViewMode mode, string? title = null, int context = 3,
        string? actionLabel = null, Action? onAction = null, string? languagePath = null)
    {
        _diff = diff;
        _loc = loc;
        _mode = mode;
        _title = title;
        _actionLabel = actionLabel;
        _onAction = onAction;
        _languagePath = languagePath ?? diff.Path;
        _collapsed = [.. diff.Sections.Select(section => section.Collapse(context))];
        (OriginalText, ModifiedText) = ReconstructSides(diff);
    }

    public string HeaderTitle => _title ?? _diff.Path ?? "";
    public string AddedBadgeText => $"+{_diff.Added}";
    public string RemovedBadgeText => $"−{_diff.Removed}";
    public string? ActionLabel => _actionLabel;
    public bool ShowLineNumbers => _diff.HasLineNumbers;
    public bool IsCompactMode => _mode == DiffViewMode.Inline;
    public bool UseArcDiffEditor => _diff.Sections.Count == 1 && !_collapsed[0].Any(l => l.Kind == DiffLineKind.Gap);
    public string OriginalText { get; }
    public string ModifiedText { get; }
    public ArcSyntaxLanguage DetectedLanguage => SyntaxHighlighter.LanguageForPath(_languagePath) ?? ArcSyntaxLanguage.PlainText;

    internal IReadOnlyList<DiffDisplayRow> RenderedRows
    {
        get
        {
            _ = _revision.Value;
            var rows = new List<DiffDisplayRow>();
            int idx = 0;
            bool first = true;
            for (int section = 0; section < _collapsed.Length; section++)
            {
                if (_collapsed[section].Count == 0) continue;
                if (!first)
                {
                    rows.Add(new DiffDisplayRow($"sep-{idx++}", true, section, -1, 0, DiffLineKind.Gap, "", "", " ", "⋯"));
                }
                first = false;
                foreach (DiffLine line in _collapsed[section])
                {
                    if (rows.Count >= MaxRenderedLines) break;
                    if (line.Kind == DiffLineKind.Gap)
                    {
                        bool open = _expanded.ContainsKey((section, line.HiddenStart));
                        string label = (open ? "▾ " : "▸ ") + _loc.F("DiffHiddenLines", line.HiddenCount);
                        rows.Add(new DiffDisplayRow($"gap-{section}-{line.HiddenStart}", true, section, line.HiddenStart, line.HiddenCount,
                            DiffLineKind.Gap, "", "", " ", label));
                        if (open)
                        {
                            for (int i = 0; i < line.HiddenCount && rows.Count < MaxRenderedLines; i++)
                            {
                                DiffLine hidden = _diff.Sections[section].Lines[line.HiddenStart + i];
                                rows.Add(MakeLineRow($"h-{section}-{line.HiddenStart}-{i}", section, hidden));
                            }
                        }
                    }
                    else
                    {
                        rows.Add(MakeLineRow($"r-{idx++}", section, line));
                    }
                }
            }

            if (rows.Count == 0)
            {
                rows.Add(new DiffDisplayRow("empty", true, -1, -1, 0, DiffLineKind.Gap, "", "", " ", _loc["DiffNoChanges"]));
            }
            return rows;
        }
    }

    public void ToggleGap(int section, int hiddenStart, int hiddenCount)
    {
        if (section < 0 || hiddenStart < 0 || hiddenCount <= 0) return;
        (int section, int hiddenStart) key = (section, hiddenStart);
        if (!_expanded.Remove(key))
        {
            _expanded.Add(key, hiddenCount);
        }
        _revision.Value = _revision.Peek() + 1;
        RowsChanged?.Invoke();
    }

    private void TriggerAction() => _onAction?.Invoke();

    private static DiffDisplayRow MakeLineRow(string key, int section, DiffLine line)
    {
        string oldNum = line.OldNumber > 0 ? line.OldNumber.ToString(CultureInfo.InvariantCulture) : "";
        string newNum = line.NewNumber > 0 ? line.NewNumber.ToString(CultureInfo.InvariantCulture) : "";
        string prefix = line.Kind switch
        {
            DiffLineKind.Added => "+",
            DiffLineKind.Removed => "-",
            _ => " "
        };
        return new DiffDisplayRow(key, false, section, -1, 0, line.Kind, oldNum, newNum, prefix, line.Text.Replace("\t", "    ", StringComparison.Ordinal));
    }

    private static (string Original, string Modified) ReconstructSides(ToolFileDiff diff)
    {
        var orig = new StringBuilder();
        var mod = new StringBuilder();
        foreach (LineDiffResult section in diff.Sections)
        {
            foreach (DiffLine line in section.Lines)
            {
                if (line.Kind != DiffLineKind.Added)
                {
                    if (orig.Length > 0) orig.Append('\n');
                    orig.Append(line.Text);
                }
                if (line.Kind != DiffLineKind.Removed)
                {
                    if (mod.Length > 0) mod.Append('\n');
                    mod.Append(line.Text);
                }
            }
        }
        return (orig.ToString(), mod.ToString());
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        _revision.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }
}
