using System.Net;
using System.Text;
using NSubstitute;
using VelaShell.Controls;
using VelaShell.Core.Diagnostics;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Services;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Emulation;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using WowUI.Style;
using InputModifiers = WowUI.Core.KeyModifiers;

namespace VelaShell.Tests.Views;

/// <summary>
/// 全部 8 个宿主自定义控件在 <see cref="WowUiTestSession" /> 下的无头渲染与交互回归：
/// <see cref="ColorPickerField" />、<see cref="IconPickerField" />、<see cref="ShortcutRecorder" />、
/// <see cref="HighlightTextBlock" />、<see cref="CapCenteredTextBlock" />、<see cref="ReparentingHost" />、
/// <see cref="SplashPreview" /> 与 <see cref="TraceWorldMap" />。
/// </summary>
[TestClass]
[TestCategory("WowUI")]
[TestCategory("ControlsUI")]
public sealed class ControlsWowUiTests
{
    [TestMethod]
    public void ColorPickerFieldAndIconPickerField_MountTogglePopoversAndRender() => HeadlessUi.RunOnUi(session =>
    {
        // 1. ColorPickerField
        var colorPicker = new ColorPickerField
        {
            Value = "#3B82F6",
            EmptyText = "Default",
            ClearText = "Clear",
            Swatches = ["#3B82F6", "#10B981", "#EF4444"],
            SwatchesTitle = "Presets",
            ViewportRect = new LayoutRect(0f, 0f, 1280f, 800f)
        };
        session.Mount(colorPicker);
        Assert.IsTrue(colorPicker.HasValidColor);
        Assert.IsFalse(colorPicker.IsOpen);
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, colorPicker.RootNode).DrawCommands);

        colorPicker.Open();
        FrameMetrics openColorFrame = WowUiViewTestHelpers.ForceRenderFrame(session, colorPicker.RootNode);
        Assert.IsTrue(colorPicker.IsOpen);
        Assert.IsGreaterThan(0, openColorFrame.DrawCommands);

        colorPicker.Close();
        _ = session.RenderFrame();
        Assert.IsFalse(colorPicker.IsOpen);

        // 2. IconPickerField
        SessionTabIconChoice firstIcon = SessionTabIcons.All[0];
        var iconPicker = new IconPickerField
        {
            Value = firstIcon.Id,
            EmptyText = "Follow Protocol",
            ViewportRect = new LayoutRect(0f, 0f, 1280f, 800f)
        };
        session.Mount(iconPicker);
        Assert.IsTrue(iconPicker.HasChosenIcon);
        Assert.IsFalse(string.IsNullOrEmpty(iconPicker.ValueTextForTest));
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, iconPicker.RootNode).DrawCommands);

        iconPicker.Open();
        FrameMetrics openIconFrame = WowUiViewTestHelpers.ForceRenderFrame(session, iconPicker.RootNode);
        Assert.IsTrue(iconPicker.IsOpen);
        Assert.IsGreaterThan(0, openIconFrame.DrawCommands);

        iconPicker.Close();
        _ = session.RenderFrame();
        Assert.IsFalse(iconPicker.IsOpen);
    });

    [TestMethod]
    public void ShortcutRecorder_CapturesChordAndCancelsOnEscape() => HeadlessUi.RunOnUi(session =>
    {
        var recorder = new ShortcutRecorder { Prompt = "Press shortcut..." };
        VelaKeyGesture? captured = null;
        int cancelledCount = 0;
        recorder.GestureCaptured += (_, gesture) => captured = gesture;
        recorder.Cancelled += (_, _) => cancelledCount++;

        session.Mount(recorder);
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, recorder.RootNode).DrawCommands);

        recorder.StartRecording();
        Assert.IsTrue(recorder.IsRecording);

        // 仅按修饰键时保持录制态、不提交手势。
        session.Arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, recorder.RootNode)
        {
            KeyCode = 0x11,
            Modifiers = InputModifiers.Control
        });
        Assert.IsTrue(recorder.IsRecording);
        Assert.IsNull(captured);

        // 按下主按键 Ctrl+Shift+K 完成录制。
        session.Arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, recorder.RootNode)
        {
            KeyCode = (ushort)VirtualKey.K,
            Modifiers = InputModifiers.Control | InputModifiers.Shift
        });
        Assert.IsFalse(recorder.IsRecording);
        Assert.IsNotNull(captured);
        Assert.AreEqual(TerminalKey.K, captured.Key);
        Assert.AreEqual(InputModifiers.Control | InputModifiers.Shift, captured.KeyModifiers);
        Assert.AreEqual(captured, recorder.Value);

        // 重新开始录制后按 Esc 取消。
        recorder.StartRecording();
        session.Arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, recorder.RootNode)
        {
            KeyCode = (ushort)VirtualKey.Escape,
            Modifiers = InputModifiers.None
        });
        Assert.IsFalse(recorder.IsRecording);
        Assert.AreEqual(1, cancelledCount);
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, recorder.RootNode).DrawCommands);
    });

    [TestMethod]
    public void HighlightTextBlockAndCapCenteredTextBlock_BuildSpansAndRender() => HeadlessUi.RunOnUi(session =>
    {
        // 纯静态分段算法校验（含乱序、重叠与越界保护）。
        IReadOnlyList<TextSpanRun> spans = HighlightTextBlock.BuildSpans(
            "Open Settings Panel",
            [(5, 8), (0, 4), (6, 3), (99, 2)],
            normalRgba: 0xFFFFFFFFu,
            highlightRgba: 0xFF3B82F6u);
        Assert.HasCount(4, spans);
        Assert.AreEqual("Open", spans[0].Text);
        Assert.AreEqual(700, spans[0].FontWeight);
        Assert.AreEqual(" ", spans[1].Text);
        Assert.AreEqual("Settings", spans[2].Text);
        Assert.AreEqual(700, spans[2].FontWeight);
        Assert.AreEqual(" Panel", spans[3].Text);

        // 4. HighlightTextBlock 挂载与动态更新。
        var highlight = new HighlightTextBlock
        {
            Text = "Connect SSH Server",
            Highlights = [(8, 3)],
            FontSize = 13f,
            Pipeline = session.Pipeline
        };
        session.Mount(highlight);
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, highlight.RootNode).DrawCommands);
        highlight.Text = "Disconnect SSH";
        highlight.Highlights = [(11, 3)];
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, highlight.RootNode).DrawCommands);

        // 5. CapCenteredTextBlock 挂载与动态更新。
        var capText = new CapCenteredTextBlock
        {
            Text = "UTF-8 · LF · 120×36",
            FontSize = 11f,
            FontWeight = 500,
            Alignment = TextAlignment.Center,
            ClassName = "status-chip",
            Pipeline = session.Pipeline
        };
        session.Mount(capText);
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, capText.RootNode).DrawCommands);
        capText.Text = "GB18030 · CRLF";
        Assert.IsGreaterThan(0, WowUiViewTestHelpers.ForceRenderFrame(session, capText.RootNode).DrawCommands);
    });

    [TestMethod]
    public void ReparentingHost_MovesCachedComponentBetweenHostsWithoutUnmounting() => HeadlessUi.RunOnUi(session =>
    {
        var hostA = new ReparentingHost();
        var hostB = new ReparentingHost();
        session.Mount(hostA);
        session.Mount(hostB);

        var child = new LifecycleTrackingComponent();
        hostA.Target = child;
        _ = session.RenderFrame();

        Assert.AreEqual(1, child.BuildCount);
        Assert.AreEqual(0, child.UnmountCount);
        NodeId originalRoot = child.RootNode;
        Assert.IsFalse(originalRoot.IsNone);
        Assert.AreEqual(hostA.RootNode, session.Arena.GetTopology(originalRoot).Parent);

        // 从 hostA 迁到 hostB：不得卸载或重建子组件。
        hostB.Target = child;
        _ = session.RenderFrame();

        Assert.AreEqual(1, child.BuildCount, "跨 ReparentingHost 迁移不得重新 Build 子组件。");
        Assert.AreEqual(0, child.UnmountCount, "跨 ReparentingHost 迁移不得触发 Unmount。");
        Assert.AreEqual(originalRoot, child.RootNode);
        Assert.AreEqual(hostB.RootNode, session.Arena.GetTopology(originalRoot).Parent);

        // 迁回 hostA 仍复用同一节点（先清除 hostA 的旧引用再赋回，使响应式信号触发收养）。
        hostB.Target = null;
        hostA.Target = null;
        hostA.Target = child;
        _ = session.RenderFrame();
        Assert.AreEqual(1, child.BuildCount);
        Assert.AreEqual(0, child.UnmountCount);
        Assert.AreEqual(hostA.RootNode, session.Arena.GetTopology(originalRoot).Parent);

        // 释放缓存子组件自身。
        hostA.Target = null;
        hostB.Target = null;
        child.Unmount(session.Arena);
        child.Dispose();
    });

    [TestMethod]
    public void SplashPreviewAndTraceWorldMap_RenderOffscreenAndLiveHeadlessFrames() => HeadlessUi.RunOnUi(session =>
    {
        // 7. SplashPreview
        var splash = new SplashPreview
        {
            SplashStyle = SplashStyles.Classic,
            ThemeId = UiThemeCatalog.DefaultDark.Id,
            Width = 300d,
            IsVisible = false,
            Pipeline = session.Pipeline
        };
        session.Mount(splash);
        DecodedImage? decoded = splash.RenderFrameToImage(elapsedMs: 400d, pixelWidth: 300, pixelHeight: 170);
        Assert.IsNotNull(decoded, "SplashPreview 离屏渲染应返回有效 DecodedImage。");
        Assert.AreEqual(300, decoded.Width);
        Assert.AreEqual(170, decoded.Height);

        splash.IsVisible = true;
        FrameMetrics splashFrame = WowUiViewTestHelpers.ForceRenderFrame(session, splash.RootNode);
        Assert.IsGreaterThan(0, splashFrame.ActiveNodes);
        Assert.IsGreaterThan(0, splashFrame.DrawCommands);
        splash.IsVisible = false;

        // 8. TraceWorldMap（空态 + 含多跳经纬度路径）
        var hop1 = new TraceHop(1);
        hop1.Add(new TraceProbe(1, IPAddress.Parse("1.1.1.1"), TimeSpan.FromMilliseconds(12), Reached: false, Unreachable: false));
        var hopVm1 = new TraceHopViewModel(hop1);
        hopVm1.SetLocation(new IpLocation(37.7749, -122.4194, "San Francisco", "United States", "US"));

        var hop2 = new TraceHop(2);
        hop2.Add(new TraceProbe(2, IPAddress.Parse("8.8.8.8"), TimeSpan.FromMilliseconds(48), Reached: true, Unreachable: false));
        var hopVm2 = new TraceHopViewModel(hop2);
        hopVm2.SetLocation(new IpLocation(35.6762, 139.6503, "Tokyo", "Japan", "JP"));

        var map = new TraceWorldMap
        {
            Width = 640d,
            Height = 320d,
            AutoRotate = false
        };
        session.Mount(map);
        FrameMetrics emptyMapFrame = WowUiViewTestHelpers.ForceRenderFrame(session, map.RootNode);
        Assert.IsGreaterThan(0, emptyMapFrame.DrawCommands);

        map.Hops = new[] { hopVm1, hopVm2 };
        map.Revision = 1;
        FrameMetrics populatedMapFrame = WowUiViewTestHelpers.ForceRenderFrame(session, map.RootNode);
        Assert.IsGreaterThan(0, populatedMapFrame.ActiveNodes);
        Assert.IsGreaterThan(0, populatedMapFrame.DrawCommands);
    });

    [TestMethod]
    public void IconPickerField_InScrolledConnectionProfile_UsesWindowPortalAndHugsTrigger() => HeadlessUi.RunOnUi(session =>
    {
        var cpVm = new ConnectionProfileViewModel
        {
            Name = "prod-web-01",
            Host = "10.0.12.34",
            Port = 22,
            Username = "ops",
            SelectedSection = ConnectionProfileSection.General,
        };
        var cpView = session.Mount(new ConnectionProfileView { ViewModel = cpVm });
        _ = session.RenderFrame();

        IconPickerField? iconPicker = null;
        foreach (WowComponent comp in session.Arena.MountedComponents)
        {
            if (comp is IconPickerField found)
            {
                iconPicker = found;
                break;
            }
        }
        Assert.IsNotNull(iconPicker, "Expected IconPickerField to be mounted on ConnectionProfileView General tab.");

        // Scroll the form scroll-view down before opening the icon picker.
        NodeId formScroll = FindFormScrollView(session.Arena, cpView.RootNode);
        Assert.IsFalse(formScroll.IsNone);
        Assert.IsTrue(LayoutStyleTable.SetScrollOffset(session.Arena, formScroll, 0f, 120f));
        _ = session.RenderFrame();

        iconPicker.Open();
        _ = session.RenderFrame();
        _ = session.RenderFrame();

        Assert.AreEqual(1, session.Session.Context.Overlays.Count, "IconPickerField must open in the window's top-level PortalOverlayManager.");
        OverlayEntry entry = session.Session.Context.Overlays.Topmost!;
        LayoutRect triggerVp = OverlayPositioner.ComputeNodeViewportRect(session.Arena, entry.AnchorNode);
        NodeId popoverCard = session.Arena.GetTopology(entry.ContentNode).FirstChild;
        Assert.IsFalse(popoverCard.IsNone);
        LayoutRect popBox = session.Arena.GetBoxModel(popoverCard).BorderBox;

        // Popover must sit directly adjacent (~6px offset) above or below the trigger's scrolled viewport rect.
        float gapAbove = triggerVp.Y - popBox.Bottom;
        float gapBelow = popBox.Y - triggerVp.Bottom;
        bool adjacentAbove = MathF.Abs(gapAbove - 6f) <= 2f;
        bool adjacentBelow = MathF.Abs(gapBelow - 6f) <= 2f;
        Assert.IsTrue(adjacentAbove || adjacentBelow, $"Expected popover 6px above or below trigger; triggerVp={triggerVp}, popBox={popBox}.");

        iconPicker.Close();
        _ = session.RenderFrame();
        Assert.AreEqual(0, session.Session.Context.Overlays.Count);
    });

    [TestMethod]
    public void ResourceMonitorWindow_CpuCoreGrid_DoesNotGrowAcrossRepeatedSampleTicks() => HeadlessUi.RunOnUi(session =>
    {
        Guid monSessionId = Guid.NewGuid();
        ISessionMetricsService metricsSvc = Substitute.For<ISessionMetricsService>();
        metricsSvc.GetStaticInfoAsync(monSessionId, Arg.Any<CancellationToken>()).Returns(new SessionStaticInfo
        {
            CpuModel = "Intel(R) Core(TM) Ultra 7 270K Plus",
            Sockets = 1,
            CoresPerSocket = 24,
            ThreadsPerCore = 1,
            MaxMhz = 6600,
        });
        metricsSvc.GetMetricsAsync(monSessionId, Arg.Any<MetricsScope>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var sb = new StringBuilder();
            sb.AppendLine("__P__\n24\n__L__\n0.32 0.26 0.21 1/1751 485");
            sb.AppendLine("__M__\n32400000000 3970000000 0 0\n__D__\n960000000000 418000000000");
            sb.AppendLine("__O__\nUbuntu 26.04.1 LTS\n__K__\n7.0.0-43-generic");
            sb.AppendLine("__S__\ncpu  120000 1000 45000 820000 12000 0 2000 0\n__C__");
            for (int c = 0; c < 24; c++) sb.AppendLine($"cpu{c} 10000 100 3000 40000 500 0 100 0");
            SessionMetrics sample = SessionMetrics.Parse(sb.ToString())!;
            sample.CpuPercent = 1.5;
            sample.CorePercents = Enumerable.Range(0, 24).Select(i => (double)(i % 7)).ToArray();
            return Task.FromResult<SessionMetrics?>(sample);
        });

        using var monVm = new ResourceMonitorWindowViewModel(metricsSvc, monSessionId, "P3Tiny");
        monVm.RefreshAsync().GetAwaiter().GetResult();
        monVm.IsPaused = true;

        var monWin = session.Mount(new ResourceMonitorWindow(monVm));
        ((System.Windows.Input.ICommand)monVm.SelectPageCommand).Execute("Cpu");
        _ = session.RenderFrame();
        monVm.IsPaused = false;
        monVm.RefreshAsync().GetAwaiter().GetResult();
        monVm.IsPaused = true;
        _ = session.RenderFrame();

        NodeId gridNode = FindNodeByDebugName(session.Arena, monWin.RootNode, "UsageHeatGrid");
        Assert.IsFalse(gridNode.IsNone, "Expected UsageHeatGrid to be mounted on CPU page.");
        float settledHeight = session.Arena.GetBoxModel(gridNode).BorderBox.Height;
        Assert.IsGreaterThan(150f, settledHeight);

        for (int tick = 0; tick < 6; tick++)
        {
            monVm.IsPaused = false;
            monVm.RefreshAsync().GetAwaiter().GetResult();
            monVm.IsPaused = true;
            _ = session.RenderFrame();
            float tickHeight = session.Arena.GetBoxModel(gridNode).BorderBox.Height;
            Assert.AreEqual(settledHeight, tickHeight, 0.5f, $"CPU core grid height must remain constant on tick #{tick + 1} ({settledHeight} -> {tickHeight}).");
        }
    });

    private static NodeId FindFormScrollView(NodeArena arena, NodeId root)
    {
        if (root.IsNone || !arena.IsAlive(root)) return NodeId.None;
        if (arena.GetTag(root) == ElementTag.ScrollView)
        {
            LayoutRect box = arena.GetBoxModel(root).BorderBox;
            if (box.X > 150f && box.Height > 100f) return root;
        }
        for (NodeId c = arena.GetTopology(root).FirstChild; !c.IsNone; c = arena.GetTopology(c).NextSibling)
        {
            NodeId found = FindFormScrollView(arena, c);
            if (!found.IsNone) return found;
        }
        return NodeId.None;
    }

    private static NodeId FindNodeByDebugName(NodeArena arena, NodeId root, string exactName)
    {
        if (root.IsNone || !arena.IsAlive(root)) return NodeId.None;
        if (string.Equals(arena.GetDebugName(root), exactName, StringComparison.Ordinal)) return root;
        for (NodeId c = arena.GetTopology(root).FirstChild; !c.IsNone; c = arena.GetTopology(c).NextSibling)
        {
            NodeId found = FindNodeByDebugName(arena, c, exactName);
            if (!found.IsNone) return found;
        }
        return NodeId.None;
    }

    private sealed class LifecycleTrackingComponent : WowComponent
    {
        public int BuildCount { get; private set; }
        public int UnmountCount { get; private set; }

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            BuildCount++;
            NodeId root = ctx.CreateElement(ElementTag.Div, "TrackedChild");
            StyleResolver.SetInlineStyle(ctx.Arena, root, new StyleDeclaration { Width = 200f, Height = 100f });
            ctx.CreateText(root, "cached", "TrackedChild.Text");
            return root;
        }

        protected override void OnUnmounting()
        {
            UnmountCount++;
            base.OnUnmounting();
        }
    }
}
