using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// Monaco/Visual Studio 风格的差异 gutter。占位行只画变更标记，不伪造另一侧的行号。
/// </summary>
internal sealed class DiffLineNumberMargin : LineNumberMargin
{
    private const double MarkerWidth = 9;
    private IReadOnlyList<DiffLine> _lines = [];
    private Func<DiffLineKind, IBrush?>? _markerBrush;

    internal void SetLines(IReadOnlyList<DiffLine> lines, Func<DiffLineKind, IBrush?> markerBrush)
    {
        _lines = lines;
        _markerBrush = markerBrush;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Size size = base.MeasureOverride(availableSize);
        return new Size(size.Width + MarkerWidth, size.Height);
    }

    public override void Render(DrawingContext drawingContext)
    {
        TextView? textView = TextView;
        if (textView is not { VisualLinesValid: true }) return;

        IBrush foreground = GetValue(TextBlock.ForegroundProperty) ?? Brushes.Gray;
        double markerX = 1;
        foreach (VisualLine visualLine in textView.VisualLines)
        {
            int row = visualLine.FirstDocumentLine.LineNumber;
            if (row < 1 || row > _lines.Count) continue;
            DiffLine diffLine = _lines[row - 1];
            double y = visualLine.GetTextLineVisualYPosition(visualLine.TextLines[0], VisualYPosition.TextTop)
                - textView.VerticalOffset;
            double height = visualLine.Height;

            if (diffLine.Kind is DiffLineKind.Added or DiffLineKind.Removed)
            {
                IBrush? brush = _markerBrush?.Invoke(diffLine.Kind);
                if (brush is not null)
                {
                    drawingContext.FillRectangle(brush, new Rect(markerX, y, 3, height));
                }
            }

            int number = diffLine.Kind switch
            {
                DiffLineKind.Removed or DiffLineKind.Context => diffLine.OldNumber,
                DiffLineKind.Added => diffLine.NewNumber,
                _ => 0
            };
            if (number <= 0) continue;

            string text = number.ToString(CultureInfo.CurrentCulture);
            FormattedText formatted = new(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                Typeface,
                EmSize,
                foreground);
            drawingContext.DrawText(formatted, new Point(Bounds.Width - formatted.Width, y));
        }
    }
}
