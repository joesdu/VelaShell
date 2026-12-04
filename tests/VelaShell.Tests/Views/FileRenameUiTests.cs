using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NSubstitute;
using ReactiveUI.Primitives;
using VelaShell.Controls;
using VelaShell.Core.Models;
using VelaShell.Core.Sftp;
using VelaShell.Core.Resources;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

[TestClass]
[TestCategory("FileRenameUi")]
public sealed class FileRenameUiTests
{
    private static HeadlessUnitTestSession Session =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(FileRenameUiTests).Assembly);

    [TestMethod]
    [DataRow(false), DataRow(true)]
    public Task DroppedFiles_ReachTheSharedConfirmationBeforeWriting(bool systemFile) => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(1);
        int prompts = 0;
        var answer = new TaskCompletionSource<FileConflictResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Browser.ConfirmRemoteOverwrite = _ => { prompts++; return answer.Task; };
        using var data = new DataTransfer();
        if (systemFile)
        {
            var file = Substitute.For<IStorageFile>();
            file.Path.Returns(new Uri(h.LocalPath));
            file.Name.Returns("item.txt");
            data.Add(DataTransferItem.CreateFile(file));
        }
        else data.Add(DataTransferItem.CreateText(DragDropFormats.LocalPaths + h.LocalPath));
        var drop = new DragEventArgs(DragDrop.DropEvent, data, h.List, new Point(5, 5), Avalonia.Input.KeyModifiers.None);
        h.List.RaiseEvent(drop);
        await WaitAsync(() => prompts == 1);
        Assert.AreEqual(0, h.UploadCount);
        answer.SetResult(FileConflictResolution.Skip);
        await Task.Delay(50);
        Assert.AreEqual(0, h.UploadCount);
    });

    [TestMethod]
    public Task DetachedConfirmationView_DoesNotDefaultToOverwrite() => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(1);
        h.Window.Content = null;
        await h.Browser.UploadLocalPathsAsync([h.LocalPath]);
        Assert.AreEqual(0, h.UploadCount);
        Assert.AreEqual(Strings.Get("Sftp_ConfirmUnavailable"), h.Browser.ErrorMessage);
    });

    [TestMethod]
    [DataRow(0), DataRow(1), DataRow(2), DataRow(3)]
    public Task ContextMenu_UsesTheSelectedEntry_AndFocusesAfterClosing(int kind) => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(kind);
        h.Select("item.txt");
        Control target = kind == 1 ? h.List.ContainerFromItem(h.Item("item.txt"))!
            .GetVisualDescendants().OfType<Border>().First(border => border.ContextMenu is not null) : h.List;
        ContextMenu menu = target.ContextMenu!;
        menu.Open(target);
        Dispatcher.UIThread.RunJobs();
        MenuItem action = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, Strings.Rename));
        Assert.IsNotNull(action.Command, "右键动作必须真正绑定到重命名命令。");
        action.Command.Execute(action.CommandParameter);
        menu.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.AreEqual("item.txt", h.Editing.Input.Text);
        Assert.IsTrue(h.Editing.Input.IsFocused);
        h.Key(Key.Escape);
        Assert.AreEqual(0, h.WriteCount);
    });

    [TestMethod]
    public Task FailedRemoteRename_KeepsTheDraft_AndCanBeRetried() => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(1);
        h.FailRename = true;
        h.Select("item.txt");
        h.Key(Key.F2);
        h.Editing.Input.Text = "retry.txt";
        h.Key(Key.Enter);
        await Task.Delay(50);
        Assert.AreEqual("rename denied", h.Error);
        Assert.AreEqual("retry.txt", h.Editing.Input.Text);
        Assert.IsFalse(h.Editing.Input.IsReadOnly);
        Assert.IsTrue(h.HasName("item.txt"));
        h.FailRename = false;
        h.Key(Key.Enter);
        await WaitAsync(() => h.HasName("retry.txt"));
        Assert.AreEqual(2, h.WriteCount);
    });

    [TestMethod]
    public Task LateRenameResult_DoesNotRefreshOrReopenTheOldDirectory() => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(1);
        h.DelayRename = new(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Select("item.txt");
        h.Key(Key.F2);
        h.Editing.Input.Text = "late.txt";
        h.Key(Key.Enter);
        Assert.AreEqual(1, h.WriteCount);
        await h.NavigateFolderAsync();
        int requests = h.ListRequests;
        h.DelayRename.SetResult(true);
        await Task.Delay(100);
        Assert.AreEqual("/work/folder", h.CurrentPath);
        Assert.AreEqual(requests, h.ListRequests);
        Assert.IsFalse(h.Editors.Any(editor => editor.IsEditing));
    });

    [TestMethod]
    [DataRow(0), DataRow(1), DataRow(2), DataRow(3)]
    public Task RenameCommand_EnterCommitsOnce(int kind) => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(kind);
        h.Select("item.txt");
        h.RequestRename();
        InlineFileNameEditor editor = h.Editing;
        Assert.AreEqual("item.txt", editor.Input.Text);
        Assert.AreEqual("item", editor.Input.SelectedText);
        Assert.IsTrue(editor.Input.IsFocused);
        TextPresenter presenter = editor.Input.GetVisualDescendants().OfType<TextPresenter>().Single();
        var selectedForeground = ((Avalonia.Media.ISolidColorBrush)presenter.SelectionForegroundBrush!).Color;
        var selectedBackground = ((Avalonia.Media.ISolidColorBrush)presenter.SelectionBrush!).Color;
        Assert.IsTrue(TextSelectionContrast.Ratio(selectedForeground.ToUInt32(), selectedBackground.ToUInt32()) >= 7,
            $"文件栏类型 {kind} 的重命名选区必须使用高对比配色。");
        editor.Input.Text = "renamed.txt";
        h.Key(Key.Enter);
        await WaitAsync(() => h.HasName("renamed.txt"));
        Assert.IsFalse(h.HasName("item.txt"));
        Assert.IsFalse(h.Editors.Any(item => item.IsEditing));
        Assert.AreEqual(1, h.WriteCount);
        Assert.IsTrue(h.Window.IsVisible, "选择窗口中的 Enter 只提交改名,不能顺便上传或关窗。");
    });

    [TestMethod]
    [DataRow(0), DataRow(1), DataRow(2), DataRow(3)]
    public Task F2AndEscape_CancelWithoutWriting(int kind) => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(kind);
        h.Select("item.txt");
        h.Key(Key.F2);
        InlineFileNameEditor editor = h.Editing;
        editor.Input.Text = "cancelled.txt";
        h.Key(Key.Escape);
        await Task.Delay(50);
        Assert.IsFalse(editor.IsEditing);
        Assert.IsTrue(h.HasName("item.txt"));
        Assert.AreEqual(0, h.WriteCount);
        Assert.IsTrue(h.Window.IsVisible);
    });

    [TestMethod]
    [DataRow(0, MouseButton.Left), DataRow(1, MouseButton.Left)]
    [DataRow(2, MouseButton.Left), DataRow(3, MouseButton.Left)]
    [DataRow(0, MouseButton.Right), DataRow(1, MouseButton.Right)]
    [DataRow(2, MouseButton.Right), DataRow(3, MouseButton.Right)]
    public Task BlankClick_CancelsTheDraftWithoutRenaming(int kind, MouseButton button) => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(kind);
        h.Select("item.txt");
        h.Key(Key.F2);
        InlineFileNameEditor editor = h.Editing;
        editor.Input.Text = "cancelled.txt";
        Point blank = new(20, h.List.Bounds.Height - 20);
        var target = h.List.InputHitTest(blank) as Visual;
        Assert.IsNotNull(target, "前置条件:点击必须落在文件列表内。");
        Assert.IsNull(target.FindAncestorOfType<ListBoxItem>(includeSelf: true),
            "前置条件:点击必须落在没有条目的空白处。");
        Point position = h.List.TranslatePoint(blank, h.Window)!.Value;
        h.Window.MouseDown(position, button);
        h.Window.MouseUp(position, button);
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(50);
        Assert.IsFalse(editor.IsEditing);
        Assert.IsTrue(h.HasName("item.txt"));
        Assert.IsFalse(h.HasName("cancelled.txt"));
        Assert.AreEqual(0, h.WriteCount);
    });

    [TestMethod]
    [DataRow(0), DataRow(1), DataRow(2), DataRow(3)]
    public Task InvalidDraftStaysEditable_AndFocusLossCancels(int kind) => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(kind);
        h.Select("item.txt");
        h.Key(Key.F2);
        InlineFileNameEditor editor = h.Editing;
        editor.Input.Text = "../invalid";
        h.Key(Key.Enter);
        await Task.Delay(50);
        Assert.IsTrue(editor.IsEditing);
        Assert.AreEqual("../invalid", editor.Input.Text);
        Assert.AreEqual(0, h.WriteCount);
        Assert.IsNotNull(h.Error);
        editor.Input.Text = "blur.txt";
        Assert.IsTrue(h.List.ContainerFromItem(h.Item("folder"))!.Focus());
        Assert.IsFalse(editor.Input.IsFocused, "前置条件:确实把焦点移出名称输入框。");
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(50);
        Assert.IsFalse(editor.IsEditing);
        Assert.IsTrue(h.HasName("item.txt"));
        Assert.IsFalse(h.HasName("blur.txt"));
        Assert.AreEqual(0, h.WriteCount);
    });

    [TestMethod]
    [DataRow(0), DataRow(1), DataRow(2), DataRow(3)]
    public Task TabAway_CancelsInsteadOfSubmitting(int kind) => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(kind);
        h.Select("item.txt");
        h.Key(Key.F2);
        InlineFileNameEditor editor = h.Editing;
        editor.Input.Text = "tab.txt";
        h.Key(Key.Tab);
        Assert.IsFalse(editor.Input.IsFocused);
        await Task.Delay(50);
        Assert.IsFalse(editor.IsEditing);
        Assert.IsTrue(h.HasName("item.txt"));
        Assert.IsFalse(h.HasName("tab.txt"));
        Assert.AreEqual(0, h.WriteCount);
    });

    [TestMethod]
    [DataRow(0), DataRow(1), DataRow(2), DataRow(3)]
    public Task SlowSecondClick_OpensEditor_AndTextSelectionDoesNotStartFileDrag(int kind) => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(kind);
        h.ClickName("item.txt");
        Assert.IsFalse(h.Editors.Any(item => item.IsEditing));
        await Task.Delay(Harness.DoubleTapTime + TimeSpan.FromMilliseconds(40));
        h.ClickName("item.txt");
        await WaitAsync(() => h.Editors.Any(item => item.IsEditing));
        InlineFileNameEditor editor = h.Editing;
        Point start = editor.Input.TranslatePoint(new Point(4, 10), h.Window)!.Value;
        h.Window.MouseDown(start, MouseButton.Left);
        h.Window.MouseMove(start + new Vector(32, 0), RawInputModifiers.LeftMouseButton);
        h.Window.MouseUp(start + new Vector(32, 0), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.IsTrue(editor.IsEditing);
        Assert.AreEqual(0, h.WriteCount);
        Assert.IsFalse(h.View.GetVisualDescendants().OfType<Border>()
            .Any(border => border.Name is "MarqueeOverlay" or "Marquee" && border.IsVisible));
    });

    [TestMethod]
    [DataRow(0), DataRow(1), DataRow(2), DataRow(3)]
    public Task FastDoubleClick_StillEntersTheFolder(int kind) => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(kind);
        Point point = h.NamePoint("folder");
        h.Window.MouseDown(point, MouseButton.Left);
        h.Window.MouseUp(point, MouseButton.Left);
        h.Window.MouseDown(point, MouseButton.Left);
        h.Window.MouseUp(point, MouseButton.Left);
        await WaitAsync(() => h.CurrentPath.EndsWith("folder", StringComparison.Ordinal));
        await Task.Delay(Harness.DoubleTapTime + TimeSpan.FromMilliseconds(30));
        Assert.IsFalse(h.Editors.Any(editor => editor.IsEditing));
        Assert.AreEqual(0, h.WriteCount);
    });

    [TestMethod]
    [DataRow(0), DataRow(1)]
    public Task CompositionEnterAndDelete_StayInsideTheInput(int kind) => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(kind);
        h.Select("item.txt");
        h.Key(Key.F2);
        InlineFileNameEditor editor = h.Editing;
        TextPresenter presenter = editor.Input.GetVisualDescendants().OfType<TextPresenter>().Single();
        presenter.SetValue(TextPresenter.PreeditTextProperty, "新");
        h.Key(Key.Enter);
        Assert.IsTrue(editor.IsEditing);
        Assert.AreEqual(0, h.WriteCount);
        presenter.SetValue(TextPresenter.PreeditTextProperty, null);
        h.Key(Key.Delete);
        Assert.AreEqual(0, h.WriteCount);
        Assert.IsTrue(h.HasName("item.txt"));
        editor.Input.Text = "新名称.txt";
        h.Key(Key.Enter);
        await WaitAsync(() => h.HasName("新名称.txt"));
    });

    [TestMethod]
    [DataRow(0), DataRow(1), DataRow(2), DataRow(3)]
    public Task NavigationCancelsPendingRename_ParentAndMultiSelectionDoNotEdit(int kind) => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(kind);
        h.Select("..");
        h.Key(Key.F2);
        Assert.IsFalse(h.Editors.Any(editor => editor.IsEditing));
        h.Select("item.txt");
        h.List.SelectedItems!.Add(h.Item("folder"));
        h.Key(Key.F2);
        Assert.IsFalse(h.Editors.Any(editor => editor.IsEditing));
        h.Select("item.txt");
        h.ClickName("item.txt");
        await h.NavigateFolderAsync();
        await Task.Delay(Harness.DoubleTapTime + TimeSpan.FromMilliseconds(40));
        Assert.IsFalse(h.Editors.Any(editor => editor.IsEditing));
        Assert.AreEqual(0, h.WriteCount);
    });

    [TestMethod]
    [DataRow(2), DataRow(3)]
    public Task PickerRename_PreservesTheCheckedItemUnderItsNewPath(int kind) => Session.RunOnUiAsync(async () =>
    {
        using var h = await Harness.CreateAsync(kind);
        h.Picker!.Picker.SetChecked((LocalFileEntry)h.Item("item.txt"), true);
        h.Select("item.txt");
        h.RequestRename();
        h.Editing.Input.Text = "checked.txt";
        h.Key(Key.Enter);
        await WaitAsync(() => h.Picker.Picker.CheckedEntries.Any(item => item.Name == "checked.txt"));
        Assert.AreSequenceEqual(["checked.txt"], h.Picker.Picker.CheckedEntries.Select(item => item.Name).ToArray());
    });

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (int i = 0; i < 300 && !condition(); i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.IsTrue(condition(), "文件栏状态未在期限内更新。");
    }

    private sealed class Harness : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "VelaShellRename-" + Guid.NewGuid().ToString("N"));
        private LocalFilePaneViewModel? _local;
        private FileBrowserViewModel? _remote;
        private readonly List<string> _remoteNames = ["item.txt", "folder"];
        private int _remoteWrites;
        internal bool FailRename { get; set; }
        internal TaskCompletionSource<bool>? DelayRename { get; set; }
        internal int ListRequests { get; private set; }
        internal int UploadCount { get; private set; }
        internal FileBrowserViewModel Browser => _remote!;
        internal string LocalPath => Path.Combine(_root, "item.txt");
        internal Window Window { get; private set; } = null!;
        internal Control View { get; private set; } = null!;
        internal ListBox List { get; private set; } = null!;
        internal LocalPathPickerDialog? Picker { get; private set; }
        internal IEnumerable<InlineFileNameEditor> Editors => List.GetVisualDescendants().OfType<InlineFileNameEditor>();
        internal InlineFileNameEditor Editing => Editors.Single(editor => editor.IsEditing);
        internal string CurrentPath => _remote?.CurrentPath ?? _local!.CurrentPath;
        internal string? Error => _remote?.ErrorMessage ?? _local?.ErrorMessage;
        internal int WriteCount => _remote is not null ? _remoteWrites : File.Exists(Path.Combine(_root, "item.txt")) ? 0 : 1;
        internal static TimeSpan DoubleTapTime => Application.Current!.PlatformSettings!.GetDoubleTapTime(PointerType.Mouse);

        internal static async Task<Harness> CreateAsync(int kind)
        {
            var h = new Harness();
            Directory.CreateDirectory(Path.Combine(h._root, "folder"));
            File.WriteAllText(Path.Combine(h._root, "item.txt"), "contents");
            if (kind == 1)
            {
                var files = Substitute.For<ISftpService>();
                files.ListDirectoryAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(_ =>
                    {
                        h.ListRequests++;
                        return Task.FromResult(h._remoteNames.Select(name => new RemoteFileInfo
                        {
                            Name = name, FullPath = "/work/" + name, IsDirectory = name == "folder", Size = 1,
                            Permissions = "", Owner = "", Group = "", LastModified = DateTime.UtcNow
                        }).ToList());
                    });
                files.RenameAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(async call =>
                    {
                        h._remoteWrites++;
                        string oldName = Path.GetFileName(call.ArgAt<string>(1));
                        string newName = Path.GetFileName(call.ArgAt<string>(2));
                        if (h.DelayRename is { } delayed) await delayed.Task;
                        if (h.FailRename) throw new IOException("rename denied");
                        h._remoteNames.Remove(oldName);
                        h._remoteNames.Add(newName);
                    });
                files.UploadFileAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(),
                        Arg.Any<IProgress<TransferProgress>?>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                    .Returns(_ => { h.UploadCount++; return Task.CompletedTask; });
                h._remote = new FileBrowserViewModel(files, Guid.NewGuid()) { IsVisible = true };
                await h._remote.NavigateToAsync("/work");
                h.View = new FileBrowserView { DataContext = h._remote, ExternalDragEnabled = false };
                h.Window = new Window { Width = 900, Height = 500, Content = h.View };
            }
            else
            {
                h._local = UnwatchedLocalFileSystem.NewPane();
                await h._local.NavigateToAsync(h._root);
                if (kind >= 2)
                {
                    h.Picker = new(h._local, false, new UploadPickerStateStore(new UploadMemoryStore()), null);
                    h.Picker.View = kind == 3 ? LocalPickerView.Icons : LocalPickerView.List;
                    h.View = h.Picker;
                    h.Window = h.Picker;
                }
                else
                {
                    h.View = new LocalFilePaneView { DataContext = h._local };
                    h.Window = new Window { Width = 700, Height = 500, Content = h.View };
                }
            }
            h.List = h.View.FindControl<ListBox>("FileList")!;
            h.Window.Show();
            Dispatcher.UIThread.RunJobs();
            h.Window.UpdateLayout();
            return h;
        }

        internal object Item(string name) => _remote is not null
            ? _remote.Files.Single(item => item.Name == name) : _local!.Entries.Single(item => item.Name == name);
        internal bool HasName(string name) => _remote is not null
            ? _remote.Files.Any(item => item.Name == name) : _local!.Entries.Any(item => item.Name == name);
        internal void Select(string name)
        {
            object item = Item(name);
            List.SelectedItems!.Clear();
            List.SelectedItems.Add(item);
            Dispatcher.UIThread.RunJobs();
            List.ContainerFromItem(item)!.Focus();
        }
        internal void RequestRename()
        {
            if (_remote is not null) _remote.RenameCommand.Execute((RemoteFileInfoViewModel)List.SelectedItem!).Subscribe();
            else _local!.RenameCommand.Execute((LocalFileEntry)List.SelectedItem!).Subscribe();
            Dispatcher.UIThread.RunJobs();
        }
        internal void Key(Key key)
        {
            Window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
            Window.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null);
            Dispatcher.UIThread.RunJobs();
        }
        internal Point NamePoint(string name)
        {
            object item = Item(name);
            var editor = Editors.Single(candidate => ReferenceEquals(candidate.DataContext, item));
            var label = editor.FindControl<TextBlock>("NameLabel")!;
            return label.TranslatePoint(new Point(Math.Min(5, label.Bounds.Width / 2), label.Bounds.Height / 2), Window)!.Value;
        }
        internal void ClickName(string name)
        {
            Point point = NamePoint(name);
            Window.MouseDown(point, MouseButton.Left);
            Window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        internal Task NavigateFolderAsync() => _remote is not null
            ? _remote.NavigateToAsync("/work/folder") : _local!.NavigateToAsync(Path.Combine(_root, "folder"));
        public void Dispose()
        {
            Window.Close();
            _local?.Dispose();
            _remote?.Detach();
            Directory.Delete(_root, recursive: true);
        }
    }
}
