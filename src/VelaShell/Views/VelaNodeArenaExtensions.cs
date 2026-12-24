using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>非泛型字符串下拉选择包装，供 `.wowui` 模板直接使用。</summary>
public sealed class VelaSelectString : ArcSelect<string>;

/// <summary>非泛型整型下拉选择包装，供 `.wowui` 模板直接使用。</summary>
public sealed class VelaSelectInt : ArcSelect<int>;

/// <summary>兼容旧命名，提供给命令式 `NodeArena` 构建辅助方法使用的长度值包装。</summary>
internal readonly record struct LayoutValue(float Pixels)
{
    public static LayoutValue Px(float px) => new(px);
}

/// <summary>
/// 面向命令式 `NodeArena` 节点构建与滚动辅助的扩展方法集合。
/// </summary>
internal static class VelaNodeArenaExtensions
{
    public static bool HasClass(this NodeArena arena, NodeId node, ushort classAtom)
    {
        if (node.IsNone || !arena.IsAlive(node))
        {
            return false;
        }
        foreach (ushort atom in arena.GetClassAtoms(node))
        {
            if (atom == classAtom)
            {
                return true;
            }
        }
        return false;
    }

    public static (float X, float Y) GetScrollOffset(this NodeArena arena, NodeId node)
    {
        NodeScrollState state = LayoutStyleTable.GetScrollState(arena, node);
        return (state.ScrollOffsetX, state.ScrollOffsetY);
    }

    public static void SetScrollOffset(this NodeArena arena, NodeId node, float x, float y)
        => LayoutStyleTable.SetScrollOffset(arena, node, x, y);

    public static void SetFlexDirection(this NodeArena arena, NodeId node, FlexDirection direction)
    {
        ref NodeLayoutSpec spec = ref arena.GetLayoutSpec(node);
        spec.IsFlexRow = direction is FlexDirection.Row or FlexDirection.RowReverse;
        arena.MarkDirty(node, DirtyFlags.Layout);
    }

    public static void SetAlignItems(this NodeArena arena, NodeId node, AlignItems align)
    {
        ref NodeLayoutSpec spec = ref arena.GetLayoutSpec(node);
        spec.AlignItems = (byte)align;
        arena.MarkDirty(node, DirtyFlags.Layout);
    }

    public static void SetFlexWrap(this NodeArena arena, NodeId node, FlexWrap wrap)
    {
        LayoutStyleTable table = LayoutStyleTable.For(arena);
        ExtendedLayoutStyle ext = table.Get(arena, node);
        ext.FlexWrap = wrap;
        table.Set(arena, node, in ext);
        arena.MarkDirty(node, DirtyFlags.Layout);
    }

    public static void SetFlexGrow(this NodeArena arena, NodeId node, float grow)
    {
        ref NodeLayoutSpec spec = ref arena.GetLayoutSpec(node);
        spec.FlexGrow = grow;
        arena.MarkDirty(node, DirtyFlags.Layout);
    }

    public static void SetGap(this NodeArena arena, NodeId node, float gap)
    {
        ref NodeLayoutSpec spec = ref arena.GetLayoutSpec(node);
        spec.Gap = gap;
        arena.MarkDirty(node, DirtyFlags.Layout);
    }

    public static void SetWidth(this NodeArena arena, NodeId node, LayoutValue width)
    {
        ref NodeLayoutSpec spec = ref arena.GetLayoutSpec(node);
        spec.HasExplicitWidth = true;
        spec.Width = width.Pixels;
        arena.MarkDirty(node, DirtyFlags.Layout);
    }

    public static void SetWidth(this NodeArena arena, NodeId node, float width)
    {
        ref NodeLayoutSpec spec = ref arena.GetLayoutSpec(node);
        spec.HasExplicitWidth = true;
        spec.Width = width;
        arena.MarkDirty(node, DirtyFlags.Layout);
    }

    public static void SetFontSize(this NodeArena arena, NodeId node, float fontSize)
    {
        ref NodeVisualStyle visual = ref arena.GetVisualStyle(node);
        visual.FontSize = fontSize;
        arena.MarkDirty(node, DirtyFlags.Layout | DirtyFlags.Paint);
    }

    public static void SetFontWeight(this NodeArena arena, NodeId node, int fontWeight)
    {
        if (Services.VelaUiHost.MainPipeline is { } pipeline)
        {
            TextParagraphStyle? existing = pipeline.GetNodeTextStyle(node);
            TextParagraphStyle updated = existing is null
                ? new TextParagraphStyle { FontWeight = fontWeight }
                : new TextParagraphStyle
                {
                    FontWeight = fontWeight,
                    FontStyle = existing.FontStyle,
                    LineHeight = existing.LineHeight,
                    MaxLines = existing.MaxLines,
                    Ellipsis = existing.Ellipsis,
                    FontFamily = existing.FontFamily,
                    FontFallbackChain = existing.FontFallbackChain,
                    Alignment = existing.Alignment,
                    BaselineAlignment = existing.BaselineAlignment,
                    TargetBaselineOffset = existing.TargetBaselineOffset,
                    Decorations = existing.Decorations,
                    DecorationColorRgba = existing.DecorationColorRgba,
                    Spans = existing.Spans,
                };
            pipeline.SetNodeTextStyle(node, updated);
        }
        arena.MarkDirty(node, DirtyFlags.Layout | DirtyFlags.Paint);
    }

    public static void SetTextColor(this NodeArena arena, NodeId node, ColorRgba color)
    {
        ref NodeVisualStyle visual = ref arena.GetVisualStyle(node);
        visual.TextColorRgba = color.Packed;
        arena.MarkDirty(node, DirtyFlags.Paint);
    }
}
