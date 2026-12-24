using System.Windows.Input;
using VelaShell.Services;
using VelaShell.Terminal.Emulation;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>文件栏视图内按键对应的动作。</summary>
internal enum FilePaneKeyAction
{
    /// <summary>不归文件栏管,原样放行。</summary>
    None,

    /// <summary>刷新当前目录(F5)。</summary>
    Refresh,

    /// <summary>重命名选中的那一项(F2)。</summary>
    Rename,

    /// <summary>删除选中的条目,先确认(Delete)。</summary>
    Delete,

    /// <summary>后退到上一个待过的目录(Alt+←)。</summary>
    Back,

    /// <summary>前进(Alt+→)。</summary>
    Forward,
}

/// <summary>
/// 本地栏与远端栏共用的视图内按键(F5 刷新、F2 重命名、Delete 删除、Alt+← / Alt+→ 后退/前进)。
/// </summary>
internal static class FilePaneKeys
{
    private static readonly ushort ClsFilePaneRoot = CssAtomRegistry.Intern("vela-file-pane-root");

    /// <summary>这一按在文件栏里是什么动作。</summary>
    public static FilePaneKeyAction Classify(
        RoutedEvent e,
        NodeArena? arena,
        NodeId listNode)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.IsDefaultPrevented || IsInTextInput(arena, e.Target))
        {
            return FilePaneKeyAction.None;
        }
        TerminalKey key = TerminalKeyExtensions.FromKeyCode(e.KeyCode);
        bool focusInList = IsDescendantOrSelf(arena, e.Target, listNode);
        return (key, e.Modifiers) switch
        {
            (TerminalKey.F5, KeyModifiers.None) => FilePaneKeyAction.Refresh,
            (TerminalKey.F2, KeyModifiers.None) when focusInList => FilePaneKeyAction.Rename,
            (TerminalKey.Delete, KeyModifiers.None) when focusInList => FilePaneKeyAction.Delete,
            (TerminalKey.Left, KeyModifiers.Alt) => FilePaneKeyAction.Back,
            (TerminalKey.Right, KeyModifiers.Alt) => FilePaneKeyAction.Forward,
            _ => FilePaneKeyAction.None,
        };
    }

    /// <summary>
    /// 主窗口的 Alt+方向移焦要不要给文件栏让路:焦点在本地栏或远端栏里(输入框除外)时,Alt+← / Alt+→ 归文件栏。
    /// </summary>
    public static bool OwnsPaneNavigationKey(NodeArena? arena, NodeId focusedNode, TerminalKey key, KeyModifiers modifiers)
    {
        if (modifiers != KeyModifiers.Alt || key is not (TerminalKey.Left or TerminalKey.Right))
        {
            return false;
        }
        if (arena is null || focusedNode.IsNone || !arena.IsAlive(focusedNode) || IsInTextInput(arena, focusedNode))
        {
            return false;
        }
        NodeId cur = focusedNode;
        while (!cur.IsNone && arena.IsAlive(cur))
        {
            if (arena.HasClass(cur, ClsFilePaneRoot))
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }

    /// <summary>与按钮一样:先问命令能不能执行,能才执行。</summary>
    public static void Run(ICommand command)
    {
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    /// <summary>事件目标是不是在一个文本输入框内。</summary>
    internal static bool IsInTextInput(NodeArena? arena, NodeId target)
    {
        if (arena is null || target.IsNone || !arena.IsAlive(target))
        {
            return false;
        }
        NodeId cur = target;
        while (!cur.IsNone && arena.IsAlive(cur))
        {
            if (arena.GetTag(cur) == ElementTag.Input)
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }

    private static bool IsDescendantOrSelf(NodeArena? arena, NodeId node, NodeId ancestor)
    {
        if (arena is null || node.IsNone || ancestor.IsNone || !arena.IsAlive(node) || !arena.IsAlive(ancestor))
        {
            return false;
        }
        NodeId cur = node;
        while (!cur.IsNone && arena.IsAlive(cur))
        {
            if (cur == ancestor)
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }
}

/// <summary>两栏过滤框共用的焦点与按键处理。</summary>
internal static class FilePaneFilter
{
    /// <summary>过滤框显现后聚焦并全选。</summary>
    public static void FocusWhenShown(Func<NodeId> inputNodeProvider, Action? selectAll = null) =>
        VelaUiDispatcher.Post(() =>
        {
            NodeId node = inputNodeProvider();
            if (!node.IsNone && VelaUiHost.MainContext is { } ctx && ctx.Arena.IsAlive(node))
            {
                ctx.Focus.Focus(node, FocusOrigin.Programmatic);
                selectAll?.Invoke();
            }
        });

    /// <summary>过滤框里的 Esc(清空并收起)与回车(保留过滤并把焦点交回列表);处理了返回 true。</summary>
    public static bool HandleKey(RoutedEvent e, Action focusList, Action close)
    {
        TerminalKey key = TerminalKeyExtensions.FromKeyCode(e.KeyCode);
        if (e.Modifiers != KeyModifiers.None || key is not (TerminalKey.Escape or TerminalKey.Enter))
        {
            return false;
        }
        if (key == TerminalKey.Escape)
        {
            close();
        }
        VelaUiDispatcher.Post(focusList);
        return true;
    }
}
