using VelaShell.Controls.Controls;
using VelaShell.Controls.Themes;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Controls.Tests;

/// <summary>
/// 嵌入式字体与其余已迁移 WowUI 控件(<see cref="CircularProgressRing" />、<see cref="MeterBar" />、
/// <see cref="TimeSeriesChart" />、<see cref="UsageHeatGrid" />)的无头挂载与行为回归测试。
/// </summary>
[TestClass]
public class MigratedControlsTests
{
    [TestMethod]
    public void VelaEmbeddedFonts_ProvidesAllFourCascadiaMonoStaticFaces()
    {
        IReadOnlyList<FontRegistration> regs = VelaEmbeddedFonts.GetRegistrations();
        Assert.AreEqual(4, regs.Count);

        var expected = new (int Weight, TextFontStyle Style)[]
        {
            (400, TextFontStyle.Normal),
            (700, TextFontStyle.Normal),
            (400, TextFontStyle.Italic),
            (700, TextFontStyle.Italic),
        };

        for (int i = 0; i < expected.Length; i++)
        {
            FontRegistration reg = regs[i];
            Assert.AreEqual(VelaEmbeddedFonts.CascadiaMonoFamily, reg.FamilyAlias);
            Assert.AreEqual(FontScriptCoverage.Monospace | FontScriptCoverage.Latin, reg.ScriptCoverage);
            Assert.AreEqual(expected[i].Weight, reg.Weight);
            Assert.AreEqual(expected[i].Style, reg.Style);
            Assert.IsFalse(reg.LazyLoad);
            Assert.IsGreaterThan(10_000, reg.FontData.Length, $"Embedded TTF looks empty for {expected[i]}");

            // 验证标准 TrueType 文件头(0x00, 0x01, 0x00, 0x00)
            ReadOnlySpan<byte> header = reg.FontData.Span;
            Assert.AreEqual((byte)0x00, header[0]);
            Assert.AreEqual((byte)0x01, header[1]);
            Assert.AreEqual((byte)0x00, header[2]);
            Assert.AreEqual((byte)0x00, header[3]);
        }

        FontRegistryOptions options = VelaEmbeddedFonts.CreateFontRegistryOptions();
        Assert.AreEqual(4, options.CustomFonts.Count);
        Assert.IsTrue(options.IncludeSystemDefaultFonts);
    }

    [TestMethod]
    public void CircularProgressRing_HeadlessMount_HandlesDeterminateAndIndeterminateModes()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        var animations = new AnimationController();
        StyleResolver.AttachAnimationController(arena, animations);
        NodeId host = arena.CreateNode(ElementTag.Root, "Host");

        VelaThemeTokens dark = VelaThemeTokens.DefaultDark;
        var ring = new CircularProgressRing
        {
            Size = 24,
            StrokeThickness = 2.5,
            TrackColor = dark.BorderSecondary,
            ArcColor = dark.Accent,
            IsIndeterminate = true,
            Animations = animations,
        };

        NodeId root = ring.Mount(arena, host);
        Assert.IsTrue(arena.IsAlive(root));
        Assert.IsTrue(arena.IsAlive(ring.TrackNode));
        Assert.IsTrue(arena.IsAlive(ring.ArcNode));
        Assert.IsTrue(animations.HasActiveAnimations, "不确定态挂载后应启动旋转动画。");

        VectorPathTable? table = VectorPathTable.TryGetFor(arena);
        Assert.IsNotNull(table);
        Assert.IsTrue(table.TryGet(arena, ring.TrackNode, out NodeVectorPathSpec? trackSpec));
        Assert.IsTrue(table.TryGet(arena, ring.ArcNode, out NodeVectorPathSpec? indetSpec));
        Assert.IsNotNull(trackSpec);
        Assert.IsNotNull(indetSpec);
        Assert.AreEqual(1, trackSpec.Layers.Length);
        Assert.AreEqual(1, indetSpec.Layers.Length);

        // 隐藏时停止动画
        ring.IsVisible = false;
        scheduler.FlushFrame();
        Assert.IsFalse(animations.HasActiveAnimations, "隐藏时应暂停不确定态动画。");

        // 切回确定态 0% → 弧为空;50% → 有弧;100% → 完整闭圆
        ring.IsVisible = true;
        ring.IsIndeterminate = false;
        ring.Value = 0;
        scheduler.FlushFrame();
        Assert.IsFalse(animations.HasActiveAnimations);
        Assert.IsFalse(table.TryGet(arena, ring.ArcNode, out _));

        ring.Value = 0.5;
        scheduler.FlushFrame();
        Assert.IsTrue(table.TryGet(arena, ring.ArcNode, out NodeVectorPathSpec? halfSpec));
        Assert.IsNotNull(halfSpec);
        Assert.IsGreaterThan(0, halfSpec.Layers[0].Path.VerbCount);

        ring.Value = 1.0;
        scheduler.FlushFrame();
        Assert.IsTrue(table.TryGet(arena, ring.ArcNode, out NodeVectorPathSpec? fullSpec));
        Assert.IsNotNull(fullSpec);
        Assert.IsGreaterThan(0, fullSpec.Layers[0].Path.VerbCount);

        ring.Unmount(arena);
        ring.Dispose();
        Assert.IsFalse(arena.IsAlive(root));
    }

    [TestMethod]
    public void MeterBar_SelectsThresholdColorsAndMountsCleanly()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        var themeState = new VelaThemeState(scheduler: scheduler);
        VelaThemeState.Attach(arena, themeState);
        NodeId host = arena.CreateNode(ElementTag.Root, "Host");

        VelaThemeTokens tokens = themeState.Tokens.Value;
        var bar = new MeterBar
        {
            Width = 200,
            Height = 6,
            Value = 45,
            Maximum = 100,
            TrackColor = tokens.GaugeTrack,
            FillColor = tokens.GaugeCpu,
            WarnColor = tokens.GaugeWarn,
            CritColor = tokens.GaugeCritical,
        };

        Assert.AreEqual(45d, bar.Percent, 0.001);
        Assert.AreEqual(tokens.GaugeCpu, bar.ResolveActiveFillColor());

        NodeId root = bar.Mount(arena, host);
        Assert.IsTrue(arena.IsAlive(root));
        Assert.IsTrue(arena.IsAlive(bar.FillNode));

        bar.Value = 75;
        scheduler.FlushFrame();
        Assert.AreEqual(tokens.GaugeWarn, bar.ResolveActiveFillColor());

        bar.Value = 95;
        scheduler.FlushFrame();
        Assert.AreEqual(tokens.GaugeCritical, bar.ResolveActiveFillColor());

        bar.Value = 0;
        scheduler.FlushFrame();
        Assert.IsNull(bar.ResolveActiveFillColor());

        bar.Unmount(arena);
        bar.Dispose();
        Assert.IsFalse(arena.IsAlive(root));
    }

    [TestMethod]
    public void TimeSeriesChart_HeadlessMount_BuildsGridMirroredMidlineAndSeriesPaths()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        NodeId host = arena.CreateNode(ElementTag.Root, "Host");

        VelaThemeTokens dark = VelaThemeTokens.DefaultDark;
        var rxSamples = new List<double> { 10, 25, 40, 60 };
        var txSamples = new List<double> { 5, 15, 30, 20 };

        var chart = new TimeSeriesChart
        {
            Width = 300,
            Height = 100,
            Capacity = 10,
            Maximum = 0, // 自动量程: 60 * 1.15 = 69
            Mirrored = true,
            GridColor = dark.BorderPrimary,
            MidlineColor = dark.BorderSecondary,
            Series =
            [
                new ChartSeries { Values = rxSamples, Stroke = dark.ShellCyan, Fill = dark.ShellCyanDim, Mirror = false },
                new ChartSeries { Values = txSamples, Stroke = dark.ShellGreen, Fill = dark.ShellGreenDim, Mirror = true },
            ],
        };

        Assert.AreEqual(69d, chart.EffectiveMaximum(), 0.001);

        NodeId node = chart.Mount(arena, host);
        Assert.AreEqual(ElementTag.Path, arena.GetTag(node));

        VectorPathTable? table = VectorPathTable.TryGetFor(arena);
        Assert.IsNotNull(table);
        Assert.IsTrue(table.TryGet(arena, node, out NodeVectorPathSpec? spec));
        Assert.IsNotNull(spec);
        // 1 网格 + 1 中线 + 2*(1 面积 + 1 折线) = 6 层
        Assert.AreEqual(6, spec.Layers.Length);

        // 原地追加采样并递增 Revision,应重新构建量程与路径
        rxSamples.Add(100);
        txSamples.Add(40);
        chart.Revision++;
        scheduler.FlushFrame();
        Assert.AreEqual(115d, chart.EffectiveMaximum(), 0.001);
        Assert.IsTrue(table.TryGet(arena, node, out NodeVectorPathSpec? updated));
        Assert.IsNotNull(updated);
        Assert.AreEqual(6, updated.Layers.Length);

        chart.Unmount(arena);
        chart.Dispose();
        Assert.IsFalse(arena.IsAlive(node));
    }

    [TestMethod]
    public void TimeSeriesChart_FillContainer_AdaptsVectorViewBoxToLaidOutBox()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        var layout = new FlexLayoutEngine();
        NodeId host = arena.CreateNode(ElementTag.Root, "Host");
        StyleResolver.SetInlineStyle(arena, host, new StyleDeclaration { Width = 640f, Height = 220f });

        VelaThemeTokens dark = VelaThemeTokens.DefaultDark;
        var chart = new TimeSeriesChart
        {
            FillContainer = true,
            GridColor = dark.BorderPrimary,
            Series = [new ChartSeries { Values = [10, 50, 80, 40], Stroke = dark.ShellBlue, Fill = dark.ShellBlueDim }],
        };

        NodeId node = chart.Mount(arena, host);
        StyleResolver.ResolveTree(arena, host);
        layout.ComputeLayout(arena, host, 640f, 220f);

        chart.Revision++;
        scheduler.FlushFrame();

        VectorPathTable? table = VectorPathTable.TryGetFor(arena);
        Assert.IsNotNull(table);
        Assert.IsTrue(table.TryGet(arena, node, out NodeVectorPathSpec? spec));
        Assert.IsNotNull(spec);
        Assert.IsGreaterThan(0, spec.Layers.Length);
        Assert.AreEqual(640f, spec.Layers[0].ViewBoxWidth, 1f);
        Assert.AreEqual(220f, spec.Layers[0].ViewBoxHeight, 1f);

        chart.Unmount(arena);
        chart.Dispose();
    }

    [TestMethod]
    public void UsageHeatGrid_HeadlessMount_HeatMapSparklineAndSelectionToggle()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        var themeState = new VelaThemeState(scheduler: scheduler);
        VelaThemeState.Attach(arena, themeState);
        NodeId host = arena.CreateNode(ElementTag.Root, "Host");

        double[] values = [5, 22, 48, 74, 92, 12, 35, 88];
        IReadOnlyList<double>[] histories =
        [
            [5, 8, 5], [10, 20, 22], [30, 40, 48], [60, 70, 74],
            [80, 90, 92], [10, 12, 12], [20, 30, 35], [70, 80, 88],
        ];

        var grid = new UsageHeatGrid
        {
            Width = 400,
            ViewportHeight = 200,
            Values = values,
            Histories = histories,
            Mode = CoreGridMode.HeatMap,
        };

        int? lastSelected = null;
        grid.SelectionChanged += (_, idx) => lastSelected = idx;

        NodeId root = grid.Mount(arena, host);
        Assert.IsTrue(arena.IsAlive(root));
        Assert.IsTrue(arena.IsAlive(grid.CanvasNode));
        Assert.IsTrue(arena.IsAlive(grid.OverlayNode));
        Assert.IsGreaterThan(0, grid.EffectiveColumns);
        Assert.IsGreaterThan(0d, grid.EffectiveCellSize.Width);

        VectorPathTable? table = VectorPathTable.TryGetFor(arena);
        Assert.IsNotNull(table);
        Assert.IsTrue(table.TryGet(arena, grid.CanvasNode, out NodeVectorPathSpec? heatSpec));
        Assert.IsNotNull(heatSpec);
        // 5 档色阶都出现 -> 5 层
        Assert.AreEqual(5, heatSpec.Layers.Length);

        // 点击第 0 格 -> 选中 0;再次点击第 0 格 -> 取消选中(-1)
        int hit = grid.HitTestCell(10, 10, 400, grid.EffectiveHeight);
        Assert.AreEqual(0, hit);

        arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, root) { PointerX = 10, PointerY = 10, PointerButton = 0 });
        Assert.AreEqual(0, grid.SelectedIndex);
        Assert.AreEqual(0, lastSelected);
        scheduler.FlushFrame();
        Assert.IsTrue(table.TryGet(arena, grid.CanvasNode, out NodeVectorPathSpec? selectedSpec));
        Assert.IsNotNull(selectedSpec);
        Assert.AreEqual(6, selectedSpec.Layers.Length, "选中后应增加 1 层选中描边。");

        arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, root) { PointerX = 10, PointerY = 10, PointerButton = 0 });
        Assert.AreEqual(-1, grid.SelectedIndex);
        Assert.AreEqual(-1, lastSelected);

        // 切换至迷你折线模式
        grid.Mode = CoreGridMode.Sparkline;
        scheduler.FlushFrame();
        Assert.IsTrue(table.TryGet(arena, grid.CanvasNode, out NodeVectorPathSpec? sparkSpec));
        Assert.IsNotNull(sparkSpec);
        // 底色 + 面积 + 折线 = 3 层
        Assert.AreEqual(3, sparkSpec.Layers.Length);

        grid.Unmount(arena);
        grid.Dispose();
        Assert.IsFalse(arena.IsAlive(root));
    }

    [TestMethod]
    public void RenderFramePipeline_EmitsGradientPathAndTextCommandsForAllMigratedControls()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        var layout = new FlexLayoutEngine();
        var animations = new AnimationController();
        StyleResolver.AttachAnimationController(arena, animations);
        var backend = new CapturingRenderBackend();
        var pipeline = new RenderFramePipeline(arena, scheduler, layout, backend, animations: animations);

        var themeState = new VelaThemeState(scheduler: scheduler);
        VelaThemeState.Attach(arena, themeState);
        VelaThemeTokens dark = themeState.Tokens.Value;

        NodeId root = arena.CreateNode(ElementTag.Root, "Root");
        StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration { Width = 800, Height = 600 });

        var pad = new ColorSpectrumPad { Width = 200, Height = 120, Hue = 210, Pipeline = pipeline };
        var hue = new HueStrip { Width = 200, Height = 14, Hue = 210, Pipeline = pipeline };
        var icon = new LucideIcon { IconKey = "Icon.logo-ubuntu", Size = 16 };
        var ring = new CircularProgressRing { Size = 20, IsIndeterminate = false, Value = 0.65, TrackColor = dark.BorderSecondary, ArcColor = dark.Accent };
        var meter = new MeterBar { Width = 180, Height = 6, Value = 80, TrackColor = dark.GaugeTrack, FillColor = dark.GaugeCpu, WarnColor = dark.GaugeWarn };
        var chart = new TimeSeriesChart
        {
            Width = 240,
            Height = 80,
            GridColor = dark.BorderPrimary,
            Series = [new ChartSeries { Values = [10, 40, 25, 70], Stroke = dark.ShellCyan, Fill = dark.ShellCyanDim }],
        };
        var heat = new UsageHeatGrid { Width = 240, ViewportHeight = 80, Values = [12, 55, 92, 5] };

        pad.Mount(arena, root);
        hue.Mount(arena, root);
        icon.Mount(arena, root);
        ring.Mount(arena, root);
        meter.Mount(arena, root);
        chart.Mount(arena, root);
        heat.Mount(arena, root);

        Assert.AreSame(ColorSpectrumPad.WhiteToClearGradient, pipeline.GetNodeBackgroundGradient(pad.WhiteOverlayNode));
        Assert.AreSame(ColorSpectrumPad.ClearToBlackGradient, pipeline.GetNodeBackgroundGradient(pad.BlackOverlayNode));
        Assert.AreSame(HueStrip.SpectrumGradient, pipeline.GetNodeBackgroundGradient(hue.TrackNode));

        StyleResolver.ResolveTree(arena, root);
        pipeline.TickFrame(root, 800f, 600f, 1f);

        Assert.IsGreaterThan(0, backend.Commands.Count);
        Assert.IsTrue(backend.Commands.Any(c => c.Kind == DisplayListCommandKind.DrawLinearGradientRRect), "应发出硬件线性渐变绘制命令。");
        Assert.IsTrue(backend.Commands.Any(c => c.Kind == DisplayListCommandKind.DrawPath), "应发出矢量路径绘制命令。");
        Assert.IsTrue(backend.Commands.Any(c => c.Kind == DisplayListCommandKind.DrawText), "应发出核心热力网格文本绘制命令。");

        heat.Unmount(arena);
        chart.Unmount(arena);
        meter.Unmount(arena);
        ring.Unmount(arena);
        icon.Unmount(arena);
        hue.Unmount(arena);
        pad.Unmount(arena);

        Assert.IsNull(pipeline.GetNodeBackgroundGradient(pad.WhiteOverlayNode));
        Assert.IsNull(pipeline.GetNodeBackgroundGradient(hue.TrackNode));

        heat.Dispose();
        chart.Dispose();
        meter.Dispose();
        ring.Dispose();
        icon.Dispose();
        hue.Dispose();
        pad.Dispose();
    }

    private sealed class CapturingRenderBackend : IRenderBackend
    {
        public List<DisplayListCommand> Commands { get; } = [];
        public string BackendName => "TestCapture";
        public RenderExecutionMode ExecutionMode => RenderExecutionMode.SingleThreaded;

        public void SubmitFrame(DisplayList displayList, float viewportWidth, float viewportHeight, float scaleFactor)
        {
            Commands.Clear();
            Commands.AddRange(displayList.Commands);
        }

        public GpuCacheStats GetCacheStats() => new(BackendName, 0, 0, 0, 0);

        public void Dispose() { }
    }
}
