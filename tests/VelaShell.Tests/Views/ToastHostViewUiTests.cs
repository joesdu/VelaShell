using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VelaShell.Core.Models;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

[TestClass]
[TestCategory("ThemeTokens")]
public sealed class ToastHostViewUiTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(ToastHostViewUiTests).Assembly);

    [TestMethod]
    [DataRow("dark")]
    [DataRow("light")]
    public Task CompiledTheme_ProvidesAnOpaqueToastBeforeRuntimeTokensAreApplied(string themeId) =>
        _session.RunOnUiAsync(() => WithThemes(app =>
        {
            UiTheme theme = UiThemeCatalog.Get(themeId);
            app.RequestedThemeVariant = theme.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
            WithToasts((window, view, _) => AssertCard(view, theme));
        }));

    [TestMethod]
    public Task VisibleToasts_FollowEveryTheme_AndCoverUnderlyingContent() =>
        _session.RunOnUiAsync(() => WithThemes(app => WithToasts((window, view, _) =>
        {
            Border[] cards = Cards(view);
            foreach (UiTheme theme in UiThemeCatalog.All)
            {
                app.RequestedThemeVariant = theme.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
                ThemeTokenApplier.Apply(app, theme);
                Pump(window);
                Assert.AreSame(cards[0], Cards(view)[0], "切主题要更新正在显示的气泡。");
                AssertCard(view, theme);

                // 在卡片内边距取像素:底下是密集文字和棋盘图片,不透明底必须完全遮住它们。
                using WriteableBitmap frame = window.CaptureRenderedFrame()
                    ?? throw new AssertFailedException("Skia headless 渲染器没有出帧。");
                foreach (Border card in cards)
                {
                    foreach (double x in new[] { 16d, card.Bounds.Width / 2, card.Bounds.Width - 16 })
                    {
                        Point at = card.TranslatePoint(new Point(x, 3), window)!.Value;
                        Assert.AreEqual(Color.Parse(theme.Palette.BgSurface), Pixel(frame, at),
                            $"{theme.Name}:底下的内容透过了消息卡片。");
                    }
                }
                SaveOptionalFrame(frame, theme.Id);
            }
        })));

    [TestMethod]
    public Task ToastButtons_ReceivePointerClicks_AndLeaveOtherMessagesVisible() =>
        _session.RunOnUiAsync(() => WithToasts((window, view, host) =>
        {
            int actions = 0;
            ToastViewModel actionable = host.Error("Connection lost", "Reconnect", () => actions++);
            Pump(window);
            Border card = Cards(view).Single(c => ReferenceEquals(c.DataContext, actionable));
            Button action = card.GetVisualDescendants().OfType<Button>()
                .Single(b => ReferenceEquals(b.Command, host.InvokeCommand));
            Click(window, action);
            Assert.AreEqual(1, actions);
            Assert.DoesNotContain(actionable, host.Toasts);
            Assert.HasCount(3, host.Toasts);

            Border remaining = Cards(view)[0];
            ToastViewModel dismissed = (ToastViewModel)remaining.DataContext!;
            Button dismiss = remaining.GetVisualDescendants().OfType<Button>()
                .Single(b => ReferenceEquals(b.Command, host.DismissCommand));
            Click(window, dismiss);
            Assert.DoesNotContain(dismissed, host.Toasts);
            Assert.HasCount(2, host.Toasts);
            Assert.IsTrue(view.IsVisible);
        }));

    private static void WithToasts(Action<Window, ToastHostView, ToastHostViewModel> body)
    {
        using ToastHostViewModel host = new((_, _) => new NoTimer());
        host.Info("Upload complete — 文件上传完成");
        host.Warning("Retrying connection — 正在重新连接");
        host.Error("Connection failed — 连接失败\nCheck the server address and try again.", "立即重连", () => { });
        var view = new ToastHostView { DataContext = host };
        var background = new Grid
        {
            Background = new DrawingBrush
            {
                TileMode = TileMode.Tile,
                DestinationRect = new RelativeRect(0, 0, 12, 12, RelativeUnit.Absolute),
                Drawing = new DrawingGroup
                {
                    Children =
                    {
                        new GeometryDrawing { Brush = Brushes.White, Geometry = new RectangleGeometry(new Rect(0, 0, 12, 12)) },
                        new GeometryDrawing { Brush = Brushes.Black, Geometry = new RectangleGeometry(new Rect(0, 0, 6, 6)) },
                        new GeometryDrawing { Brush = Brushes.Black, Geometry = new RectangleGeometry(new Rect(6, 6, 6, 6)) },
                    },
                },
            },
            Children =
            {
                new TextBlock
                {
                    Text = string.Concat(Enumerable.Repeat("server$ status 0123456789 ABCDEFGHIJKLMNOPQRSTUVWXYZ\n", 40)),
                    Foreground = Brushes.Black,
                    FontSize = 16,
                },
                view,
            },
        };
        var window = new Window { Width = 720, Height = 420, Content = background };
        try
        {
            window.Show();
            Pump(window);
            body(window, view, host);
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertCard(ToastHostView view, UiTheme theme)
    {
        Border[] cards = Cards(view);
        Assert.HasCount(3, cards);
        foreach (Border card in cards)
        {
            Assert.IsInstanceOfType<ISolidColorBrush>(card.Background,
                $"{theme.Name}:气泡背景资源缺失,正文会与底下的文字重叠。");
            var fill = (ISolidColorBrush)card.Background!;
            Assert.AreEqual(byte.MaxValue, fill.Color.A);
            Assert.AreEqual(1d, fill.Opacity);
            Assert.AreEqual(Color.Parse(theme.Palette.BgSurface), fill.Color);
            Assert.AreEqual(Color.Parse(theme.Palette.BorderSecondary), ((ISolidColorBrush)card.BorderBrush!).Color);
            Assert.IsGreaterThan(0, card.BoxShadow.Count);
            TextBlock text = card.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Text == ((ToastViewModel)card.DataContext!).Message);
            Assert.AreEqual(Color.Parse(theme.Palette.TextPrimary), ((ISolidColorBrush)text.Foreground!).Color);
            Assert.IsTrue(text.IsEffectivelyVisible);
            Assert.IsTrue(card.GetVisualAncestors().Prepend(card).All(v => v.Opacity == 1),
                "消息卡片不能继承内容区的透明度。");
            Button dismiss = card.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Command is not null && !ReferenceEquals(b.Content, ((ToastViewModel)card.DataContext!).ActionLabel));
            Assert.AreEqual(new Size(22, 22), dismiss.Bounds.Size, "关闭按钮应为 22×22 的紧凑无边框图标钮。");
            if (((ToastViewModel)card.DataContext!).HasAction)
            {
                Button action = card.GetVisualDescendants().OfType<Button>()
                    .Single(b => Equals(b.Content, ((ToastViewModel)card.DataContext!).ActionLabel));
                Assert.AreEqual(24d, action.Bounds.Height, "浮层操作按钮应走 24 高紧凑描边主题。");
                Assert.AreEqual(Color.Parse(theme.Palette.BorderSecondary), ((ISolidColorBrush)action.BorderBrush!).Color,
                    "描边按钮常态应使用柔和的次级边框色。");
            }
        }
    }

    private static Border[] Cards(ToastHostView view) =>
        [.. view.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("toast"))];

    private static void WithThemes(Action<Application> body)
    {
        Application app = Application.Current!;
        ThemeVariant? requested = app.RequestedThemeVariant;
        app.Resources.ThemeDictionaries.TryGetValue(ThemeVariant.Dark, out IThemeVariantProvider? dark);
        app.Resources.ThemeDictionaries.TryGetValue(ThemeVariant.Light, out IThemeVariantProvider? light);
        try
        {
            body(app);
        }
        finally
        {
            Restore(ThemeVariant.Dark, dark);
            Restore(ThemeVariant.Light, light);
            app.RequestedThemeVariant = requested;
        }
        return;

        void Restore(ThemeVariant variant, IThemeVariantProvider? saved)
        {
            if (saved is null)
            {
                app.Resources.ThemeDictionaries.Remove(variant);
            }
            else
            {
                app.Resources.ThemeDictionaries[variant] = saved;
            }
        }
    }

    private static Color Pixel(WriteableBitmap frame, Point at)
    {
        byte[] pixel = new byte[4];
        var pin = GCHandle.Alloc(pixel, GCHandleType.Pinned);
        try
        {
            frame.CopyPixels(new PixelRect((int)at.X, (int)at.Y, 1, 1), pin.AddrOfPinnedObject(), 4, 4);
        }
        finally
        {
            pin.Free();
        }
        return frame.Format == PixelFormat.Rgba8888
            ? new Color(pixel[3], pixel[0], pixel[1], pixel[2])
            : new Color(pixel[3], pixel[2], pixel[1], pixel[0]);
    }

    private static void SaveOptionalFrame(WriteableBitmap frame, string themeId)
    {
        string? directory = Environment.GetEnvironmentVariable("VELASHELL_VISUAL_QA_DIR");
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }
        Directory.CreateDirectory(directory);
        using FileStream file = File.Create(Path.Combine(directory, $"toast-{themeId}.png"));
        frame.Save(file, PngBitmapEncoderOptions.Default);
    }

    private static void Click(Window window, Control control)
    {
        Point at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Pump(window);
    }

    private static void Pump(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private sealed class NoTimer : IDisposable
    {
        public void Dispose() { }
    }
}
