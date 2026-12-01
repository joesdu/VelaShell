using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VelaShell.Core.Localization;
using VelaShell.Localization;
using VelaShell.Terminal.Rendering;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>
/// 标签页断开覆盖层的按钮必须落在卡片里(#847)。
/// </summary>
/// <remarks>
/// 非错误态(本地 shell 退出、SSH 掉线)的卡片曾写死 <c>Width=340</c>,扣掉左右各 32 的内边距只剩 276,
/// 而「重新连接 / 关闭提示 / 关闭标签页」三颗按钮加两道间距在每种界面语言下都更宽,最右那颗伸出了卡片边框。
/// </remarks>
[TestClass]
[TestCategory("TerminalOverlayUI")]
public sealed class DisconnectOverlayLayoutUiTests
{
    private static HeadlessUnitTestSession _session = null!;
    private static LocalizationService _localization = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(DisconnectOverlayLayoutUiTests).Assembly);
        _localization = new();
        LocalizedStrings.Instance.Attach(_localization);
    }

    [TestMethod]
    [DataRow("zh-CN")]
    [DataRow("zh-TW")]
    [DataRow("en-US")]
    [DataRow("ja-JP")]
    [DataRow("ko-KR")]
    public void LocalShellExitedOverlay_KeepsEveryButtonInsideTheCard(string language)
    {
        OnUi(() =>
        {
            CultureInfo previousCulture = CultureInfo.CurrentCulture;
            CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(language);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            _localization.SetLanguage(language);
            var control = new VelaTerminalControl();
            var tab = new TerminalTabViewModel(control) { LocalShell = new("cmd", "命令提示符 (CMD)", "cmd.exe") };
            var window = new Window { Width = 1100, Height = 600, Content = new TerminalTabView { DataContext = tab } };
            // 无头测试的字体比真实界面字体窄得多(这里三颗按钮合计约 260,用户截图里约 335):放大按钮字号,
            // 模拟真实字形与系统字体缩放下更宽的按钮,让「卡片宽度写死」这类问题不依赖测试机的字体也能暴露出来。
            window.Resources["VelaFontSize12"] = 18d;
            try
            {
                tab.MarkDisconnected();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.IsTrue(tab.ShowDisconnectedOverlay, "前提:断开覆盖层应当显示。");

                Border card = window.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Classes.Contains("dc-card") && b.IsEffectivelyVisible);
                Rect cardRect = BoundsIn(card, window);
                Button[] buttons = [.. card.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible)];
                Assert.IsGreaterThanOrEqualTo(3, buttons.Length, "前提:重新连接 / 关闭提示 / 关闭标签页三颗按钮都在。");
                foreach (Button button in buttons)
                {
                    Rect rect = BoundsIn(button, window);
                    Assert.IsTrue(cardRect.Contains(rect), $"[{language}] 按钮伸出了卡片:button={rect} card={cardRect}");
                }
            }
            finally
            {
                window.Close();
                control.Dispose();
                CultureInfo.CurrentCulture = previousCulture;
                CultureInfo.CurrentUICulture = previousUiCulture;
                _localization.SetLanguage(previousUiCulture.Name);
            }
        });
    }

    private static Rect BoundsIn(Visual visual, Visual root) =>
        new(visual.TranslatePoint(default, root)!.Value, visual.Bounds.Size);

    private static void OnUi(Action action) => _session.Dispatch(action, CancellationToken.None).GetAwaiter().GetResult();
}
