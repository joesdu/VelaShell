using VelaShell.Controls.Themes;
using VelaShell.Themes;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Docking.Controls;

/// <summary>
/// 拖拽指示覆盖层：铺满工作区且不参与命中测试。
/// 拖到组内容区时高亮五区目标区域（18% 主题强调底 + 2px 强调边框）；
/// 拖到标签条时绘制 2px 实心插入位置线。
/// </summary>
public sealed class DockDropOverlay : WowComponent
{
    private LayoutRect? _region;
    private Signal<LayoutRect?>? _regionSig;

    private LayoutRect? _insertion;
    private Signal<LayoutRect?>? _insertionSig;

    /// <summary>高亮一个放置区域（工作区局部坐标系）。</summary>
    public void ShowRegion(LayoutRect region)
    {
        _region = region;
        _insertion = null;
        if (_regionSig is not null) _regionSig.Value = region;
        if (_insertionSig is not null) _insertionSig.Value = null;
    }

    /// <summary>显示标签插入位置线（工作区局部坐标系）。</summary>
    public void ShowInsertion(LayoutRect line)
    {
        _insertion = line;
        _region = null;
        if (_insertionSig is not null) _insertionSig.Value = line;
        if (_regionSig is not null) _regionSig.Value = null;
    }

    /// <summary>清除当前高亮与插入线。</summary>
    public void Hide()
    {
        _region = null;
        _insertion = null;
        if (_regionSig is not null) _regionSig.Value = null;
        if (_insertionSig is not null) _insertionSig.Value = null;
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        _regionSig = new Signal<LayoutRect?>(_region, scheduler);
        _insertionSig = new Signal<LayoutRect?>(_insertion, scheduler);

        NodeId root = ctx.CreateElement(ElementTag.Div, "DockDropOverlay");
        NodeId regionBox = ctx.CreateElement(ElementTag.Div, "DockDropOverlay.Region");
        NodeId insertLine = ctx.CreateElement(ElementTag.Div, "DockDropOverlay.Insertion");

        ctx.AttachChild(root, regionBox);
        ctx.AttachChild(root, insertLine);

        arena.SetBoundaries(root, NodeBoundaryFlags.IgnoreHitTest);
        arena.SetBoundaries(regionBox, NodeBoundaryFlags.IgnoreHitTest);
        arena.SetBoundaries(insertLine, NodeBoundaryFlags.IgnoreHitTest);

        ref ExtendedLayoutStyle rootExt = ref LayoutStyleTable.Edit(arena, root);
        rootExt.Position = PositionType.Absolute;
        rootExt.SetInset(LayoutLength.Px(0f));
        rootExt.ZIndex = 100;
        rootExt.SetOverflow(OverflowMode.Hidden);

        ref ExtendedLayoutStyle regionExt = ref LayoutStyleTable.Edit(arena, regionBox);
        regionExt.Position = PositionType.Absolute;

        ref ExtendedLayoutStyle insertExt = ref LayoutStyleTable.Edit(arena, insertLine);
        insertExt.Position = PositionType.Absolute;

        disposables.Add(new ActionDisposable(() =>
        {
            _regionSig = null;
            _insertionSig = null;
        }));

        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(regionBox) || !arena.IsAlive(insertLine))
            {
                return;
            }

            VelaThemeTokens tokens = VelaShellDesignTokens.ResolveTokens(arena);
            ColorRgba accent = tokens.Accent;
            LayoutRect? region = _regionSig?.Value;
            LayoutRect? line = _insertionSig?.Value;

            if (region is { Width: > 0f, Height: > 0f } r)
            {
                ref ExtendedLayoutStyle rExt = ref LayoutStyleTable.Edit(arena, regionBox);
                rExt.InsetLeft = LayoutLength.Px(r.X);
                rExt.InsetTop = LayoutLength.Px(r.Y);
                StyleResolver.SetInlineStyle(arena, regionBox, new StyleDeclaration
                {
                    Width = r.Width,
                    Height = r.Height,
                    Background = accent.WithAlpha(0.18f),
                    Border = EdgeInsets.All(2f),
                    BorderColor = accent,
                    BorderRadius = 3f,
                    Opacity = 1f,
                });
            }
            else
            {
                StyleResolver.SetInlineStyle(arena, regionBox, new StyleDeclaration
                {
                    Width = 0f,
                    Height = 0f,
                    Opacity = 0f,
                });
            }

            if (line is { Width: > 0f, Height: > 0f } l)
            {
                ref ExtendedLayoutStyle lExt = ref LayoutStyleTable.Edit(arena, insertLine);
                lExt.InsetLeft = LayoutLength.Px(l.X);
                lExt.InsetTop = LayoutLength.Px(l.Y);
                StyleResolver.SetInlineStyle(arena, insertLine, new StyleDeclaration
                {
                    Width = l.Width,
                    Height = l.Height,
                    Background = accent,
                    BorderRadius = 1f,
                    Opacity = 1f,
                });
            }
            else
            {
                StyleResolver.SetInlineStyle(arena, insertLine, new StyleDeclaration
                {
                    Width = 0f,
                    Height = 0f,
                    Opacity = 0f,
                });
            }
        }, scheduler));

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
                _regionSig = null;
                _insertionSig = null;
            }
        }
    }
}
