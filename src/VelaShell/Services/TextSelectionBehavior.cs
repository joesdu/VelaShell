using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using LiveMarkdown.Avalonia;
using VelaShell.Core.Models;

namespace VelaShell.Services;

/// <summary>富文本选区只调整低对比字符，不改动文档、语法定义或复制内容。</summary>
public sealed class TextSelectionBehavior : AvaloniaObject
{
    /// <summary>为编辑器或 Markdown 文本启用共享选区规则。</summary>
    public static readonly AttachedProperty<bool> EnabledProperty =
        AvaloniaProperty.RegisterAttached<TextSelectionBehavior, Control, bool>("Enabled");

    private static readonly ConditionalWeakTable<Control, IDisposable> States = new();

    static TextSelectionBehavior()
    {
        EnabledProperty.Changed.AddClassHandler<Control>((control, change) =>
        {
            control.AttachedToVisualTree -= Attach;
            control.DetachedFromVisualTree -= Detach;
            Remove(control);
            if (!change.GetNewValue<bool>()) return;
            control.AttachedToVisualTree += Attach;
            control.DetachedFromVisualTree += Detach;
            if (TopLevel.GetTopLevel(control) is not null) Add(control);
        });
    }

    /// <summary>设置是否启用。</summary>
    public static void SetEnabled(Control control, bool enabled) => control.SetValue(EnabledProperty, enabled);
    /// <summary>获取是否启用。</summary>
    public static bool GetEnabled(Control control) => control.GetValue(EnabledProperty);

    private static void Attach(object? sender, VisualTreeAttachmentEventArgs e) { if (sender is Control control) Add(control); }
    private static void Detach(object? sender, VisualTreeAttachmentEventArgs e) { if (sender is Control control) Remove(control); }
    private static void Add(Control control)
    {
        if (States.TryGetValue(control, out _)) return;
        IDisposable? state = control switch
        {
            TextEditor editor => new EditorState(editor),
            MarkdownTextBlock markdown => new MarkdownState(markdown),
            _ => null
        };
        if (state is not null) States.Add(control, state);
    }
    private static void Remove(Control control)
    {
        if (!States.TryGetValue(control, out IDisposable? state)) return;
        States.Remove(control);
        state.Dispose();
    }

    private static uint? Argb(IBrush? brush) => brush is ISolidColorBrush solid
        ? new Color((byte)Math.Round(solid.Color.A * solid.Opacity), solid.Color.R, solid.Color.G, solid.Color.B).ToUInt32()
        : null;

    private static IBrush Fallback(Control control) => control.TryFindResource("VelaTextSelectionForeground", out object? value)
        && value is IBrush brush ? brush : control is TextEditor editor ? editor.Foreground! : ((MarkdownTextBlock)control).Foreground!;

    private sealed class EditorState : ColorizingTransformer, IDisposable
    {
        private readonly TextEditor _editor;
        private readonly TextArea _area;
        private readonly IDisposable _binding;
        private readonly IDisposable _foregroundOverride;
        private readonly Dictionary<ulong, IBrush> _cache = [];

        internal EditorState(TextEditor editor)
        {
            _editor = editor;
            _area = editor.TextArea;
            _foregroundOverride = _area.SetValue(TextArea.SelectionForegroundProperty, null, BindingPriority.Animation)!;
            _binding = _area.Bind(TextArea.SelectionBrushProperty, editor.GetResourceObservable("VelaTextSelectionBackground"), BindingPriority.Animation);
            _area.SelectionChanged += SelectionChanged;
            _area.PropertyChanged += AreaChanged;
            _area.TextView.LineTransformers.Add(this);
            _area.TextView.VisualLineConstructionStarting += ConstructionStarting;
        }

        private void SelectionChanged(object? sender, EventArgs e) => _area.TextView.Redraw();
        private void AreaChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != TextArea.SelectionBrushProperty) return;
            _cache.Clear();
            _area.TextView.Redraw();
        }
        private void ConstructionStarting(object? sender, VisualLineConstructionStartEventArgs e)
        {
            // 高亮器可能在控件附着后才安装；在取本轮着色器快照前保证本层最后执行。
            IList<IVisualLineTransformer> transformers = _area.TextView.LineTransformers;
            if (transformers.Count > 0 && ReferenceEquals(transformers[^1], this)) return;
            transformers.Remove(this);
            transformers.Add(this);
        }

        protected override void Colorize(ITextRunConstructionContext context)
        {
            if (_area.Selection.IsEmpty) return;
            VisualLine line = context.VisualLine;
            int first = line.FirstDocumentLine.Offset;
            int last = line.LastDocumentLine.EndOffset;
            foreach (SelectionSegment segment in _area.Selection.Segments)
            {
                if (segment.EndOffset <= first || segment.StartOffset > last) continue;
                int start = segment.StartOffset < first ? 0
                    : line.ValidateVisualColumn(segment.StartOffset, segment.StartVisualColumn, _area.Selection.EnableVirtualSpace);
                int end = segment.EndOffset > last ? line.VisualLengthWithEndOfLineMarker
                    : line.ValidateVisualColumn(segment.EndOffset, segment.EndVisualColumn, _area.Selection.EnableVirtualSpace);
                if (end <= start) continue;
                ChangeVisualElements(start, end, element =>
                {
                    IBrush? original = element.TextRunProperties.ForegroundBrush ?? context.GlobalTextRunProperties.ForegroundBrush;
                    uint? foreground = Argb(original), background = Argb(_area.SelectionBrush);
                    if (foreground is not { } fg || background is not { } bg)
                    {
                        element.TextRunProperties.SetForegroundBrush(Fallback(_editor));
                        return;
                    }
                    ulong key = ((ulong)bg << 32) | fg;
                    if (!_cache.TryGetValue(key, out IBrush? readable))
                    {
                        uint adjusted = TextSelectionContrast.ReadableForeground(fg, bg);
                        readable = adjusted == fg ? original! : new SolidColorBrush(Color.FromUInt32(adjusted));
                        if (_cache.Count >= 256) _cache.Clear();
                        _cache[key] = readable;
                    }
                    element.TextRunProperties.SetForegroundBrush(readable);
                });
            }
        }

        public void Dispose()
        {
            _area.SelectionChanged -= SelectionChanged;
            _area.PropertyChanged -= AreaChanged;
            _area.TextView.VisualLineConstructionStarting -= ConstructionStarting;
            _area.TextView.LineTransformers.Remove(this);
            _binding.Dispose();
            _foregroundOverride.Dispose();
        }
    }

    private sealed class MarkdownState : IDisposable
    {
        private const string Prefix = "VelaSelectionForeground_";
        private static readonly ConditionalWeakTable<TextHighlightStyles, SelectionStyles> Palettes = new();
        private readonly MarkdownTextBlock _block;
        private readonly IDisposable _foregroundOverride;
        private readonly TextHighlightStyles _styles;
        private readonly SelectionStyles _palette;
        private readonly HashSet<uint> _colors = [];
        private readonly List<AvaloniaObject> _inlines = [];
        private readonly List<INotifyCollectionChanged> _collections = [];
        private bool _queued, _disposed;

        internal MarkdownState(MarkdownTextBlock block)
        {
            _block = block;
            _foregroundOverride = block.SetValue(SelectableTextBlock.SelectionForegroundBrushProperty, null, BindingPriority.Animation)!;
            _styles = block.HighlightStyles ?? new TextHighlightStyles();
            if (block.HighlightStyles is null) block.SetCurrentValue(MarkdownTextBlock.HighlightStylesProperty, _styles);
            _palette = Palettes.GetValue(_styles, static styles => new SelectionStyles(styles));
            block.PropertyChanged += BlockChanged;
            Rewire();
            Queue();
        }

        private void BlockChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property.Name is "Inlines" or "Text") Rewire();
            if (e.Property.Name is "SelectionStart" or "SelectionEnd" or "SelectionBrush" or "Foreground" or "Inlines" or "Text") Queue();
        }
        private void InlineChanged(object? sender, AvaloniaPropertyChangedEventArgs e) { if (e.Property.Name is "Foreground" or "Text") Queue(); }
        private void CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) { Rewire(); Queue(); }
        private void Unwire()
        {
            foreach (AvaloniaObject inline in _inlines) inline.PropertyChanged -= InlineChanged;
            foreach (INotifyCollectionChanged collection in _collections) collection.CollectionChanged -= CollectionChanged;
            _inlines.Clear();
            _collections.Clear();
        }
        private void Rewire()
        {
            Unwire();
            Observe(_block.Inlines);
            void Observe(InlineCollection? collection)
            {
                if (collection is null) return;
                if (collection is INotifyCollectionChanged observable)
                {
                    observable.CollectionChanged += CollectionChanged;
                    _collections.Add(observable);
                }
                foreach (Inline inline in collection)
                {
                    inline.PropertyChanged += InlineChanged;
                    _inlines.Add(inline);
                    if (inline is Span span) Observe(span.Inlines);
                }
            }
        }
        private void Queue()
        {
            if (_queued || _disposed) return;
            _queued = true;
            Dispatcher.UIThread.Post(() => { _queued = false; if (!_disposed) Update(); }, DispatcherPriority.Render);
        }

        private void Update()
        {
            int start = Math.Min(_block.SelectionStart, _block.SelectionEnd);
            int end = Math.Max(_block.SelectionStart, _block.SelectionEnd);
            uint? fill = Argb(_block.SelectionBrush);
            var ranges = new Dictionary<uint, List<TextHighlightRange>>();
            if (end > start && fill is { } background)
            {
                int offset = 0;
                if (_block.Inlines is { Count: > 0 } inlines) Walk(inlines);
                else Add(_block.Text?.Length ?? 0, _block.Foreground);

                void Walk(InlineCollection collection)
                {
                    foreach (Inline inline in collection)
                    {
                        if (inline is Run run) Add(run.Text?.Length ?? 0, run.Foreground);
                        else if (inline is Span span) Walk(span.Inlines);
                        else if (inline is LineBreak) offset++;
                        else if (inline is InlineUIContainer) offset++; // 嵌入控件使用自己的布局与选区。
                    }
                }
                void Add(int length, IBrush? original)
                {
                    int lower = Math.Max(start, offset), upper = Math.Min(end, offset + length);
                    offset += length;
                    if (upper <= lower) return;
                    uint foreground = Argb(original ?? _block.Foreground) ?? Argb(Fallback(_block))!.Value;
                    uint adjusted = TextSelectionContrast.ReadableForeground(foreground, background);
                    if (adjusted == foreground) return;
                    if (!ranges.TryGetValue(adjusted, out List<TextHighlightRange>? list)) ranges[adjusted] = list = [];
                    list.Add(new TextHighlightRange(lower, upper - lower));
                }
            }
            foreach (uint previous in _colors.ToArray())
            {
                if (ranges.ContainsKey(previous)) continue;
                _block.Highlights.Remove(Name(previous));
                _palette.Release(previous);
                _colors.Remove(previous);
            }
            foreach ((uint color, List<TextHighlightRange> spans) in ranges)
            {
                if (_colors.Add(color)) _palette.Acquire(color);
                if (!_block.Highlights.TryGetValue(Name(color), out TextHighlight? existing)
                    || existing is null || !existing.Ranges.SequenceEqual(spans)) _block.Highlights.Set(Name(color), spans, int.MaxValue);
            }
        }
        private static string Name(uint color) => Prefix + color.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);

        public void Dispose()
        {
            _disposed = true;
            _block.PropertyChanged -= BlockChanged;
            Unwire();
            foreach (uint color in _colors)
            {
                _block.Highlights.Remove(Name(color));
                _palette.Release(color);
            }
            _colors.Clear();
            _foregroundOverride.Dispose();
        }

        private sealed class SelectionStyles(TextHighlightStyles styles)
        {
            private readonly Dictionary<uint, int> _references = [];
            internal void Acquire(uint color)
            {
                if (_references.TryGetValue(color, out int count)) _references[color] = count + 1;
                else
                {
                    _references[color] = 1;
                    styles.Set(Name(color), new TextHighlightStyle { Foreground = new SolidColorBrush(Color.FromUInt32(color)) });
                }
            }
            internal void Release(uint color)
            {
                if (_references[color] > 1) _references[color]--;
                else { _references.Remove(color); styles.Remove(Name(color)); }
            }
        }
    }
}
