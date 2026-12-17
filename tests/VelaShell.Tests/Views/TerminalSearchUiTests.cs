using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using VelaShell.Core.Localization;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Terminal;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

[TestClass]
[TestCategory("Search")]
public sealed class TerminalSearchUiTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TerminalSearchUiTests).Assembly);
        LocalizedStrings.Instance.Attach(new LocalizationService());
    }

    private static (Window Window, TerminalTabView View, VelaTerminalControl Control) CreateHarness(int rows = 6, int cols = 40)
    {
        var control = new VelaTerminalControl();
        control.Resize(cols, rows);
        var vm = new TerminalTabViewModel(control);
        var view = new TerminalTabView { DataContext = vm };
        var window = new Window
        {
            Width = 800,
            Height = 400,
            Content = view
        };
        window.Show();
        window.UpdateLayout();
        return (window, view, control);
    }

    private static void FeedLines(VelaTerminalControl control, int count, Func<int, string> textForLine)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                sb.Append("\r\n");
            }
            sb.Append(textForLine(i));
        }
        control.Feed(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    [TestMethod]
    public Task OpenSearch_StartsFromCurrentViewport_DoesNotJumpBackToRowZero() =>
        _session.RunOnUiAsync(() =>
        {
            (Window win, TerminalTabView view, VelaTerminalControl ctrl) = CreateHarness();
            try
            {
                // 按布局后的真实行数构造 4 屏历史:首屏(row 0)、中段(row rows)、末屏(row total - 2)各一处命中。
                int rows = ctrl.Rows;
                int total = rows * 4;
                int midRow = rows;
                int bottomRow = total - 2;
                FeedLines(ctrl, total, i => i == 0 || i == midRow || i == bottomRow ? $"row-{i} needle" : $"row-{i} filler");
                ctrl.ScrollOffset = 0;
                Assert.IsGreaterThan(midRow, ctrl.ViewportTopRow, "前提:当前视口顶行应在中段命中之后");
                int offsetBefore = ctrl.ScrollOffset;

                TextBox box = view.FindControl<TextBox>("SearchBox")!;
                TextBlock count = view.FindControl<TextBlock>("SearchCount")!;
                TextBlock wrapNotice = view.FindControl<TextBlock>("SearchWrapNotice")!;

                view.OpenSearch();
                box.Text = "needle";
                view.RunSearchForTest(jumpToHit: true);

                // 应从当前视口命中第 3/3 处(bottomRow),且因为已在视口内,绝不强行滚动视口!
                Assert.AreEqual("3/3", count.Text);
                Assert.AreEqual(offsetBefore, ctrl.ScrollOffset, "命中已在当前视口内时不应强行滚动视口");
                Assert.IsFalse(wrapNotice.IsVisible);

                // 再按下一处:到达末尾回绕到第 1/3 处(row 0),并显示回绕提示!
                view.MoveHitForTest(+1);
                Assert.AreEqual("1/3", count.Text);
                Assert.IsTrue(wrapNotice.IsVisible);
                Assert.AreEqual(Strings.Get("Term_SearchWrappedTop"), wrapNotice.Text);
            }
            finally
            {
                win.Close();
            }
        });

    [TestMethod]
    public Task IncrementalTyping_KeepsViewportAnchorWithoutDriftingToTop() =>
        _session.RunOnUiAsync(() =>
        {
            (Window win, TerminalTabView view, VelaTerminalControl ctrl) = CreateHarness();
            try
            {
                int rows = ctrl.Rows;
                int total = rows * 4;
                int bottomRow = total - 2;
                FeedLines(ctrl, total, i => i == 1
                    ? "err_old"
                    : i == 2
                        ? "err_timeout_early"
                        : i == bottomRow
                            ? "err_timeout_here"
                            : $"line-{i}");
                ctrl.ScrollOffset = 0;

                TextBox box = view.FindControl<TextBox>("SearchBox")!;
                TextBlock count = view.FindControl<TextBlock>("SearchCount")!;

                view.OpenSearch();
                box.Text = "err_old";
                view.RunSearchForTest(jumpToHit: true);
                Assert.AreEqual("1/1", count.Text);

                // 紧接着改为 "err_timeout":锚点仍在原底部视口,应命中最底部的第 2/2 处!
                box.Text = "err_timeout";
                view.RunSearchForTest(jumpToHit: true);
                Assert.AreEqual("2/2", count.Text);
            }
            finally
            {
                win.Close();
            }
        });

    [TestMethod]
    public Task OpenSearch_PrefillsSingleLineSelection_AndSupportsCaseWholeWordRegex() =>
        _session.RunOnUiAsync(() =>
        {
            (Window win, TerminalTabView view, VelaTerminalControl ctrl) = CreateHarness(rows: 6, cols: 40);
            try
            {
                FeedLines(ctrl, 4, i => i switch
                {
                    0 => "token TOKEN token_extra",
                    1 => "code 404 and 503",
                    _ => $"row-{i}"
                });

                // 先选中第 0 行上的 "TOKEN"(列 6..11)
                ctrl.ShowHit(new BufferSearchHit(0, 6, 5));

                TextBox box = view.FindControl<TextBox>("SearchBox")!;
                TextBlock count = view.FindControl<TextBlock>("SearchCount")!;
                ToggleButton caseToggle = view.FindControl<ToggleButton>("SearchCaseToggle")!;
                ToggleButton wordToggle = view.FindControl<ToggleButton>("SearchWholeWordToggle")!;
                ToggleButton regexToggle = view.FindControl<ToggleButton>("SearchRegexToggle")!;

                view.OpenSearch();
                Assert.AreEqual("TOKEN", box.Text, "Ctrl+F 应自动预填终端中的单行选区");
                Assert.AreEqual("1/3", count.Text);

                // 打开区分大小写:只剩 1 处 "TOKEN"
                caseToggle.IsChecked = true;
                Assert.AreEqual("1/1", count.Text);

                // 关闭大小写、开启全字匹配:命中 "token" 与 "TOKEN",跳过 "token_extra"
                caseToggle.IsChecked = false;
                wordToggle.IsChecked = true;
                Assert.AreEqual("1/2", count.Text);

                // 开启正则 + 非法表达式提示
                wordToggle.IsChecked = false;
                regexToggle.IsChecked = true;
                box.Text = @"\d{3}";
                view.RunSearchForTest(jumpToHit: true);
                Assert.AreEqual("1/2", count.Text);

                box.Text = "[invalid(";
                view.RunSearchForTest(jumpToHit: true);
                Assert.AreEqual(Strings.Get("Term_SearchInvalidRegex"), count.Text);
                Assert.IsTrue(count.Classes.Contains("error"));
            }
            finally
            {
                win.Close();
            }
        });

    [TestMethod]
    public Task LiveOutputRefresh_UpdatesCountWithoutForcingViewportScroll() =>
        _session.RunOnUiAsync(() =>
        {
            (Window win, TerminalTabView view, VelaTerminalControl ctrl) = CreateHarness();
            try
            {
                int rows = ctrl.Rows;
                int total = rows * 3;
                int bottomRow = total - 2;
                FeedLines(ctrl, total, i => i == 2 || i == bottomRow ? $"hit-{i}" : $"filler-{i}");
                TextBox box = view.FindControl<TextBox>("SearchBox")!;
                TextBlock count = view.FindControl<TextBlock>("SearchCount")!;

                view.OpenSearch();
                box.Text = "hit-";
                view.RunSearchForTest(jumpToHit: true);
                Assert.AreEqual("2/2", count.Text);
                // 导航到第 1 处(第 2 行,在历史里)
                view.MoveHitForTest(+1);
                Assert.AreEqual("1/2", count.Text);
                int scrollBeforeOutput = ctrl.ScrollOffset;
                Assert.IsGreaterThan(0, scrollBeforeOutput);

                // 模拟后台追加新输出含第 3 处命中,调用非跳转刷新:计数涨为 1/3,不把用户拉离历史视口!
                ctrl.Feed(Encoding.UTF8.GetBytes("\r\nhit-new"));
                view.RunSearchForTest(jumpToHit: false);
                Assert.AreEqual("1/3", count.Text);
                Assert.IsGreaterThan(0, ctrl.ScrollOffset);
            }
            finally
            {
                win.Close();
            }
        });

    [TestMethod]
    public Task F3AndShiftF3_NavigateMatchesWhileSearchBarIsOpen() =>
        _session.RunOnUiAsync(() =>
        {
            (Window win, TerminalTabView view, VelaTerminalControl ctrl) = CreateHarness(rows: 6, cols: 40);
            try
            {
                FeedLines(ctrl, 5, i => $"alpha-{i}");
                TextBox box = view.FindControl<TextBox>("SearchBox")!;
                TextBlock count = view.FindControl<TextBlock>("SearchCount")!;

                view.OpenSearch();
                box.Text = "alpha";
                view.RunSearchForTest(jumpToHit: true);
                Assert.AreEqual("1/5", count.Text);

                box.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.F3,
                    KeyModifiers = KeyModifiers.None,
                    Source = box
                });
                Assert.AreEqual("2/5", count.Text);

                box.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.F3,
                    KeyModifiers = KeyModifiers.Shift,
                    Source = box
                });
                Assert.AreEqual("1/5", count.Text);
            }
            finally
            {
                win.Close();
            }
        });
}
