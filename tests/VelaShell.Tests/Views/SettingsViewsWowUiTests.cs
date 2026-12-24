using NSubstitute;
using VelaShell.Core.Data;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Services;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;
using VelaShell.Views.Settings;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Platform.Abstractions;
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
    public void NewSettingsWindow_FirstEscapeClosesWithoutClick() => HeadlessUi.RunOnUi(main =>
    {
        var view = new SettingsView(CreateSettingsViewModel());
        var child = VelaWindowHost.OpenToolWindow(view, "Settings", owner: main.Session);
        Assert.IsNotNull(child);
        child.RenderFrame(16);
        Assert.IsFalse(child.Context.Focus.FocusedNode.IsNone);
        child.Input.OnVirtualKeyDown(VirtualKey.Escape, WowUI.Core.KeyModifiers.None);
        Assert.IsTrue(child.IsClosed || child.Window.IsClosing);
        Assert.IsFalse(main.Session.IsClosed);
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task NewModal_FirstEscapeCancelsWithoutClick(bool prompt) => HeadlessUi.RunOnUiAsync(async main =>
    {
        var dialog = new MessageDialog { ShowInput = prompt };
        var result = VelaWindowHost.ShowModalAsync(dialog, "Message", owner: main.Session);
        var child = dialog.DialogSession;
        Assert.IsNotNull(child);
        main.PumpPending();
        child.RenderFrame(16);
        if (prompt)
        {
            Assert.AreEqual(ElementTag.Input, child.Arena.GetTag(child.Context.Focus.FocusedNode));
        }
        child.Input.OnVirtualKeyDown(VirtualKey.Escape, WowUI.Core.KeyModifiers.None);
        Assert.IsTrue(dialog.IsCompleted);
        var value = await result;
        Assert.AreEqual(false, value);
        Assert.IsFalse(main.Session.IsClosed);
    });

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

        LayoutRect header = Box("set-sidebar-header");
        LayoutRect scroll = Box("set-content-scroll");
        LayoutRect title = Box("set-page-title");
        LayoutRect footer = Box("set-footer");
        Assert.AreEqual(200f, Box("set-sidebar").Width, 1f);
        Assert.AreEqual(48f, header.Height, 1f);
        Assert.AreEqual(header.Y, scroll.Y, 1f);
        Assert.AreEqual(scroll.X + 28f, title.X, 1f);
        Assert.AreEqual(scroll.Y + 24f, title.Y, 1f);
        Assert.AreEqual(scroll.Y + scroll.Height, footer.Y, 1f);
        Assert.AreEqual(52f, footer.Height, 1f);
        Assert.IsGreaterThan(scroll.Height, Box("set-content-body").Height);
    });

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
