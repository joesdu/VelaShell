using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using LiveMarkdown.Avalonia;
using VelaShell.Core.Models;
using VelaShell.Controls;
using VelaShell.Services;
using VelaShell.Services.Plugins;
using VelaShell.Tests.TestSupport;

namespace VelaShell.Tests.Views;

[TestClass]
public sealed class TextSelectionContrastUiTests
{
    private static HeadlessUnitTestSession Session => HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TextSelectionContrastUiTests).Assembly);

    public static IEnumerable<object[]> Themes => UiThemeCatalog.All.Select(theme => new object[] { theme.Id });

    [TestMethod]
    [DynamicData(nameof(Themes))]
    public Task StandardInputsAndTemplateInputsUseThePairedColors(string themeId) => Session.RunOnUiAsync(() =>
    {
        using var theme = new ThemeScope(themeId);
        var input = new TextBox { Text = "filename中文.txt" };
        var derived = new DerivedInput { Text = "abcdef" };
        var readOnly = new TextBox { Text = "read only", IsReadOnly = true };
        var selectable = new SelectableTextBlock { Text = "selectable" };
        var number = new NumericUpDown { Value = 12345 };
        var panel = new StackPanel();
        panel.Children.AddRange([input, derived, readOnly, number, selectable]);
        var window = new Window { Content = panel, Width = 500, Height = 300 };
        try
        {
            window.Show();
            window.UpdateLayout();
            TextBox inner = number.GetVisualDescendants().OfType<TextBox>().Single();
            foreach (TextBox textBox in new[] { input, derived, readOnly, inner })
            {
                textBox.Focus();
                textBox.SelectAll();
                Dispatcher.UIThread.RunJobs();
                TextPresenter presenter = textBox.GetVisualDescendants().OfType<TextPresenter>().Single();
                Assert.IsTrue(TextSelectionContrast.Ratio(ColorOf(presenter.SelectionForegroundBrush), ColorOf(presenter.SelectionBrush)) >= 7,
                    $"{themeId} / {textBox.GetType().Name}");
                Assert.AreEqual(Resolve("VelaTextSelectionBackground"), ColorOf(presenter.SelectionBrush));
                Assert.AreEqual(Resolve("VelaTextSelectionForeground"), ColorOf(presenter.SelectionForegroundBrush));
            }
            Assert.IsTrue(TextSelectionContrast.Ratio(ColorOf(selectable.SelectionForegroundBrush), ColorOf(selectable.SelectionBrush)) >= 7);
        }
        finally { window.Close(); }
    });

    [TestMethod]
    [DataRow("dark", 1.0), DataRow("dark", 1.5), DataRow("dark", 2.0)]
    [DataRow("light", 1.0), DataRow("light", 1.5), DataRow("light", 2.0)]
    public Task RenameSelectionRendersThePairAtDisplayScales(string themeId, double scale) => Session.RunOnUiAsync(() =>
    {
        using var theme = new ThemeScope(themeId);
        var editor = new InlineFileNameEditor { FileName = "filename中文.txt", Margin = new Thickness(20) };
        var window = new Window { Content = editor, Width = 400, Height = 100 };
        try
        {
            window.Show(); window.SetRenderScaling(scale);
            editor.BeginEdit((_, _) => throw new AssertFailedException("选区测试不能提交文件名。"));
            window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            TextPresenter presenter = editor.Input.GetVisualDescendants().OfType<TextPresenter>().Single();
            uint foreground = ColorOf(presenter.SelectionForegroundBrush), background = ColorOf(presenter.SelectionBrush);
            Assert.IsTrue(TextSelectionContrast.Ratio(foreground, background) >= 7);
            Assert.AreEqual(scale, window.RenderScaling);
            using WriteableBitmap bitmap = window.CaptureRenderedFrame() ?? throw new AssertFailedException("未取得 Skia 帧。");
            int bytes = bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
            IntPtr buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(bytes);
            try
            {
                bitmap.CopyPixels(new PixelRect(bitmap.PixelSize), buffer, bytes, bitmap.PixelSize.Width * 4);
                var pixels = new int[bytes / 4];
                System.Runtime.InteropServices.Marshal.Copy(buffer, pixels, 0, pixels.Length);
                if (bitmap.Format == Avalonia.Platform.PixelFormat.Rgba8888)
                    for (int index = 0; index < pixels.Length; index++)
                    {
                        uint pixel = (uint)pixels[index];
                        pixels[index] = (int)((pixel & 0xff00ff00) | ((pixel & 255) << 16) | ((pixel >> 16) & 255));
                    }
                Assert.IsTrue(pixels.Count(pixel => (uint)pixel == background) > 20, "选区底必须实际绘制。");
                Assert.IsTrue(pixels.Count(pixel => Near((uint)pixel, foreground)) > 5, "选中文字必须用配对前景绘制。");
            }
            finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer); }
            if (Environment.GetEnvironmentVariable("VELASHELL_UI_ARTIFACTS") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                bitmap.Save(Path.Combine(directory, $"selection-{themeId}-{scale * 100:0}.png"), PngBitmapEncoderOptions.Default);
            }
            editor.CancelEdit();
        }
        finally { window.Close(); }
    });

    [TestMethod]
    public Task DynamicPopupAndIsolatedHostStyleFollowThemeChanges() => Session.RunOnUiAsync(() =>
    {
        using var theme = new ThemeScope("dark");
        _ = System.Reflection.Assembly.Load("VelaShell.PluginHost");
        var window = new Window { Width = 400, Height = 150 };
        window.Styles.Add(new StyleInclude(new Uri("avares://VelaShell.PluginHost/"))
        {
            Source = new Uri("avares://VelaShell.PluginHost/Themes/TextSelectionStyles.axaml")
        });
        var anchor = new Button { Content = "anchor" };
        var panel = new StackPanel { Children = { anchor } };
        window.Content = panel;
        var input = new TextBox { Text = "dynamic popup" };
        var popup = new Popup { PlacementTarget = anchor, Child = input };
        try
        {
            window.Show();
            panel.Children.Add(popup);
            popup.Open(); Dispatcher.UIThread.RunJobs();
            foreach (string id in new[] { "dark", "light", "nord" })
            {
                UiTheme selected = UiThemeCatalog.Get(id);
                ThemeTokenApplier.Apply(Application.Current!, selected);
                Application.Current!.RequestedThemeVariant = selected.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
                input.Focus(); input.SelectAll(); Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(Resolve("VelaTextSelectionBackground"), ColorOf(input.SelectionBrush));
                Assert.AreEqual(Resolve("VelaTextSelectionForeground"), ColorOf(input.SelectionForegroundBrush));
                Assert.IsTrue(TextSelectionContrast.Ratio(ColorOf(input.SelectionForegroundBrush), ColorOf(input.SelectionBrush)) >= 7);
            }
        }
        finally { popup.Close(); window.Close(); }
    });

    [TestMethod]
    public Task CustomAccentPreviewResetAndPluginSnapshotStayPaired() => Session.RunOnUiAsync(async () =>
    {
        using var theme = new ThemeScope("tokyo-night");
        var input = new TextBox { Text = "selected" };
        var window = new Window { Content = input, Width = 400, Height = 150 };
        try
        {
            window.Show(); input.Focus(); input.SelectAll();
            uint original = ColorOf(input.SelectionBrush);
            foreach (Color accent in new[] { Color.FromRgb(0, 120, 215), Colors.White, Colors.Black, Colors.Gray })
            {
                ThemeTokenApplier.Apply(Application.Current!, UiThemeCatalog.Get("tokyo-night"), accent);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(TextSelectionContrast.Ratio(ColorOf(input.SelectionForegroundBrush), ColorOf(input.SelectionBrush)) >= 7);
                IReadOnlyList<VelaShell.PluginSdk.Rpc.ThemeTokenDto> snapshot = await PluginThemeTokens.CollectAsync();
                Assert.IsTrue(snapshot.Any(token => token.Key == "VelaTextSelectionBackground"));
                Assert.IsTrue(snapshot.Any(token => token.Key == "VelaTextSelectionForeground"));
            }
            ThemeTokenApplier.Apply(Application.Current!, UiThemeCatalog.Get("tokyo-night"));
            Assert.AreEqual(original, ColorOf(input.SelectionBrush));
        }
        finally { window.Close(); }
    });

    [TestMethod]
    public Task EditorKeepsReadableSyntaxAndAdjustsCollisionsAfterLateHighlighter() => Session.RunOnUiAsync(() =>
    {
        using var theme = new ThemeScope("dark");
        var editor = new TextEditor { Text = "abc中文" };
        var window = new Window { Content = editor, Width = 500, Height = 200 };
        try
        {
            window.Show(); window.UpdateLayout();
            uint safe = 0xffffffff;
            uint unsafeColor = Resolve("VelaTextSelectionBackground");
            editor.TextArea.TextView.LineTransformers.Add(new SplitColorizer(safe, unsafeColor));
            editor.Select(0, editor.Text.Length);
            editor.TextArea.TextView.EnsureVisualLines();
            uint[] selected = editor.TextArea.TextView.VisualLines.SelectMany(line => line.Elements)
                .Where(element => element.DocumentLength > 0).Select(element => ColorOf(element.TextRunProperties.ForegroundBrush)).ToArray();
            Assert.Contains(safe, selected);
            Assert.DoesNotContain(unsafeColor, selected);
            Assert.IsTrue(selected.All(color => TextSelectionContrast.Ratio(color, unsafeColor) >= 4.5));
            Assert.AreEqual("abc中文", editor.SelectedText);
            ThemeTokenApplier.Apply(Application.Current!, UiThemeCatalog.Get("light"));
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs(); editor.TextArea.TextView.EnsureVisualLines();
            uint lightBackground = ColorOf(editor.TextArea.SelectionBrush);
            Assert.IsNull(editor.TextArea.SelectionForeground);
            Assert.IsTrue(editor.TextArea.TextView.VisualLines.SelectMany(line => line.Elements)
                .Where(element => element.DocumentLength > 0)
                .All(element => TextSelectionContrast.Ratio(ColorOf(element.TextRunProperties.ForegroundBrush), lightBackground) >= 4.5));
            editor.Select(0, 0);
            editor.TextArea.TextView.EnsureVisualLines();
            Assert.IsTrue(editor.TextArea.TextView.VisualLines.SelectMany(line => line.Elements)
                .Any(element => ColorOf(element.TextRunProperties.ForegroundBrush) == unsafeColor));
        }
        finally { window.Close(); }
    });

    [TestMethod]
    public Task MarkdownSelectionUsesRangeOverridesWithoutChangingSyntaxOrCopyText() => Session.RunOnUiAsync(() =>
    {
        using var theme = new ThemeScope("dark");
        var safe = new SolidColorBrush(Colors.White);
        var collision = new SolidColorBrush(Color.FromUInt32(Resolve("VelaTextSelectionBackground")));
        var first = new Run("abc") { Foreground = safe };
        var second = new Run("中文") { Foreground = collision };
        var block = new MarkdownTextBlock();
        block.Inlines!.Add(first); block.Inlines.Add(second);
        var window = new Window { Content = block, Width = 500, Height = 200 };
        try
        {
            window.Show(); window.UpdateLayout();
            block.SelectionStart = 0; block.SelectionEnd = 5;
            Dispatcher.UIThread.RunJobs();
            Assert.IsNull(block.SelectionForegroundBrush);
            Assert.AreEqual("abc中文", block.ActualSelectedText);
            Assert.AreSame(safe, first.Foreground);
            Assert.AreSame(collision, second.Foreground);
            TextHighlight highlight = block.Highlights.Values.Single(value => value.Name.StartsWith("VelaSelectionForeground_", StringComparison.Ordinal));
            Assert.AreEqual(new TextHighlightRange(3, 2), highlight.Ranges.Single());
            Assert.IsTrue(block.HighlightStyles!.TryGetValue(highlight.Name, out TextHighlightStyle? style));
            Assert.IsTrue(TextSelectionContrast.Ratio(ColorOf(style.Foreground), ColorOf(block.SelectionBrush)) >= 4.5);
            ThemeTokenApplier.Apply(Application.Current!, UiThemeCatalog.Get("dark"), Colors.Blue);
            Dispatcher.UIThread.RunJobs();
            Assert.IsNull(block.SelectionForegroundBrush, "切主题／强调色不能恢复统一字色并覆盖语法色。");
            block.SelectionEnd = 0;
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(block.Highlights.Values.Any(value => value.Name.StartsWith("VelaSelectionForeground_", StringComparison.Ordinal)));
            Assert.AreSame(collision, second.Foreground);
        }
        finally { window.Close(); }
    });

    private static uint ColorOf(IBrush? brush) => ((ISolidColorBrush)brush!).Color.ToUInt32();
    private static bool Near(uint first, uint second) =>
        Math.Abs((int)((first >> 16) & 255) - (int)((second >> 16) & 255))
        + Math.Abs((int)((first >> 8) & 255) - (int)((second >> 8) & 255))
        + Math.Abs((int)(first & 255) - (int)(second & 255)) < 15;
    private static uint Resolve(string key)
    {
        Application app = Application.Current!;
        Assert.IsTrue(app.TryGetResource(key, app.ActualThemeVariant, out object? value));
        return ColorOf((IBrush)value!);
    }
    private sealed class DerivedInput : TextBox
    {
        protected override Type StyleKeyOverride => typeof(TextBox);
    }
    private sealed class SplitColorizer(uint safe, uint collision) : DocumentColorizingTransformer
    {
        protected override void ColorizeLine(DocumentLine line)
        {
            ChangeLinePart(line.Offset, Math.Min(line.EndOffset, line.Offset + 3), element =>
                element.TextRunProperties.SetForegroundBrush(new SolidColorBrush(Color.FromUInt32(safe))));
            if (line.Length > 3) ChangeLinePart(line.Offset + 3, line.EndOffset, element =>
                element.TextRunProperties.SetForegroundBrush(new SolidColorBrush(Color.FromUInt32(collision))));
        }
    }
    private sealed class ThemeScope : IDisposable
    {
        private readonly Application _app = Application.Current!;
        private readonly ThemeVariant? _requested;
        private readonly IThemeVariantProvider? _dark, _light;
        internal ThemeScope(string id)
        {
            _requested = _app.RequestedThemeVariant;
            _app.Resources.ThemeDictionaries.TryGetValue(ThemeVariant.Dark, out _dark);
            _app.Resources.ThemeDictionaries.TryGetValue(ThemeVariant.Light, out _light);
            UiTheme theme = UiThemeCatalog.Get(id);
            ThemeTokenApplier.Apply(_app, theme);
            _app.RequestedThemeVariant = theme.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
        }
        public void Dispose()
        {
            if (_dark is not null) _app.Resources.ThemeDictionaries[ThemeVariant.Dark] = _dark;
            else _app.Resources.ThemeDictionaries.Remove(ThemeVariant.Dark);
            if (_light is not null) _app.Resources.ThemeDictionaries[ThemeVariant.Light] = _light;
            else _app.Resources.ThemeDictionaries.Remove(ThemeVariant.Light);
            _app.RequestedThemeVariant = _requested;
        }
    }
}
