using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using LiveMarkdown.Avalonia;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>
/// 锁住流式 Markdown 每次渲染定稿后的 <c>RenderedTextProjection</c> 属性通知,
/// 使读取正文投影的调用方能观察首次渲染与后续追加;公式配色由渲染后端独立处理。
/// </summary>
[TestClass]
[TestCategory("Plugins")]
public sealed class MarkdownProjectionNotificationTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(
            typeof(MarkdownProjectionNotificationTests).Assembly);

    [TestMethod]
    public void RenderedTextProjection_RaisesPropertyChanged_OnEveryCommittedRender()
    {
        OnUi(async () =>
        {
            MarkdownSetup.EnsureRegistered();
            var text = new ObservableStringBuilder();
            var renderer = new MarkdownRenderer { MarkdownBuilder = text };
            int hits = 0;
            renderer.PropertyChanged += (_, e) =>
            {
                if (e.Property == MarkdownRenderer.RenderedTextProjectionProperty)
                {
                    hits++;
                }
            };

            var window = new Window { Width = 480, Height = 320, Content = renderer };
            window.Show();
            await PumpAsync();
            try
            {
                text.Append("# 标题\n\n正文一段。\n");
                await PumpUntilCommittedAsync(renderer, text);
                Assert.IsGreaterThan(0, hits, "首次渲染定稿后应当有一次投影变更通知。");

                // 流式追加也必须通知正文投影的观察方。
                int afterFirst = hits;
                text.Append("\n$E = mc^2$\n\n又一段。\n");
                await PumpUntilCommittedAsync(renderer, text);
                Assert.IsGreaterThan(
                    afterFirst, hits,
                    "后续追加渲染定稿后应当再发通知,以便观察方读取更新后的正文投影。"
                );
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public void MathRendering_InheritsForeground_OnInitialRenderAndThemeChanges()
    {
        OnUi(async () =>
        {
            MarkdownSetup.EnsureRegistered();
            var text = new ObservableStringBuilder();
            var renderer = new MarkdownRenderer { MarkdownBuilder = text };
            var window = new Window { Width = 480, Height = 320, Content = renderer, RequestedThemeVariant = ThemeVariant.Dark };
            TextElement.SetForeground(renderer, Brushes.White);
            window.Show();
            try
            {
                text.Append("行内 $E=mc^2$。\n\n$$\n\\frac{1}{2}\n$$\n");
                await PumpUntilCommittedAsync(renderer, text);
                await PumpAsync();
                MathPresenter[] Formulas() => [.. renderer.GetLogicalDescendants().OfType<MathPresenter>().Where(p => p.IsRendered)];
                var formulas = Formulas();
                Assert.IsGreaterThanOrEqualTo(2, formulas.Length, "行内与块级公式应生成 MathPresenter,而非退回纯文本。");
                foreach (MathPresenter formula in formulas)
                    Assert.AreEqual(Brushes.White, TextElement.GetForeground(formula.Formula));

                window.RequestedThemeVariant = ThemeVariant.Light;
                TextElement.SetForeground(renderer, Brushes.Black);
                await PumpAsync();
                foreach (MathPresenter formula in formulas)
                    Assert.AreEqual(Brushes.Black, TextElement.GetForeground(formula.Formula), "已有公式应跟随前景色变化。");

                window.RequestedThemeVariant = ThemeVariant.Dark;
                TextElement.SetForeground(renderer, Brushes.White);
                text.Append("\n新增 $a+b$。\n");
                await PumpUntilCommittedAsync(renderer, text);
                await PumpAsync();
                formulas = Formulas();
                Assert.IsGreaterThanOrEqualTo(3, formulas.Length, "流式追加应渲染新公式。");
                foreach (MathPresenter formula in formulas)
                    Assert.AreEqual(Brushes.White, TextElement.GetForeground(formula.Formula));
            }
            finally { window.Close(); }
        });
    }

    /// <summary>渲染是后台解析 + UI 线程提交,跑几拍调度器让它落定。</summary>
    private static Task PumpAsync(int rounds = 60) => HeadlessPump.RunAsync(rounds);

    /// <summary>跑调度器,直到 <paramref name="text"/> 当前这一版渲染定稿(投影的版本追上源);至多 10 秒,没定稿就交给后面的断言去报。</summary>
    /// <remarks>
    /// 不能只泵固定的 60 拍(300 ms):一次渲染要先到线程池上解析、再回 UI 线程提交、再等一次布局才发投影通知,
    /// CI 上几个测试进程抢核时这一趟会超过 300 ms(Windows runner 上偶发「通知没来」)。
    /// 以投影的版本而不是通知的次数为准:上一版迟到的通知不会被算到下一版头上。
    /// </remarks>
    private static async Task PumpUntilCommittedAsync(MarkdownRenderer renderer, ObservableStringBuilder text)
    {
        long deadline = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
        while (renderer.RenderedTextProjection?.SourceVersion != text.Version && Stopwatch.GetTimestamp() < deadline)
        {
            await HeadlessPump.RunAsync(1);
        }
    }

    /// <summary>在 headless UI 线程上跑一段异步测试体(重载选择的坑见 ChatPanelViewUiTests.OnUi)。</summary>
    private static void OnUi(Func<Task> body) =>
        _session.Dispatch(async () =>
        {
            await body();
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();
}
