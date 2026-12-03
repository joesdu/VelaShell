using Avalonia;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using TextMateSharp.Grammars;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// AvaloniaEdit 的 TextMate 着色:逐行分词,按行缓存「这一行结束时的状态」与着色段;
/// 文档一改,从改动所在那一行起作废缓存,之后的行在下次绘制时接着上一行的状态重算。
/// </summary>
/// <remarks>
/// 只从头顺序往下算:要画第 n 行,前 n-1 行的状态得先有 —— 跳着算,多行注释与字符串的状态就断了。
/// 超过 <see cref="TextMateHighlighter.MaxLines" /> 行的文档整份不着色;单行过长、分词超时的那一行不着色,状态原样往下传。
/// </remarks>
internal sealed class TextMateColorizer : DocumentColorizingTransformer
{
    private readonly TextMateLineTokenizer _tokenizer;
    private readonly TextDocument _document;
    private readonly List<IStateStack?> _endStates = [];
    private readonly List<IReadOnlyList<HighlightSpan>> _spans = [];

    internal TextMateColorizer(TextMateLineTokenizer tokenizer, TextDocument document)
    {
        _tokenizer = tokenizer;
        _document = document;
        document.Changed += OnDocumentChanged;
    }

    /// <summary>已经算过的行数(测试用)。</summary>
    internal int CachedLines => _spans.Count;

    /// <summary>取某行(从 1 起)的着色段,必要时从缓存末尾顺序算到这一行。</summary>
    internal IReadOnlyList<HighlightSpan> SpansOf(int lineNumber)
    {
        if (lineNumber < 1 || lineNumber > _document.LineCount || _document.LineCount > TextMateHighlighter.MaxLines) return [];
        while (_spans.Count < lineNumber)
        {
            int index = _spans.Count;
            DocumentLine line = _document.GetLineByNumber(index + 1);
            IStateStack? previous = index == 0 ? null : _endStates[index - 1];
            IStateStack? next = _tokenizer.TokenizeLine(_document.GetText(line.Offset, line.Length), previous, out IReadOnlyList<HighlightSpan> spans);
            _endStates.Add(next);
            _spans.Add(spans);
        }
        return _spans[lineNumber - 1];
    }

    /// <summary>解除对文档的订阅(换配色、换文档时)。</summary>
    internal void Detach() => _document.Changed -= OnDocumentChanged;

    protected override void ColorizeLine(DocumentLine line)
    {
        foreach (HighlightSpan span in SpansOf(line.LineNumber))
        {
            int start = line.Offset + span.Start;
            int end = Math.Min(start + span.Length, line.EndOffset);
            if (end <= start) continue;
            IBrush brush = span.Brush;
            ChangeLinePart(start, end, element => element.TextRunProperties.SetForegroundBrush(brush));
        }
    }

    private void OnDocumentChanged(object? sender, DocumentChangeEventArgs e)
    {
        int offset = Math.Clamp(e.Offset, 0, _document.TextLength);
        int index = _document.GetLineByOffset(offset).LineNumber - 1;
        if (index < _spans.Count)
        {
            _spans.RemoveRange(index, _spans.Count - index);
            _endStates.RemoveRange(index, _endStates.Count - index);
        }
    }
}

/// <summary>
/// 并排差异的背景(仿 Visual Studio):增删行用令牌色(<c>VelaStatusConnected</c> / <c>VelaError</c>)压低不透明度垫整行底色,
/// 字符级改动段再叠一层;另一侧缺行处的占位行画斜线阴影,一眼看出「这边没有这几行」。
/// </summary>
internal sealed class DiffLineBackgroundRenderer(Func<IBrush?> brush, Func<IBrush?>? hatchBrush = null) : IBackgroundRenderer
{
    /// <summary>整行底色的不透明度;gutter 的 <c>-</c> / <c>+</c> 列用同一个值,两段连成一条。</summary>
    internal const double TintOpacity = 0.24;

    /// <summary>字符级改动段叠加的不透明度。</summary>
    private const double SpanOpacity = 0.3;

    /// <summary>斜线阴影的线距与不透明度。</summary>
    private const double HatchSpacing = 7;
    private const double HatchOpacity = 0.45;

    /// <summary>要垫底色的行号(从 1 起)。</summary>
    internal HashSet<int> Lines { get; set; } = [];

    /// <summary>画斜线阴影的占位行(从 1 起)。</summary>
    internal HashSet<int> PlaceholderRows { get; set; } = [];

    /// <summary>同一侧里不同种类的行使用的底色;键是对齐后的行号。</summary>
    internal Dictionary<int, IBrush?> LineBrushes { get; set; } = [];

    /// <summary>字符级改动段;键是对齐后的行号。</summary>
    internal Dictionary<int, DiffTextSpan> ChangedSpans { get; set; } = [];

    public KnownLayer Layer => KnownLayer.Background;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (Lines.Count == 0 && LineBrushes.Count == 0 && PlaceholderRows.Count == 0 || !textView.VisualLinesValid) return;
        DrawHatching(textView, drawingContext);
        foreach (VisualLine line in textView.VisualLines)
        {
            DocumentLine documentLine = line.FirstDocumentLine;
            // 差异首次计算时视图往往还没进可视树,那时解析出的令牌刷子是 null:落到绘制时再取
            LineBrushes.TryGetValue(documentLine.LineNumber, out IBrush? fill);
            if (fill is null && (Lines.Contains(documentLine.LineNumber) || LineBrushes.ContainsKey(documentLine.LineNumber)))
                fill = brush();
            if (fill is null) continue;
            double top = line.VisualTop - textView.VerticalOffset;
            using (drawingContext.PushOpacity(TintOpacity))
                drawingContext.FillRectangle(fill, new Rect(0, top, Math.Max(textView.Bounds.Width, 1), line.Height));
            if (!ChangedSpans.TryGetValue(documentLine.LineNumber, out DiffTextSpan span) || span.Start + span.Length > documentLine.Length) continue;
            var segment = new TextSegment { StartOffset = documentLine.Offset + span.Start, Length = span.Length };
            using (drawingContext.PushOpacity(SpanOpacity))
            {
                foreach (Rect rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment))
                    drawingContext.FillRectangle(fill, rect);
            }
        }
    }

    /// <summary>
    /// 连续的占位行合成一块,裁剪后画「/」斜线。线的位置按文档坐标对齐,滚动时阴影跟着内容走,不会抖。
    /// </summary>
    private void DrawHatching(TextView textView, DrawingContext drawingContext)
    {
        if (PlaceholderRows.Count == 0 || hatchBrush?.Invoke() is not { } hatch) return;
        var pen = new Pen(hatch, 1);
        double width = Math.Max(textView.Bounds.Width, 1);
        double offset = textView.VerticalOffset;
        double? blockTop = null;
        double blockBottom = 0;
        foreach (VisualLine line in textView.VisualLines)
        {
            double top = line.VisualTop - offset;
            if (PlaceholderRows.Contains(line.FirstDocumentLine.LineNumber))
            {
                blockTop ??= top;
                blockBottom = top + line.Height;
                continue;
            }
            Flush();
        }
        Flush();

        void Flush()
        {
            if (blockTop is not { } y0) return;
            blockTop = null;
            var rect = new Rect(0, y0, width, blockBottom - y0);
            using (drawingContext.PushClip(rect))
            using (drawingContext.PushOpacity(HatchOpacity))
            {
                // 「/」线满足 x + y = c(屏幕坐标);c + 滚动偏移取线距的整数倍,保证跨块、跨帧连续
                double first = Math.Floor((rect.Top + offset) / HatchSpacing) * HatchSpacing - offset;
                for (double c = first; c <= rect.Right + rect.Bottom; c += HatchSpacing)
                {
                    drawingContext.DrawLine(pen, new Point(c - rect.Bottom, rect.Bottom), new Point(c - rect.Top, rect.Top));
                }
            }
        }
    }
}

/// <summary>
/// 差异并排视图的编辑器:文档内部按 diff 行补齐空行,但公开的 <see cref="Text" /> 仍是实际文件内容。
/// 空占位行由只读区拦住,因此左右两侧既能逐行对齐,又不会把合成空行保存回文件。
/// </summary>
internal sealed class AlignedDiffEditor : TextEditor
{
    protected override Type StyleKeyOverride => typeof(TextEditor);

    private readonly DiffReadOnlySectionProvider _readOnlySections;

    internal DiffLineNumberMargin? DiffMargin { get; set; }
    private bool _updating;
    private int _alignedRowCount;
    private string _realText;

    internal AlignedDiffEditor(string text)
    {
        _realText = text;
        Document = new TextDocument(text);
        _readOnlySections = new DiffReadOnlySectionProvider(Document);
        TextArea.ReadOnlySectionProvider = _readOnlySections;
        Document.TextChanged += OnDocumentTextChanged;
    }

    /// <summary>实际文件内容;不包含并排对齐用的占位行。</summary>
    public new string Text
    {
        get => _realText;
        set => SetText(value ?? "");
    }

    /// <summary>当前文档里的占位行(从 1 起)。</summary>
    internal IReadOnlySet<int> PlaceholderRows => _readOnlySections.Rows;

    internal void SetAlignedText(string text, IReadOnlyCollection<int> placeholderRows, int alignedRowCount)
    {
        _realText = text;
        _alignedRowCount = Math.Max(0, alignedRowCount);
        string aligned = BuildAlignedText(text, placeholderRows, _alignedRowCount);
        if (string.Equals(Document.Text, aligned, StringComparison.Ordinal)
            && _readOnlySections.Rows.SetEquals(placeholderRows))
        {
            return;
        }
        _updating = true;
        try
        {
            Document.Text = aligned;
            _readOnlySections.SetRows(placeholderRows);
        }
        finally
        {
            _updating = false;
        }
    }

    private void SetText(string text)
    {
        bool changed = !string.Equals(_realText, text, StringComparison.Ordinal);
        _realText = text;
        string[] lines = LineDiff.SplitLines(text);
        _alignedRowCount = lines.Length;
        _updating = true;
        try
        {
            Document.Text = text;
            _readOnlySections.SetRows([]);
        }
        finally
        {
            _updating = false;
        }
        if (changed) ProjectedTextChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnDocumentTextChanged(object? sender, EventArgs e)
    {
        if (_updating) return;
        int rowCount = LogicalRowCount();
        var lines = new List<string>(rowCount);
        for (int row = 1; row <= rowCount; row++)
        {
            if (_readOnlySections.IsPlaceholderRow(row)) continue;
            DocumentLine line = Document.GetLineByNumber(row);
            lines.Add(Document.GetText(line.Offset, line.Length));
        }
        bool trailingNewline = rowCount > 0 && !_readOnlySections.IsPlaceholderRow(rowCount)
            && Document.GetLineByNumber(rowCount).DelimiterLength > 0;
        _realText = string.Join('\n', lines) + (trailingNewline ? "\n" : "");
        _alignedRowCount = rowCount;
        ProjectedTextChanged?.Invoke(this, EventArgs.Empty);
    }

    private int LogicalRowCount()
    {
        int count = Document.LineCount;
        if (count == 0) return 0;
        DocumentLine last = Document.GetLineByNumber(count);
        if (last.Length == 0 && last.DelimiterLength == 0 && !_readOnlySections.IsPlaceholderRow(count)) count--;
        if (count == 1 && Document.TextLength == 0 && !_readOnlySections.IsPlaceholderRow(1)) return 0;
        return Math.Max(0, count);
    }

    private static string BuildAlignedText(string text, IReadOnlyCollection<int> placeholderRows, int rowCount)
    {
        if (rowCount == 0) return "";
        string[] lines = LineDiff.SplitLines(text);
        var placeholders = placeholderRows as IReadOnlySet<int> ?? placeholderRows.ToHashSet();
        var aligned = new List<string>(Math.Max(rowCount, lines.Length));
        int source = 0;
        for (int row = 1; row <= rowCount; row++)
        {
            if (placeholders.Contains(row)) aligned.Add("");
            else aligned.Add(source < lines.Length ? lines[source++] : "");
        }
        while (source < lines.Length) aligned.Add(lines[source++]);
        return string.Join('\n', aligned) + (text.EndsWith('\n') || text.EndsWith('\r') ? "\n" : "");
    }

    internal event EventHandler? ProjectedTextChanged;
}

/// <summary>跟随文档偏移移动的占位行只读区。</summary>
internal sealed class DiffReadOnlySectionProvider : IReadOnlySectionProvider
{
    private readonly TextDocument _document;
    private readonly TextSegmentCollection<TextSegment> _segments;

    internal DiffReadOnlySectionProvider(TextDocument document)
    {
        _document = document;
        _segments = new TextSegmentCollection<TextSegment>(document);
    }

    internal IReadOnlySet<int> Rows => _segments.Select(s => RowOf(s)).Where(row => row > 0).ToHashSet();

    internal void SetRows(IEnumerable<int> rows)
    {
        _segments.Clear();
        foreach (int row in rows.Distinct().Order())
        {
            if (row < 1 || row > _document.LineCount) continue;
            DocumentLine line = _document.GetLineByNumber(row);
            _segments.Add(new TextSegment { StartOffset = line.Offset, Length = line.Length + line.DelimiterLength });
        }
    }

    internal bool IsPlaceholderRow(int row) => Rows.Contains(row);

    public bool CanInsert(int offset)
    {
        if (offset < 0 || offset > _document.TextLength) return false;
        DocumentLine line = _document.GetLineByOffset(offset);
        return !IsPlaceholderRow(line.LineNumber) && !_segments.FindSegmentsContaining(offset).Any();
    }

    public IEnumerable<ISegment> GetDeletableSegments(ISegment segment)
    {
        if (segment is null) throw new ArgumentNullException(nameof(segment));
        if (segment.Length == 0) return CanInsert(segment.Offset) ? [segment] : [];
        int end = segment.EndOffset;
        int cursor = segment.Offset;
        var deletable = new List<ISegment>();
        foreach (DocumentLine line in _document.Lines)
        {
            int lineStart = line.Offset;
            int lineEnd = line.EndOffset + line.DelimiterLength;
            if (lineEnd <= segment.Offset) continue;
            if (lineStart >= end) break;
            int overlapStart = Math.Max(cursor, lineStart);
            int overlapEnd = Math.Min(end, lineEnd);
            if (overlapEnd <= overlapStart) continue;
            if (IsPlaceholderRow(line.LineNumber))
            {
                cursor = Math.Max(cursor, overlapEnd);
                continue;
            }
            if (overlapStart > cursor) deletable.Add(new SimpleSegment(cursor, overlapStart - cursor));
            deletable.Add(new SimpleSegment(overlapStart, overlapEnd - overlapStart));
            cursor = overlapEnd;
        }
        if (cursor < end) deletable.Add(new SimpleSegment(cursor, end - cursor));
        return deletable;
    }

    private int RowOf(TextSegment segment)
    {
        if (segment.StartOffset > _document.TextLength) return -1;
        return _document.GetLineByOffset(segment.StartOffset).LineNumber;
    }
}
