using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VelaShell.Core.Models;
using VelaShell.Services;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>
/// 对话框动作按钮的统一视觉方案:主操作 = 强调药丸(VelaAccentPillButtonTheme),
/// 次操作 = 描边按钮(VelaOutlineButtonTheme)。见 DESIGN.md 的 Buttons 一节。
/// </summary>
/// <remarks>
/// 起因是"选择要上传的文件与文件夹"对话框:确认按钮虽然挂了药丸主题却没拿到强调色前景,
/// 取消按钮干脆是 Fluent 默认外观 —— 同一个「上传」动作在文件浏览器工具条和这个对话框里
/// 长成了两个样子。这里钉住的是【方案本身】(挂对主题、拿到对的前景),不钉具体像素:
/// 尺寸是照观感调的,该由眼睛拍板。
/// </remarks>
[TestClass]
[TestCategory("DialogButtonStyle")]
public class DialogButtonStyleTests
{
    private static HeadlessUnitTestSession _session = null!;

    // 共用全程序集的宿主(见 VelaHeadlessApp):不能各起各的 App。
    [ClassInitialize]
    public static void Init(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(DialogButtonStyleTests).Assembly);

    [TestMethod]
    public void AccentPillTheme_PaintsItsContentInAccent()
    {
        OnUi(() =>
        {
            // 药丸主题自带强调色前景,调用处不必逐个元素重复写 Foreground ——
            // 少写一处就少一处漏写(上传对话框的确认按钮当初漏的就是它)。
            var button = new Button { Theme = Theme("VelaAccentPillButtonTheme") };
            var label = new TextBlock { Text = "上传" };
            button.Content = new StackPanel { Children = { label } };
            var window = new Window { Content = button };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                Assert.AreEqual(Brush("VelaAccent"), button.Foreground);
                // 内容里的文字靠继承拿到同一支画刷,不写 Foreground 也不会退回默认文字色。
                Assert.AreEqual(Brush("VelaAccent"), label.Foreground);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public void UploadDialog_UsesSharedActionButtonThemes()
    {
        OnUi(() =>
        {
            // loadInitial: false —— 不去真读磁盘,本组只关心按钮长什么样。
            var window = new LocalPathPickerDialog(new LocalFilePaneViewModel(new TransferOptions()), loadInitial: false);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                Button confirm = ButtonNamed(window, "ConfirmButton");
                Assert.AreEqual(Theme("VelaAccentPillButtonTheme"), confirm.Theme, "上传按钮没走强调药丸方案");

                // 没选中任何条目时确认按钮是禁用的(前景走 VelaTextMuted),放开才看得到强调色。
                confirm.IsEnabled = true;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(Brush("VelaAccent"), confirm.Foreground);

                // 取消:与确认同处一条动作条,必须是描边次操作,而不是 Fluent 默认按钮
                // (默认按钮是实底灰,和旁边透明的药丸完全不是一套东西)。
                Button cancel = SiblingButtons(confirm).Single(b => b != confirm);
                Assert.AreEqual(Theme("VelaOutlineButtonTheme"), cancel.Theme, "取消按钮没走描边方案");

                // 两个按钮等高,否则一条动作条上高低不齐。
                Assert.AreEqual(confirm.Bounds.Height, cancel.Bounds.Height);
                foreach (Button action in new[] { confirm, cancel })
                {
                    Border outline = action.GetVisualDescendants().OfType<Border>()
                        .First(b => b.TemplatedParent == action);
                    Assert.AreEqual(new CornerRadius(3), outline.CornerRadius,
                        "确认和取消都应是圆角 3 的矩形，而不是两端半圆的药丸");
                    Assert.AreEqual(new Thickness(1), outline.BorderThickness);
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>确认按钮带 upload 图标:与文件浏览器工具条上的「上传」是同一个图标。</summary>
    [TestMethod]
    public void UploadDialog_ConfirmButtonCarriesUploadIcon()
    {
        OnUi(() =>
        {
            // loadInitial: false —— 不去真读磁盘,本组只关心按钮长什么样。
            var window = new LocalPathPickerDialog(new LocalFilePaneViewModel(new TransferOptions()), loadInitial: false);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                Assert.IsNotEmpty(
                    ButtonNamed(window, "ConfirmButton").GetVisualDescendants()
                        .OfType<Control>()
                        .Where(c => c.GetType().Name == "LucideIcon")
                        .ToList(),
                    "上传按钮少了 upload 图标"
                );
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// agent 签名确认框:动作按钮走共享主题;「拒绝」同时是默认键与取消键,且一弹出就拿到焦点。
    /// </summary>
    /// <remarks>
    /// 这个窗口会在用户正往终端里打字时弹出来 —— 顺手的一个回车、一个 Esc 只能落在拒绝上,
    /// 绝不能替用户批准一次签名。
    /// </remarks>
    [TestMethod]
    public void AgentSignPrompt_DenyIsTheDefaultAndCancel_AndButtonsUseSharedThemes()
    {
        OnUi(() =>
        {
            var window = new AgentSignPromptView
            {
                DataContext = new AgentSignPromptViewModel(new Core.Ssh.AgentSignRequest(
                    "ops@10.0.0.3:22", "ssh-ed25519", "SHA256:abc", "C:/keys/id", TimeSpan.FromSeconds(60)))
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                Button deny = ButtonNamed(window, "DenyButton");
                Button once = ButtonNamed(window, "AllowOnceButton");
                Button session = ButtonNamed(window, "AllowForSessionButton");

                Assert.IsTrue(deny.IsDefault, "回车必须落在拒绝上");
                Assert.IsTrue(deny.IsCancel, "Esc 必须落在拒绝上");
                Assert.IsFalse(once.IsDefault || session.IsDefault, "任何「允许」都不能是默认键");
                Assert.IsTrue(deny.IsFocused, "弹出时焦点应当在拒绝上");

                Assert.AreEqual(Theme("VelaAccentPillButtonTheme"), once.Theme);
                Assert.AreEqual(Theme("VelaOutlineButtonTheme"), deny.Theme);
                Assert.AreEqual(Theme("VelaOutlineButtonTheme"), session.Theme);
                Assert.AreEqual(once.Bounds.Height, deny.Bounds.Height, "同一条动作条上的按钮要等高");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public void SharedButtonThemes_UseRestrainedBordersCompactHeightsAndGhostChrome()
    {
        OnUi(() =>
        {
            var outline = new Button { Content = "取消", Theme = Theme("VelaOutlineButtonTheme") };
            var compactOutline = new Button { Content = "立即重连", Theme = Theme("VelaOutlineCompactButtonTheme") };
            var compactDanger = new Button { Content = "停止", Theme = Theme("VelaDangerCompactButtonTheme") };
            var compactPrimary = new Button { Content = "批准", Theme = Theme("VelaAccentPillCompactButtonTheme") };
            var ghost = new Button { Content = "×", Theme = Theme("VelaGhostIconButtonTheme") };

            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(16),
                VerticalAlignment = VerticalAlignment.Center,
                Children = { compactPrimary, compactOutline, compactDanger, outline, ghost }
            };
            var card = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10),
                Child = panel
            };
            card[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("VelaBgSurface");
            card[!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("VelaBorderSecondary");

            var window = new Window { Width = 420, Height = 120, Content = card };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                Assert.AreEqual(Brushes.Transparent, compactPrimary.BorderBrush,
                    "主操作药丸常态不画多余外框,仅键盘焦点显露强调描边");
                Assert.AreEqual(Brush("VelaBorderSecondary"), outline.BorderBrush,
                    "描边按钮常态应使用柔和的次级边框色而非正文弱化色");
                Assert.AreEqual(28d, outline.Bounds.Height);
                Assert.AreEqual(24d, compactPrimary.Bounds.Height);
                Assert.AreEqual(24d, compactOutline.Bounds.Height);
                Assert.AreEqual(24d, compactDanger.Bounds.Height);
                Assert.AreEqual(Brush("VelaError"), compactDanger.Foreground);
                Assert.AreEqual(Brush("VelaBorderSecondary"), compactDanger.BorderBrush,
                    "危险按钮常态保持柔和描边,悬停时再亮起红底与红框");
                Assert.AreEqual(new Size(22, 22), ghost.Bounds.Size);
                Assert.AreEqual(Brushes.Transparent, ghost.Background);
                Assert.AreEqual(Brushes.Transparent, ghost.BorderBrush);

                string? qaDir = Environment.GetEnvironmentVariable("VELASHELL_VISUAL_QA_DIR");
                if (!string.IsNullOrWhiteSpace(qaDir))
                {
                    Directory.CreateDirectory(qaDir);
                    Application app = Application.Current!;
                    ThemeVariant? saved = app.RequestedThemeVariant;
                    try
                    {
                        foreach (string id in new[] { "dark", "light" })
                        {
                            UiTheme theme = UiThemeCatalog.Get(id);
                            app.RequestedThemeVariant = theme.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
                            ThemeTokenApplier.Apply(app, theme);
                            Dispatcher.UIThread.RunJobs();
                            window.UpdateLayout();
                            using WriteableBitmap? frame = window.CaptureRenderedFrame();
                            if (frame is not null)
                            {
                                using FileStream fs = File.Create(Path.Combine(qaDir, $"button-gallery-{id}.png"));
                                frame.Save(fs, PngBitmapEncoderOptions.Default);
                            }
                        }
                    }
                    finally
                    {
                        app.RequestedThemeVariant = saved;
                        ThemeTokenApplier.Apply(app, UiThemeCatalog.DefaultDark);
                    }
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static Button ButtonNamed(Window window, string name) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);

    private static IEnumerable<Button> SiblingButtons(Button button) =>
        button.GetVisualAncestors()
              .OfType<StackPanel>()
              .First()
              .GetVisualDescendants()
              .OfType<Button>();

    private static ControlTheme Theme(string key) =>
        Application.Current!.TryGetResource(key, null, out object? value) && value is ControlTheme theme
            ? theme
            : throw new AssertFailedException($"按钮主题 {key} 不存在");

    private static IBrush Brush(string key) =>
        Application.Current!.TryGetResource(key, ThemeVariant.Dark, out object? value) && value is IBrush brush
            ? brush
            : throw new AssertFailedException($"画刷令牌 {key} 不存在");

    private static void OnUi(Action body) =>
        _session.Dispatch(
            () =>
            {
                body();
                return Task.CompletedTask;
            },
            CancellationToken.None
        ).GetAwaiter().GetResult();
}
