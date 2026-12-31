using ReactiveUI.Primitives;
using VelaShell.Core.Models;
using VelaShell.Services;
using VelaShell.ViewModels;

namespace VelaShell.Tests.ViewModels;

[TestClass]
[TestCategory("LocalFilePane")]
public sealed class LocalFilePaneViewModelTests
{
    [TestMethod]
    public async Task InitialPath_UsesAccessibleConfiguredDirectory()
    {
        using TempDirectory temp = new();
        TransferOptions options = new() { LocalDownloadDirectory = temp.Path };

        LocalFilePaneViewModel viewModel = new(options);
        await viewModel.LoadInitialAsync();

        Assert.AreEqual(Path.GetFullPath(temp.Path), viewModel.CurrentPath);
    }

    // ---- 目录变化自动刷新 ----
    //
    // 远端面板早有静默刷新,本地面板却要手按 F5:在本地解个压、下个文件,面板还停在旧内容上。
    // 这几条钉住"挂得上、换得掉、释放得干净、监视不了时不炸"。

    [TestMethod]
    public async Task NavigatingToADirectory_StartsWatchingIt()
    {
        var fs = new FakeLocalFileSystem();
        fs.SetChildren("/a", new LocalFileSystemEntry("f.txt", "/a/f.txt", false, 1, DateTime.UtcNow));
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), fs, new FakeLocalRootProvider());

        await vm.NavigateToAsync("/a");

        Assert.AreEqual(Path.GetFullPath("/a"), fs.WatchedDirectory);
        Assert.AreEqual(1, fs.WatchCount);
    }

    [TestMethod]
    public async Task NavigatingAway_SwapsTheWatcherInsteadOfStacking()
    {
        var fs = new FakeLocalFileSystem();
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), fs, new FakeLocalRootProvider());

        await vm.NavigateToAsync("/a");
        await vm.NavigateToAsync("/b");

        Assert.AreEqual(2, fs.WatchCount);
        Assert.AreEqual(1, fs.DisposedWatchCount, "切目录必须把上一个监视器释放掉,否则句柄一路累加。");
        Assert.AreEqual(Path.GetFullPath("/b"), fs.WatchedDirectory);
    }

    [TestMethod]
    public async Task Dispose_StopsWatching()
    {
        var fs = new FakeLocalFileSystem();
        var vm = new LocalFilePaneViewModel(new TransferOptions(), fs, new FakeLocalRootProvider());
        await vm.NavigateToAsync("/a");

        vm.Dispose();

        Assert.AreEqual(1, fs.DisposedWatchCount);
        Assert.IsNull(fs.WatchedDirectory);
    }

    [TestMethod]
    public async Task UnsupportedWatch_DegradesQuietly()
    {
        // 网络盘上 FileSystemWatcher 装不起来。那只是"没有自动刷新",不是错误 ——
        // 既不该抛,也不该在面板上留一条错误信息。
        var fs = new FakeLocalFileSystem { WatchUnsupported = true };
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), fs, new FakeLocalRootProvider());

        await vm.NavigateToAsync("/a");

        Assert.AreEqual(Path.GetFullPath("/a"), vm.CurrentPath);
        Assert.IsNull(vm.ErrorMessage);
    }

    [TestMethod]
    public async Task DisposingTwice_IsSafe()
    {
        var fs = new FakeLocalFileSystem();
        var vm = new LocalFilePaneViewModel(new TransferOptions(), fs, new FakeLocalRootProvider());
        await vm.NavigateToAsync("/a");

        vm.Dispose();
        vm.Dispose();

        Assert.AreEqual(1, fs.DisposedWatchCount);
    }

    [TestMethod]
    public void ParentEntry_ExposesOnlyParentIconState()
    {
        var parent = LocalFileEntry.CreateParent(Path.GetTempPath());
        LocalFileEntry folder = new("folder", Path.Combine(Path.GetTempPath(), "folder"), true, 0, DateTime.UtcNow);
        LocalFileEntry file = new("file.txt", Path.Combine(Path.GetTempPath(), "file.txt"), false, 1, DateTime.UtcNow);

        Assert.IsFalse(parent.IsRegularDirectory);
        Assert.IsFalse(parent.IsRegularFile);
        Assert.IsTrue(folder.IsRegularDirectory);
        Assert.IsFalse(folder.IsRegularFile);
        Assert.IsFalse(file.IsRegularDirectory);
        Assert.IsTrue(file.IsRegularFile);
        Assert.AreEqual(string.Empty, parent.FormattedSize);
        Assert.AreEqual(string.Empty, parent.FormattedModifiedTime);
        Assert.AreEqual(string.Empty, folder.FormattedSize);
        Assert.AreEqual("1.0 KB", new LocalFileEntry("data", "data", false, 1024, DateTime.Now).FormattedSize);
        Assert.IsFalse(string.IsNullOrWhiteSpace(file.FormattedModifiedTime));
    }

    [TestMethod]
    public async Task RootSwitch_ChangesDirectoryAndSynchronizesSelectedRoot()
    {
        string first = Path.Combine(Path.GetTempPath(), "velashell-root-a");
        string second = Path.Combine(Path.GetTempPath(), "velashell-root-b");
        FakeLocalFileSystem fileSystem = new();
        fileSystem.SetChildren(first);
        fileSystem.SetChildren(second);
        FakeLocalRootProvider roots = new(
            new LocalRootEntry("A", first, true, first),
            new LocalRootEntry("B", second, true, second)
        );
        LocalFilePaneViewModel viewModel = new(new() { LocalDownloadDirectory = first }, fileSystem, roots);

        await viewModel.LoadInitialAsync();
        await viewModel.SwitchRootAsync(viewModel.Roots.Single(root => root.DisplayName == "B"));

        Assert.AreEqual(Path.GetFullPath(second), viewModel.CurrentPath);
        Assert.AreEqual("B", viewModel.SelectedRoot?.DisplayName);
    }

    [TestMethod]
    public async Task RootSwitch_InaccessibleRootFailsClosed()
    {
        string accessible = Path.Combine(Path.GetTempPath(), "velashell-root-accessible");
        string inaccessible = Path.Combine(Path.GetTempPath(), "velashell-root-inaccessible");
        FakeLocalFileSystem fileSystem = new();
        fileSystem.SetChildren(accessible);
        FakeLocalRootProvider roots = new(
            new LocalRootEntry("Accessible", accessible, true, accessible),
            new LocalRootEntry("Unavailable", inaccessible, false, inaccessible)
        );
        LocalFilePaneViewModel viewModel = new(new() { LocalDownloadDirectory = accessible }, fileSystem, roots);

        await viewModel.LoadInitialAsync();
        await viewModel.SwitchRootAsync(viewModel.Roots.Single(root => !root.IsAccessible));

        Assert.AreNotEqual(Path.GetFullPath(inaccessible), viewModel.CurrentPath);
        Assert.IsNull(viewModel.ErrorMessage);
    }

    [TestMethod]
    public async Task RefreshRoots_ReplacesRootsAndKeepsLongestContainingRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "velashell-root");
        string nested = Path.Combine(root, "nested");
        FakeLocalFileSystem fileSystem = new();
        fileSystem.SetChildren(root, new LocalFileSystemEntry("nested", nested, true, 0, DateTime.Now));
        fileSystem.SetChildren(nested);
        FakeLocalRootProvider roots = new(new LocalRootEntry("Root", root, true, root));
        LocalFilePaneViewModel viewModel = new(new() { LocalDownloadDirectory = root }, fileSystem, roots);

        await viewModel.LoadInitialAsync();
        await viewModel.NavigateToAsync(nested);
        roots.Set(new LocalRootEntry("Nested", nested, true, nested));
        await viewModel.RefreshRootsAsync();

        Assert.AreEqual("Nested", viewModel.SelectedRoot?.DisplayName);
    }

    [TestMethod]
    public async Task PhysicalRoots_UseNeutralHomeLabelAndCanonicalTooltips()
    {
        IReadOnlyList<LocalRootEntry> roots = await new PhysicalLocalRootProvider().EnumerateAsync(CancellationToken.None);
        LocalRootEntry home = roots.Single(root =>
            string.Equals(root.FullPath, Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

        Assert.AreEqual("~", home.DisplayName);
        Assert.AreEqual(home.FullPath, home.Tooltip);
        Assert.Contains(root => root.FullPath == (OperatingSystem.IsWindows() ? Path.GetPathRoot(home.FullPath) : "/"), roots);
    }

    [TestMethod]
    public void LinuxMountFilteringAndFormatting_FollowNautilusAndPosixConventions()
    {
        Assert.IsTrue(PhysicalLocalRootProvider.IsRelevantLinuxMount("/run/media/joe/USB_DATA", "exfat"));
        Assert.IsTrue(PhysicalLocalRootProvider.IsRelevantLinuxMount("/media/joe/BackupSSD", "ext4"));
        Assert.IsTrue(PhysicalLocalRootProvider.IsRelevantLinuxMount("/mnt/c", "drvfs"));
        Assert.IsTrue(PhysicalLocalRootProvider.IsRelevantLinuxMount("/mnt/nas", "cifs"));
        Assert.IsTrue(PhysicalLocalRootProvider.IsRelevantLinuxMount("/data", "xfs"));

        Assert.IsFalse(PhysicalLocalRootProvider.IsRelevantLinuxMount("/", "ext4"));
        Assert.IsFalse(PhysicalLocalRootProvider.IsRelevantLinuxMount("/home", "ext4"));
        Assert.IsFalse(PhysicalLocalRootProvider.IsRelevantLinuxMount("/boot/efi", "vfat"));
        Assert.IsFalse(PhysicalLocalRootProvider.IsRelevantLinuxMount("/proc", "proc"));
        Assert.IsFalse(PhysicalLocalRootProvider.IsRelevantLinuxMount("/sys/fs/cgroup", "cgroup2"));
        Assert.IsFalse(PhysicalLocalRootProvider.IsRelevantLinuxMount("/run/user/1000", "tmpfs"));
        Assert.IsFalse(PhysicalLocalRootProvider.IsRelevantLinuxMount("/run/media/joe", "tmpfs"));
        Assert.IsFalse(PhysicalLocalRootProvider.IsRelevantLinuxMount("/snap/core22/1722", "squashfs"));
        Assert.IsFalse(PhysicalLocalRootProvider.IsRelevantLinuxMount("/var/lib/docker/overlay2/abc", "overlay"));

        Assert.AreEqual("USB_DATA", PhysicalLocalRootProvider.FormatLinuxMountLabel("/run/media/joe/USB_DATA", "joe"));
        Assert.AreEqual("BackupSSD", PhysicalLocalRootProvider.FormatLinuxMountLabel("/media/joe/BackupSSD/", "joe"));
        Assert.AreEqual("/mnt/c", PhysicalLocalRootProvider.FormatLinuxMountLabel("/mnt/c", "joe"));
        Assert.AreEqual("/data", PhysicalLocalRootProvider.FormatLinuxMountLabel("/data/", "joe"));
    }

    [TestMethod]
    public void MacVolumesEnumeration_ListsVisibleVolumesByFinderName_AndSkipsHiddenEntries()
    {
        using TempDirectory temp = new();
        Directory.CreateDirectory(Path.Combine(temp.Path, "Samsung_T7"));
        Directory.CreateDirectory(Path.Combine(temp.Path, "ProjectDMG"));
        Directory.CreateDirectory(Path.Combine(temp.Path, ".timemachine"));
        Directory.CreateDirectory(Path.Combine(temp.Path, ".Spotlight-V100"));

        IReadOnlyList<(string DisplayName, string FullPath)> volumes = PhysicalLocalRootProvider.EnumerateMacVolumes(temp.Path);

        Assert.AreSequenceEqual(
            ["ProjectDMG", "Samsung_T7"],
            [.. volumes.Select(v => v.DisplayName)]);
        Assert.AreSequenceEqual(
            [Path.GetFullPath(Path.Combine(temp.Path, "ProjectDMG")), Path.GetFullPath(Path.Combine(temp.Path, "Samsung_T7"))],
            [.. volumes.Select(v => v.FullPath)]);
    }

    [TestMethod]
    public void ResolvePathInput_ExpandsPosixVariables_WhilePreservingUnknownDollarNames()
    {
        string home = UserPathResolver.Home;
        string baseDir = Path.GetFullPath(Path.GetTempPath());

        Assert.AreEqual(
            Path.GetFullPath(Path.Combine(home, "Downloads")),
            LocalFilePaneViewModel.ResolvePathInput("$HOME/Downloads", baseDir));
        Assert.AreEqual(
            Path.GetFullPath(Path.Combine(home, "Documents", "spec.md")),
            LocalFilePaneViewModel.ResolvePathInput("${HOME}/Documents/spec.md", baseDir));
        Assert.AreEqual(
            Path.GetFullPath(Path.Combine(baseDir, "$RECYCLE.BIN")),
            LocalFilePaneViewModel.ResolvePathInput("$RECYCLE.BIN", baseDir),
            "未定义为环境变量的 $RECYCLE.BIN 等目录名不得被清空或误替换。");
    }

    [TestMethod]
    public async Task InitialPath_FallsBackToHome_WhenConfiguredDirectoryIsInvalid()
    {
        TransferOptions options = new()
        {
            LocalDownloadDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
        };

        LocalFilePaneViewModel viewModel = new(options);
        await viewModel.LoadInitialAsync();

        Assert.AreEqual(
            Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            viewModel.CurrentPath
        );
    }

    [TestMethod]
    public async Task InitialPath_FallsBackToHome_WhenConfiguredPathIsMalformed()
    {
        TransferOptions options = new() { LocalDownloadDirectory = "\0malformed" };
        LocalFilePaneViewModel viewModel = new(options);

        await viewModel.LoadInitialAsync();

        Assert.AreEqual(
            Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            viewModel.CurrentPath
        );
    }

    [TestMethod]
    public async Task Listing_NavigatesSortsAndPreservesMultiSelection()
    {
        using TempDirectory temp = new();
        Directory.CreateDirectory(Path.Combine(temp.Path, "z-folder"));
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "b.txt"), "b");
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "a.txt"), "a");
        LocalFilePaneViewModel viewModel = new(new() { LocalDownloadDirectory = temp.Path });

        await viewModel.LoadInitialAsync();
        Assert.AreEqual("z-folder", viewModel.Entries[1].Name);
        viewModel.SelectedEntries.Add(viewModel.Entries.Single(entry => entry.Name == "b.txt"));
        viewModel.SelectedEntries.Add(viewModel.Entries.Single(entry => entry.Name == "a.txt"));
        viewModel.SortCommand.Execute("name").Subscribe();
        Assert.IsTrue(viewModel.SortDescending);
        Assert.HasCount(2, viewModel.SelectedEntries);

        await viewModel.NavigateToAsync(Path.Combine(temp.Path, "z-folder"));
        Assert.AreEqual(Path.Combine(temp.Path, "z-folder"), viewModel.CurrentPath);
        await viewModel.GoUpAsync();
        Assert.AreEqual(Path.GetFullPath(temp.Path), viewModel.CurrentPath);
    }

    [TestMethod]
    public async Task Refresh_SetsErrorState_AndRetainsRows()
    {
        using TempDirectory temp = new();
        string file = Path.Combine(temp.Path, "file.txt");
        await File.WriteAllTextAsync(file, "data");
        LocalFilePaneViewModel viewModel = new(new() { LocalDownloadDirectory = temp.Path });
        await viewModel.LoadInitialAsync();
        int rowCount = viewModel.Entries.Count;

        string inaccessible = Path.Combine(temp.Path, "missing");
        await viewModel.NavigateToAsync(inaccessible);

        Assert.AreEqual(Path.GetFullPath(temp.Path), viewModel.CurrentPath);
        Assert.HasCount(rowCount, viewModel.Entries);
        Assert.IsFalse(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
    }

    [TestMethod]
    public async Task Delete_RequiresConfirmation_AndHonorsRejectAndAccept()
    {
        using TempDirectory temp = new();
        string file = Path.Combine(temp.Path, "delete.txt");
        await File.WriteAllTextAsync(file, "data");
        LocalFilePaneViewModel viewModel = new(new() { LocalDownloadDirectory = temp.Path });
        await viewModel.LoadInitialAsync();
        LocalFileEntry entry = viewModel.Entries.Single(item => item.Name == "delete.txt");

        viewModel.ConfirmDelete = _ => Task.FromResult(false);
        await viewModel.DeleteItemAsync(entry);
        Assert.IsTrue(File.Exists(file));

        viewModel.ConfirmDelete = _ => Task.FromResult(true);
        await viewModel.DeleteItemAsync(entry);
        Assert.IsFalse(File.Exists(file));
    }

    [TestMethod]
    public async Task Delete_CancellationLeavesRemainingTreeAndCanBeRetried()
    {
        using TempDirectory temp = new();
        string folder = Path.Combine(temp.Path, "folder");
        Directory.CreateDirectory(Path.Combine(folder, "nested"));
        await File.WriteAllTextAsync(Path.Combine(folder, "nested", "file.txt"), "data");
        LocalFilePaneViewModel viewModel = new(new() { LocalDownloadDirectory = temp.Path })
        {
            ConfirmDelete = _ => Task.FromResult(true),
        };
        await viewModel.LoadInitialAsync();
        LocalFileEntry entry = viewModel.Entries.Single(item => item.Name == "folder");

        using (CancellationTokenSource cancelled = new())
        {
            cancelled.Cancel();
            await viewModel.DeleteItemAsync(entry, cancelled.Token);
        }
        Assert.IsTrue(Directory.Exists(folder));

        using (CancellationTokenSource interruptedAgain = new())
        {
            interruptedAgain.Cancel();
            await viewModel.DeleteItemAsync(entry, interruptedAgain.Token);
        }
        Assert.IsTrue(Directory.Exists(folder));

        await viewModel.DeleteItemAsync(entry);
        Assert.IsFalse(Directory.Exists(folder));
    }

    [TestMethod]
    public async Task Delete_ReparseDirectoryEntryIsDeletedWithoutEnumeratingItsTarget()
    {
        string root = Path.Combine(Path.GetTempPath(), $"velashell-fake-local-{Guid.NewGuid():N}");
        string folder = Path.Combine(root, "folder");
        string link = Path.Combine(folder, "outside-link");
        string outside = Path.Combine(root, "outside");
        FakeLocalFileSystem fileSystem = new();
        fileSystem.SetChildren(
            root,
            new LocalFileSystemEntry("folder", folder, true, 0, DateTime.UtcNow)
        );
        fileSystem.SetChildren(
            folder,
            new LocalFileSystemEntry("outside-link", link, true, 0, DateTime.UtcNow, true)
        );
        fileSystem.SetChildren(
            outside,
            new LocalFileSystemEntry("must-survive.txt", Path.Combine(outside, "must-survive.txt"), false, 1, DateTime.UtcNow)
        );
        LocalFilePaneViewModel viewModel = new(
            new() { LocalDownloadDirectory = root },
            fileSystem
        )
        {
            ConfirmDelete = _ => Task.FromResult(true),
        };

        await viewModel.NavigateToAsync(root);
        await viewModel.DeleteItemAsync(viewModel.Entries.Single(item => item.Name == "folder"));

        Assert.DoesNotContain(outside, fileSystem.EnumeratedPaths);
        Assert.Contains(link, fileSystem.DeletedDirectories);
        Assert.Contains(folder, fileSystem.DeletedDirectories);
        Assert.DoesNotContain(Path.Combine(outside, "must-survive.txt"), fileSystem.DeletedFiles);
    }

    [TestMethod]
    public async Task Delete_CancellationAfterFirstChildStopsRecursiveTraversalDeterministically()
    {
        string root = Path.Combine(Path.GetTempPath(), $"velashell-fake-local-{Guid.NewGuid():N}");
        string folder = Path.Combine(root, "folder");
        string first = Path.Combine(folder, "01-first.txt");
        string second = Path.Combine(folder, "02-second.txt");
        FakeLocalFileSystem fileSystem = new();
        fileSystem.SetChildren(
            root,
            new LocalFileSystemEntry("folder", folder, true, 0, DateTime.UtcNow)
        );
        fileSystem.SetChildren(
            folder,
            new LocalFileSystemEntry("01-first.txt", first, false, 1, DateTime.UtcNow),
            new LocalFileSystemEntry("02-second.txt", second, false, 1, DateTime.UtcNow)
        );
        using CancellationTokenSource cancellation = new();
        fileSystem.AfterFirstDeletion = cancellation.Cancel;
        LocalFilePaneViewModel viewModel = new(
            new() { LocalDownloadDirectory = root },
            fileSystem
        )
        {
            ConfirmDelete = _ => Task.FromResult(true),
        };

        await viewModel.NavigateToAsync(root);
        await viewModel.DeleteItemAsync(
            viewModel.Entries.Single(item => item.Name == "folder"),
            cancellation.Token
        );

        Assert.Contains(first, fileSystem.DeletedFiles);
        Assert.DoesNotContain(second, fileSystem.DeletedFiles);
        Assert.DoesNotContain(folder, fileSystem.DeletedDirectories);
        Assert.Contains(folder, fileSystem.EnumeratedPaths);
    }

    [TestMethod]
    [DataRow("C:\\absolute.txt")]
    [DataRow("..")]
    [DataRow(".")]
    [DataRow("nested/name.txt")]
    [DataRow("nested\\name.txt")]
    public void Destination_RejectsUnsafeRemoteNames(string name)
    {
        using TempDirectory temp = new();
        Assert.IsFalse(LocalPathSafety.TryResolveDestination(temp.Path, name, out _));
    }

    [TestMethod]
    public void Destination_HandlesWindowsReservedDeviceNamesByPlatform()
    {
        using TempDirectory temp = new();
        bool safe = LocalPathSafety.TryResolveDestination(temp.Path, "CON", out _);

        Assert.AreEqual(!OperatingSystem.IsWindows(), safe);
    }

    [TestMethod]
    public void Destination_CanonicalizesInsideCurrentDirectory()
    {
        using TempDirectory temp = new();
        string? resolved = LocalPathSafety.ResolveDestination(temp.Path, "report.txt");

        Assert.AreEqual(Path.Combine(Path.GetFullPath(temp.Path), "report.txt"), resolved);
    }

    [TestMethod]
    public void Destination_RejectsExistingSymlinkChild()
    {
        using TempDirectory root = new();
        using TempDirectory outside = new();
        string link = Path.Combine(root.Path, "linked");
        try
        {
            Directory.CreateSymbolicLink(link, outside.Path);
        }
        catch (Exception ex) when (
            ex is UnauthorizedAccessException
                or PlatformNotSupportedException
                or IOException
        )
        {
            Assert.Inconclusive($"Symlink creation is unavailable: {ex.Message}");
            return;
        }

        Assert.IsFalse(LocalPathSafety.TryResolveDestination(root.Path, "linked", out _));
    }

    // ---- 手动输入路径 ----
    //
    // 上传选择器的路径栏:敲(或贴)一条路径回车直达,不必在面包屑里一级级点。

    /// <summary>测试用的虚拟目录树根;只经过 FakeLocalFileSystem,不碰磁盘。</summary>
    private static readonly string FakeRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "vela-fake-local"));

    private static string Fake(params string[] parts) => Path.Combine([FakeRoot, .. parts]);

    /// <summary>FakeRoot\Books\123\35 下有 fxyc.txt 与子目录 deeper,FakeRoot 下有 Books。</summary>
    private static FakeLocalFileSystem BooksTree()
    {
        var fs = new FakeLocalFileSystem();
        fs.SetChildren(FakeRoot, new LocalFileSystemEntry("Books", Fake("Books"), true, 0, DateTime.UtcNow));
        fs.SetChildren(
            Fake("Books", "123", "35"),
            new LocalFileSystemEntry("deeper", Fake("Books", "123", "35", "deeper"), true, 0, DateTime.UtcNow),
            new LocalFileSystemEntry("abc.txt", Fake("Books", "123", "35", "abc.txt"), false, 3, DateTime.UtcNow),
            new LocalFileSystemEntry("fxyc.txt", Fake("Books", "123", "35", "fxyc.txt"), false, 4, DateTime.UtcNow)
        );
        return fs;
    }

    [TestMethod]
    public async Task BeginPathEdit_PrefillsTheCurrentPath_AndAsksTheViewToFocusTheBox()
    {
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), BooksTree(), new FakeLocalRootProvider());
        await vm.NavigateToAsync(FakeRoot);
        int activated = 0;
        vm.PathEditActivated += (_, _) => activated++;

        vm.BeginPathEdit();
        vm.BeginPathEdit();

        Assert.IsTrue(vm.IsPathEditing);
        Assert.AreEqual(FakeRoot, vm.PathEditText);
        Assert.AreEqual(1, activated, "已在输入态时再进一次不该重置文本、也不该再抢一次焦点。");
    }

    [TestMethod]
    public async Task CommittingADirectory_NavigatesThere_AndLeavesEditMode()
    {
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), BooksTree(), new FakeLocalRootProvider());
        await vm.NavigateToAsync(FakeRoot);
        vm.BeginPathEdit();
        vm.PathEditText = Fake("Books", "123", "35");

        await vm.CommitPathEditAsync();

        Assert.AreEqual(Fake("Books", "123", "35"), vm.CurrentPath);
        Assert.IsFalse(vm.IsPathEditing);
        Assert.IsNull(vm.ErrorMessage);
        Assert.IsEmpty(vm.SelectedEntries, "进目录不该顺手选中什么。");
    }

    [TestMethod]
    public async Task CommittingAFilePath_OpensItsFolder_AndSelectsTheFile()
    {
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), BooksTree(), new FakeLocalRootProvider());
        await vm.NavigateToAsync(FakeRoot);
        vm.BeginPathEdit();
        // 大小写照抄:Linux / macOS 上文件名分大小写(视图模型按平台比较),这个假文件系统却一概不分。
        vm.PathEditText = Fake("Books", "123", "35", "fxyc.txt");

        await vm.CommitPathEditAsync();

        Assert.AreEqual(Fake("Books", "123", "35"), vm.CurrentPath);
        Assert.IsFalse(vm.IsPathEditing);
        Assert.AreSequenceEqual(["fxyc.txt"], [.. vm.SelectedEntries.Select(entry => entry.Name)]);
    }

    [TestMethod]
    public async Task CommittingAMissingPath_StaysInEditMode_WithTheTextKept()
    {
        FakeLocalFileSystem fs = BooksTree();
        fs.MissingDirectories.Add(Fake("Books", "123", "36"));
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), fs, new FakeLocalRootProvider());
        await vm.NavigateToAsync(FakeRoot);
        vm.BeginPathEdit();
        vm.PathEditText = Fake("Books", "123", "36");

        await vm.CommitPathEditAsync();

        Assert.IsTrue(vm.IsPathEditing, "输错了要能就地改一个字再回车,不能把输入框收掉。");
        Assert.AreEqual(Fake("Books", "123", "36"), vm.PathEditText);
        Assert.AreEqual(FakeRoot, vm.CurrentPath, "导航失败时留在原目录。");
        Assert.IsNotNull(vm.ErrorMessage);
    }

    [TestMethod]
    public async Task CommittingBlank_JustLeavesEditMode()
    {
        FakeLocalFileSystem fs = BooksTree();
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), fs, new FakeLocalRootProvider());
        await vm.NavigateToAsync(FakeRoot);
        int enumerated = fs.EnumeratedPaths.Count;
        vm.BeginPathEdit();
        vm.PathEditText = "   ";

        await vm.CommitPathEditAsync();

        Assert.IsFalse(vm.IsPathEditing);
        Assert.HasCount(enumerated, fs.EnumeratedPaths, "空白不该触发任何列举。");
    }

    [TestMethod]
    public void ResolvePathInput_StripsTheQuotesThatExplorersCopyAsPathAdds() => Assert.AreEqual(Fake("Books", "123"), LocalFilePaneViewModel.ResolvePathInput($"  \"{Fake("Books", "123")}\"  ", FakeRoot));

    [TestMethod]
    public void ResolvePathInput_ResolvesRelativePathsAgainstTheCurrentDirectory()
    {
        string current = Fake("Books", "123");

        Assert.AreEqual(Fake("Books", "123", "35"), LocalFilePaneViewModel.ResolvePathInput("35", current));
        Assert.AreEqual(Fake("Books"), LocalFilePaneViewModel.ResolvePathInput("..", current));
    }

    [TestMethod]
    public void ResolvePathInput_ExpandsTheHomeDirectory()
    {
        string home = UserPathResolver.Home;

        Assert.AreEqual(Path.GetFullPath(home), LocalFilePaneViewModel.ResolvePathInput("~", FakeRoot));
        Assert.AreEqual(Path.GetFullPath(Path.Combine(home, "Docs")), LocalFilePaneViewModel.ResolvePathInput("~/Docs", FakeRoot));
    }

    [TestMethod]
    public void ResolvePathInput_ExpandsEnvironmentVariables()
    {
        const string name = "VELA_PICKER_PATH_TEST";
        Environment.SetEnvironmentVariable(name, Fake("Books"));
        try
        {
            Assert.AreEqual(Fake("Books", "123"), LocalFilePaneViewModel.ResolvePathInput($"%{name}%{Path.DirectorySeparatorChar}123", FakeRoot));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)] // 盘符只在 Windows 上有意义。
    public void ResolvePathInput_TreatsABareDriveLetterAsTheDriveRoot()
    {

        // 按 Windows 的规矩 "D:" 是「D 盘上的当前目录」;当前就在 D 盘深处时尤其容易原地不动。
        Assert.AreEqual(@"D:\", LocalFilePaneViewModel.ResolvePathInput("D:", @"D:\Books\123"));
        Assert.AreEqual(@"E:\", LocalFilePaneViewModel.ResolvePathInput("E:", @"C:\Users"));
    }

    [TestMethod]
    public void ResolvePathInput_ReturnsNullForBlankInput()
    {
        Assert.IsNull(LocalFilePaneViewModel.ResolvePathInput("  ", FakeRoot));
        Assert.IsNull(LocalFilePaneViewModel.ResolvePathInput("\"\"", FakeRoot));
        Assert.IsNull(LocalFilePaneViewModel.ResolvePathInput(null, FakeRoot));
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"velashell-local-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, true);
            }
        }
    }

    private static readonly LocalShellInfo TerminalPwsh = new("pwsh", "PowerShell 7", "pwsh.exe");
    private static readonly LocalShellInfo TerminalCmd = new("cmd", "Command Prompt", "cmd.exe");

    [TestMethod]
    public async Task LocalPane_OpenContainingDirectory_UsesSelectedItemLocation()
    {
        var fs = new FakeLocalFileSystem();
        string work = Path.GetFullPath("/work");
        fs.SetChildren(work,
            new LocalFileSystemEntry("src", Path.Combine(work, "src"), true, 0, DateTime.UtcNow),
            new LocalFileSystemEntry("readme.md", Path.Combine(work, "readme.md"), false, 1, DateTime.UtcNow));
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), fs, new FakeLocalRootProvider());
        await vm.NavigateToAsync(work);
        List<string> opened = [];
        vm.OpenLocalPath = path =>
        {
            opened.Add(path);
            return Task.CompletedTask;
        };

        vm.SelectedEntries.Add(vm.Entries.Single(e => e.Name == "readme.md"));
        await vm.OpenContainingDirectoryCommand.Execute().FirstAsync();
        vm.SelectedEntries.Clear();
        vm.SelectedEntries.Add(vm.Entries.Single(e => e.Name == "src"));
        await vm.OpenContainingDirectoryCommand.Execute().FirstAsync();

        Assert.HasCount(2, opened);
        Assert.AreEqual(Path.Combine(work, "readme.md"), opened[0]);
        Assert.AreEqual(Path.Combine(work, "src"), opened[1]);
    }

    [TestMethod]
    public async Task LocalPane_OpenContainingDirectory_IgnoresAmbiguousOrParentSelection()
    {
        var fs = new FakeLocalFileSystem();
        string work = Path.GetFullPath("/work");
        fs.SetChildren(work, new LocalFileSystemEntry("readme.md", Path.Combine(work, "readme.md"), false, 1, DateTime.UtcNow));
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), fs, new FakeLocalRootProvider());
        await vm.NavigateToAsync(work);
        List<string> opened = [];
        vm.OpenLocalPath = path =>
        {
            opened.Add(path);
            return Task.CompletedTask;
        };

        vm.SelectedEntries.Add(vm.Entries.Single(e => e.IsParentEntry));
        bool parentOnly = await vm.OpenContainingDirectoryCommand.CanExecute.FirstAsync();
        vm.SelectedEntries.Clear();
        vm.SelectedEntries.Add(vm.Entries.Single(e => e.Name == "readme.md"));
        bool single = await vm.OpenContainingDirectoryCommand.CanExecute.FirstAsync();
        vm.SelectedEntries.Add(vm.Entries.Single(e => e.IsParentEntry));
        bool multiple = await vm.OpenContainingDirectoryCommand.CanExecute.FirstAsync();

        Assert.IsFalse(parentOnly);
        Assert.IsTrue(single);
        Assert.IsFalse(multiple);
        Assert.IsEmpty(opened);
    }

    [TestMethod]
    public async Task LocalPane_OpenContainingDirectory_IsDisabledWithoutHostCallback()
    {
        var fs = new FakeLocalFileSystem();
        string work = Path.GetFullPath("/work");
        fs.SetChildren(work, new LocalFileSystemEntry("readme.md", Path.Combine(work, "readme.md"), false, 1, DateTime.UtcNow));
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), fs, new FakeLocalRootProvider());
        await vm.NavigateToAsync(work);
        vm.SelectedEntries.Add(vm.Entries.Single(e => e.Name == "readme.md"));

        bool withoutCallback = await vm.OpenContainingDirectoryCommand.CanExecute.FirstAsync();
        vm.OpenLocalPath = _ => Task.CompletedTask;
        bool withCallback = await vm.OpenContainingDirectoryCommand.CanExecute.FirstAsync();

        Assert.IsFalse(withoutCallback);
        Assert.IsTrue(withCallback);
    }

    [TestMethod]
    public async Task LocalPane_OpenContainingDirectory_ReportsLaunchFailureInsteadOfThrowing()
    {
        var fs = new FakeLocalFileSystem();
        string work = Path.GetFullPath("/work");
        fs.SetChildren(work, new LocalFileSystemEntry("readme.md", Path.Combine(work, "readme.md"), false, 1, DateTime.UtcNow));
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), fs, new FakeLocalRootProvider());
        await vm.NavigateToAsync(work);
        vm.OpenLocalPath = _ => throw new System.ComponentModel.Win32Exception(2, "explorer missing");
        vm.SelectedEntries.Add(vm.Entries.Single(e => e.Name == "readme.md"));

        await vm.OpenContainingDirectoryCommand.Execute().FirstAsync();

        Assert.Contains("explorer missing", vm.ErrorMessage!);
    }

    // ---- 本地文件栏右键「在此处打开本地终端」(方案 D) ----

    [TestMethod]
    public void LocalPane_OffersTheMenuOnlyWhenTheHostWiresIt()
    {
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), new FakeLocalFileSystem(), new FakeLocalRootProvider());
        Assert.IsFalse(vm.CanOpenLocalTerminalHere, "本地路径选择对话框里没有这一项");

        vm.OpenLocalTerminalAt = (_, _) => Task.CompletedTask;
        Assert.IsFalse(vm.CanOpenLocalTerminalHere, "没有可列的 shell 时也不出现");

        vm.LocalShellMenuItems = [new LocalShellMenuItem(TerminalPwsh)];
        Assert.IsTrue(vm.CanOpenLocalTerminalHere);
    }

    [TestMethod]
    public async Task LocalPane_StartsInTheRightClickedFolder_OtherwiseTheCurrentDirectory()
    {
        var fs = new FakeLocalFileSystem();
        string work = Path.GetFullPath("/work");
        fs.SetChildren(work,
            new LocalFileSystemEntry("src", Path.Combine(work, "src"), true, 0, DateTime.UtcNow),
            new LocalFileSystemEntry("readme.md", Path.Combine(work, "readme.md"), false, 1, DateTime.UtcNow));
        using var vm = new LocalFilePaneViewModel(new TransferOptions(), fs, new FakeLocalRootProvider());
        await vm.NavigateToAsync(work);
        List<(LocalShellInfo Shell, string Directory)> opened = [];
        vm.LocalShellMenuItems = [new LocalShellMenuItem(TerminalPwsh), new LocalShellMenuItem(TerminalCmd)];
        vm.OpenLocalTerminalAt = (shell, directory) =>
        {
            opened.Add((shell, directory));
            return Task.CompletedTask;
        };

        await vm.OpenLocalTerminalHereCommand.Execute(TerminalCmd).FirstAsync();
        vm.SelectedEntries.Add(vm.Entries.Single(e => e.Name == "src"));
        await vm.OpenLocalTerminalHereCommand.Execute(TerminalPwsh).FirstAsync();
        vm.SelectedEntries.Clear();
        vm.SelectedEntries.Add(vm.Entries.Single(e => e.Name == "readme.md"));
        await vm.OpenLocalTerminalHereCommand.Execute(TerminalPwsh).FirstAsync();

        Assert.HasCount(3, opened);
        Assert.AreEqual((TerminalCmd, vm.CurrentPath), opened[0], "什么都没选:当前目录");
        Assert.AreSame(TerminalPwsh, opened[1].Shell);
        Assert.AreEqual(vm.Entries.Single(e => e.Name == "src").FullPath, opened[1].Directory, "右键点在文件夹上:那个文件夹");
        Assert.AreEqual(vm.CurrentPath, opened[2].Directory, "点在文件上:仍是当前目录");
    }

    private sealed class FakeLocalFileSystem : ILocalFileSystem
    {
        private readonly Dictionary<string, IReadOnlyList<LocalFileSystemEntry>> _children = [with(
            StringComparer.OrdinalIgnoreCase
        )];

        public List<string> EnumeratedPaths { get; } = [];
        public List<string> DeletedFiles { get; } = [];
        public List<string> DeletedDirectories { get; } = [];
        public Action? AfterFirstDeletion { get; set; }

        public void SetChildren(string path, params LocalFileSystemEntry[] children) =>
            _children[path] = children;

        public Task<IReadOnlyList<LocalFileSystemEntry>> EnumerateAsync(
            string path,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnumeratedPaths.Add(path);
            if (MissingDirectories.Contains(path))
            {
                return Task.FromException<IReadOnlyList<LocalFileSystemEntry>>(
                    new DirectoryNotFoundException($"Could not find a part of the path '{path}'."));
            }
            return Task.FromResult(_children.GetValueOrDefault(path, []));
        }

        /// <summary>列举时报"目录不存在"的路径。</summary>
        public HashSet<string> MissingDirectories { get; } = [with(StringComparer.OrdinalIgnoreCase)];

        public Task DeleteFileAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeletedFiles.Add(path);
            AfterFirstDeletion?.Invoke();
            return Task.CompletedTask;
        }

        public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeletedDirectories.Add(path);
            return Task.CompletedTask;
        }

        public Task MoveAsync(string sourcePath, string destPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<long> GetFileSizeAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LocalFileSystemEntry? file = _children.Values
                .SelectMany(children => children)
                .FirstOrDefault(entry => !entry.IsDirectory && string.Equals(entry.FullPath, path, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(file?.SizeBytes ?? -1L);
        }

        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<Stream>(new MemoryStream());
        }

        public Task<Stream> OpenWriteAsync(string path, FileMode mode, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<Stream>(new MemoryStream());
        }

        // ---- 目录监视(自动刷新) ----

        /// <summary>当前被监视的目录;没在监视时为 null。</summary>
        public string? WatchedDirectory { get; private set; }

        /// <summary>累计装过的监视器数量(切目录应当是"换一个",不是"再加一个")。</summary>
        public int WatchCount { get; private set; }

        /// <summary>已释放的监视器数量。</summary>
        public int DisposedWatchCount { get; private set; }

        /// <summary>置 true 时 <see cref="Watch" /> 返回 null,模拟网络盘等监视不了的情形。</summary>
        public bool WatchUnsupported { get; set; }

        private Action? _onChanged;

        /// <summary>模拟目录发生了变化。</summary>
        public void RaiseChanged() => _onChanged?.Invoke();

        public IDisposable? Watch(string directory, Action onChanged)
        {
            if (WatchUnsupported)
            {
                return null;
            }
            WatchedDirectory = directory;
            WatchCount++;
            _onChanged = onChanged;
            return new WatchHandle(this);
        }

        private sealed class WatchHandle(FakeLocalFileSystem owner) : IDisposable
        {
            public void Dispose()
            {
                owner.DisposedWatchCount++;
                owner.WatchedDirectory = null;
                owner._onChanged = null;
            }
        }
    }

    private sealed class FakeLocalRootProvider(params LocalRootEntry[] roots) : ILocalRootProvider
    {
        private IReadOnlyList<LocalRootEntry> _roots = roots;

        public void Set(params LocalRootEntry[] roots) => _roots = roots;

        public Task<IReadOnlyList<LocalRootEntry>> EnumerateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_roots);
        }
    }
}
