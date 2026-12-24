using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Behaviors;

/// <summary>
/// 无障碍名称辅助：把图标按钮的悬停提示或设置行的 <c>row-label</c> 文本写入
/// <see cref="SemanticsTree" />，仅在节点未显式声明可读名称时补全。
/// </summary>
public static class AccessibleName
{
    private static readonly ushort RowLabelAtom = CssAtomRegistry.Intern("row-label");

    /// <summary>
    /// 显式为 <paramref name="node" /> 写入无障碍名称（保留该节点既有的其它语义覆写字段）。
    /// </summary>
    public static void SetName(
        NodeArena arena,
        NodeId node,
        string name,
        SemanticsRole? role = null,
        string? helpText = null)
    {
        ArgumentNullException.ThrowIfNull(arena);
        if (node.IsNone || !arena.IsAlive(node) || string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (SemanticsTree.TryGetOverride(arena, node, out SemanticsOverride existing))
        {
            SemanticsOverride merged = existing with
            {
                Role = role ?? existing.Role,
                Name = name,
                HelpText = helpText ?? existing.HelpText
            };
            SemanticsTree.SetSemantics(arena, node, in merged);
            return;
        }

        SemanticsTree.SetSemantics(arena, node, role: role, name: name, helpText: helpText);
    }

    /// <summary>
    /// 把提示文案填进无障碍名称（仅当节点尚无显式名称且自身不含可读文字时）。
    /// </summary>
    public static void Apply(NodeArena arena, NodeId node, string? tip, SemanticsRole? role = null)
    {
        ArgumentNullException.ThrowIfNull(arena);
        if (node.IsNone || !arena.IsAlive(node) || string.IsNullOrWhiteSpace(tip))
        {
            return;
        }
        if (HasExplicitName(arena, node) || HasReadableText(arena, node))
        {
            return;
        }

        SetName(arena, node, tip.Trim(), role);
    }

    /// <summary>
    /// 把同一设置行的 <c>row-label</c> 文本填进无障碍名称（仅当节点尚无显式名称时）。
    /// 未提供 <paramref name="explicitRowLabel" /> 时沿父链最多上溯 3 层查找 <c>.row-label</c> 文本节点。
    /// </summary>
    public static void ApplyRowLabel(
        NodeArena arena,
        NodeId node,
        string? explicitRowLabel = null,
        SemanticsRole? role = null)
    {
        ArgumentNullException.ThrowIfNull(arena);
        if (node.IsNone || !arena.IsAlive(node) || HasExplicitName(arena, node))
        {
            return;
        }

        string? label = !string.IsNullOrWhiteSpace(explicitRowLabel)
            ? explicitRowLabel
            : FindRowLabel(arena, node);
        if (!string.IsNullOrWhiteSpace(label))
        {
            SetName(arena, node, label.Trim(), role);
        }
    }

    private static bool HasExplicitName(NodeArena arena, NodeId node) =>
        SemanticsTree.TryGetOverride(arena, node, out SemanticsOverride existing)
        && !string.IsNullOrWhiteSpace(existing.Name);

    private static bool HasReadableText(NodeArena arena, NodeId node)
    {
        string? direct = arena.GetText(node);
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return true;
        }
        NodeId child = arena.GetTopology(node).FirstChild;
        while (!child.IsNone && arena.IsAlive(child))
        {
            if (arena.GetTag(child) == ElementTag.Text && !string.IsNullOrWhiteSpace(arena.GetText(child)))
            {
                return true;
            }
            child = arena.GetTopology(child).NextSibling;
        }
        return false;
    }

    private static string? FindRowLabel(NodeArena arena, NodeId node)
    {
        NodeId current = arena.GetTopology(node).Parent;
        for (int depth = 0; depth < 3 && !current.IsNone && arena.IsAlive(current); depth++)
        {
            if (FindLabelInSubtree(arena, current, 2) is { } found)
            {
                return found;
            }
            current = arena.GetTopology(current).Parent;
        }
        return null;
    }

    private static string? FindLabelInSubtree(NodeArena arena, NodeId container, int depth)
    {
        NodeId child = arena.GetTopology(container).FirstChild;
        while (!child.IsNone && arena.IsAlive(child))
        {
            if (arena.GetTag(child) == ElementTag.Text
                && HasClass(arena, child, RowLabelAtom)
                && arena.GetText(child) is { Length: > 0 } text)
            {
                return text;
            }
            if (depth > 0 && FindLabelInSubtree(arena, child, depth - 1) is { } nested)
            {
                return nested;
            }
            child = arena.GetTopology(child).NextSibling;
        }
        return null;
    }

    private static bool HasClass(NodeArena arena, NodeId node, ushort atom)
    {
        foreach (ushort cls in arena.GetClassAtoms(node))
        {
            if (cls == atom)
            {
                return true;
            }
        }
        return false;
    }
}
