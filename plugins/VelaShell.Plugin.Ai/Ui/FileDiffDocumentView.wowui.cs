using VelaShell.Plugin.Ai.Agent;
using VelaShell.PluginSdk.Theming;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>差异文档里显示的内容:哪个文件、在哪儿、改动前后。</summary>
internal sealed record FileDiffDocument(string Path, string? Location, string? OldPath, ToolFileDiff? Diff)
{
    public string? RawLocation { get; init; }
    internal ChangedFileEntry? ReviewEntry { get; init; }
    public string? Before { get; init; }
    public string? After { get; init; }
    public bool HasFullText { get; init; }
    public FileChangeKind Kind { get; init; } = FileChangeKind.Modified;
    public bool CanEdit => HasFullText && RawLocation is not null && After is not null && Kind != FileChangeKind.Deleted;
    public bool CanLoadFull => !HasFullText && RawLocation is not null && Kind != FileChangeKind.Deleted;
}

/// <summary>差异文档读写文件、通报保存结果的那一头(由聊天面板实现)。</summary>
internal interface IFileDiffHost
{
    Task<FileTextReadResult> ReadAsync(string location, string path);
    Task<string?> WriteAsync(string location, string path, string text, bool withBom);
    void Saved(FileDiffDocument document, string text);
    Task<string?> ReviewAsync(ChangedFileEntry entry, int revision, bool keep);
}

/// <summary>
/// Full document diff and edit view backed by <see cref="ArcDiffEditor"/> and <see cref="ArcTextarea"/>.
/// Supports side-by-side &amp; inline toggle, whitespace ignore, change navigation, save conflict resolution, and revert.
/// </summary>
public sealed partial class FileDiffDocumentView
{
    internal static readonly TimeSpan RecomputeDelay = TimeSpan.FromMilliseconds(300);

    private readonly Loc _loc;
    private readonly IFileDiffHost? _host;
    private readonly ArcScopedState<FileDiffDocument> _document;
    private readonly ArcScopedState<string> _draft = new("");
    private readonly ArcScopedState<string> _baseline = new("");
    private readonly ArcScopedState<bool> _sideBySide = new(true);
    private readonly ArcScopedState<bool> _ignoreWhitespace = new(false);
    private readonly ArcScopedState<bool> _busy = new(false);
    private readonly ArcScopedState<string> _status = new("");
    private readonly ArcScopedState<bool> _conflictShown = new(false);
    private readonly ArcScopedState<int> _currentChangeIndex = new(0);
    private (string Text, bool HasBom)? _pendingOverwrite;
    private string? _reloadText;
    private IDisposable? _themeSub;

    internal FileDiffDocument Document => _document.Value;
    internal string Baseline => _baseline.Value;
    internal bool IsSideBySide => _sideBySide.Value;
    internal bool IgnoreWhitespace => _ignoreWhitespace.Value;
    internal bool IsBusy => _busy.Value;
    internal bool IsDirty => Document.CanEdit && !SameText(_draft.Value, _baseline.Value);
    internal LineDiffResult? CurrentDiff { get; private set; }
    internal IReadOnlyList<int> ChangeStarts { get; private set; } = [];
    internal string StatusText => _status.Value;
    internal bool IsConflictShown => _conflictShown.Value;
    internal int CurrentChangeIndex => _currentChangeIndex.Value;

    public string DocumentPathText => Document.OldPath is { Length: > 0 } oldPath ? $"{oldPath} → {Document.Path}" : Document.Path;
    public string LocationText => Document.Location ?? "";
    public string OriginalHeaderTitle => Document.OldPath ?? Document.Path;
    public string ModifiedHeaderTitle => Document.Path;
    public string OriginalContent => Document.Before ?? ReconstructFromDiff(Document.Diff, modified: false);
    public string ModifiedContent => Document.CanEdit ? _draft.Value : (Document.After ?? ReconstructFromDiff(Document.Diff, modified: true));
    public ArcSyntaxLanguage DetectedLanguage => SyntaxHighlighter.LanguageForPath(Document.Path) ?? ArcSyntaxLanguage.PlainText;
    public bool CanEdit => Document.CanEdit;
    public bool CanSave => Document.CanEdit && _host is not null;
    public bool CanLoadFull => Document.CanLoadFull && _host is not null;
    public bool CanRevert => (Document.CanEdit || Document.ReviewEntry is not null) && _host is not null;
    public string AddedLabel => $"+{CurrentDiff?.Added ?? Document.Diff?.Added ?? 0}";
    public string RemovedLabel => $"−{CurrentDiff?.Removed ?? Document.Diff?.Removed ?? 0}";
    public string LoadFullLabel => _loc["DiffLoadFull"];
    public string RevertLabel => _loc["DiffRevert"];
    public string SaveLabel => _loc["DiffSave"];
    public string SideBySideLabel => _loc["DiffSideBySide"];
    public string InlineLabel => _loc["DiffInline"];
    public string IgnoreWhitespaceLabel => _loc["DiffIgnoreWhitespace"];
    public string ConflictMessage => _loc["DiffConflict"];
    public string OverwriteLabel => _loc["DiffOverwrite"];
    public string ReloadLabel => _loc["DiffReload"];
    public string EditorCardTitle => Document.Path;

    internal FileDiffDocumentView(FileDiffDocument document, Loc loc, IFileDiffHost? host = null, IHostThemeApi? themeApi = null)
    {
        _loc = loc;
        _host = host;
        _document = new ArcScopedState<FileDiffDocument>(document);
        _baseline.Value = document.After ?? "";
        _draft.Value = document.After ?? "";
        if (themeApi is not null)
        {
            _themeSub = AiThemeBridge.Attach(this, themeApi, out _);
        }
        Recompute();
    }

    internal void Update(FileDiffDocument document)
    {
        _document.Value = document;
        _baseline.Value = document.After ?? "";
        _draft.Value = document.After ?? "";
        _conflictShown.Value = false;
        _pendingOverwrite = null;
        _reloadText = null;
        Recompute();
    }

    internal void Recompute()
    {
        LineDiffResult diff = LineDiff.Compute(OriginalContent, ModifiedContent, IgnoreWhitespace);
        CurrentDiff = diff;
        var starts = new List<int>();
        bool inHunk = false;
        for (int i = 0; i < diff.Lines.Count; i++)
        {
            DiffLine line = diff.Lines[i];
            bool changed = line.Kind is DiffLineKind.Added or DiffLineKind.Removed;
            if (changed && !inHunk)
            {
                starts.Add(IsSideBySide ? Math.Max(1, line.NewNumber) : i);
                inHunk = true;
            }
            else if (!changed)
            {
                inHunk = false;
            }
        }
        ChangeStarts = starts;
    }

    internal static double MapAcross(double position, double[] from, double[] to)
    {
        int count = Math.Min(from.Length, to.Length);
        if (count == 0) return position;
        if (position <= from[0]) return to[0] + (position - from[0]);
        if (position >= from[count - 1]) return to[count - 1] + (position - from[count - 1]);
        int index = Array.BinarySearch(from, 0, count, position);
        if (index >= 0) return to[index];
        int upper = ~index, lower = upper - 1;
        double share = (position - from[lower]) / (from[upper] - from[lower]);
        return to[lower] + share * (to[upper] - to[lower]);
    }

    internal void SetBusy(bool busy) => UiThreadDispatcher.RunOnUi(() => _busy.Value = busy);

    internal void SetDraftText(string text)
    {
        _draft.Value = text ?? "";
        Recompute();
    }

    internal void FinishReview(ChangedFileEntry entry, bool keep)
    {
        _ = keep;
        _document.Value = Document with { ReviewEntry = entry };
    }

    internal async Task RevertOrDiscardAsync()
    {
        if (IsDirty)
        {
            Revert();
            return;
        }
        if (Document.ReviewEntry is { } entry && _host is not null)
        {
            SetBusy(true);
            try
            {
                string? error = await _host.ReviewAsync(entry, entry.Revision, keep: false);
                UiThreadDispatcher.RunOnUi(() => _status.Value = error is null ? _loc["DiffReverted"] : error);
            }
            finally
            {
                SetBusy(false);
            }
        }
    }

    internal async Task SaveAsync()
    {
        if (!CanSave || _host is null || Document.RawLocation is not { } location)
        {
            return;
        }
        string text = _draft.Peek();
        SetBusy(true);
        try
        {
            FileTextReadResult disk = await _host.ReadAsync(location, Document.Path);
            bool hasBom = disk.HasBom;
            if (disk.Exists && disk.Error is null && disk.Text is not null && !SameText(disk.Text, _baseline.Peek()))
            {
                _pendingOverwrite = (text, hasBom);
                _reloadText = disk.Text;
                UiThreadDispatcher.RunOnUi(() =>
                {
                    _conflictShown.Value = true;
                    _status.Value = _loc["DiffConflict"];
                });
                return;
            }
            string? error = await _host.WriteAsync(location, Document.Path, text, hasBom);
            if (error is not null)
            {
                UiThreadDispatcher.RunOnUi(() => _status.Value = error);
                return;
            }
            await UiThreadDispatcher.InvokeAsync(() =>
            {
                _baseline.Value = text;
                _document.Value = Document with { After = text };
                _conflictShown.Value = false;
                _host.Saved(Document, text);
                _status.Value = _loc["Saved"];
                Recompute();
            });
        }
        finally
        {
            SetBusy(false);
        }
    }

    internal async Task OverwriteAsync()
    {
        if (_pendingOverwrite is not { } pending || _host is null || Document.RawLocation is not { } location)
        {
            return;
        }
        SetBusy(true);
        try
        {
            string? error = await _host.WriteAsync(location, Document.Path, pending.Text, pending.HasBom);
            if (error is not null)
            {
                UiThreadDispatcher.RunOnUi(() => _status.Value = error);
                return;
            }
            await UiThreadDispatcher.InvokeAsync(() =>
            {
                _baseline.Value = pending.Text;
                _document.Value = Document with { After = pending.Text };
                _pendingOverwrite = null;
                _reloadText = null;
                _conflictShown.Value = false;
                _host.Saved(Document, pending.Text);
                _status.Value = _loc["Saved"];
                Recompute();
            });
        }
        finally
        {
            SetBusy(false);
        }
    }

    internal void ReloadFromDisk()
    {
        if (_reloadText is not { } diskText) return;
        _baseline.Value = diskText;
        _draft.Value = diskText;
        _document.Value = Document with { After = diskText };
        _pendingOverwrite = null;
        _reloadText = null;
        _conflictShown.Value = false;
        _status.Value = "";
        Recompute();
    }

    internal void Revert()
    {
        _draft.Value = _baseline.Value;
        _conflictShown.Value = false;
        _status.Value = "";
        Recompute();
    }

    internal async Task LoadFullFileAsync()
    {
        if (!CanLoadFull || _host is null || Document.RawLocation is not { } location)
        {
            return;
        }
        SetBusy(true);
        try
        {
            FileTextReadResult result = await _host.ReadAsync(location, Document.Path);
            if (!result.Exists || result.Error is not null || result.Text is null)
            {
                UiThreadDispatcher.RunOnUi(() => _status.Value = result.Error ?? _loc["DiffLoadFailed"]);
                return;
            }
            await UiThreadDispatcher.InvokeAsync(() =>
            {
                FileDiffDocument updated = Document with
                {
                    Before = Document.Before ?? result.Text,
                    After = result.Text,
                    HasFullText = true
                };
                Update(updated);
            });
        }
        finally
        {
            SetBusy(false);
        }
    }

    internal void Navigate(int direction)
    {
        if (ChangeStarts.Count == 0) return;
        int next = (_currentChangeIndex.Peek() + direction + ChangeStarts.Count) % ChangeStarts.Count;
        _currentChangeIndex.Value = next;
    }

    private void SelectSideBySide()
    {
        _sideBySide.Value = true;
        Recompute();
    }

    private void SelectInline()
    {
        _sideBySide.Value = false;
        Recompute();
    }

    private void ToggleIgnoreWhitespace()
    {
        _ignoreWhitespace.Value = !_ignoreWhitespace.Peek();
        Recompute();
    }

    private void NavigatePrevious() => Navigate(-1);
    private void NavigateNext() => Navigate(1);
    private void OnDraftEdited(string text) => SetDraftText(text);
    private void HandleSave() => _ = SaveAsync();
    private void HandleRevert() => _ = RevertOrDiscardAsync();
    private void HandleLoadFull() => _ = LoadFullFileAsync();
    private void HandleOverwrite() => _ = OverwriteAsync();

    private static bool SameText(string a, string b)
        => string.Equals(a.Replace("\r\n", "\n", StringComparison.Ordinal), b.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);

    private static string ReconstructFromDiff(ToolFileDiff? diff, bool modified)
    {
        if (diff is null) return "";
        var lines = new List<string>();
        foreach (LineDiffResult section in diff.Sections)
        {
            foreach (DiffLine line in section.Lines)
            {
                if (modified ? line.Kind != DiffLineKind.Removed : line.Kind != DiffLineKind.Added)
                {
                    lines.Add(line.Text);
                }
            }
        }
        return string.Join('\n', lines);
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        AiThemeBridge.UseWindowTheme(this, ctx.Arena, ref _themeSub);
        _document.Attach(ref disposables);
        _draft.Attach(ref disposables);
        _baseline.Attach(ref disposables);
        _sideBySide.Attach(ref disposables);
        _ignoreWhitespace.Attach(ref disposables);
        _busy.Attach(ref disposables);
        _status.Attach(ref disposables);
        _conflictShown.Attach(ref disposables);
        _currentChangeIndex.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ApplyRootSemantics(ctx.Arena, rootNode, role: SemanticsRole.Group, name: Document.Path);
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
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
    }
}
