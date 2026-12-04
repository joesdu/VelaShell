using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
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
