using VelaShell.Services;
using WowUI.Core;

namespace VelaShell.Views;

/// <summary>WowUI 节点树上的列表键盘焦点助手:把焦点放到列表容器或指定行节点上。</summary>
internal static class ListBoxFocus
{
    /// <summary>
    /// 焦点给列表中的选定行或第一行;若尚未实现单独行节点,则聚焦列表容器本身。
    /// </summary>
    public static void FocusSelectedOrFirstRow(
        NodeArena? arena,
        FocusManager? focusManager,
        NodeId listNode,
        int selectedIndex = -1)
    {
        if (arena is null || focusManager is null || listNode.IsNone || !arena.IsAlive(listNode))
        {
            return;
        }

        NodeId target = FindRowChildAt(arena, listNode, selectedIndex >= 0 ? selectedIndex : 0);
        if (target.IsNone || !arena.IsFocusable(target))
        {
            target = listNode;
        }
        if (arena.IsAlive(target) && arena.IsFocusable(target))
        {
            focusManager.Focus(target, FocusOrigin.Programmatic);
        }
    }

    /// <summary>
    /// 列表刷新后若焦点脱离了有效节点,将其温和归还给列表容器,保证方向键和键入定位不中断。
    /// </summary>
    public static void RestoreFocusIfLost(
        NodeArena? arena,
        FocusManager? focusManager,
        NodeId listNode,
        int selectedIndex = -1)
    {
        VelaUiDispatcher.Post(() =>
        {
            if (arena is null || focusManager is null || listNode.IsNone || !arena.IsAlive(listNode))
            {
                return;
            }
            NodeId focused = focusManager.FocusedNode;
            if (focused.IsNone || !arena.IsAlive(focused))
            {
                FocusSelectedOrFirstRow(arena, focusManager, listNode, selectedIndex);
            }
        });
    }

    private static NodeId FindRowChildAt(NodeArena arena, NodeId container, int targetIndex)
    {
        if (targetIndex < 0)
        {
            return NodeId.None;
        }
        int current = 0;
        NodeId child = arena.GetTopology(container).FirstChild;
        while (!child.IsNone && arena.IsAlive(child))
        {
            if (arena.IsFocusable(child))
            {
                if (current == targetIndex)
                {
                    return child;
                }
                current++;
            }
            child = arena.GetTopology(child).NextSibling;
        }
        return NodeId.None;
    }
}
