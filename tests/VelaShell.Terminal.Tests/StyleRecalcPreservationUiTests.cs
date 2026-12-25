using VelaShell.Terminal.Rendering;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Style;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 验证当宿主或插件注册全局样式表（<c>scopeId == 0</c>）并触发整树 <see cref="StyleResolver.ResolveTree(NodeArena, NodeId)" />
/// 或继承样式传播时，<see cref="VelaTerminalControl" /> 的根节点弹性高度、配色、字号、ANSI 背景、光标及
/// <see cref="NodeBoundaryFlags.IgnoreHitTest" /> 均不会被覆盖或塌缩为零。
/// </summary>
[TestClass]
[TestCategory("WowUI")]
public sealed class StyleRecalcPreservationUiTests
{
    [TestMethod]
    public void GlobalStyleSheetAndFullStyleResolve_PreservesTerminalGeometryVisualsCursorAndHitTest()
    {
        var control = new VelaTerminalControl
        {
            ShowLineNumber = true,
            CursorBlink = false,
        };
        using TerminalTestHost host = TerminalTestHost.Create(control, 640f, 360f);
        NodeArena arena = host.Arena;

        // 模拟宿主祖先（如 TerminalTabView）设置了较小的界面字号，且终端处于 flex-column 容器中。
        StyleResolver.SetInlineStyle(arena, host.RootNode, new StyleDeclaration
        {
            IsFlexRow = false,
            Width = 640f,
            Height = 360f,
            FontSize = 11f,
        });
        host.FeedText("\x1b[41;32mstyled-cell\x1b[0m\r\nready> ");
        host.RenderFrame();

        LayoutRect boxBefore = arena.GetBoxModel(control.RootNode).BorderBox;
        uint bgBefore = arena.GetVisualStyle(control.RootNode).BackgroundRgba;
        Assert.IsGreaterThan(100f, boxBefore.Height, $"初始终端高度必须为正: {boxBefore}");
        Assert.AreNotEqual(0u, bgBefore, "初始终端背景色应非空。");
        Assert.AreEqual(1f, arena.GetLayoutSpec(control.RootNode).FlexGrow);

        // 注册 scopeId=0 全局样式表（与 AI 插件 ChatPanelView.BindChatStyles 同路径），并强制整树解析。
        var globalStyles = new StyleSheetBuilder(scopeId: 0);
        globalStyles.Rule(".ai-chat-input-wrap .arc-textarea-box").BorderWidth(0f);
        ResolvedStyleSheet sheet = globalStyles.Build();
        StyleResolver.AddGlobalStyleSheet(arena, sheet);
        try
        {
            StyleResolver.ResolveTree(arena, host.RootNode);
            host.TickSingleFrame();

            LayoutRect boxAfter = arena.GetBoxModel(control.RootNode).BorderBox;
            Assert.AreEqual(1f, arena.GetLayoutSpec(control.RootNode).FlexGrow,
                "整树样式解析不得清除 VelaTerminalRoot 的 FlexGrow。");
            Assert.AreEqual(boxBefore.Width, boxAfter.Width, 0.5f,
                $"整树样式解析不得改变终端宽度: before={boxBefore}, after={boxAfter}");
            Assert.AreEqual(boxBefore.Height, boxAfter.Height, 0.5f,
                $"整树样式解析不得使终端高度塌缩为零: before={boxBefore}, after={boxAfter}");
            Assert.AreEqual(bgBefore,
                arena.GetVisualStyle(control.RootNode).BackgroundRgba,
                "整树样式解析不得清空终端背景色。");

            // 检查正文行文本字号、ANSI 背景矩形与侧栏行号节点未被覆盖。
            NodeId contentLayer = FindByDebugName(arena, control.BodyHostNodeForTest, "TerminalContentLayer");
            Assert.IsFalse(contentLayer.IsNone);
            NodeId row0 = arena.GetTopology(contentLayer).FirstChild;
            Assert.IsFalse(row0.IsNone);
            NodeId bgHost = arena.GetTopology(row0).FirstChild;
            NodeId bg0 = arena.GetTopology(bgHost).FirstChild;
            NodeId text0 = arena.GetTopology(bgHost).NextSibling;

            Assert.IsFalse(bg0.IsNone, "带 ANSI 背景色的首行应存在背景矩形节点。");
            Assert.AreNotEqual(0u, arena.GetVisualStyle(bg0).BackgroundRgba,
                "整树样式解析不得清空 ANSI 单元格背景色。");
            Assert.IsGreaterThan(0f, arena.GetLayoutSpec(bg0).Width);
            Assert.AreEqual((float)control.FontSize, arena.GetVisualStyle(text0).FontSize, 0.01f,
                "整树样式解析不得把终端行字号覆写为父级继承字号。");

            // 检查光标节点保持可见尺寸与着色。
            NodeId cursorShape = FindByDebugName(arena, control.CursorOverlayNodeForTest, "TerminalCursorShape");
            Assert.IsFalse(cursorShape.IsNone);
            Assert.IsGreaterThan(0f, arena.GetLayoutSpec(cursorShape).Width);
            Assert.IsGreaterThan(0f, arena.GetLayoutSpec(cursorShape).Height);
            Assert.IsTrue(
                arena.GetVisualStyle(cursorShape).BackgroundRgba != 0u
                || arena.GetVisualStyle(cursorShape).BorderColorRgba != 0u,
                "整树样式解析不得清空光标着色。");

            // 检查 RepaintBoundary 与 IgnoreHitTest 均保留，点击终端中心仍直接命中 VelaTerminalRoot。
            Assert.IsTrue(arena.GetBoundaries(control.BodyHostNodeForTest).HasFlag(NodeBoundaryFlags.RepaintBoundary));
            Assert.IsTrue(arena.GetBoundaries(control.BodyHostNodeForTest).HasFlag(NodeBoundaryFlags.IgnoreHitTest));
            Assert.IsTrue(arena.GetBoundaries(control.CursorOverlayNodeForTest).HasFlag(NodeBoundaryFlags.IgnoreHitTest));

            NodeId hit = host.Layout.HitTest(
                arena,
                host.RootNode,
                boxAfter.X + (boxAfter.Width * 0.5f),
                boxAfter.Y + (boxAfter.Height * 0.5f));
            Assert.AreEqual(control.RootNode, hit,
                $"整树样式解析后点击终端中心应命中 VelaTerminalRoot，实际命中: {arena.GetDebugName(hit)}");
        }
        finally
        {
            StyleResolver.RemoveGlobalStyleSheet(arena, sheet);
        }
    }

    [TestMethod]
    public void GlobalStyleSheetAndFullStyleResolve_PreservesAlternateScreenBands()
    {
        var control = new VelaTerminalControl { CursorBlink = false };
        using TerminalTestHost host = TerminalTestHost.Create(control, 640f, 360f);
        NodeArena arena = host.Arena;

        StyleResolver.SetInlineStyle(arena, host.RootNode, new StyleDeclaration
        {
            IsFlexRow = false,
            Width = 640f,
            Height = 360f,
            FontSize = 11f,
        });
        host.FeedText("\x1b[?1049h\x1b[2J\x1b[H\x1b[44;37mALT_SCREEN_STATUS\x1b[0m");
        host.RenderFrame();

        var globalStyles = new StyleSheetBuilder(scopeId: 0);
        globalStyles.Rule(".ai-chat-msg .arc-md-inline-code").BorderWidth(0f);
        ResolvedStyleSheet sheet = globalStyles.Build();
        StyleResolver.AddGlobalStyleSheet(arena, sheet);
        try
        {
            StyleResolver.ResolveTree(arena, host.RootNode);
            host.TickSingleFrame();

            LayoutRect box = arena.GetBoxModel(control.RootNode).BorderBox;
            Assert.AreEqual(1f, arena.GetLayoutSpec(control.RootNode).FlexGrow);
            Assert.IsGreaterThan(100f, box.Height);

            NodeId bandsHost = FindByDebugName(arena, control.BodyHostNodeForTest, "TerminalAlternateBandsHost");
            Assert.IsFalse(bandsHost.IsNone);
            NodeId band0 = arena.GetTopology(bandsHost).FirstChild;
            Assert.IsFalse(band0.IsNone, "备用屏分带节点应保持存在。");
            Assert.IsTrue(arena.GetBoundaries(band0).HasFlag(NodeBoundaryFlags.RepaintBoundary));
            Assert.IsTrue(arena.GetBoundaries(band0).HasFlag(NodeBoundaryFlags.IgnoreHitTest));
            Assert.IsGreaterThan(0f, arena.GetBoxModel(band0).BorderBox.Height);
        }
        finally
        {
            StyleResolver.RemoveGlobalStyleSheet(arena, sheet);
        }
    }

    private static NodeId FindByDebugName(NodeArena arena, NodeId root, string name)
    {
        if (root.IsNone || !arena.IsAlive(root))
        {
            return NodeId.None;
        }
        if (string.Equals(arena.GetDebugName(root), name, StringComparison.Ordinal))
        {
            return root;
        }
        NodeId child = arena.GetTopology(root).FirstChild;
        while (!child.IsNone && arena.IsAlive(child))
        {
            NodeId found = FindByDebugName(arena, child, name);
            if (!found.IsNone)
            {
                return found;
            }
            child = arena.GetTopology(child).NextSibling;
        }
        return NodeId.None;
    }
}
