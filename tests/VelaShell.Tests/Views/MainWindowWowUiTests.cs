using NSubstitute;
using VelaShell.Controls.Themes;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Services;
using VelaShell.Core.Ssh;
using VelaShell.Docking;
using VelaShell.Docking.Model;
using VelaShell.Core.Data;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using WowUI.Style;
using InputModifiers = WowUI.Core.KeyModifiers;

namespace VelaShell.Tests.Views;

/// <summary>
/// 主窗口（WowUI + ArcDesign）无头渲染与核心交互回归：首帧节点与绘制指令、12 套内置主题切换、
/// 界面字号阶梯缩放、侧边栏/状态栏/锁屏可见性以及窗口级快捷键路由。
/// </summary>
[TestClass]
[TestCategory("WowUI")]
[TestCategory("MainWindow")]
public sealed class MainWindowWowUiTests
{
    [TestMethod]
    public void MainWindow_InitialHeadlessRender_ProducesNodesAndDrawCommands() => HeadlessUi.RunOnUi(session =>
    {
        var vm = new MainWindowViewModel();
        var window = new MainWindow(vm, session.Session);
        session.Mount(window);

        FrameMetrics frame = WowUiViewTestHelpers.ForceRenderFrame(session, window.RootNode);
        Assert.IsFalse(window.RootNode.IsNone, "MainWindow 必须生成有效根节点。");
        Assert.IsTrue(session.Arena.IsAlive(window.RootNode));
        Assert.IsGreaterThan(0, frame.ActiveNodes, "首帧应包含活跃 UI 节点。");
        Assert.IsGreaterThan(0, frame.DrawCommands, "首帧应产出非空绘制指令。");
        Assert.IsNotNull(window.SidebarVm);
        Assert.IsNotNull(window.StatusBarVm);
    });

    [TestMethod]
    public void LaunchActions_StaySideBySide_AndTrackDefaultShell() => HeadlessUi.RunOnUi(session =>
    {
        var vm = new MainWindowViewModel
        {
            LocalShells = [new LocalShellInfo("bash", "Bash", "bash"), new LocalShellInfo("pwsh", "PowerShell", "pwsh")],
        };
        vm.StatusMetrics.Dispose();
        var main = session.Mount(new MainWindow(vm, session.Session));
        var arena = session.Arena;
        WowUiViewTestHelpers.ForceRenderFrame(session, main.RootNode);
        var remote = FindFirstByClass(arena, main.RootNode, CssAtomRegistry.Intern("launch-new"));
        var local = FindFirstByClass(arena, main.RootNode, CssAtomRegistry.Intern("launch-default"));
        Assert.IsFalse(remote.IsNone || local.IsNone);
        LayoutRect left = arena.GetBoxModel(remote).BorderBox, right = arena.GetBoxModel(local).BorderBox;
        Assert.AreEqual(left.Y, right.Y, 1f);
        Assert.IsTrue(left.Width > 0 && left.X + left.Width < right.X && right.Width > 0);
        string previous = vm.EmptyWorkspace.OpenDefaultShellLabel;
        vm.EmptyWorkspace.ApplyDefaultShell("pwsh");
        WowUiViewTestHelpers.ForceRenderFrame(session, main.RootNode);
        Assert.AreNotEqual(previous, vm.EmptyWorkspace.OpenDefaultShellLabel);
        Assert.IsFalse(FindFirstButtonWithText(arena, main.RootNode, vm.EmptyWorkspace.OpenDefaultShellLabel).IsNone);
        Assert.IsTrue(FindFirstButtonWithText(arena, main.RootNode, previous).IsNone);
    });

    [TestMethod]
    public void AiRegionExpandAndHide_PreservesMountedTerminalAndPaintedOutput() => HeadlessUi.RunOnUi(session =>
    {
        var vm = new MainWindowViewModel();
        vm.StatusMetrics.Dispose();
        var terminal = new VelaTerminalControl();
        terminal.Feed("AI layout regression\r\nready> "u8.ToArray());
        var tab = new TerminalTabViewModel(terminal)
        {
            Title = "AI layout terminal",
            ConnectionStatus = SessionStatus.Connected,
        };
        vm.Layout.AddDocument(new TerminalDocument(tab));

        var main = session.Mount(new MainWindow(vm, session.Session));
        WowUiViewTestHelpers.ForceRenderFrame(session, main.RootNode);

        TerminalTabView? mountedView = TerminalTabView.FindMounted(tab);
        Assert.IsNotNull(mountedView, "The terminal view must stay mounted before opening the AI region.");
        Assert.IsTrue(terminal.RootNode.IsNone is false && session.Arena.IsAlive(terminal.RootNode));
        NodeId initialTerminalRoot = terminal.RootNode;
        NodeId aiSpacer = FindFirstByClass(session.Arena, main.RootNode, CssAtomRegistry.Intern("vela-mw-ai-spacer"));
        Assert.IsFalse(aiSpacer.IsNone, "The AI reservation must remain a stable layout node when hidden.");
        Assert.IsTrue(PaintsTerminalText(session, "AI layout regression"),
            "The terminal output must be painted before opening the AI region.");

        vm.AiAssistant.Attach(new TestAiContent(), "AI Assistant");
        WowUiViewTestHelpers.ForceRenderFrame(session, main.RootNode);

        Assert.AreSame(mountedView, TerminalTabView.FindMounted(tab),
            "Opening the AI region must not remount or replace the terminal view.");
        Assert.AreEqual(initialTerminalRoot, terminal.RootNode,
            "Opening the AI region must not remount the terminal renderer.");
        Assert.IsTrue(session.Arena.IsAlive(aiSpacer),
            "Opening the AI region must not replace the reservation node.");
        LayoutRect expandedBounds = session.Arena.GetBoxModel(terminal.RootNode).BorderBox;
        Assert.IsGreaterThan(0f, session.Arena.GetBoxModel(aiSpacer).BorderBox.Width,
            "The stable reservation node must grow when the AI pane is expanded.");
        Assert.IsTrue(expandedBounds.Width > 0 && expandedBounds.Height > 0,
            $"Expanded AI region left the terminal without a layout box: {expandedBounds}.");
        Assert.IsTrue(PaintsTerminalText(session, "AI layout regression"),
            "The terminal output must remain in the display list with the AI region expanded.");

        vm.AiAssistant.Hide();
        WowUiViewTestHelpers.ForceRenderFrame(session, main.RootNode);

        Assert.AreSame(mountedView, TerminalTabView.FindMounted(tab),
            "Closing the AI region must not remount or replace the terminal view.");
        Assert.AreEqual(initialTerminalRoot, terminal.RootNode,
            "Closing the AI region must not remount the terminal renderer.");
        Assert.IsTrue(session.Arena.IsAlive(aiSpacer),
            "Closing the AI region must not replace the reservation node.");
        Assert.IsTrue(session.Arena.IsAlive(terminal.RootNode));
        LayoutRect hiddenBounds = session.Arena.GetBoxModel(terminal.RootNode).BorderBox;
        Assert.AreEqual(0f, session.Arena.GetBoxModel(aiSpacer).BorderBox.Width, 0.5f,
            "Closing the AI region must collapse, not remove, the reservation node.");
        Assert.IsTrue(hiddenBounds.Width >= expandedBounds.Width,
            $"Closing the AI region did not restore terminal width: expanded={expandedBounds}, hidden={hiddenBounds}.");
        Assert.IsTrue(PaintsTerminalText(session, "AI layout regression"),
            "Closing the AI region must restore terminal painting without reconnecting.");
    });

    [TestMethod]
    public void AiRegionWithGlobalAndMediaStyleSheets_PreservesTerminalBoxClipAndHitTest() => HeadlessUi.RunOnUi(session =>
    {
        var vm = new MainWindowViewModel();
        vm.StatusMetrics.Dispose();
        var terminal = new VelaTerminalControl { CursorBlink = false };
        terminal.Feed("\x1b[41;32mAI style recalc regression\x1b[0m\r\nready> "u8.ToArray());
        var tab = new TerminalTabViewModel(terminal)
        {
            Title = "AI style recalc terminal",
            ConnectionStatus = SessionStatus.Connected,
        };
        vm.Layout.AddDocument(new TerminalDocument(tab));
        vm.FileBrowser.IsVisible = true;

        var main = session.Mount(new MainWindow(vm, session.Session));
        for (int i = 0; i < 3; i++)
        {
            session.RenderFrame();
        }

        NodeArena arena = session.Arena;
        NodeId terminalRoot = terminal.RootNode;
        LayoutRect initialBox = arena.GetBoxModel(terminalRoot).BorderBox;
        Assert.IsGreaterThan(100f, initialBox.Height);
        Assert.IsTrue(PaintsTerminalText(session, "AI style recalc regression"));

        // 挂载同时带有 @media (prefers-reduced-motion: reduce) 与 scopeId=0 全局样式表的 AI 内容（与 ChatPanelView 一致）。
        vm.AiAssistant.Attach(new StyledAiPluginContent(), "VelaShell Copilot");
        for (int i = 0; i < 4; i++)
        {
            session.RenderFrame();
        }

        LayoutRect expandedBox = arena.GetBoxModel(terminalRoot).BorderBox;
        Assert.AreEqual(1f, arena.GetLayoutSpec(terminalRoot).FlexGrow,
            "打开带全局样式表与 @media 规则的 AI 助手后，终端根节点 FlexGrow 不得被覆盖为 0。");
        Assert.IsGreaterThan(100f, expandedBox.Height,
            $"打开 AI 助手后终端高度不得塌缩为零: initial={initialBox}, expanded={expandedBox}");
        Assert.IsTrue(expandedBox.Width > 0f && expandedBox.Width < initialBox.Width,
            $"固定态展开 AI 助手后终端宽度应正常收缩且为正: initial={initialBox}, expanded={expandedBox}");
        Assert.IsTrue(PaintsTerminalText(session, "AI style recalc regression"),
            "打开 AI 助手后终端正文必须保持绘制且不被 0 高度裁切。");

        NodeId hit = session.Session.Context.Layout.HitTest(
            arena,
            session.Session.Context.Root,
            expandedBox.X + (expandedBox.Width * 0.5f),
            expandedBox.Y + (expandedBox.Height * 0.5f));
        Assert.AreEqual(terminalRoot, hit,
            $"打开 AI 助手后点击终端中心必须仍命中终端根节点，实际命中: {arena.GetDebugName(hit)}");

        // 取消固定（自动隐藏浮层态，终端宽度不变化）后再触发整树样式解析与隐藏/重新展开。
        vm.AiAssistant.TogglePin();
        for (int i = 0; i < 3; i++)
        {
            session.RenderFrame();
        }
        StyleResolver.ResolveTree(arena, session.Session.Context.Root);
        session.RenderFrame();
        Assert.IsGreaterThan(100f, arena.GetBoxModel(terminalRoot).BorderBox.Height);
        Assert.IsTrue(PaintsTerminalText(session, "AI style recalc regression"));

        vm.AiAssistant.Hide();
        for (int i = 0; i < 3; i++)
        {
            session.RenderFrame();
        }
        LayoutRect hiddenBox = arena.GetBoxModel(terminalRoot).BorderBox;
        Assert.IsGreaterThan(100f, hiddenBox.Height);
        Assert.IsTrue(hiddenBox.Width > expandedBox.Width);
        Assert.IsTrue(PaintsTerminalText(session, "AI style recalc regression"));

        vm.AiAssistant.Activate();
        for (int i = 0; i < 3; i++)
        {
            session.RenderFrame();
        }
        Assert.IsGreaterThan(100f, arena.GetBoxModel(terminalRoot).BorderBox.Height);
        Assert.IsTrue(PaintsTerminalText(session, "AI style recalc regression"));
    });

    [TestMethod]
    public void SplittersAndAiResizeHandle_ResolveResizeCursorsWithoutHoverHighlightAndDrag() => HeadlessUi.RunOnUi(session =>
    {
        var vm = new MainWindowViewModel();
        vm.StatusMetrics.Dispose();
        var terminal = new VelaTerminalControl { CursorBlink = false };
        terminal.Feed("splitter cursor regression\r\n"u8.ToArray());
        var tab = new TerminalTabViewModel(terminal)
        {
            Title = "Splitter cursor terminal",
            ConnectionStatus = SessionStatus.Connected,
        };
        vm.Layout.AddDocument(new TerminalDocument(tab));
        vm.FileBrowser.IsVisible = true;

        var main = session.Mount(new MainWindow(vm, session.Session));
        vm.AiAssistant.Attach(new StyledAiPluginContent(), "VelaShell Copilot");
        for (int i = 0; i < 4; i++)
        {
            session.RenderFrame();
        }

        NodeArena arena = session.Arena;
        NodeId vSplitter = FindFirstByClass(arena, main.RootNode, CssAtomRegistry.Intern("vela-mw-v-splitter"));
        NodeId hSplitter = FindFirstByClass(arena, main.RootNode, CssAtomRegistry.Intern("vela-mw-h-splitter"));
        NodeId aiHandle = FindFirstByClass(arena, main.RootNode, CssAtomRegistry.Intern("vela-ai-resize-handle"));
        Assert.IsFalse(vSplitter.IsNone, "应找到左侧边栏垂直分隔条。");
        Assert.IsFalse(hSplitter.IsNone, "应找到底部 SFTP 水平分隔条。");
        Assert.IsFalse(aiHandle.IsNone, "应找到右侧 AI 助手面板分隔条。");

        // 1. 悬停终端区应为 Default，不再因 tabindex="0" 误显示手指光标。
        LayoutRect termBox = arena.GetBoxModel(terminal.RootNode).BorderBox;
        session.Session.Input.OnPointerMoved(termBox.X + (termBox.Width * 0.5f), termBox.Y + (termBox.Height * 0.5f));
        Assert.AreEqual(CursorKind.Default, session.Session.Window.Cursor,
            "终端正文区默认应显示普通箭头光标，而非手指光标。");

        // 2. 左侧边栏垂直分隔条：悬停保持透明无高亮，显示左右双向箭头光标，拖动可调宽。
        LayoutRect vBox = arena.GetBoxModel(vSplitter).BorderBox;
        float vx = vBox.X + (vBox.Width * 0.5f);
        float vy = vBox.Y + (vBox.Height * 0.5f);
        session.Session.Input.OnPointerMoved(vx, vy);
        session.RenderFrame();
        Assert.AreEqual(CursorKind.ResizeEW, session.Session.Window.Cursor,
            "左侧边栏拖动条悬停时必须显示左右双向箭头光标（ResizeEW）。");
        Assert.AreEqual(0u, arena.GetVisualStyle(vSplitter).BackgroundRgba,
            "左侧边栏拖动条悬停时应保持透明背景，不显示背景高亮。");

        float sidebarBefore = main.SidebarWidthPx;
        session.Session.Input.OnPointerDown(vx, vy);
        session.Session.Input.OnPointerMoved(vx + 40f, vy);
        Assert.AreEqual(CursorKind.ResizeEW, session.Session.Window.Cursor,
            "拖动左侧边栏分隔条过程中应保持左右双向箭头光标。");
        session.Session.Input.OnPointerUp(vx + 40f, vy);
        session.RenderFrame();
        Assert.AreEqual(sidebarBefore + 40f, main.SidebarWidthPx, 1f,
            "拖动左侧边栏分隔条应同步更新侧边栏宽度。");

        // 3. 底部 SFTP 水平分隔条：悬停保持透明无高亮，显示上下双向箭头光标，拖动可调高。
        LayoutRect hBox = arena.GetBoxModel(hSplitter).BorderBox;
        float hx = hBox.X + (hBox.Width * 0.5f);
        float hy = hBox.Y + (hBox.Height * 0.5f);
        session.Session.Input.OnPointerMoved(hx, hy);
        session.RenderFrame();
        Assert.AreEqual(CursorKind.ResizeNS, session.Session.Window.Cursor,
            "底部 SFTP 拖动条悬停时必须显示上下双向箭头光标（ResizeNS）。");
        Assert.AreEqual(0u, arena.GetVisualStyle(hSplitter).BackgroundRgba,
            "底部 SFTP 拖动条悬停时应保持透明背景，不显示背景高亮。");

        float fileHeightBefore = main.FileRowHeightPx;
        session.Session.Input.OnPointerDown(hx, hy);
        session.Session.Input.OnPointerMoved(hx, hy - 36f);
        Assert.AreEqual(CursorKind.ResizeNS, session.Session.Window.Cursor,
            "拖动底部 SFTP 分隔条过程中应保持上下双向箭头光标。");
        session.Session.Input.OnPointerUp(hx, hy - 36f);
        session.RenderFrame();
        Assert.AreEqual(fileHeightBefore + 36f, main.FileRowHeightPx, 1f,
            "向上拖动底部 SFTP 分隔条应增高文件面板。");

        // 4. 右侧 AI 助手面板分隔条：悬停保持透明无高亮、显示左右双向箭头光标、宽窗口支持拖宽并在跨区松手后干净结束拖拽。
        LayoutRect aiBox = arena.GetBoxModel(aiHandle).BorderBox;
        float ax = aiBox.X + (aiBox.Width * 0.5f);
        float ay = aiBox.Y + (aiBox.Height * 0.5f);
        session.Session.Input.OnPointerMoved(ax, ay);
        session.RenderFrame();
        Assert.AreEqual(CursorKind.ResizeEW, session.Session.Window.Cursor,
            "右侧 AI 面板拖动条悬停时必须显示左右双向箭头光标（ResizeEW）。");
        Assert.AreEqual(0u, arena.GetVisualStyle(aiHandle).BackgroundRgba,
            "右侧 AI 面板拖动条悬停时应保持透明背景，不显示背景高亮。");

        double aiWidthBefore = vm.AiAssistant.PaneWidth;
        session.Session.Input.OnPointerDown(ax, ay);
        session.Session.Input.OnPointerMoved(ax - 350f, ay);
        session.RenderFrame();
        Assert.AreEqual(CursorKind.ResizeEW, session.Session.Window.Cursor,
            "拖动右侧 AI 面板分隔条过程中应保持左右双向箭头光标。");
        double aiWidthAfterDrag = vm.AiAssistant.PaneWidth;
        Assert.IsGreaterThan(aiWidthBefore + 250d, aiWidthAfterDrag,
            $"宽窗口下向左拖动 AI 面板应突破默认 1280px 的 610px 上限: before={aiWidthBefore}, after={aiWidthAfterDrag}");

        // 在左侧终端区松手后，必须立刻结束拖拽且恢复终端光标，后续移动不再改变 AI 面板宽度。
        session.Session.Input.OnPointerUp(termBox.X + 40f, ay);
        session.RenderFrame();
        Assert.AreEqual(CursorKind.Default, session.Session.Window.Cursor,
            "在终端区松开 AI 面板拖动条后应立即恢复终端默认光标。");
        session.Session.Input.OnPointerMoved(termBox.X + 120f, ay);
        session.RenderFrame();
        Assert.AreEqual(aiWidthAfterDrag, vm.AiAssistant.PaneWidth, 0.5d,
            "跨区松手后移动鼠标不得继续改动 AI 面板宽度。");
    }, width: 2560, height: 1440);

    [TestMethod]
    public void AiAndSidebarLayout_UpdatesTerminalGridBoundsPtyAndPaint() => HeadlessUi.RunOnUi(session =>
    {
        var vm = new MainWindowViewModel();
        vm.StatusMetrics.Dispose();
        var terminal = new VelaTerminalControl();
        terminal.Feed("layout geometry regression\r\nready> "u8.ToArray());
        var tab = new TerminalTabViewModel(terminal)
        {
            Title = "Layout geometry terminal",
            ConnectionStatus = SessionStatus.Connected,
        };
        vm.Layout.AddDocument(new TerminalDocument(tab));

        var ptyReports = new List<PtySize>();
        terminal.PtySizeChanged += ptyReports.Add;

        var main = session.Mount(new MainWindow(vm, session.Session));
        WowUiViewTestHelpers.ForceRenderFrame(session, main.RootNode);

        NodeId terminalRoot = terminal.RootNode;
        Assert.IsTrue(session.Arena.IsAlive(terminalRoot));
        LayoutRect initialBounds = session.Arena.GetBoxModel(terminalRoot).BorderBox;
        int initialColumns = terminal.Columns;
        int initialRows = terminal.Rows;
        AssertTerminalGeometry(session, terminal, initialBounds, ptyReports);

        vm.AiAssistant.Attach(new TestAiContent(), "AI Assistant");
        WowUiViewTestHelpers.ForceRenderFrame(session, main.RootNode);
        LayoutRect aiExpandedBounds = session.Arena.GetBoxModel(terminalRoot).BorderBox;
        int aiExpandedColumns = terminal.Columns;
        Assert.IsLessThan(initialColumns, aiExpandedColumns,
            "AI region expansion must reduce the terminal column count.");
        Assert.AreEqual(initialRows, terminal.Rows);
        Assert.IsTrue(aiExpandedBounds.Width < initialBounds.Width,
            $"AI region expansion must reduce the terminal width: initial={initialBounds}, expanded={aiExpandedBounds}.");
        AssertTerminalGeometry(session, terminal, aiExpandedBounds, ptyReports);

        vm.AiAssistant.Collapse();
        WowUiViewTestHelpers.ForceRenderFrame(session, main.RootNode);
        LayoutRect aiCollapsedBounds = session.Arena.GetBoxModel(terminalRoot).BorderBox;
        int aiCollapsedColumns = terminal.Columns;
        Assert.IsGreaterThan(aiExpandedColumns, aiCollapsedColumns,
            "Collapsing AI to its rail must restore terminal columns.");
        Assert.IsTrue(aiCollapsedBounds.Width > aiExpandedBounds.Width,
            $"Collapsing AI to its rail must restore terminal width: expanded={aiExpandedBounds}, collapsed={aiCollapsedBounds}.");
        AssertTerminalGeometry(session, terminal, aiCollapsedBounds, ptyReports);

        vm.AiAssistant.Hide();
        WowUiViewTestHelpers.ForceRenderFrame(session, main.RootNode);
        LayoutRect aiHiddenBounds = session.Arena.GetBoxModel(terminalRoot).BorderBox;
        int aiHiddenColumns = terminal.Columns;
        Assert.IsGreaterThan(aiCollapsedColumns, aiHiddenColumns,
            "Hiding AI must restore the columns reserved by the AI rail.");
        Assert.IsTrue(aiHiddenBounds.Width >= aiCollapsedBounds.Width,
            $"Hiding AI must not leave the terminal narrowed: collapsed={aiCollapsedBounds}, hidden={aiHiddenBounds}.");
        AssertTerminalGeometry(session, terminal, aiHiddenBounds, ptyReports);

        vm.ToggleSidebar();
        WowUiViewTestHelpers.ForceRenderFrame(session, main.RootNode);
        LayoutRect sidebarCollapsedBounds = session.Arena.GetBoxModel(terminalRoot).BorderBox;
        int sidebarCollapsedColumns = terminal.Columns;
        Assert.IsTrue(sidebarCollapsedBounds.Width > aiHiddenBounds.Width,
            $"Collapsing the sidebar must restore terminal width: hidden={aiHiddenBounds}, collapsed={sidebarCollapsedBounds}.");
        Assert.IsGreaterThan(initialColumns, sidebarCollapsedColumns,
            "Collapsing the sidebar must increase terminal columns.");
        AssertTerminalGeometry(session, terminal, sidebarCollapsedBounds, ptyReports);

        vm.ToggleSidebar();
        WowUiViewTestHelpers.ForceRenderFrame(session, main.RootNode);
        LayoutRect sidebarExpandedBounds = session.Arena.GetBoxModel(terminalRoot).BorderBox;
        Assert.IsTrue(sidebarExpandedBounds.Width < sidebarCollapsedBounds.Width,
            $"Expanding the sidebar must reduce terminal width: collapsed={sidebarCollapsedBounds}, expanded={sidebarExpandedBounds}.");
        Assert.AreEqual(initialColumns, terminal.Columns,
            "Restoring the sidebar after hiding AI must restore the original terminal grid.");
        Assert.AreEqual(initialRows, terminal.Rows);
        AssertTerminalGeometry(session, terminal, sidebarExpandedBounds, ptyReports);

        static void AssertTerminalGeometry(
            WowUiTestSession session,
            VelaTerminalControl terminal,
            LayoutRect rootBounds,
            List<PtySize> ptyReports)
        {
            Assert.IsGreaterThan(0f, rootBounds.Width, $"Terminal RootNode width must be positive: {rootBounds}.");
            Assert.IsGreaterThan(0f, rootBounds.Height, $"Terminal RootNode height must be positive: {rootBounds}.");
            Assert.AreEqual(terminal.Columns, terminal.CurrentPtySize.Columns);
            Assert.AreEqual(terminal.Rows, terminal.CurrentPtySize.Rows);
            Assert.IsNotEmpty(ptyReports, "Every mounted terminal layout must have reported a PTY size.");
            Assert.AreEqual(terminal.CurrentPtySize, ptyReports[^1],
                "The latest PtySizeChanged value must match the terminal's actual grid and pixel size.");
            Assert.IsTrue(PaintsTerminalText(session, "layout geometry regression"),
                "Terminal output must remain painted after the layout transition.");
        }
    });

    [TestMethod]
    public void SwitchingAllTwelveThemes_UpdatesVelaThemeStateAndArcConfigProvider() => HeadlessUi.RunOnUi(session =>
    {
        var vm = new MainWindowViewModel();
        var window = new MainWindow(vm, session.Session);
        session.Mount(window);

        UiTheme[] allThemes = UiThemeCatalog.All;
        Assert.HasCount(12, allThemes, "UiThemeCatalog 应包含全部 12 套内置主题。");

        foreach (UiTheme theme in allThemes)
        {
            VelaArcTheme applied = session.ThemeState.ApplyTheme(theme);
            if (session.ThemeState.ArcProvider is null)
            {
                applied.ApplyTo(session.ArcConfig);
            }

            FrameMetrics frame = WowUiViewTestHelpers.ForceRenderFrame(session, window.RootNode);
            VelaThemeTokens activeTokens = session.ThemeState.Tokens.Peek();

            Assert.AreEqual(theme.Id, activeTokens.ThemeId, $"主题 '{theme.Id}' 应写入 VelaThemeState。");
            Assert.AreEqual(theme.IsDark, activeTokens.IsDark);
            ArcAppearance expectedAppearance = theme.IsDark ? ArcAppearance.Dark : ArcAppearance.Light;
            Assert.AreEqual(expectedAppearance, session.ArcConfig.CurrentConfig.Appearance,
                $"主题 '{theme.Id}' 应同步更新 ArcConfigProvider 明暗外观。");
            Assert.AreEqual(activeTokens.Accent, session.ArcConfig.CurrentConfig.CustomAccentSeed,
                $"主题 '{theme.Id}' 应同步更新 ArcConfigProvider 强调色种子。");
            Assert.IsGreaterThan(0, frame.ActiveNodes, $"切换到主题 '{theme.Id}' 后渲染应成功。");
            Assert.IsGreaterThan(0, frame.DrawCommands, $"切换到主题 '{theme.Id}' 后应生成绘制指令。");
        }
    });

    [TestMethod]
    public void ApplyUiFontTokens_ScalesThemeStateFontLadderAndClampsBounds() => HeadlessUi.RunOnUi(session =>
    {
        var vm = new MainWindowViewModel();
        vm.StatusMetrics.Dispose();
        var window = new MainWindow(vm, session.Session);
        session.Mount(window);
        vm.AiAssistant.Attach(new StyledAiPluginContent(), "VelaShell Copilot");
        _ = WowUiViewTestHelpers.ForceRenderFrame(session, window.RootNode);

        NodeId aiTitle = FindFirstByClass(session.Arena, window.RootNode, CssAtomRegistry.Intern("vela-ai-title"));
        Assert.IsFalse(aiTitle.IsNone, "应找到 AI 专属区标题文本节点。");

        MainWindow.ApplyUiFontTokens(new AppearanceOptions { UiFontSize = 16, UiFont = "Inter" });
        _ = WowUiViewTestHelpers.ForceRenderFrame(session, window.RootNode);
        Assert.AreEqual(16f, session.ThemeState.UiFontSize.Peek());
        Assert.AreEqual(16f, session.ThemeState.FontSize13);
        Assert.AreEqual(MathF.Round(12f * (16f / 13f)), session.ThemeState.FontSize12);
        Assert.AreEqual(16f, session.ArcConfig.CurrentConfig.FontSize,
            "ApplyUiFontTokens 必须把新字号同步到共享 ArcConfigProvider，供 AI 插件与 Arc 控件读取。");
        Assert.AreEqual(session.ThemeState.FontSize11, session.ArcConfig.GlobalTokenOverride.TypeXS.Value);
        Assert.AreEqual(session.ThemeState.FontSize12, session.ArcConfig.GlobalTokenOverride.TypeSM.Value);
        Assert.AreEqual(session.ThemeState.FontSize13, session.ArcConfig.GlobalTokenOverride.TypeBase.Value);
        Assert.AreEqual(session.ThemeState.FontSize15, session.ArcConfig.GlobalTokenOverride.TypeLG.Value);
        Assert.AreEqual(session.ThemeState.FontSize12, session.Arena.GetVisualStyle(aiTitle).FontSize, 0.1f,
            "AI 专属区标题字号必须随宿主界面字号联动。");
        Assert.AreEqual(VelaEmbeddedFonts.DefaultUiFontStack, session.ThemeState.UiFontFamily.Peek());

        // 缩小字号与自定义字体族（含上下界钳制 [9, 24]）。
        MainWindow.ApplyUiFontTokens(new AppearanceOptions { UiFontSize = 4, UiFont = "Cascadia Code" });
        _ = WowUiViewTestHelpers.ForceRenderFrame(session, window.RootNode);
        Assert.AreEqual(9f, session.ThemeState.UiFontSize.Peek());
        Assert.AreEqual(9f, session.ArcConfig.CurrentConfig.FontSize);
        Assert.AreEqual(session.ThemeState.FontSize12, session.Arena.GetVisualStyle(aiTitle).FontSize, 0.1f);
        Assert.StartsWith("Cascadia Code", session.ThemeState.UiFontFamily.Peek());
        Assert.StartsWith("Cascadia Code", StyleResolver.GetInlineStyle(session.Arena, window.RootNode)?.FontFamily ?? string.Empty);

        MainWindow.ApplyUiFontTokens(new AppearanceOptions { UiFontSize = 99, UiFont = "" });
        _ = WowUiViewTestHelpers.ForceRenderFrame(session, window.RootNode);
        Assert.AreEqual(24f, session.ThemeState.UiFontSize.Peek());
        Assert.AreEqual(24f, session.ArcConfig.CurrentConfig.FontSize);
        Assert.AreEqual(VelaEmbeddedFonts.DefaultUiFontStack, session.ThemeState.UiFontFamily.Peek());
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, window.RootNode).DrawCommands);
    });

    [TestMethod]
    public void SidebarStatusBarAndLockScreenVisibility_UpdateWindowLayoutState() => HeadlessUi.RunOnUi(session =>
    {
        IMasterPasswordService masterPassword = Substitute.For<IMasterPasswordService>();
        var vm = new MainWindowViewModel(masterPassword: masterPassword);
        var window = new MainWindow(vm, session.Session);
        session.Mount(window);

        // 侧边栏折叠/展开与右侧停靠。
        Assert.IsFalse(window.IsSidebarCollapsed);
        float expandedWidth = window.SidebarWidthPx;
        Assert.IsGreaterThan(40f, expandedWidth);

        vm.ToggleSidebar();
        _ = session.RenderFrame();
        Assert.IsTrue(window.IsSidebarCollapsed);
        Assert.AreEqual(40f, window.SidebarWidthPx);

        vm.ToggleSidebar();
        _ = session.RenderFrame();
        Assert.IsFalse(window.IsSidebarCollapsed);
        Assert.AreEqual(expandedWidth, window.SidebarWidthPx);

        window.ApplyStartupAppearance(new AppSettings
        {
            Appearance = new AppearanceOptions { SidebarPosition = "right", UiFontSize = 13 }
        });
        _ = session.RenderFrame();
        Assert.IsTrue(window.SidebarOnRight);

        // 状态栏绑定存在且可见。
        Assert.AreSame(vm.StatusBar, window.StatusBarVm);

        // 锁屏激活后隐藏主内容并屏蔽常规窗口快捷键。
        vm.BeginProvisionalLockScreen();
        _ = session.RenderFrame();
        Assert.IsTrue(window.IsLockScreenVisible);
        Assert.AreEqual(0f, window.ContentOpacity);
        Assert.IsFalse(window.TryHandleWindowVirtualKeyDown(VirtualKey.P, InputModifiers.Control),
            "锁屏状态下不应响应常规窗口快捷键。");
        Assert.IsFalse(vm.CommandPalette.IsOpen);

        vm.CompleteLockScreen(unlocked: true);
        _ = session.RenderFrame();
        Assert.IsFalse(window.IsLockScreenVisible);
        Assert.AreEqual(1f, window.ContentOpacity);
    });

    [TestMethod]
    public void WindowShortcutRouting_HandlesGlobalShortcutsPaneFocusAndBlocksDuringRename() => HeadlessUi.RunOnUi(session =>
    {
        var vm = new MainWindowViewModel();
        var window = new MainWindow(vm, session.Session);
        session.Mount(window);

        // Ctrl+B 切换侧边栏折叠状态。
        bool collapsedBefore = vm.Sidebar.IsCollapsed;
        bool handledSidebar = window.TryHandleWindowVirtualKeyDown(VirtualKey.B, InputModifiers.Control);
        Assert.IsTrue(handledSidebar, "Ctrl+B 应路由到侧边栏切换快捷键。");
        Assert.AreNotEqual(collapsedBefore, vm.Sidebar.IsCollapsed);

        // Ctrl+P 打开命令面板。
        Assert.IsFalse(vm.CommandPalette.IsOpen);
        bool handledPalette = window.TryHandleWindowVirtualKeyDown(VirtualKey.P, InputModifiers.Control);
        Assert.IsTrue(handledPalette, "Ctrl+P 应打开命令面板。");
        Assert.IsTrue(vm.CommandPalette.IsOpen);
        vm.CommandPalette.Close();

        // 多窗格下 Alt+Right / Alt+Left 应在分屏间移焦。
        var docA = new TerminalDocument(new TerminalTabViewModel(new VelaTerminalControl()) { Title = "Tab A" });
        var docB = new TerminalDocument(new TerminalTabViewModel(new VelaTerminalControl()) { Title = "Tab B" });
        vm.Layout.AddDocument(docA);
        vm.Layout.AddDocument(docB);
        vm.Layout.SplitDocument(docB, DockOrientation.Horizontal);
        vm.Layout.ActivateDocument(docA);
        _ = session.RenderFrame();

        Assert.IsTrue(vm.Layout.HasMultipleGroups);
        bool movedRight = window.TryHandleWindowVirtualKeyDown(VirtualKey.Right, InputModifiers.Alt);
        Assert.IsTrue(movedRight, "多窗格下 Alt+Right 应由主窗口拦截移焦。");
        Assert.AreSame(docB, vm.Layout.ActiveDocument);

        // 重命名标签期间不截走窗口快捷键。
        var renamerToken = new object();
        vm.Layout.SetRenamingTab(renamerToken, true);
        try
        {
            Assert.IsFalse(window.TryHandleWindowVirtualKeyDown(VirtualKey.P, InputModifiers.Control),
                "标签重命名期间应放行按键给输入框。");
            Assert.IsFalse(vm.CommandPalette.IsOpen);
        }
        finally
        {
            vm.Layout.SetRenamingTab(renamerToken, false);
        }
    });

    [TestMethod]
    public void MainWindow_HitTestAndPointerClicks_ReachTitleBarCloseDragAndWorkspaceButtons() => HeadlessUi.RunOnUi(session =>
    {
        var vm = new MainWindowViewModel();
        var window = new MainWindow(vm, session.Session);
        session.Mount(window);
        _ = WowUiViewTestHelpers.ForceRenderFrame(session, window.RootNode);

        NodeArena arena = session.Arena;
        NodeId root = session.Session.Context.Root;

        // 1. 绝不存在覆盖全窗的透明缩放容器拦截点击。
        ushort clsClose = CssAtomRegistry.Intern("vela-tb-caption-close");
        ushort clsDragSpacer = CssAtomRegistry.Intern("vela-tb-drag-spacer");
        ushort clsAction = CssAtomRegistry.Intern("vela-tb-action");

        NodeId closeBtn = FindFirstByClass(arena, window.RootNode, clsClose);
        NodeId dragSpacer = FindFirstByClass(arena, window.RootNode, clsDragSpacer);
        List<NodeId> titleActions = FindAllByClass(arena, window.RootNode, clsAction);
        NodeId primaryArcBtn = FindFirstButtonWithText(arena, window.RootNode, LocalizedStrings.Instance["Dock_NewRemoteConnection"]);

        Assert.IsFalse(closeBtn.IsNone, "应找到标题栏关闭按钮。");
        Assert.IsFalse(dragSpacer.IsNone, "应找到标题栏空白拖动区。");
        Assert.IsNotEmpty(titleActions, "应找到标题栏工具按钮。");
        Assert.IsFalse(primaryArcBtn.IsNone, "应找到空工作区「新建远程连接」按钮。");

        // 2. 验证每个目标的中心点 HitTest 真正命中目标自身或其子节点（绝非遮罩层）。
        LayoutRect closeRect = arena.GetBoxModel(closeBtn).BorderBox;
        LayoutRect dragRect = arena.GetBoxModel(dragSpacer).BorderBox;
        LayoutRect primaryRect = arena.GetBoxModel(primaryArcBtn).BorderBox;

        Assert.IsGreaterThan(0f, closeRect.Width);
        Assert.IsGreaterThan(0f, dragRect.Width);
        Assert.IsGreaterThan(0f, primaryRect.Width);

        NodeId hitClose = session.Session.Context.Layout.HitTest(arena, root, closeRect.X + (closeRect.Width * 0.5f), closeRect.Y + (closeRect.Height * 0.5f));
        NodeId hitDrag = session.Session.Context.Layout.HitTest(arena, root, dragRect.X + (dragRect.Width * 0.5f), dragRect.Y + (dragRect.Height * 0.5f));
        NodeId hitPrimary = session.Session.Context.Layout.HitTest(arena, root, primaryRect.X + (primaryRect.Width * 0.5f), primaryRect.Y + (primaryRect.Height * 0.5f));

        Assert.IsTrue(IsDescendantOrSelf(arena, hitClose, closeBtn), $"关闭按钮中心点被其他节点遮挡: hit={hitClose}");
        Assert.IsTrue(IsDescendantOrSelf(arena, hitDrag, dragSpacer), $"标题栏拖动区中心点被其他节点遮挡: hit={hitDrag}");
        Assert.IsTrue(IsDescendantOrSelf(arena, hitPrimary, primaryArcBtn), $"空工作区主按钮中心点被其他节点遮挡: hit={hitPrimary}");

        // 3. 真实模拟点击关闭按钮：应以 WindowCloseReason.User 触发窗口关闭链路。
        WindowCloseReason? capturedReason = null;
        session.Session.Closing += e =>
        {
            capturedReason = e.Reason;
            e.Cancel = true;
        };
        float closeX = closeRect.X + (closeRect.Width * 0.5f);
        float closeY = closeRect.Y + (closeRect.Height * 0.5f);
        session.Session.Input.OnPointerDown(closeX, closeY);
        session.Session.Input.OnPointerUp(closeX, closeY);
        Assert.AreEqual(WindowCloseReason.User, capturedReason, "点击标题栏关闭按钮应触发用户关闭事件。");

        // 4. 真实模拟点击标题栏最小化按钮：应切换窗口为 Minimized 状态。
        ushort clsCaption = CssAtomRegistry.Intern("vela-tb-caption");
        List<NodeId> captions = FindAllByClass(arena, window.RootNode, clsCaption);
        Assert.IsGreaterThanOrEqualTo(3, captions.Count);
        LayoutRect minRect = arena.GetBoxModel(captions[0]).BorderBox;
        float minX = minRect.X + (minRect.Width * 0.5f);
        float minY = minRect.Y + (minRect.Height * 0.5f);
        session.Session.Input.OnPointerDown(minX, minY);
        session.Session.Input.OnPointerUp(minX, minY);
        Assert.AreEqual(WindowVisualState.Minimized, session.Session.Window.WindowState, "点击最小化按钮应将窗口最小化。");

        // 5. 标题栏空白区按下应同步调用 WindowController.BeginMoveDrag()（非延迟 Post）。
        var dragController = new TrackingChromeController();
        var standaloneTitleBar = new TitleBarView { ViewModel = vm, WindowController = dragController };
        session.Mount(standaloneTitleBar);
        _ = WowUiViewTestHelpers.ForceRenderFrame(session, standaloneTitleBar.RootNode);
        NodeId tbDrag = FindFirstByClass(arena, standaloneTitleBar.RootNode, clsDragSpacer);
        LayoutRect tbDragRect = arena.GetBoxModel(tbDrag).BorderBox;
        session.Session.Input.OnPointerDown(tbDragRect.X + (tbDragRect.Width * 0.5f), tbDragRect.Y + (tbDragRect.Height * 0.5f));
        Assert.AreEqual(1, dragController.MoveDragCalls, "在标题栏空白区按下鼠标左键应同步调用 BeginMoveDrag()。");
    });

    private static bool PaintsTerminalText(WowUiTestSession session, string text)
    {
        bool painted = false;
        void Inspect(DisplayList list)
        {
            var clipStack = new Stack<LayoutRect>();
            foreach (DisplayListCommand command in list.Commands)
            {
                if (command.Kind is DisplayListCommandKind.PushClipRect or DisplayListCommandKind.PushClipRRect)
                {
                    clipStack.Push(command.Rect);
                    continue;
                }
                if (command.Kind == DisplayListCommandKind.PopClip)
                {
                    if (clipStack.Count > 0)
                    {
                        clipStack.Pop();
                    }
                    continue;
                }
                if (command.Kind != DisplayListCommandKind.DrawLayer
                    || command.Opacity <= 0
                    || !list.TryGetLayer(command.LayerId, out DisplayList? layer)
                    || layer is null)
                {
                    continue;
                }
                bool clippedEmpty = clipStack.Any(clip => clip.Width <= 0f || clip.Height <= 0f);
                if (clippedEmpty)
                {
                    continue;
                }
                if (layer.Commands.Any(c => c.Kind == DisplayListCommandKind.DrawText
                    && c.Rect.Width > 0
                    && c.Rect.Height > 0
                    && c.Text?.Contains(text, StringComparison.Ordinal) == true))
                {
                    painted = true;
                    return;
                }
            }
        }

        session.Pipeline.OverlayPaintHook += Inspect;
        try
        {
            for (int i = 0; i < 3 && !painted; i++)
            {
                session.RenderFrame();
            }
            return painted;
        }
        finally
        {
            session.Pipeline.OverlayPaintHook -= Inspect;
        }
    }

    private sealed class TestAiContent : WowComponent
    {
        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            NodeId root = ctx.CreateElement(ElementTag.Div, "TestAiContent");
            StyleResolver.SetInlineStyle(ctx.Arena, root, new StyleDeclaration { Width = 320f, Height = 240f });
            ctx.CreateText(root, "AI Ready", "TestAiContent.Text");
            return root;
        }
    }

    private sealed class StyledAiPluginContent : ArcComponentBase
    {
        private static readonly ComponentStyleKey StyledKey = ComponentStyleKey.Register("MainWindowTests.StyledAiPluginContent");

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            NodeArena arena = ctx.Arena;
            AttachArena(arena);
            NodeId root = ctx.CreateElement(ElementTag.Div, "StyledAiPluginContent");
            StyleResolver.SetNodeScope(arena, root, StyledKey.ScopeId);
            StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration { Width = 320f, Height = 240f });
            ctx.CreateText(root, "AI Copilot Ready", "StyledAiPluginContent.Text");

            var globalStyles = new StyleSheetBuilder(scopeId: 0);
            globalStyles.Rule(".ai-chat-input-wrap .arc-textarea-box").BorderWidth(0f);
            globalStyles.Rule(".ai-chat-msg .arc-md-inline-code").WhiteSpaceNoWrap();
            ResolvedStyleSheet globalSheet = globalStyles.Build();
            StyleResolver.AddGlobalStyleSheet(arena, globalSheet);
            disposables.Add(new ActionDisposable(() => StyleResolver.RemoveGlobalStyleSheet(arena, globalSheet)));

            BindConfigThemeIfPresent(arena, root, ref disposables);
            return root;
        }

        protected override void RegisterOwnStyleSheet(
            NodeArena arena,
            in ResolvedTheme theme,
            StyleSheetCache cache,
            ArcConfigProvider? config)
        {
            var scoped = new StyleSheetBuilder(StyledKey.ScopeId);
            scoped.Rule(".ai-chat-phase-dot").Media("(prefers-reduced-motion: reduce)").Opacity(1f);
            ResolvedStyleSheet sheet = scoped.Build();
            StyleResolver.RegisterScopedStyleSheet(arena, sheet);
            ActiveStyleSheet = sheet;
        }
    }

    private static NodeId FindFirstByClass(NodeArena arena, NodeId root, ushort classAtom)
    {
        List<NodeId> list = FindAllByClass(arena, root, classAtom);
        return list.Count > 0 ? list[0] : NodeId.None;
    }

    private static List<NodeId> FindAllByClass(NodeArena arena, NodeId root, ushort classAtom)
    {
        var result = new List<NodeId>();
        Visit(arena, root, node =>
        {
            foreach (ushort atom in arena.GetClassAtoms(node))
            {
                if (atom == classAtom)
                {
                    result.Add(node);
                    break;
                }
            }
        });
        return result;
    }

    private static NodeId FindFirstButtonWithText(NodeArena arena, NodeId root, string expectedText)
    {
        NodeId match = NodeId.None;
        Visit(arena, root, node =>
        {
            if (!match.IsNone || arena.GetTag(node) != ElementTag.Button)
            {
                return;
            }
            bool hasText = false;
            Visit(arena, node, child =>
            {
                if (arena.GetTag(child) == ElementTag.Text && string.Equals(arena.GetText(child), expectedText, StringComparison.Ordinal))
                {
                    hasText = true;
                }
            });
            if (hasText)
            {
                match = node;
            }
        });
        return match;
    }

    private static void Visit(NodeArena arena, NodeId node, Action<NodeId> visitor)
    {
        if (node.IsNone || !arena.IsAlive(node))
        {
            return;
        }
        visitor(node);
        NodeId child = arena.GetTopology(node).FirstChild;
        while (!child.IsNone && arena.IsAlive(child))
        {
            Visit(arena, child, visitor);
            child = arena.GetTopology(child).NextSibling;
        }
    }

    private static bool IsDescendantOrSelf(NodeArena arena, NodeId candidate, NodeId ancestor)
    {
        NodeId cur = candidate;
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

    private sealed class TrackingChromeController : IWindowChromeController
    {
        public TargetPlatformKind Platform => TargetPlatformKind.Windows;
        public WindowChromeMode ChromeMode => WindowChromeMode.Borderless;
        public WindowVisualState WindowState { get; private set; } = WindowVisualState.Normal;
        public bool UsesNativeTrafficLights => false;
        public float NativeTitleBarHeight => 0f;
        public Func<LayoutRect?>? MaximizeButtonRectProvider { get; set; }
        public int MoveDragCalls { get; private set; }
        public event Action<WindowVisualState>? WindowStateChanged;
        public event Action<bool>? MaximizeButtonNcHoverChanged;
        public event Action<WindowClosingEventArgs>? Closing;

        public void Minimize() { WindowState = WindowVisualState.Minimized; WindowStateChanged?.Invoke(WindowState); }
        public void Maximize() { WindowState = WindowVisualState.Maximized; WindowStateChanged?.Invoke(WindowState); }
        public void Restore() { WindowState = WindowVisualState.Normal; WindowStateChanged?.Invoke(WindowState); }
        public void BeginMoveDrag() => MoveDragCalls++;
        public void BeginResizeDrag(WindowResizeEdge edge) { }
        public void SetTitle(string title) { }
        public void RequestClose() => Closing?.Invoke(new WindowClosingEventArgs(WindowCloseReason.User));
        internal void RaiseNcHover(bool hovered) => MaximizeButtonNcHoverChanged?.Invoke(hovered);
    }
}
