using VelaShell.Docking.Model;
using VelaShell.Themes;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Docking.Controls;

/// <summary>
/// 标签条排版容器与 VS Code 风格收窄算法（<see cref="ShrinkCap" />）：
/// 单排模式下优先削减最宽标签至统一封顶宽，短标签保持原宽；
/// 收到 <see cref="MinTabWidth" /> 仍放不下则交由外层滚动；
/// <see cref="MultiRow" /> 打开时改为自动换行多排。
/// </summary>
public sealed class DockTabPanel : WowComponent
{
    private DockOrientation _orientation = DockOrientation.Horizontal;
    private Signal<DockOrientation>? _orientationSig;

    private bool _multiRow;
    private Signal<bool>? _multiRowSig;

    private double _minTabWidth = VelaShellDesignTokens.TabMinWidth;
    private Signal<double>? _minTabWidthSig;

    private double _minRowHeight = VelaShellDesignTokens.TabStripRowHeight;
    private Signal<double>? _minRowHeightSig;

    /// <summary>标签排列方向；纵排时忽略 <see cref="MultiRow" />。</summary>
    public DockOrientation Orientation
    {
        get => _orientationSig is not null ? _orientationSig.Value : _orientation;
        set
        {
            if (_orientationSig is not null) _orientationSig.Value = value;
            _orientation = value;
        }
    }

    /// <summary>横排时放不下是否换行成多排。</summary>
    public bool MultiRow
    {
        get => _multiRowSig is not null ? _multiRowSig.Value : _multiRow;
        set
        {
            if (_multiRowSig is not null) _multiRowSig.Value = value;
            _multiRow = value;
        }
    }

    /// <summary>单排收窄的最小标签宽度下限（默认 120px）。</summary>
    public double MinTabWidth
    {
        get => _minTabWidthSig is not null ? _minTabWidthSig.Value : _minTabWidth;
        set
        {
            double safe = double.IsFinite(value) && value > 0d ? value : VelaShellDesignTokens.TabMinWidth;
            if (_minTabWidthSig is not null) _minTabWidthSig.Value = safe;
            _minTabWidth = safe;
        }
    }

    /// <summary>每排最小高度（默认 35px）。</summary>
    public double MinRowHeight
    {
        get => _minRowHeightSig is not null ? _minRowHeightSig.Value : _minRowHeight;
        set
        {
            double safe = double.IsFinite(value) && value >= 0d ? value : VelaShellDesignTokens.TabStripRowHeight;
            if (_minRowHeightSig is not null) _minRowHeightSig.Value = safe;
            _minRowHeight = safe;
        }
    }

    /// <summary>
    /// 收窄封顶宽度算法：找最大的 <c>c</c>，使 Σ min(原宽, c) 不超过预算——
    /// 比 <c>c</c> 窄的标签原样保留，其余一律削到 <c>c</c> 并向下取整到整像素；
    /// 低于下限则按下限算，剩余交给滚动。
    /// </summary>
    internal static double ShrinkCap(IReadOnlyList<double> natural, double budget, double minWidth)
    {
        double[] sorted = [.. natural];
        Array.Sort(sorted);
        double prefix = 0d;
        for (int k = 0; k < sorted.Length; k++)
        {
            double cap = (budget - prefix) / (sorted.Length - k);
            if (cap <= sorted[k])
            {
                return Math.Max(Math.Floor(cap), minWidth);
            }
            prefix += sorted[k];
        }
        return double.PositiveInfinity;
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        _orientationSig = new Signal<DockOrientation>(_orientation, scheduler);
        _multiRowSig = new Signal<bool>(_multiRow, scheduler);
        _minTabWidthSig = new Signal<double>(_minTabWidth, scheduler);
        _minRowHeightSig = new Signal<double>(_minRowHeight, scheduler);

        NodeId root = ctx.CreateElement(ElementTag.Div, "DockTabPanel");

        disposables.Add(new ActionDisposable(() =>
        {
            _orientationSig = null;
            _multiRowSig = null;
            _minTabWidthSig = null;
            _minRowHeightSig = null;
        }));

        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(root))
            {
                return;
            }
            bool vertical = Orientation == DockOrientation.Vertical;
            bool wrap = !vertical && MultiRow;

            ref ExtendedLayoutStyle ext = ref LayoutStyleTable.Edit(arena, root);
            ext.FlexDirection = vertical ? FlexDirection.Column : FlexDirection.Row;
            ext.FlexWrap = wrap ? FlexWrap.Wrap : FlexWrap.NoWrap;
            ext.AlignItems = AlignItems.Stretch;
            ext.MinHeight = vertical ? LayoutLength.Auto : LayoutLength.Px((float)MinRowHeight);

            StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration
            {
                IsFlexRow = !vertical,
                AlignItems = (byte)AlignItems.Stretch,
            });
        }, scheduler));

        if (HasSlot())
        {
            ComponentMountContext childCtx = ctx.ForChildContainer();
            MountSlot(ref childCtx, root, ref disposables);
        }

        return root;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            if (disposing)
            {
                _orientationSig = null;
                _multiRowSig = null;
                _minTabWidthSig = null;
                _minRowHeightSig = null;
            }
        }
    }
}
