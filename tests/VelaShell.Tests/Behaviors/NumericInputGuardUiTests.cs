using NSubstitute;
using ReactiveUI.Primitives;
using VelaShell.Behaviors;
using VelaShell.Core.Data;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Services;
using VelaShell.Localization;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Core;

namespace VelaShell.Tests.Behaviors;

/// <summary>
/// 数字输入框的校验文案、非法字符拦截、失焦空值兜底恢复与设置页覆盖回归测试（WowUI）。
/// </summary>
[TestClass]
[TestCategory("NumericInputGuardUi")]
public sealed class NumericInputGuardUiTests
{
    [ClassInitialize]
    public static void Init(TestContext _) => HeadlessUi.EnsureInitialized();

    [TestMethod]
    public void Bounded_range_hint_reports_the_allowed_range_instead_of_an_exception()
    {
        string hint = NumericInputGuard.Hint(0m, 3600m, "0");

        Assert.IsNotEmpty(hint);
        Assert.DoesNotContain("Exception", hint, StringComparison.Ordinal);
        Assert.Contains("0", hint, StringComparison.Ordinal);
        Assert.Contains("3600", hint, StringComparison.Ordinal);
    }

    [TestMethod]
    public void An_unbounded_box_just_asks_for_a_number()
    {
        string hint = NumericInputGuard.Hint(decimal.MinValue, decimal.MaxValue);

        Assert.DoesNotContain("79228162514264337593543950335", hint, StringComparison.Ordinal);
        Assert.IsNotEmpty(hint);
    }

    [TestMethod]
    public void A_decimal_box_states_its_bounds_the_way_it_shows_them()
    {
        string hint = NumericInputGuard.Hint(0.8m, 2.0m, "0.0");

        Assert.Contains("0.8", hint, StringComparison.Ordinal);
        Assert.Contains("2.0", hint, StringComparison.Ordinal);
    }

    [TestMethod]
    public void IsAllowedTextInput_FiltersLettersAndHonorsDecimalAndNegativeFlags()
    {
        Assert.IsTrue(NumericInputGuard.IsAllowedTextInput("12345", allowDecimal: false, allowNegative: false));
        Assert.IsFalse(NumericInputGuard.IsAllowedTextInput("abc", allowDecimal: true, allowNegative: true));
        Assert.IsFalse(NumericInputGuard.IsAllowedTextInput("12.5", allowDecimal: false, allowNegative: false));
        Assert.IsTrue(NumericInputGuard.IsAllowedTextInput("12.5", allowDecimal: true, allowNegative: false));
        Assert.IsFalse(NumericInputGuard.IsAllowedTextInput("-5", allowDecimal: true, allowNegative: false));
        Assert.IsTrue(NumericInputGuard.IsAllowedTextInput("-5", allowDecimal: true, allowNegative: true));
    }

    [TestMethod]
    public void Leaving_an_emptied_input_restores_the_last_valid_value_and_updates_node_text()
    {
        HeadlessUi.RunOnUi(ui =>
        {
            NodeArena arena = ui.Arena;
            NodeId input = arena.CreateNode(ElementTag.Input, "DelaySeconds");
            arena.SetTabIndex(input, 0);
            arena.SetText(input, "30");
            arena.AppendChild(ui.Session.Context.Root, input);

            decimal? current = 30m;
            using IDisposable guard = NumericInputGuard.Attach(
                arena,
                input,
                minimum: 0m,
                maximum: 3600m,
                getValue: () => current,
                setValue: v => current = v,
                allowDecimal: false,
                allowNegative: false,
                formatString: "0");

            // 模拟按键记录最后有效值，随后清空输入并失焦
            arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, input));
            current = null;
            arena.SetText(input, "");
            arena.DispatchEvent(new RoutedEvent(EventKind.Blur, input, bubbles: false, cancelable: false));

            Assert.AreEqual(30m, current, "失焦后应恢复为上一个有效值。");
            Assert.AreEqual("30", arena.GetText(input), "节点显示文本也应同步恢复。");
        });
    }

    [TestMethod]
    public void Restoring_keeps_subsequent_valid_edits_working_and_clamps_out_of_range_values()
    {
        HeadlessUi.RunOnUi(ui =>
        {
            NodeArena arena = ui.Arena;
            NodeId input = arena.CreateNode(ElementTag.Input, "DelaySeconds");
            arena.SetTabIndex(input, 0);
            arena.SetText(input, "30");
            arena.AppendChild(ui.Session.Context.Root, input);

            decimal? current = 30m;
            using IDisposable guard = NumericInputGuard.Attach(
                arena,
                input,
                minimum: 0m,
                maximum: 3600m,
                getValue: () => current,
                setValue: v => current = v,
                allowDecimal: false,
                allowNegative: false,
                formatString: "0");

            // 清空 → 失焦恢复
            current = null;
            arena.SetText(input, "");
            arena.DispatchEvent(new RoutedEvent(EventKind.Blur, input, bubbles: false, cancelable: false));
            Assert.AreEqual(30m, current);

            // 恢复之后继续输入新有效值仍正常落盘
            current = null;
            arena.SetText(input, "12");
            arena.DispatchEvent(new RoutedEvent(EventKind.Blur, input, bubbles: false, cancelable: false));
            Assert.AreEqual(12m, current);

            // 超出上界时在失焦时夹紧到上界
            current = 9999m;
            arena.DispatchEvent(new RoutedEvent(EventKind.Blur, input, bubbles: false, cancelable: false));
            Assert.AreEqual(3600m, current);
        });
    }

    [TestMethod]
    public void Typing_letters_is_blocked_before_reaching_the_control()
    {
        HeadlessUi.RunOnUi(ui =>
        {
            NodeArena arena = ui.Arena;
            NodeId input = arena.CreateNode(ElementTag.Input, "Port");
            arena.SetTabIndex(input, 0);
            arena.SetText(input, "22");
            arena.AppendChild(ui.Session.Context.Root, input);

            decimal? current = 22m;
            using IDisposable guard = NumericInputGuard.Attach(
                arena,
                input,
                minimum: 1m,
                maximum: 65535m,
                getValue: () => current,
                setValue: v => current = v,
                allowDecimal: false,
                allowNegative: false,
                formatString: "0");

            var letters = new RoutedEvent(EventKind.TextInput, input)
            {
                Text = "abc",
                IsIncrementalTextInput = true,
            };
            arena.DispatchEvent(letters);
            Assert.IsTrue(letters.IsDefaultPrevented, "字母增量输入应被拦截。");
            Assert.AreEqual(22m, current);

            var digits = new RoutedEvent(EventKind.TextInput, input)
            {
                Text = "80",
                IsIncrementalTextInput = true,
            };
            arena.DispatchEvent(digits);
            Assert.IsFalse(digits.IsDefaultPrevented, "合法数字输入应放行。");
        });
    }

    /// <summary>
    /// 设置窗口各分区逐页挂载并渲染，确认全部数值输入字段在开启依赖开关后都能正常挂载与排布。
    /// </summary>
    [TestMethod]
    public Task Every_settings_page_mounts_its_numeric_and_text_inputs_cleanly() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        ISettingsService settings = Substitute.For<ISettingsService>();
        IThemeService theme = Substitute.For<IThemeService>();
        settings.GetSettingsAsync().Returns(new AppSettings());
        var viewModel = new SettingsViewModel(settings, theme);
        await viewModel.LoadCommand.Execute().FirstAsync();

        viewModel.General.AutoReconnect = true;
        viewModel.General.SessionLogging = true;
        viewModel.Transfer.BandwidthLimitEnabled = true;
        viewModel.Transfer.TransferLogging = true;
        viewModel.ProxyTypeIndex = 2;

        var view = new SettingsView(viewModel);
        ui.Mount(view);

        int inputNodesSeen = 0;
        foreach (SettingsSectionKey key in Enum.GetValues<SettingsSectionKey>())
        {
            view.SelectSection(key);
            XTestWire.PumpUi();
            _ = ui.RenderFrame();
            inputNodesSeen += CountNodesByTag(ui.Arena, view.RootNode, ElementTag.Input);
        }

        Assert.IsGreaterThanOrEqualTo(15, inputNodesSeen,
            $"设置窗口逐页扫到的输入节点仅 {inputNodesSeen} 个，低于预期。");
    });

    private static int CountNodesByTag(NodeArena arena, NodeId root, ElementTag tag)
    {
        if (root.IsNone || !arena.IsAlive(root))
        {
            return 0;
        }
        int count = arena.GetTag(root) == tag ? 1 : 0;
        NodeId child = arena.GetTopology(root).FirstChild;
        while (!child.IsNone && arena.IsAlive(child))
        {
            count += CountNodesByTag(arena, child, tag);
            child = arena.GetTopology(child).NextSibling;
        }
        return count;
    }
}
