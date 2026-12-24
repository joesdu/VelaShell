using System.Net;
using VelaShell.Controls;
using VelaShell.Core.Diagnostics;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Emulation;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using WowUI.Core;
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
