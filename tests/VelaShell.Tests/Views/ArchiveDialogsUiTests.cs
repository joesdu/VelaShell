using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VelaShell.Core.Archives;
using VelaShell.Core.Resources;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>压缩 / 解压的两个弹窗:密码两遍一致才能确认,远端密码限 ASCII,确认键禁用时点了也不算。</summary>
[TestClass]
[TestCategory("FileBrowserUi")]
public sealed class ArchiveDialogsUiTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(ArchiveDialogsUiTests).Assembly);

    private static MessageDialog OpenDialog(Window owner)
    {
        Dispatcher.UIThread.RunJobs();
        return owner.OwnedWindows.OfType<MessageDialog>().Single();
    }

    private static T Find<T>(Window dialog, string name) where T : Control =>
        dialog.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static Button Confirm(Window dialog) => Find<Button>(dialog, "ConfirmButton");

    /// <summary>设了 VELA_RENDER_DIR 时把弹窗截下来(人工核对版式用,CI 不设)。</summary>
    private static void Snapshot(Window dialog, string name)
    {
        if (Environment.GetEnvironmentVariable("VELA_RENDER_DIR") is { Length: > 0 } directory)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            using Avalonia.Media.Imaging.WriteableBitmap? frame = dialog.CaptureRenderedFrame();
            if (frame is not null)
            {
                using FileStream output = File.Create(Path.Combine(directory, name + ".png"));
                frame.Save(output, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            }
        }
    }

    [TestMethod]
    public Task CompressDialog_PasswordMustMatch_ThenReturnsTheChosenEncryption() => _session.RunOnUiAsync(async () =>
    {
        var owner = new Window { Width = 900, Height = 700 };
        owner.Show();
        try
        {
            Task<ArchiveCompressAnswer?> answer = ArchiveDialogs.PromptCompressAsync(
                owner, new ArchiveCompressPrompt("Compress to ZIP", "logs.zip", ArchivePasswordSupport.Zip, Remote: false));
            MessageDialog dialog = OpenDialog(owner);
            Snapshot(dialog, "compress-plain");
            Assert.IsTrue(Confirm(dialog).IsEnabled, "没设密码时预填了名字就能确认。");

            Find<CheckBox>(dialog, "ArchiveEncryptToggle").IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(Confirm(dialog).IsEnabled, "勾了设置密码、还没填:不能确认。");
            TextBox focused = Find<TextBox>(dialog, "ArchivePasswordInput");
            Assert.IsTrue(focused.IsFocused, "勾上设置密码后光标落在密码框。");
            Border frame = focused.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_BorderElement");
            Assert.IsTrue(dialog.TryFindResource("VelaBgInput", dialog.ActualThemeVariant, out object? input));
            Assert.AreEqual(((ISolidColorBrush)input!).Color, ((ISolidColorBrush)frame.Background!).Color,
                "焦点态的输入框底色仍是输入框令牌,不是 Fluent 深色主题的纯黑。");
            Snapshot(dialog, "compress-focused");

            Find<TextBox>(dialog, "ArchivePasswordInput").Text = "s3cret";
            Find<TextBox>(dialog, "ArchivePasswordConfirm").Text = "s3cre";
            Dispatcher.UIThread.RunJobs();
            TextBlock error = Find<TextBlock>(dialog, "ArchivePasswordError");
            Assert.IsTrue(error.IsVisible);
            Assert.AreEqual(Strings.Get("Archive_PasswordMismatch"), error.Text);
            Assert.IsFalse(Confirm(dialog).IsEnabled);
            Snapshot(dialog, "compress-mismatch");

            Find<TextBox>(dialog, "ArchivePasswordConfirm").Text = "s3cret";
            Find<CheckBox>(dialog, "ArchiveLegacyToggle").IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(error.IsVisible);
            Assert.IsTrue(Confirm(dialog).IsEnabled);
            Snapshot(dialog, "compress-legacy");

            Confirm(dialog).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            ArchiveCompressAnswer? result = await answer;

            Assert.IsNotNull(result);
            Assert.AreEqual("logs.zip", result.Path);
            Assert.AreEqual(new ArchiveEncryption("s3cret", ArchiveEncryptionMethod.ZipCrypto), result.Encryption);
            Assert.AreEqual(string.Empty, Find<TextBox>(dialog, "ArchivePasswordInput").Text, "关掉弹窗后密码框清空。");
        }
        finally
        {
            owner.Close();
        }
    });

    [TestMethod]
    public Task CompressDialog_Remote_RefusesNonAsciiPasswords_AndTarHasNoPasswordOption() => _session.RunOnUiAsync(async () =>
    {
        var owner = new Window { Width = 900, Height = 700 };
        owner.Show();
        try
        {
            Task<ArchiveCompressAnswer?> remote = ArchiveDialogs.PromptCompressAsync(
                owner, new ArchiveCompressPrompt("Compress to ZIP", "/srv/logs.zip", ArchivePasswordSupport.Zip, Remote: true));
            MessageDialog dialog = OpenDialog(owner);
            Find<CheckBox>(dialog, "ArchiveEncryptToggle").IsChecked = true;
            Find<TextBox>(dialog, "ArchivePasswordInput").Text = "密码";
            Find<TextBox>(dialog, "ArchivePasswordConfirm").Text = "密码";
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(Strings.Get("Archive_RemoteAsciiOnly"), Find<TextBlock>(dialog, "ArchivePasswordError").Text);
            Assert.IsFalse(Confirm(dialog).IsEnabled);
            Snapshot(dialog, "compress-remote");
            // 表单不能比弹窗内容区宽:宽了会被居中挤出去,左右各裁掉一列像素,复选框的左边线就没了。
            ContentControl host = Find<ContentControl>(dialog, "BodyHost");
            CheckBox legacyToggle = Find<CheckBox>(dialog, "ArchiveLegacyToggle");
            Point? left = legacyToggle.TranslatePoint(new Point(0, 0), host);
            Assert.IsNotNull(left);
            Assert.IsGreaterThanOrEqualTo(0d, left.Value.X, "复选框的左边缘在内容区里,不被裁掉。");
            Assert.IsLessThanOrEqualTo(host.Bounds.Width, ((Control)host.Content!).Bounds.Width, "表单不比内容区宽。");
            dialog.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.IsNull(await remote);

            Task<ArchiveCompressAnswer?> tar = ArchiveDialogs.PromptCompressAsync(
                owner, new ArchiveCompressPrompt("Compress to TAR", "logs.tar", ArchivePasswordSupport.None, Remote: false));
            MessageDialog tarDialog = OpenDialog(owner);
            Assert.IsEmpty(tarDialog.GetVisualDescendants().OfType<CheckBox>(), "tar 没有加密,不给密码选项。");
            Confirm(tarDialog).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(new ArchiveCompressAnswer("logs.tar", null), await tar);
        }
        finally
        {
            owner.Close();
        }
    });

    [TestMethod]
    public Task ConflictDialog_NamesTheFile_ShowsBothSides_AndDefaultsToSkip() => _session.RunOnUiAsync(async () =>
    {
        var owner = new Window { Width = 900, Height = 700 };
        owner.Show();
        try
        {
            var conflict = new ArchiveConflict("config/app.settings.json", "/srv/app/config/app.settings.json", "/srv/app/.vela-x-1/config/app.settings.json")
            {
                Existing = new ArchiveFileFacts(2048, new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero)),
                Incoming = null,
            };
            Task<ArchiveConflictChoice> answer = ArchiveDialogs.PromptConflictAsync(owner, conflict);
            MessageDialog dialog = OpenDialog(owner);
            Snapshot(dialog, "extract-conflict");

            Assert.AreEqual("config/app.settings.json", Find<TextBlock>(dialog, "ArchiveConflictPath").Text, "点名是哪个文件。");
            Assert.Contains(LocalFileEntry.FormatSize(2048), Find<TextBlock>(dialog, "ArchiveConflictExisting").Text!);
            Assert.AreEqual(Strings.Get("Archive_ConflictUnknown"), Find<TextBlock>(dialog, "ArchiveConflictIncoming").Text);

            StackPanel bar = Find<StackPanel>(dialog, "ButtonBar");
            Button[] buttons = [.. bar.Children.OfType<Button>().Where(static b => b.IsVisible)];
            Assert.AreSequenceEqual(
                [Strings.Get("Sftp_ConflictOverwrite"), Strings.Get("Sftp_ConflictOverwriteAll"), Strings.Get("Sftp_ConflictSkip"), Strings.Get("Sftp_ConflictSkipAll"), Strings.Cancel],
                [.. buttons.Select(static b => (string)b.Content!)]);
            Assert.IsTrue(buttons[2].IsDefault, "回车 = 跳过,不覆盖。");
            Point? leftEdge = buttons[0].TranslatePoint(new Point(0, 0), dialog);
            Assert.IsNotNull(leftEdge);
            Assert.IsGreaterThanOrEqualTo(0d, leftEdge.Value.X, "五个按钮在弹窗宽度里放得下。");

            buttons[3].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(ArchiveConflictChoice.SkipAll, await answer);

            Task<ArchiveConflictChoice> closed = ArchiveDialogs.PromptConflictAsync(owner, conflict);
            OpenDialog(owner).Close();
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(ArchiveConflictChoice.Cancel, await closed, "关掉弹窗 = 取消整次解压(目标还没动)。");
        }
        finally
        {
            owner.Close();
        }
    });

    [TestMethod]
    public Task PasswordPrompt_ShowsTheRetryLine_AndNeedsAPassword() => _session.RunOnUiAsync(async () =>
    {
        var owner = new Window { Width = 900, Height = 700 };
        owner.Show();
        try
        {
            Task<string?> answer = ArchiveDialogs.PromptPasswordAsync(owner, new ArchivePasswordPrompt("backup.zip", Retry: true, Remote: true));
            MessageDialog dialog = OpenDialog(owner);
            Assert.IsTrue(Find<TextBlock>(dialog, "ArchivePasswordRetry").IsVisible);
            Assert.IsFalse(Confirm(dialog).IsEnabled, "没填密码不能确认。");

            Find<TextBox>(dialog, "ArchivePasswordInput").Text = "right";
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(Confirm(dialog).IsEnabled);
            Snapshot(dialog, "password-retry");

            Confirm(dialog).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual("right", await answer);
        }
        finally
        {
            owner.Close();
        }
    });
}
