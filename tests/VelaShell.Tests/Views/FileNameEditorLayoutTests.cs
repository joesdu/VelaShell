using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using VelaShell.Controls;
using VelaShell.Tests.TestSupport;

namespace VelaShell.Tests.Views;

[TestClass]
public sealed class FileNameEditorLayoutTests
{
    private static HeadlessUnitTestSession Session =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(FileNameEditorLayoutTests).Assembly);

    [TestMethod]
    [DataRow("archive.tar.gz", false, "archive.tar")]
    [DataRow(".env", false, ".env")]
    [DataRow("folder.name", true, "folder.name")]
    public Task InitialSelection_PreservesExtensionsAndDotNames(string name, bool directory, string selection) => Session.RunOnUiAsync(() =>
    {
        var editor = new InlineFileNameEditor { FileName = name, IsDirectory = directory };
        var window = new Window { Width = 250, Height = 100, Content = editor };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            editor.BeginEdit((_, _) => throw new AssertFailedException("取消编辑不能写入。"));
            Assert.AreEqual(selection, editor.Input.SelectedText);
            editor.CancelEdit();
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [TestMethod]
    [DataRow(false, 1.0), DataRow(false, 1.5), DataRow(false, 2.0)]
    [DataRow(true, 1.0), DataRow(true, 1.5), DataRow(true, 2.0)]
    public Task ThemeAndLayoutScaling_KeepTheInputReadableAndWithinItsColumn(bool light, double scale) => Session.RunOnUiAsync(() =>
    {
        var editor = new InlineFileNameEditor { FileName = "a-long-file-name-with-an-extension.txt" };
        var row = new Grid { Width = 150, Height = 28, Children = { editor } };
        var window = new Window
        {
            Width = 350, Height = 150, RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
            Content = new LayoutTransformControl { LayoutTransform = new ScaleTransform(scale, scale), Child = row }
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            editor.BeginEdit((_, _) => Task.FromResult(true));
            window.UpdateLayout();
            Assert.IsLessThanOrEqualTo(editor.Bounds.Width, editor.Input.Bounds.Width);
            Assert.IsLessThanOrEqualTo(28d, editor.Input.Bounds.Height);
            var background = ((ISolidColorBrush)editor.Input.Background!).Color;
            var foreground = ((ISolidColorBrush)editor.Input.Foreground!).Color;
            Assert.AreEqual(byte.MaxValue, background.A);
            double a = Luminance(background), b = Luminance(foreground);
            double contrast = (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
            Assert.IsGreaterThanOrEqualTo(4.5, contrast);
            editor.CancelEdit();
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    private static double Luminance(Color color)
    {
        static double Linear(byte channel)
        {
            double value = channel / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }
}
