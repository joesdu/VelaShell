using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NSubstitute;
using VelaShell.Core.Localization;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Core.Sftp;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

[TestClass]
public sealed class RemoteDirectoryPickerTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteDirectoryPickerTests).Assembly);
        LocalizedStrings.Instance.Attach(new LocalizationService());
    }

    [TestMethod]
    public Task CopyContextMenu_OpensTheRemotePicker_AndMouseSelectionCopiesWithOriginalName() => _session.RunOnUiAsync(async () =>
    {
        ISftpService service = Service();
        var vm = new FileBrowserViewModel(service, Guid.NewGuid()) { CurrentPath = "/source", IsVisible = true };
        vm.TransferOptions.TransferLogging = false;
        vm.TransferOptions.NotifyOnComplete = false;
        var row = new RemoteFileInfoViewModel(Entry("report.txt", "/source/report.txt", false));
        vm.Files.Add(row);
        vm.SelectedFiles.Add(row);
        var owner = new Window { Width = 1200, Height = 400, Content = new FileBrowserView { DataContext = vm } };
        try
        {
            owner.Show(); Pump(owner);
            Border border = owner.GetVisualDescendants().OfType<Border>()
                .Single(item => item.Classes.Contains("file-row") && ReferenceEquals(item.DataContext, row));
            ContextMenu menu = border.ContextMenu!;
            menu.Open(border); Pump(owner);
            MenuItem copy = menu.Items.OfType<MenuItem>().Single(item => ReferenceEquals(item.Command, vm.CopyToCommand));
            Assert.AreEqual(Strings.Get("CopyTo"), copy.Header);
            copy.Command!.Execute(copy.CommandParameter);
            menu.Close();
            await UntilAsync(owner, () => owner.OwnedWindows.OfType<RemoteDirectoryPickerDialog>().Any());
            RemoteDirectoryPickerDialog dialog = owner.OwnedWindows.OfType<RemoteDirectoryPickerDialog>().Single();
            await UntilAsync(dialog, () => dialog.ConfirmButton.IsEnabled);
            var pane = (DirectoryNavigationPane)dialog.DataContext!;
            Assert.AreEqual("/source", pane.CurrentPath);
            Assert.AreSequenceEqual(["child"], [.. pane.Entries.Select(item => item.Name)]);
            Pump(dialog);
            ListBoxItem directory = dialog.DirectoryList.GetVisualDescendants().OfType<ListBoxItem>().Single();
            Click(dialog, directory);
            Assert.AreEqual("/source/child", pane.SelectedPath);
            Assert.AreEqual("/source", vm.CurrentPath, "选择器导航不改变主文件面板。");
            Click(dialog, dialog.ConfirmButton);
            await UntilAsync(owner, () => service.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(ISftpService.CopyAsync)));
            await service.Received(1).CopyAsync(vm.SessionId, "/source/report.txt", "/source/child/report.txt",
                Arg.Any<IProgress<TransferProgress>?>(), Arg.Any<CancellationToken>());
        }
        finally { Close(owner); vm.Detach(); }
    });

    [TestMethod]
    public Task ConfirmationRestoresAcrossWindows_AndCancelNeverChangesTheRememberedDirectory() => _session.RunOnUiAsync(async () =>
    {
        ISftpService service = Service();
        var disk = new UploadMemoryStore();
        Guid profile = Guid.NewGuid();
        var owner = new Window(); owner.Show();
        try
        {
            Task<string?> first = RemoteDirectoryPickerDialog.PickAsync(owner, service, Guid.NewGuid(), "/source", profile,
                new RemoteDirectoryPickerStateStore(disk), CancellationToken.None);
            RemoteDirectoryPickerDialog dialog = await OpenedAsync(owner);
            ((DirectoryNavigationPane)dialog.DataContext!).InputPath = "/confirmed ";
            dialog.ConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(owner, () => first.IsCompleted);
            string? confirmed = await first;
            Assert.AreEqual("/confirmed ", confirmed);

            var restarted = new RemoteDirectoryPickerStateStore(disk);
            Task<string?> second = RemoteDirectoryPickerDialog.PickAsync(owner, service, Guid.NewGuid(), "/elsewhere", profile,
                restarted, CancellationToken.None);
            dialog = await OpenedAsync(owner);
            var pane = (DirectoryNavigationPane)dialog.DataContext!;
            Assert.AreEqual("/confirmed ", pane.CurrentPath);
            await pane.NavigateAsync("/browsed-only");
            pane.InputPath = "/unconfirmed";
            dialog.CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(owner, () => second.IsCompleted);
            string? cancelled = await second;
            string? remembered = await new RemoteDirectoryPickerStateStore(disk).LoadAsync(profile, Guid.NewGuid());
            Assert.IsNull(cancelled);
            Assert.AreEqual("/confirmed ", remembered);
        }
        finally { Close(owner); }
    });

    [TestMethod]
    public Task NavigationSupportsDoubleClick_Enter_RelativePaths_Home_Parent_AndRefresh() => WithDialogAsync(async (dialog, pane, _) =>
    {
        pane.SelectedItem = pane.Entries.Single();
        ListBoxItem child = dialog.DirectoryList.GetVisualDescendants().OfType<ListBoxItem>().Single();
        Click(dialog, child); Click(dialog, child);
        await UntilAsync(dialog, () => pane.CurrentPath == "/source/child");
        pane.SelectedItem = pane.Entries.Single();
        dialog.DirectoryList.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await UntilAsync(dialog, () => pane.CurrentPath == "/source/child/child");
        Assert.IsTrue(dialog.IsVisible, "列表 Enter 只进入目录。");
        dialog.ParentButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(dialog, () => pane.CurrentPath == "/source/child");
        pane.InputPath = "../typed";
        dialog.PathBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await UntilAsync(dialog, () => pane.CurrentPath == "/source/typed");
        pane.InputPath = "~/backup";
        dialog.OpenPathButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(dialog, () => pane.CurrentPath == "/home/test/backup");
        dialog.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(dialog, () => !pane.IsBusy);
        Assert.IsTrue(dialog.IsVisible);
    });

    [TestMethod]
    public Task InaccessibleRememberedDirectoryFallsBack_AndInvalidTypedDirectoryKeepsDialogOpen() => _session.RunOnUiAsync(async () =>
    {
        ISftpService service = Service();
        service.ListDirectoryAsync(Arg.Any<Guid>(), "/denied", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<List<RemoteFileInfo>>(new UnauthorizedAccessException("permission denied")));
        using var pane = DirectoryNavigationPane.CreateRemote(service, Guid.NewGuid());
        var owner = new Window(); owner.Show();
        var dialog = new RemoteDirectoryPickerDialog(pane);
        Task<string?> result = dialog.ShowDialog<string?>(owner);
        try
        {
            await dialog.InitializeAsync("/denied", "/source"); Pump(dialog);
            Assert.AreEqual("/source", pane.CurrentPath);
            Assert.IsTrue(dialog.NoticeText.IsVisible);
            Assert.AreEqual(Strings.Format("Sftp_CopyDirectoryFallback", "/denied", "/source"), dialog.NoticeText.Text);
            pane.InputPath = "/denied";
            dialog.ConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(dialog, () => !pane.IsBusy);
            Assert.IsFalse(result.IsCompleted);
            Assert.AreEqual("/source", pane.CurrentPath);
            Assert.AreEqual("permission denied", pane.ErrorMessage);
            Assert.HasCount(1, pane.Entries);
            dialog.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            await UntilAsync(owner, () => result.IsCompleted);
            string? cancelled = await result;
            Assert.IsNull(cancelled);
        }
        finally { Close(owner); }
    });

    [TestMethod]
    public Task RootFallbackAndInitialFailure_CanRecoverByTypingAValidDirectory() => _session.RunOnUiAsync(async () =>
    {
        ISftpService service = Service();
        foreach (string bad in new[] { "/missing", "/source" })
        {
            service.ListDirectoryAsync(Arg.Any<Guid>(), bad, Arg.Any<CancellationToken>())
                .Returns(Task.FromException<List<RemoteFileInfo>>(new IOException("missing")));
        }
        using var pane = DirectoryNavigationPane.CreateRemote(service, Guid.NewGuid());
        var owner = new Window(); owner.Show();
        var dialog = new RemoteDirectoryPickerDialog(pane);
        dialog.Show(owner);
        try
        {
            await dialog.InitializeAsync("/missing", "/source");
            Assert.AreEqual("/", pane.CurrentPath);
            Assert.IsTrue(dialog.ConfirmButton.IsEnabled);
        }
        finally { Close(owner); }
        service.ListDirectoryAsync(Arg.Any<Guid>(), "/", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<List<RemoteFileInfo>>(new IOException("root denied")));
        using var failedPane = DirectoryNavigationPane.CreateRemote(service, Guid.NewGuid());
        owner = new Window(); owner.Show();
        dialog = new RemoteDirectoryPickerDialog(failedPane); dialog.Show(owner);
        try
        {
            await dialog.InitializeAsync("/missing", "/source");
            Assert.IsFalse(dialog.ConfirmButton.IsEnabled);
            failedPane.InputPath = "/recovered";
            dialog.OpenPathButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(dialog, () => dialog.ConfirmButton.IsEnabled);
            Assert.AreEqual("/recovered", failedPane.CurrentPath);
        }
        finally { Close(owner); }
    });

    [TestMethod]
    public Task CancellationClosesTheWindow_AndLateListingsCannotChangeStateOrSave() => _session.RunOnUiAsync(async () =>
    {
        var late = new TaskCompletionSource<List<RemoteFileInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        ISftpService service = Service();
        service.ListDirectoryAsync(Arg.Any<Guid>(), "/slow", Arg.Any<CancellationToken>()).Returns(late.Task);
        var disk = new UploadMemoryStore();
        var store = new RemoteDirectoryPickerStateStore(disk);
        Guid profile = Guid.NewGuid();
        var owner = new Window(); owner.Show();
        using var cancellation = new CancellationTokenSource();
        try
        {
            Task<string?> result = RemoteDirectoryPickerDialog.PickAsync(owner, service, Guid.NewGuid(), "/source", profile, store, cancellation.Token);
            RemoteDirectoryPickerDialog dialog = await OpenedAsync(owner);
            var pane = (DirectoryNavigationPane)dialog.DataContext!;
            Task<bool> navigation = pane.NavigateAsync("/slow");
            cancellation.Cancel();
            await UntilAsync(owner, () => result.IsCompleted);
            bool cancelled = false;
            try { await result; }
            catch (OperationCanceledException) { cancelled = true; }
            Assert.IsTrue(cancelled);
            late.SetResult([Entry("late", "/slow/late", true)]);
            bool accepted = await navigation;
            string? remembered = await store.LoadAsync(profile, Guid.NewGuid());
            Assert.IsFalse(accepted);
            Assert.AreEqual("/source", pane.CurrentPath);
            Assert.IsNull(remembered);
        }
        finally { Close(owner); }
    });

    [TestMethod]
    [DataRow("dark", 1.0)]
    [DataRow("dark", 1.5)]
    [DataRow("dark", 2.0)]
    [DataRow("light", 1.0)]
    [DataRow("light", 1.5)]
    [DataRow("light", 2.0)]
    public Task SharedChromeAndControls_RenderAtRequestedScale(string themeId, double scale) => _session.RunOnUiAsync(async () =>
    {
        Application app = Application.Current!;
        ThemeVariant? requested = app.RequestedThemeVariant;
        app.Resources.ThemeDictionaries.TryGetValue(ThemeVariant.Dark, out IThemeVariantProvider? dark);
        app.Resources.ThemeDictionaries.TryGetValue(ThemeVariant.Light, out IThemeVariantProvider? light);
        UiTheme theme = UiThemeCatalog.Get(themeId);
        ThemeTokenApplier.Apply(app, theme);
        app.RequestedThemeVariant = theme.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
        using var pane = DirectoryNavigationPane.CreateRemote(Service(), Guid.NewGuid());
        var owner = new Window(); owner.Show();
        var dialog = new RemoteDirectoryPickerDialog(pane); dialog.Show(owner); dialog.SetRenderScaling(scale);
        try
        {
            await dialog.InitializeAsync(null, "/服务器/备份目录"); Pump(dialog);
            Assert.AreEqual(scale, dialog.RenderScaling);
            Assert.AreEqual(Strings.Get("Sftp_CopyDirectoryTitle"), dialog.Title);
            Assert.IsTrue(dialog.ConfirmButton.IsEnabled);
            Assert.IsGreaterThan(100, dialog.DirectoryList.Bounds.Height);
            Assert.IsGreaterThan(100, dialog.PathBox.Bounds.Width);
            Assert.AreEqual(dialog.CancelButton.Bounds.Height, dialog.ConfirmButton.Bounds.Height);
            Assert.AreEqual(32, dialog.PathBox.Bounds.Height);
            using WriteableBitmap frame = dialog.CaptureRenderedFrame() ?? throw new AssertFailedException("No rendered directory picker frame.");
            if (Environment.GetEnvironmentVariable("VELASHELL_UI_ARTIFACTS") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                frame.Save(Path.Combine(directory, $"copy-directory-{themeId}-{scale:0.0}.png"), PngBitmapEncoderOptions.Default);
            }
        }
        finally
        {
            Close(owner);
            if (dark is not null) app.Resources.ThemeDictionaries[ThemeVariant.Dark] = dark;
            else app.Resources.ThemeDictionaries.Remove(ThemeVariant.Dark);
            if (light is not null) app.Resources.ThemeDictionaries[ThemeVariant.Light] = light;
            else app.Resources.ThemeDictionaries.Remove(ThemeVariant.Light);
            app.RequestedThemeVariant = requested;
        }
    });

    private static Task WithDialogAsync(Func<RemoteDirectoryPickerDialog, DirectoryNavigationPane, Task<string?>, Task> body) =>
        _session.RunOnUiAsync(async () =>
        {
            using var pane = DirectoryNavigationPane.CreateRemote(Service(), Guid.NewGuid());
            var owner = new Window(); owner.Show();
            var dialog = new RemoteDirectoryPickerDialog(pane);
            Task<string?> result = dialog.ShowDialog<string?>(owner);
            try { await dialog.InitializeAsync(null, "/source"); Pump(dialog); await body(dialog, pane, result); }
            finally { Close(owner); }
        });

    private static async Task<RemoteDirectoryPickerDialog> OpenedAsync(Window owner)
    {
        await UntilAsync(owner, () => owner.OwnedWindows.OfType<RemoteDirectoryPickerDialog>().Any());
        RemoteDirectoryPickerDialog dialog = owner.OwnedWindows.OfType<RemoteDirectoryPickerDialog>().Single();
        await UntilAsync(dialog, () => dialog.ConfirmButton.IsEnabled);
        return dialog;
    }
    private static ISftpService Service()
    {
        ISftpService service = Substitute.For<ISftpService>();
        service.ExpandPathAsync(Arg.Any<Guid>(), "~/backup", Arg.Any<CancellationToken>()).Returns("/home/test/backup");
        service.ListDirectoryAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new List<RemoteFileInfo>
            {
                Entry("child", call.ArgAt<string>(1).TrimEnd('/') + "/child", true),
                Entry("file.txt", call.ArgAt<string>(1).TrimEnd('/') + "/file.txt", false),
                Entry("..", "/", true), Entry(".", "/", true),
            }));
        return service;
    }
    private static RemoteFileInfo Entry(string name, string path, bool directory) => new()
    {
        Name = name, FullPath = path, IsDirectory = directory, Size = 0, Permissions = "",
        Owner = "", Group = "", LastModified = DateTime.UtcNow,
    };
    private static void Click(Window window, Control control)
    {
        Pump(window);
        Point point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
            ?? throw new AssertFailedException("Control is not in the window.");
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Pump(window);
    }
    private static void Pump(Window window) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
    private static async Task UntilAsync(Window window, Func<bool> complete)
    {
        for (int i = 0; i < 200 && !complete(); i++) { await Task.Delay(10); Pump(window); }
        Assert.IsTrue(complete(), "Directory picker operation did not finish.");
    }
    private static void Close(Window owner)
    {
        foreach (Window child in owner.OwnedWindows.ToArray()) { child.Close(); }
        owner.Close(); Dispatcher.UIThread.RunJobs();
    }
}
