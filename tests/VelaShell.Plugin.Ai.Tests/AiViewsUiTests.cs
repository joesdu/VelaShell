using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>
/// Headless WowUI + ArcDesign UI tests covering every secondary AI plugin view:
/// <see cref="ConfirmOverlay"/>, <see cref="UsageDetailView"/>, <see cref="ContextDetailView"/>,
/// <see cref="ImagePreviewView"/>, <see cref="DiffView"/>, <see cref="FileDiffDocumentView"/>,
/// <see cref="McpServersView"/>, <see cref="GlobalSettingsView"/>, <see cref="ToolPickerView"/>,
/// and <see cref="TeamConsoleView"/>.
/// </summary>
[TestClass]
[TestCategory("Plugins")]
public sealed class AiViewsUiTests
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [TestMethod]
    public Task ConfirmOverlay_AcceptDismissAndUnmountResolveCorrectly() => WowUiHeadlessHost.RunAsync(async host =>
    {
        int baseline = host.Arena.ActiveCount;
        var overlay = new ConfirmOverlay();
        host.Mount(overlay);

        Task<bool> ask1 = overlay.AskAsync("Delete?", "Confirm action", "Yes", "No");
        host.Pump();
        Assert.IsTrue(overlay.IsOpen);
        overlay.Accept();
        bool result1 = await ask1;
        Assert.IsTrue(result1);
        Assert.IsFalse(overlay.IsOpen);

        Task<bool> ask2 = overlay.AskAsync("Clear?", "Second prompt", "Clear", "Cancel");
        host.Pump();
        host.UnmountAndAssertZeroLeaks(overlay, baseline);
        bool result2 = await ask2;
        Assert.IsFalse(result2, "Unmounting an open ConfirmOverlay must resolve false.");
    });

    [TestMethod]
    public void UsageAndContextDetailViews_RenderBreakdownAndInsights() => WowUiHeadlessHost.Run(host =>
    {
        var loc = new Loc("en");
        var breakdown = new ContextBreakdown(
            System: 2000,
            Summary: 500,
            BuiltinTools: [new ContextEntry("run_command", 1200)],
            McpServers: [new McpServerShare("github", [new ContextEntry("list_issues", 800)], Calls: 0)],
            Parts: new Dictionary<ContextPart, int> { [ContextPart.ToolResult] = 4000, [ContextPart.User] = 2000 },
            MessageCount: 6,
            Largest: [new ContextLargeItem(ContextPart.ToolResult, "run_command", 3500)]);
        var figures = new UsageFigures(
            Streaming: false, ContextTokens: 15_000, Window: 128_000, WindowWarning: "",
            LastInput: 15_000, LastCacheRead: 10_000, LastCacheWrite: 1000,
            TotalInput: 30_000, TotalOutput: 4000, TotalReasoning: 500, TotalCacheRead: 20_000, TotalCacheWrite: 1000,
            Dropped: 0, Cost: 0.12, MaxOutput: 8192, ReportsCacheWrites: true,
            Breakdown: breakdown, CompactAt: 90_000, CompactionEnabled: true, Model: "claude-sonnet");

        int baseline = host.Arena.ActiveCount;
        var usage = new UsageDetailView(loc);
        host.Mount(usage);
        usage.Update(figures, "summary");
        host.VerifyThemesAndLayout(usage);
        Assert.AreEqual("summary", usage.ToString());
        Assert.IsTrue(usage.ShowCacheSection);
        Assert.IsTrue(usage.HasCompactMark);
        Assert.HasCount(5, usage.SliceRows);
        Assert.HasCount(3, usage.CacheLegendItems);
        Assert.IsNotEmpty(usage.BarSegments);
        Assert.IsNotEmpty(usage.CacheSegments);
        Assert.AreEqual(300f, host.Arena.GetBoxModel(usage.RootNode).BorderBox.Width, 1f);
        Assert.IsGreaterThan(150f, host.Arena.GetBoxModel(usage.RootNode).BorderBox.Height);
        NodeId usageBarTrack = Nodes(host.Arena, usage.RootNode).Single(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-usage-bar-track")));
        NodeId usageBarTick = Nodes(host.Arena, usage.RootNode).Single(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-usage-bar-tick")));
        LayoutRect usageTrackBox = host.Arena.GetBoxModel(usageBarTrack).BorderBox;
        LayoutRect usageTickBox = host.Arena.GetBoxModel(usageBarTick).BorderBox;
        Assert.AreEqual(8f, usageTrackBox.Height, 0.5f);
        Assert.IsGreaterThan(260f, usageTrackBox.Width);
        Assert.AreEqual(2f, usageTickBox.Width, 0.5f);
        Assert.AreEqual(14f, usageTickBox.Height, 0.5f);
        float expectedUsageTickX = usageTrackBox.X + (usageTrackBox.Width * (90_000f / 128_000f));
        Assert.AreEqual(expectedUsageTickX, usageTickBox.X, 4f, "Compaction tick mark must sit at CompactAt / Window.");
        List<LayoutRect> usageMiniFills = [.. Nodes(host.Arena, usage.RootNode)
            .Where(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-usage-mini-fill")))
            .Select(n => host.Arena.GetBoxModel(n).BorderBox)];
        Assert.HasCount(5, usageMiniFills);
        Assert.IsGreaterThan(50f, usageMiniFills.Max(b => b.Width), "Largest slice mini-bar must span the 64px track.");
        Assert.IsLessThan(usageMiniFills.Max(b => b.Width) - 20f, usageMiniFills.Min(b => b.Width), "Smaller slice mini-bar must scale proportionally.");
        NodeId cacheTrack = Nodes(host.Arena, usage.RootNode).Single(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-usage-cache-track")));
        List<LayoutRect> cacheSegs = [.. Nodes(host.Arena, cacheTrack).Select(n => host.Arena.GetBoxModel(n).BorderBox)];
        Assert.HasCount(3, cacheSegs);
        Assert.IsGreaterThan(150f, cacheSegs[0].Width, "Cache read segment (~67%) must span most of the cache track.");
        Assert.IsGreaterThan(10f, cacheSegs[1].Width, "Cache write segment (~6.7%) must render proportionally.");
        List<LayoutRect> cacheLegendBoxes = [.. Nodes(host.Arena, usage.RootNode)
            .Where(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-usage-legend-item")))
            .Select(n => host.Arena.GetBoxModel(n).BorderBox)];
        Assert.HasCount(3, cacheLegendBoxes);
        Assert.IsGreaterThanOrEqualTo(8f, cacheLegendBoxes[1].X - (cacheLegendBoxes[0].X + cacheLegendBoxes[0].Width),
            "Cache legend items must have horizontal spacing.");
        host.UnmountAndAssertZeroLeaks(usage, baseline);

        var detail = new ContextDetailView(loc);
        host.Mount(detail);
        detail.Update(figures);
        host.VerifyThemesAndLayout(detail);
        Assert.IsTrue(detail.ShowCellGrid);
        Assert.IsTrue(detail.HasCompactMark);
        Assert.IsTrue(detail.ShowCacheHit);
        Assert.HasCount(ContextDetailView.GridRows, detail.CellGridRows);
        Assert.AreEqual(ContextDetailView.GridCells, detail.CellGridRows.Sum(r => r.Cells.Count));
        Assert.AreEqual(ContextDetailView.GridCells,
            Nodes(host.Arena, detail.RootNode).Count(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-ctx-cell"))));
        NodeId ctxBarTrack = Nodes(host.Arena, detail.RootNode).Single(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-ctx-bar-track")));
        NodeId ctxBarTick = Nodes(host.Arena, detail.RootNode).Single(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-ctx-bar-tick")));
        LayoutRect ctxTrackBox = host.Arena.GetBoxModel(ctxBarTrack).BorderBox;
        LayoutRect ctxTickBox = host.Arena.GetBoxModel(ctxBarTick).BorderBox;
        Assert.AreEqual(10f, ctxTrackBox.Height, 0.5f);
        Assert.AreEqual(16f, ctxTickBox.Height, 0.5f);
        Assert.AreEqual(ctxTrackBox.X + (ctxTrackBox.Width * (90_000f / 128_000f)), ctxTickBox.X, 4f,
            "ContextDetailView compaction tick must sit at CompactAt / Window.");
        List<LayoutRect> ctxMiniFills = [.. Nodes(host.Arena, detail.RootNode)
            .Where(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-ctx-mini-fill")))
            .Select(n => host.Arena.GetBoxModel(n).BorderBox)];
        Assert.IsNotEmpty(ctxMiniFills);
        Assert.IsGreaterThan(60f, ctxMiniFills.Max(b => b.Width), "Largest expanded item mini-bar must span the 72px track.");
        NodeId gridNode = Nodes(host.Arena, detail.RootNode).Single(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-ctx-cell-grid")));
        NodeId legendNode = Nodes(host.Arena, detail.RootNode).Single(n => host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-ctx-legend")));
        LayoutRect gridBox = host.Arena.GetBoxModel(gridNode).BorderBox;
        LayoutRect legendBox = host.Arena.GetBoxModel(legendNode).BorderBox;
        Assert.AreEqual(218f, gridBox.Width, 1f);
        Assert.AreEqual(108f, gridBox.Height, 1f);
        Assert.IsGreaterThanOrEqualTo(12f, legendBox.X - (gridBox.X + gridBox.Width),
            "Legend table must sit to the right of the 20x10 cell grid with horizontal gap.");
        Assert.IsLessThan(4f, MathF.Abs(legendBox.Y - gridBox.Y),
            "Legend table must top-align beside the 20x10 cell grid.");
        Assert.IsGreaterThanOrEqualTo(7, detail.LegendRows.Count);
        Assert.IsNotEmpty(detail.InsightRows);
        Assert.Contains("github", detail.ToString());
        detail.ToggleGroup("messages");
        host.Pump();
        host.UnmountAndAssertZeroLeaks(detail, baseline);

        var popupDetail = new ContextDetailView(loc, isPopup: true, popupMaxHeightPx: 420f);
        host.Mount(popupDetail);
        popupDetail.Update(figures);
        host.VerifyThemesAndLayout(popupDetail);
        LayoutRect popupBox = host.Arena.GetBoxModel(popupDetail.RootNode).BorderBox;
        Assert.IsGreaterThan(120f, popupBox.Height);
        Assert.IsLessThanOrEqualTo(460f, popupBox.Height);
        host.UnmountAndAssertZeroLeaks(popupDetail, baseline);
    });

    [TestMethod]
    public void ImagePreviewView_DecodesPngAndZooms() => WowUiHeadlessHost.Run(host =>
    {
        int baseline = host.Arena.ActiveCount;
        ImagePreviewView? view = ImagePreviewView.FromBytes(OnePixelPng, new Loc("en"));
        Assert.IsNotNull(view);
        host.Mount(view!);
        host.VerifyThemesAndLayout(view!);

        Assert.IsNotNull(view!.Image);
        Assert.AreEqual(1, view.Image!.Width);
        Assert.IsTrue(host.Session.Pipeline.Images.TryGet(view.ImageKey, out _, out _));
        view.ZoomIn();
        Assert.IsGreaterThan(1.0, view.Zoom);
        view.SetActualSize();
        Assert.AreEqual(1.0, view.Zoom, 0.001);
        view.ReleaseImage();
        Assert.IsNull(view.Image);
        Assert.IsFalse(host.Session.Pipeline.Images.TryGet(view.ImageKey, out _, out _));

        host.UnmountAndAssertZeroLeaks(view, baseline);
    });

    [TestMethod]
    public Task DiffViewAndFileDiffDocumentView_EditSaveAndResolveConflict() => WowUiHeadlessHost.RunAsync(async host =>
    {
        var loc = new Loc("en");
        string before = string.Join('\n', Enumerable.Range(1, 20).Select(i => $"line {i}"));
        string after = before.Replace("line 10", "line TEN", StringComparison.Ordinal);
        ToolFileDiff toolDiff = ToolDiff.FromChange(new FileChange("patch", "local:w", "demo.cs", FileChangeKind.Modified, before, after))!;

        int baseline = host.Arena.ActiveCount;
        var diffView = new DiffView(toolDiff, loc, DiffViewMode.Inline);
        host.Mount(diffView);
        host.VerifyThemesAndLayout(diffView);
        Assert.IsTrue(diffView.IsHighlighted);
        host.UnmountAndAssertZeroLeaks(diffView, baseline);

        var fakeHost = new FakeDiffHost(after);
        var doc = new FileDiffDocument("demo.cs", "local", null, toolDiff)
        {
            RawLocation = "local:w",
            Before = before,
            After = after,
            HasFullText = true
        };
        var docView = new FileDiffDocumentView(doc, loc, fakeHost);
        host.Mount(docView);
        host.VerifyThemesAndLayout(docView);

        Assert.IsFalse(docView.IsDirty);
        docView.SetDraftText(after + "\nadded line");
        Assert.IsTrue(docView.IsDirty);
        await docView.SaveAsync();
        Assert.IsFalse(docView.IsDirty);
        Assert.AreEqual(after + "\nadded line", fakeHost.DiskText);

        fakeHost.DiskText = "externally modified";
        docView.SetDraftText("local draft");
        await docView.SaveAsync();
        Assert.IsTrue(docView.IsConflictShown);
        await docView.OverwriteAsync();
        Assert.IsFalse(docView.IsConflictShown);
        Assert.AreEqual("local draft", fakeHost.DiskText);

        host.UnmountAndAssertZeroLeaks(docView, baseline);
    });

    [TestMethod]
    public Task McpGlobalSettingsAndToolPickerViews_MountAndPersist() => WowUiHeadlessHost.RunAsync(async host =>
    {
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        var settings = new AiSettings();
        var loc = new Loc("en");

        int baseline = host.Arena.ActiveCount;
        var mcpView = new McpServersView(context, settings, loc, () => store.SaveAsync(settings));
        host.Mount(mcpView);
        NodeId sidebar = Nodes(host.Arena, mcpView.RootNode).Single(n =>
            host.Arena.GetClassAtoms(n).Contains(CssAtomRegistry.Intern("ai-mcp-sidebar")));
        Assert.AreEqual(230f, host.Arena.GetBoxModel(sidebar).BorderBox.Width, 0.1f);
        Assert.AreEqual(loc["McpTransportStdio"], mcpView.StdioLabel);
        mcpView.BeginAdd();
        host.VerifyThemesAndLayout(mcpView);
        Assert.HasCount(1, settings.McpServers);
        mcpView.DeleteCurrent();
        mcpView.DeleteCurrent();
        Assert.IsEmpty(settings.McpServers);
        host.UnmountAndAssertZeroLeaks(mcpView, baseline);

        var globalView = new GlobalSettingsView(context, store, settings, loc, s => store.SaveAsync(s), _ => { });
        host.Mount(globalView);
        host.VerifyThemesAndLayout(globalView);
        await globalView.SaveAsync();
        host.UnmountAndAssertZeroLeaks(globalView, baseline);

        var picker = new ToolPickerView(context, settings, loc, () => store.SaveAsync(settings), _ => { });
        host.Mount(picker);
        foreach (ToolPickerView.Page page in Enum.GetValues<ToolPickerView.Page>())
        {
            picker.ShowPage(page);
            host.Pump();
        }
        picker.ShowPage(ToolPickerView.Page.Tools);
        picker.ToggleRow("tool:run_command", false);
        Assert.Contains("run_command", settings.DisabledBuiltinTools);
        host.UnmountAndAssertZeroLeaks(picker, baseline);
    });

    [TestMethod]
    public void StreamingFlowLight_UsesCompositorAnimationAndStopsWithoutLeaks() => WowUiHeadlessHost.Run(host =>
    {
        var animations = new AnimationController();
        StyleResolver.AttachAnimationController(host.Arena, animations);
        int baseline = host.Arena.ActiveCount;
        var light = new StreamingFlowLight { Active = true };

        light.Mount(host.Arena, host.Root);
        host.Pump();
        Assert.IsTrue(animations.HasActiveAnimations, "Active streaming light must use the shared animation controller.");

        for (int i = 0; i < 8; i++) host.Pump();
        light.Active = false;
        host.Pump();
        Assert.IsFalse(animations.HasActiveAnimations, "Inactive streaming light must cancel its animation.");
        Assert.AreEqual(0f, StyleResolver.GetComputedStyle(host.Arena, light.LightNode).Opacity, 0.01f,
            "The idle flow-light layer must be fully hidden.");

        host.UnmountAndAssertZeroLeaks(light, baseline);
        Assert.IsFalse(animations.HasActiveAnimations, "Unmounting the effect must leave no active animation.");
    });

    [TestMethod]
    public void StreamingFlowLight_ReducedMotionKeepsStaticStateWithoutAnimation() => WowUiHeadlessHost.Run(
        host =>
        {
            var animations = new AnimationController();
            StyleResolver.AttachAnimationController(host.Arena, animations);
            var light = new StreamingFlowLight { Active = true };

            light.Mount(host.Arena, host.Root);
            host.Pump();
            Assert.IsFalse(animations.HasActiveAnimations, "Reduced motion must not start the compositor animation.");

            host.UnmountAndAssertZeroLeaks(light);
        },
        theme: new ArcThemeConfig
        {
            Appearance = ArcAppearance.Dark,
            Density = ArcDensity.Compact,
            MotionLevel = ArcMotionLevel.Reduced
        });

    [TestMethod]
    public void StreamingFlowLight_SystemReducedMotionKeepsStaticIndicator() => WowUiHeadlessHost.Run(host =>
    {
        StyleResolver.SetMediaEnvironment(host.Arena, prefersDark: true, prefersReducedMotion: true, scaleFactor: 1f);
        var animations = new AnimationController();
        StyleResolver.AttachAnimationController(host.Arena, animations);
        var light = new StreamingFlowLight { Active = true };

        light.Mount(host.Arena, host.Root);
        host.Pump();
        Assert.IsFalse(animations.HasActiveAnimations, "The system reduced-motion preference must suppress flow animation.");
        Assert.AreEqual(1f, StyleResolver.GetComputedStyle(host.Arena, light.LightNode).Opacity, 0.01f,
            "Reduced motion keeps a static activity indicator visible.");
        host.UnmountAndAssertZeroLeaks(light);
    });

    [TestMethod]
    public void StreamingFlowLight_OffMotionKeepsStaticIndicatorAndIdleHidesIt() => WowUiHeadlessHost.Run(
        host =>
        {
            var animations = new AnimationController();
            StyleResolver.AttachAnimationController(host.Arena, animations);
            var light = new StreamingFlowLight { Active = true };

            light.Mount(host.Arena, host.Root);
            host.Pump();
            Assert.IsFalse(animations.HasActiveAnimations, "Motion off must not start the compositor animation.");
            Assert.AreEqual(1f, StyleResolver.GetComputedStyle(host.Arena, light.LightNode).Opacity, 0.01f,
                "Reduced motion keeps a static activity indicator visible.");

            light.Active = false;
            host.Pump();
            Assert.AreEqual(0f, StyleResolver.GetComputedStyle(host.Arena, light.LightNode).Opacity, 0.01f,
                "Idle motion-off state must hide the indicator.");
            host.UnmountAndAssertZeroLeaks(light);
        },
        theme: new ArcThemeConfig
        {
            Appearance = ArcAppearance.Dark,
            Density = ArcDensity.Compact,
            MotionLevel = ArcMotionLevel.Off
        });

    [TestMethod]
    public void StreamingFlowLight_NativeFramesHaveNoSteadyStateAllocations() => WowUiHeadlessHost.Run(host =>
    {
        var animations = new AnimationController();
        StyleResolver.AttachAnimationController(host.Arena, animations);
        var light = new StreamingFlowLight { Active = true };
        light.Mount(host.Arena, host.Root);
        host.Pump();
        for (int i = 0; i < 10; i++) host.Session.RenderFrame(16.0);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            host.Session.RenderFrame(16.0);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.IsGreaterThan(0, host.Session.RenderedFrames, "Native headless capture must render the flow-light frame.");
        Assert.AreEqual(0L, allocated, "The compositor-owned effect must not allocate on steady-state frames.");
        host.UnmountAndAssertZeroLeaks(light);
    });

    [TestMethod]
    public void TeamConsoleView_MountsTopologyVectorPathAndCleansUp() => WowUiHeadlessHost.Run(host =>
    {
        int baseline = host.Arena.ActiveCount;
        var team = new TeamBoardSnapshot(
            "t-1", "Diagnose outage", "running",
            [new TeamMemberInfo("scout", "inspector", null, false, 0), new TeamMemberInfo("fixer", "engineer", null, true, 1)],
            [
                new TeamTaskInfo("t1", "Inspect logs", "scout", "completed", [], null, 1, null, "r1", "", "", TimeSpan.FromSeconds(5)),
                new TeamTaskInfo("t2", "Apply patch", "fixer", "running", ["t1"], null, 1, null, "r2", "", "", TimeSpan.FromSeconds(3))
            ],
            [new TeamMessageInfo(DateTimeOffset.UtcNow, "scout", "fixer", "peer", "Found root cause")],
            TimeSpan.FromSeconds(12));
        var session = new TeamConsoleSession(team, []);
        var console = new TeamConsoleView(session, new FakeTeamHost(new Loc("en")));

        host.Mount(console);
        host.VerifyThemesAndLayout(console);

        VectorPathTable? vecTable = VectorPathTable.TryGetFor(host.Arena);
        Assert.IsNotNull(vecTable);
        Assert.IsGreaterThan(0, vecTable!.Count, "TeamConsoleView topology graph must emit GPU VectorPath layers.");
        Assert.AreEqual("1/2", console.TasksProgressText);

        host.UnmountAndAssertZeroLeaks(console, baseline);
    });

    private static IEnumerable<NodeId> Nodes(NodeArena arena, NodeId root)
    {
        for (NodeId node = arena.GetTopology(root).FirstChild; !node.IsNone; node = arena.GetTopology(node).NextSibling)
        {
            yield return node;
            foreach (NodeId child in Nodes(arena, node)) yield return child;
        }
    }

    private sealed class FakeDiffHost(string initialText) : IFileDiffHost
    {
        public string DiskText { get; set; } = initialText;
        public Task<FileTextReadResult> ReadAsync(string location, string path)
            => Task.FromResult(new FileTextReadResult(DiskText, true, false, null));
        public Task<string?> WriteAsync(string location, string path, string text, bool withBom)
        {
            DiskText = text;
            return Task.FromResult<string?>(null);
        }
        public void Saved(FileDiffDocument document, string text) { }
        public Task<string?> ReviewAsync(ChangedFileEntry entry, int revision, bool keep) => Task.FromResult<string?>(null);
    }

    private sealed class FakeTeamHost(Loc loc) : ITeamConsoleHost
    {
        public Loc Loc => loc;
        public ResolvedModel? FindModel(string? modelId) => null;
        public string ReasoningLabel(ResolvedModel model) => "";
        public void OpenLink(Uri uri) { }
    }
}
