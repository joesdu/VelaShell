using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// Visual Studio 风格的差异 gutter:行号 + 一列 <c>-</c> / <c>+</c> 标记;标记列垫与整行底色相同的色块,
/// 和右边文本区的底色连成一条。占位行既不画号码也不画标记,不伪造另一侧的行号。
/// </summary>
internal sealed class DiffLineNumberMargin : LineNumberMargin
{
    /// <summary>行号右侧那一列 <c>-</c> / <c>+</c> 的宽度。</summary>
    private const double SignWidth = 16;

    /// <summary>行号左边留的空。</summary>
    private const double LeadingPad = 6;

    private IReadOnlyList<DiffLine?> _lines = [];
    private Func<DiffLineKind, IBrush?>? _markerBrush;

    /// <summary>true 表示这是左侧(旧文档)的 gutter,显示旧行号;false 为右侧(新文档),显示新行号。</summary>
    internal bool OldSide { get; set; }

    /// <summary>某一侧该显示的行号;该侧没有这一行(占位行)或为折叠行时返回 0,不画号码。</summary>
    internal static int NumberFor(DiffLine line, bool oldSide) => line.Kind switch
    {
        DiffLineKind.Context => oldSide ? line.OldNumber : line.NewNumber,
        DiffLineKind.Removed => oldSide ? line.OldNumber : 0,
        DiffLineKind.Added => oldSide ? 0 : line.NewNumber,
        _ => 0
    };

    /// <summary>
    /// 设置这一侧逐行(对齐后的物理行,下标 = 行号 - 1)显示的内容;null 为占位行。
    /// </summary>
    internal void SetLines(IReadOnlyList<DiffLine?> lines, Func<DiffLineKind, IBrush?> markerBrush)
    {
        _lines = lines;
        _markerBrush = markerBrush;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Size size = base.MeasureOverride(availableSize);
        return new Size(size.Width + LeadingPad + SignWidth, size.Height);
    }

    public override void Render(DrawingContext drawingContext)
    {
        TextView? textView = TextView;
        if (textView is not { VisualLinesValid: true }) return;

        IBrush foreground = GetValue(TextBlock.ForegroundProperty) ?? Brushes.Gray;
        double signX = Bounds.Width - SignWidth;
        foreach (VisualLine visualLine in textView.VisualLines)
        {
            int row = visualLine.FirstDocumentLine.LineNumber;
            if (row < 1 || row > _lines.Count || _lines[row - 1] is not { } diffLine) continue;
            double top = visualLine.VisualTop - textView.VerticalOffset;
            double textY = visualLine.GetTextLineVisualYPosition(visualLine.TextLines[0], VisualYPosition.TextTop)
                - textView.VerticalOffset;

            if (diffLine.Kind is DiffLineKind.Added or DiffLineKind.Removed
                && _markerBrush?.Invoke(diffLine.Kind) is { } brush)
            {
                using (drawingContext.PushOpacity(DiffLineBackgroundRenderer.TintOpacity))
                    drawingContext.FillRectangle(brush, new Rect(signX, top, SignWidth, visualLine.Height));
                FormattedText sign = Format(diffLine.Kind == DiffLineKind.Added ? "+" : "-", brush);
                drawingContext.DrawText(sign, new Point(signX + (SignWidth - sign.Width) / 2, textY));
            }

            int number = NumberFor(diffLine, OldSide);
            if (number <= 0) continue;
            FormattedText formatted = Format(number.ToString(CultureInfo.CurrentCulture), foreground);
            drawingContext.DrawText(formatted, new Point(signX - formatted.Width - 2, textY));
        }
    }

    private FormattedText Format(string text, IBrush brush)
        => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface, EmSize, brush);
}
