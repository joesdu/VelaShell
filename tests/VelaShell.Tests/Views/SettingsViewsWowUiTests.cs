using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using VelaShell.Controls;
using VelaShell.Core.Data;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Services;
using VelaShell.Localization;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;
using VelaShell.Views.Settings;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Rendering.Abstractions;
using WowUI.Style;
using ViewModelUiHost = VelaShell.Tests.ViewModels.ViewModelUiHost;

namespace VelaShell.Tests.Views;

/// <summary>
/// 设置窗口（<see cref="SettingsView" />）与分页宿主（<see cref="SettingsPageHost" />）无头测试：
/// 覆盖全部 15 个 <see cref="SettingsSectionKey" /> 页面懒加载、页面实例缓存复用与逐页无头渲染。
/// </summary>
[TestClass]
[TestCategory("WowUI")]
[TestCategory("SettingsUI")]
public sealed class SettingsViewsWowUiTests
{
    [TestMethod]
    public void SettingsView_MountsWithLazyInitialPage_AndCyclesAllFifteenSections() => HeadlessUi.RunOnUi(session =>
    {
        SettingsSectionKey[] allSections = Enum.GetValues<SettingsSectionKey>();
        Assert.HasCount(15, allSections, "设置页枚举应包含全部 15 个分区。");

        SettingsViewModel vm = CreateSettingsViewModel();
        var view = new SettingsView(vm);
        session.Mount(view);

        FrameMetrics initial = WowUiViewTestHelpers.ForceRenderFrame(session, view.RootNode);
        Assert.IsGreaterThan(0, initial.ActiveNodes);
        Assert.IsGreaterThan(0, initial.DrawCommands);
        Assert.AreEqual(1, view.CreatedPageCountForTest, "初始挂载只应按需创建当前激活页（常规页）。");

        for (int i = 0; i < allSections.Length; i++)
        {
            SettingsSectionKey section = allSections[i];
            view.SelectSection(section);
            FrameMetrics frame = WowUiViewTestHelpers.ForceRenderFrame(session, view.RootNode);

            Assert.AreEqual(section, vm.SelectedSectionKey);
            Assert.IsGreaterThan(0, frame.ActiveNodes, $"设置页 '{section}' 应产出有效节点。");
            Assert.IsGreaterThan(0, frame.DrawCommands, $"设置页 '{section}' 应产出绘制指令。");
        }

        Assert.AreEqual(allSections.Length, view.CreatedPageCountForTest, "遍历 15 页后缓存数应恰好为 15。");

        // 第二轮切换不再新建页面。
        foreach (SettingsSectionKey section in allSections)
        {
            view.SelectSection(section);
            _ = session.RenderFrame();
        }
        Assert.AreEqual(allSections.Length, view.CreatedPageCountForTest, "重复切换不得重建已缓存设置页。");
    });

    [TestMethod]
    public void SettingsPageHost_CachesEveryPageInstance_AndRendersAllFifteenPages() => HeadlessUi.RunOnUi(session =>
    {
        SettingsSectionKey[] allSections = Enum.GetValues<SettingsSectionKey>();
        Assert.HasCount(15, allSections);

        SettingsViewModel vm = CreateSettingsViewModel();
        var host = new SettingsPageHost(vm) { OwnerSession = session.Session };
        session.Mount(host);

        Assert.AreEqual(SettingsSectionKey.General, host.CurrentSection);
        Assert.AreEqual(1, host.CreatedPageCount);

        var firstPassPages = new Dictionary<SettingsSectionKey, ArcComponentBase>(allSections.Length);
        int expectedCreated = 1;

        foreach (SettingsSectionKey section in allSections)
        {
            host.Show(section);
            FrameMetrics frame = WowUiViewTestHelpers.ForceRenderFrame(session, host.RootNode);

            Assert.AreEqual(section, host.CurrentSection);
            Assert.IsNotNull(host.ActivePage, $"SettingsPageHost.Show({section}) 必须激活对应页面组件。");
            Assert.IsFalse(host.ActivePage.RootNode.IsNone, $"设置页 '{section}' 必须挂载到 Arena。");
            Assert.IsTrue(session.Arena.IsAlive(host.ActivePage.RootNode));
            Assert.IsGreaterThan(0, frame.ActiveNodes, $"设置页 '{section}' 帧节点数应大于 0。");
            Assert.IsGreaterThan(0, frame.DrawCommands, $"设置页 '{section}' 帧绘制指令应大于 0。");

            firstPassPages[section] = host.ActivePage;
            if (section != SettingsSectionKey.General)
            {
                expectedCreated++;
            }
            Assert.AreEqual(expectedCreated, host.CreatedPageCount,
                $"首次切到 '{section}' 后 CreatedPageCount 应递增至 {expectedCreated}。");
        }

        Assert.AreEqual(15, host.CreatedPageCount);

        // 再次切回全部 15 个分区：返回完全相同的组件实例，CreatedPageCount 保持 15。
        foreach (SettingsSectionKey section in allSections)
        {
            host.Show(section);
            _ = session.RenderFrame();
            Assert.AreSame(firstPassPages[section], host.ActivePage,
                $"再次访问 '{section}' 必须复用已缓存的页面组件实例。");
            Assert.AreEqual(15, host.CreatedPageCount);
        }
    });

    [TestMethod]
    public void General_AntiIdleEditsTheGlobalIntervalIndependentlyOfKeepAlive() => HeadlessUi.RunOnUi(session =>
    {
        SettingsViewModel vm = CreateSettingsViewModel();
        vm.General.KeepAliveSeconds = 40;
        vm.General.AntiIdleSeconds = 90;
        var page = session.Mount(new GeneralSettingsPage(vm));
        ArcNumberField field = page.MountedChildren.OfType<ArcNumberField>()
            .Single(f => f.AriaLabel == LocalizedStrings.Instance["SetGeneral_AntiIdleInterval"]);

        Assert.AreEqual(90m, field.Value);
        field.StepUp();
        Assert.AreEqual(120, vm.General.AntiIdleSeconds);
        field.SetClampedValue(-1m);
        Assert.AreEqual(0, vm.General.AntiIdleSeconds);
        field.SetClampedValue(3601m);
        Assert.AreEqual(TerminalOverrides.MaxAntiIdleSeconds, vm.General.AntiIdleSeconds);
        Assert.AreEqual(40, vm.General.KeepAliveSeconds);

        vm.General.AntiIdleSeconds = 45;
        session.PumpPending();
        Assert.AreEqual(45m, field.Value);
        Assert.Contains(LocalizedStrings.Instance["SetGeneral_AntiIdleIntervalDesc"],
            ViewModelUiHost.CollectTexts(session.Arena, page.RootNode));
    });

    [TestMethod]
    public void Connection_AntiIdleDistinguishesFollowGlobalOffAndCustom() => HeadlessUi.RunOnUi(session =>
    {
        var vm = new ConnectionProfileViewModel { SelectedSection = ConnectionProfileSection.Terminal };
        var dialog = session.Mount(new ConnectionProfileView { ViewModel = vm });
        ArcNumberField? field = dialog.AntiIdleField;
        Assert.IsNotNull(field);
        Assert.AreEqual(-1m, field.Value);
        Assert.AreEqual("-1", field.EditModel.Text);

        field.SetClampedValue(0m);
        Assert.AreEqual(0, vm.AntiIdleSeconds);
        Assert.IsTrue(vm.IsTerminalSectionModified);
        field.StepUp();
        Assert.AreEqual(30, vm.AntiIdleSeconds);
        field.SetClampedValue(3601m);
        Assert.AreEqual(TerminalOverrides.MaxAntiIdleSeconds, vm.AntiIdleSeconds);
        field.SetClampedValue(-2m);
        Assert.AreEqual(vm.FollowGlobalAntiIdle, vm.AntiIdleSeconds);
        Assert.IsFalse(vm.IsTerminalSectionModified);
    });

    [TestMethod]
    public void Appearance_TabBarPositionPresentsAndSelectsAllFourLocalizedEdges() => HeadlessUi.RunOnUi(session =>
    {
        SettingsViewModel vm = CreateSettingsViewModel();
        vm.Appearance.TabBarPosition = "right";
        var page = session.Mount(new AppearanceSettingsPage(vm));
        SettingsIndexSelect select = page.MountedChildren.OfType<SettingsIndexSelect>()
            .Single(s => s.AriaLabel == LocalizedStrings.Instance["SetAppear_TabBarPosition"]);
        Assert.AreEqual(LocalizedStrings.Instance["Dock_TabsRight"], select.SelectedLabel);
        string[] labels = ["Dock_TabsTop", "Dock_TabsBottom", "Dock_TabsLeft", "Dock_TabsRight"];
        var options = select.Options;
        Assert.IsNotNull(options);
        Assert.HasCount(labels.Length, options);
        for (int i = 0; i < labels.Length; i++)
        {
            Assert.AreEqual(LocalizedStrings.Instance[labels[i]], options[i].Label);
            select.SelectValue(options[i].Value);
            session.PumpPending();
            Assert.AreEqual(vm.AvailableTabBarPositions[i], vm.Appearance.TabBarPosition);
            Assert.AreEqual(options[i].Label, select.SelectedLabel);
        }
    });

    [TestMethod]
    public void SettingsView_ContentStartsBesideTheNavigationHeaderAndEndsAtTheFixedFooter() => HeadlessUi.RunOnUi(session =>
    {
        var view = session.Mount(new SettingsView(CreateSettingsViewModel()));
        WowUiViewTestHelpers.AssertRendered(session, nameof(SettingsView), view.RootNode);
        NodeArena arena = session.Arena;
        LayoutRect Box(string name)
        {
            ushort atom = CssAtomRegistry.Intern(name);
            NodeId node = ViewModelUiHost.NodesAndSelf(arena, view.RootNode)
                .Single(id => arena.GetClassAtoms(id).Contains(atom));
            return arena.GetBoxModel(node).BorderBox;
        }

        LayoutRect card = Box("set-card");
        LayoutRect header = Box("set-sidebar-header");
        LayoutRect scroll = Box("set-content-scroll");
        LayoutRect title = Box("set-page-title");
        LayoutRect footer = Box("set-footer");
        Assert.AreEqual(0f, card.X, 0.5f, "不透明原生窗口下设置卡片应紧贴窗口左边界，不得留出透明/黑色外圈。");
        Assert.AreEqual(0f, card.Y, 0.5f, "不透明原生窗口下设置卡片应紧贴窗口上边界，不得留出透明/黑色外圈。");
        Assert.AreEqual(200f, Box("set-sidebar").Width, 1f);
        Assert.AreEqual(48f, header.Height, 1f);
        Assert.AreEqual(header.Y, scroll.Y, 1f);
        Assert.AreEqual(scroll.X + 28f, title.X, 1f);
        Assert.AreEqual(scroll.Y + 24f, title.Y, 1f);
        Assert.AreEqual(scroll.Y + scroll.Height, footer.Y, 1f);
        Assert.AreEqual(52f, footer.Height, 1f);
        Assert.IsGreaterThan(scroll.Height, Box("set-content-body").Height);
    });

    [TestMethod]
    public void AppearanceAndDonatePages_RestoreColorPickerFieldsAndEmbeddedQrAssets() => HeadlessUi.RunOnUi(session =>
    {
        SettingsViewModel vm = CreateSettingsViewModel();

        var appearance = session.Mount(new AppearanceSettingsPage(vm) { OwnerSession = session.Session });
        WowUiViewTestHelpers.AssertRendered(session, nameof(AppearanceSettingsPage), appearance.RootNode);
        ColorPickerField[] pickers = [.. appearance.MountedChildren.OfType<ColorPickerField>()];
        Assert.HasCount(5, pickers, "外观页应包含强调色 + 终端四色共 5 个 ColorPickerField。");
        Assert.AreEqual(LocalizedStrings.Instance["SetAppear_AccentFollowTheme"], pickers[0].EmptyText);
        for (int i = 1; i < pickers.Length; i++)
        {
            Assert.AreEqual(LocalizedStrings.Instance["ColorPicker_SchemeColors"], pickers[i].SwatchesTitle);
        }

        var donate = session.Mount(new DonatePage(vm) { OwnerSession = session.Session });
        WowUiViewTestHelpers.AssertRendered(session, nameof(DonatePage), donate.RootNode);
        Assert.IsTrue(session.Pipeline.Images.TryGet(ImageKey.FromUri("velashell://asset/donate-alipay.png"), out DecodedImage? alipay, out _));
        Assert.IsTrue(session.Pipeline.Images.TryGet(ImageKey.FromUri("velashell://asset/donate-wechat.png"), out DecodedImage? wechat, out _));
        Assert.IsTrue(session.Pipeline.Images.TryGet(ImageKey.FromUri("velashell://asset/donate-wise.png"), out DecodedImage? wise, out _));
        Assert.IsNotNull(alipay);
        Assert.IsNotNull(wechat);
        Assert.IsNotNull(wise);
        Assert.IsEmpty(donate.MountedChildren.OfType<ArcQrCode>(), "捐赠页应展示内置真实收款码图片而非占位二维码。");
    });

    [TestMethod]
    public void ResourceMonitorWindow_CyclesAllPagesAndRendersResponsiveCharts() => HeadlessUi.RunOnUi(session =>
    {
        ISessionMetricsService metricsService = Substitute.For<ISessionMetricsService>();
        var vm = new ResourceMonitorWindowViewModel(metricsService, Guid.NewGuid(), "prod-node-1");
        var window = session.Mount(new ResourceMonitorWindow(vm));

        foreach (string page in (string[])["Overview", "Cpu", "Gpu", "Memory", "Disk", "Network"])
        {
            vm.SelectPageCommand.Execute(page);
            session.PumpPending();
            FrameMetrics metrics = WowUiViewTestHelpers.ForceRenderFrame(session, window.RootNode);
            Assert.IsGreaterThan(0, metrics.ActiveNodes, $"资源监视器 '{page}' 页应产出有效节点。");
            Assert.IsGreaterThan(0, metrics.DrawCommands, $"资源监视器 '{page}' 页应产出绘制指令。");
        }
    });

    [TestMethod]
    public void SettingsView_SecondaryWindow_AccentSwatchAndColorPickerDoNotCrash()
    {
        var scheduler = new WowUI.Reactive.ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var builder = WowUI.Desktop.WowUIDesktopApplication.CreateSlimBuilder(["--headless"]);
        builder.Window.Headless = true;
        builder.Window.Width = 1280;
        builder.Window.Height = 800;
        builder.Services.AddSingleton(scheduler);
        builder.UseArcDesign(o => o.Theme = VelaShell.Controls.Themes.VelaThemeBridge.BuildArcTheme(UiThemeCatalog.DefaultDark).ArcConfig);
        builder.Services.AddSingleton(sp => new VelaShell.Controls.Themes.VelaThemeState(
            UiThemeCatalog.DefaultDark,
            customAccentHex: null,
            arcProvider: sp.GetRequiredService<ArcConfigProvider>(),
            scheduler: scheduler));

        var oldServices = VelaShell.Services.VelaUiHost.Services;
        var oldArc = VelaShell.Services.VelaUiHost.ArcConfig;
        var oldTheme = VelaShell.Services.VelaUiHost.ThemeState;
        try
        {
            using var app = builder.Build();
            using var mainSession = app.CreateSession();
            var arc = app.Services.GetRequiredService<ArcConfigProvider>();
            var themeState = app.Services.GetRequiredService<VelaShell.Controls.Themes.VelaThemeState>();
            var desktopSvc = app.Services.GetRequiredService<WowUI.Desktop.IWowUIDesktopServices>();
            VelaShell.Services.VelaUiHost.Attach(app.Services, desktopSvc, mainSession, arc, themeState);

            var themeSvc = new ThemeService(UiThemeCatalog.DefaultDark.Id);
            themeSvc.AccentChanged += _ =>
            {
                UiTheme resolved = UiThemeCatalog.Resolve(themeSvc.CurrentTheme, systemPrefersDark: true);
                VelaShell.Services.ThemeTokenApplier.Apply(resolved, themeSvc.AccentColor);
                VelaShell.Services.VelaUiHost.InvalidateAllOpenWindowsTheme();
            };

            ISettingsService settingsService = Substitute.For<ISettingsService>();
            var defaults = new AppSettings();
            settingsService.GetSettingsAsync().Returns(_ => Task.FromResult(defaults));
            settingsService.SaveSettingsAsync(Arg.Any<AppSettings>()).Returns(Task.CompletedTask);
            var vm = new SettingsViewModel(settingsService, themeSvc, new LocalizationService());
            // 复现真实场景：SettingsViewModel 是 DI 单例，若切到外观页后再打开 SettingsView，
            // OnBuilt 期间 WindowSession 尚未赋值会导致 OwnerSession 落到 MainSession！
            vm.SelectSection(SettingsSectionKey.Appearance);

            var settingsView = new SettingsView(vm);
            WowUI.Desktop.WowUIDesktopSession? secSession = settingsView.Open(mainSession);
            Assert.IsNotNull(secSession);
            using (secSession)
            {
                using var secScope = secSession.Scheduler.EnterScope();
                settingsView.SelectSection(SettingsSectionKey.Appearance);
                ((UiDispatcher)mainSession.Dispatcher).DrainPending();
                secSession.Scheduler.FlushFrame();
                _ = secSession.RenderFrame(16.0);

                // 1) 点击 7 个圆形主题色块之一
                ushort dotAtom = CssAtomRegistry.Intern("set-accent-dot");
                NodeId firstDot = ViewModelUiHost.NodesAndSelf(secSession.Arena, settingsView.RootNode)
                    .First(id => secSession.Arena.GetClassAtoms(id).Contains(dotAtom));
                LayoutRect dotBox = WowUI.Controls.OverlayPositioner.ComputeNodeViewportRect(secSession.Arena, firstDot);
                secSession.Input.OnPointerDown(dotBox.X + (dotBox.Width * 0.5f), dotBox.Y + (dotBox.Height * 0.5f));
                secSession.Input.OnPointerUp(dotBox.X + (dotBox.Width * 0.5f), dotBox.Y + (dotBox.Height * 0.5f));
                ((UiDispatcher)mainSession.Dispatcher).DrainPending();
                secSession.Scheduler.FlushFrame();
                _ = secSession.RenderFrame(16.0);

                // 2) 点击主题色 ColorPickerField 弹出取色浮层，并点选浮层色块
                ushort triggerAtom = CssAtomRegistry.Intern("vela-color-field");
                NodeId colorTrigger = ViewModelUiHost.NodesAndSelf(secSession.Arena, settingsView.RootNode)
                    .First(id => secSession.Arena.GetClassAtoms(id).Contains(triggerAtom));
                LayoutRect trigBox = WowUI.Controls.OverlayPositioner.ComputeNodeViewportRect(secSession.Arena, colorTrigger);
                secSession.Input.OnPointerDown(trigBox.X + (trigBox.Width * 0.5f), trigBox.Y + (trigBox.Height * 0.5f));
                secSession.Input.OnPointerUp(trigBox.X + (trigBox.Width * 0.5f), trigBox.Y + (trigBox.Height * 0.5f));
                ((UiDispatcher)mainSession.Dispatcher).DrainPending();
                secSession.Scheduler.FlushFrame();
                _ = secSession.RenderFrame(16.0);

                Assert.IsTrue(secSession.Context.Overlays.HasOpenOverlays, "取色浮层应挂载在设置窗口自身 Overlay 上。");
                Assert.IsFalse(mainSession.Context.Overlays.HasOpenOverlays, "取色浮层不得跨窗口挂到主窗口 Overlay 上。");

                ushort swatchAtom = CssAtomRegistry.Intern("vela-color-swatch-btn");
                NodeId popSwatch = ViewModelUiHost.NodesAndSelf(secSession.Arena, secSession.Context.Overlays.OverlayLayerRoot)
                    .First(id => secSession.Arena.GetClassAtoms(id).Contains(swatchAtom));
                LayoutRect popBox = WowUI.Controls.OverlayPositioner.ComputeNodeViewportRect(secSession.Arena, popSwatch);
                secSession.Input.OnPointerDown(popBox.X + (popBox.Width * 0.5f), popBox.Y + (popBox.Height * 0.5f));
                secSession.Input.OnPointerUp(popBox.X + (popBox.Width * 0.5f), popBox.Y + (popBox.Height * 0.5f));
                ((UiDispatcher)mainSession.Dispatcher).DrainPending();
                secSession.Scheduler.FlushFrame();
                _ = secSession.RenderFrame(16.0);
            }
        }
        finally
        {
            VelaShell.Services.VelaUiHost.Detach();
            VelaShell.Services.VelaUiHost.Attach(oldServices, null, null, oldArc, oldTheme);
        }
    }

    private static SettingsViewModel CreateSettingsViewModel()
    {
        ISettingsService settingsService = Substitute.For<ISettingsService>();
        var defaults = new AppSettings();
        settingsService.GetSettingsAsync().Returns(_ => Task.FromResult(defaults));
        settingsService.SaveSettingsAsync(Arg.Any<AppSettings>()).Returns(Task.CompletedTask);

        IThemeService themeService = Substitute.For<IThemeService>();
        themeService.CurrentTheme.Returns(UiThemeCatalog.DefaultDark.Id);

        return new SettingsViewModel(settingsService, themeService, new LocalizationService());
    }
}
