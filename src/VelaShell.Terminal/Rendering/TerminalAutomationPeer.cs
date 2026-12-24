using WowUI.Core;

namespace VelaShell.Terminal.Rendering;

/// <summary>
/// 终端控件的 WowUI 无障碍语义同步器（基于 <see cref="SemanticsTree" />）。
/// </summary>
/// <remarks>
/// 终端是自绘网格：通过把根节点登记为 <see cref="SemanticsRole.TextBox" />，
/// 把标签标题写成无障碍名称、把光标所在行文本写成当前值，读屏器即可播报所在会话与光标行内容。
/// </remarks>
public sealed class TerminalAutomationPeer(VelaTerminalControl owner)
{
    /// <summary>无障碍角色（对应 WowUI 的文本输入控件角色）。</summary>
    public static SemanticsRole Role => SemanticsRole.TextBox;

    /// <summary>控件类名标识。</summary>
    public static string ClassName => "Terminal";

    /// <summary>解析后的无障碍名称。</summary>
    public string Name => string.IsNullOrWhiteSpace(owner.AccessibleName) ? ClassName : owner.AccessibleName!;

    /// <summary>当前光标所在行的文本值。</summary>
    public string Value => owner.Rows > 0
        ? owner.GetBufferLine(Math.Clamp(owner.CursorRow, 0, owner.Rows - 1))
        : string.Empty;

    /// <summary>把当前终端的无障碍属性同步到 <paramref name="arena" /> 中的 <paramref name="node" />。</summary>
    public void SyncTo(NodeArena arena, NodeId node)
    {
        ArgumentNullException.ThrowIfNull(arena);
        if (node.IsNone || !arena.IsAlive(node))
        {
            return;
        }
        SemanticsTree.SetSemantics(
            arena,
            node,
            role: Role,
            name: Name,
            value: Value,
            isEnabled: true,
            isFocusable: true,
            isFocused: owner.IsFocused);
    }
}
