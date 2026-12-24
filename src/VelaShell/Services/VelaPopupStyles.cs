using System.Runtime.CompilerServices;
using VelaShell.Controls.Themes;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Layout;
using WowUI.Style;

namespace VelaShell.Services;

/// <summary>弹层挂在窗口的 Portal 上，不能继承触发控件所在的样式作用域。</summary>
internal sealed class VelaPopupStyles
{
    private static readonly ConditionalWeakTable<WowUIDesktopSession, VelaPopupStyles> Bindings = new();
    private readonly PortalOverlayManager _overlays;

    private VelaPopupStyles(WowUIDesktopSession session)
    {
        _overlays = session.Context.Overlays;
        _overlays.OverlayOpened += OnOpened;
    }

    internal static void Attach(WowUIDesktopSession session) =>
        Bindings.GetValue(session, static window => new VelaPopupStyles(window));

    private void OnOpened(OverlayEntry entry)
    {
        if (entry.Kind is not (OverlayKind.Tooltip or OverlayKind.Dropdown)) return;
        NodeArena arena = _overlays.Arena;
        NodeId panel = arena.GetTopology(entry.ContentNode).FirstChild;
        if (panel.IsNone) return;
        VelaThemeState theme = VelaThemeState.TryGet(arena) ?? VelaUiHost.ThemeState;
        float fontSize = theme.FontSize11;
        if (HasClass(arena, panel, "arc-tooltip-bubble"))
        {
            NodeId text = arena.GetTopology(panel).FirstChild;
            if (!text.IsNone && HasClass(arena, text, "arc-tooltip-text"))
                StyleResolver.SetInlineStyle(arena, text, new StyleDeclaration { FontSize = fontSize, FontFamily = theme.UiFontFamily.Peek() });
            return;
        }
        bool context = HasClass(arena, panel, "arc-context-menu-panel");
        if (!context && !HasClass(arena, panel, "arc-dropdown-panel")) return;

        var label = new StyleDeclaration { FontSize = fontSize, FontFamily = theme.UiMonoFontFamily.Peek() };
        var shortcut = new StyleDeclaration { FontSize = theme.FontSize10, FontFamily = theme.UiMonoFontFamily.Peek() };
        float rowHeight = MathF.Max(24f, MathF.Ceiling(fontSize * 1.35f) + 10f);
        const float gap = 2f;
        float height = 10f; // 上下各 4px 内边距和 1px 边框。
        for (NodeId row = arena.GetTopology(panel).FirstChild; !row.IsNone; row = arena.GetTopology(row).NextSibling)
        {
            if (!arena.GetTopology(row).NextSibling.IsNone) height += gap;
            if (HasClass(arena, row, "arc-context-menu-sep"))
            {
                StyleResolver.SetInlineStyle(arena, row, new StyleDeclaration { Height = 1f, Margin = EdgeInsets.Symmetric(4f, 8f) });
                height += 9f;
                continue;
            }
            if (arena.GetTag(row) != ElementTag.Button) continue;
            if (context)
            {
                StyleResolver.SetInlineStyle(arena, row, new StyleDeclaration { Height = rowHeight, Padding = EdgeInsets.Symmetric(4f, 10f) });
                LayoutStyleTable.Edit(arena, row).MinHeight = LayoutLength.Px(rowHeight);
                height += rowHeight;
            }
            for (NodeId child = arena.GetTopology(row).FirstChild; !child.IsNone; child = arena.GetTopology(child).NextSibling)
            {
                if (arena.GetTag(child) != ElementTag.Text) continue;
                bool isShortcut = HasClass(arena, child, context ? "arc-context-menu-shortcut" : "arc-dropdown-shortcut");
                StyleResolver.SetInlineStyle(arena, child, isShortcut ? shortcut : label);
            }
        }
        if (!context || entry.AnchorPlacement is not { } request) return;

        // 让实际面板与定位器使用同一高度。小窗口滚动外层，不压缩行或裁掉最后一项。
        StyleResolver.SetInlineStyle(arena, panel, new StyleDeclaration { Height = height, Gap = gap, Padding = EdgeInsets.All(4f) });
        LayoutStyleTable.Edit(arena, panel).MinHeight = LayoutLength.Px(height);
        LayoutRect viewport = request.ViewportRect;
        float inset = request.ViewportPadding;
        float visible = MathF.Min(height, MathF.Max(1f, viewport.Height - 2f * inset));
        if (visible < height) LayoutStyleTable.Edit(arena, entry.ContentNode).OverflowY = OverflowMode.Scroll;
        _overlays.Reposition(entry, request with { PopupHeight = visible });
        if (entry.AssignedRect is { } rect)
        {
            float y = Math.Clamp(rect.Y, viewport.Y + inset, MathF.Max(viewport.Y + inset, viewport.Bottom - inset - visible));
            if (y != rect.Y) _overlays.SetOverlayRect(entry, rect with { Y = y });
        }
    }

    private static bool HasClass(NodeArena arena, NodeId node, string name) =>
        arena.GetClassAtoms(node).Contains(CssAtomRegistry.Intern(name));
}
