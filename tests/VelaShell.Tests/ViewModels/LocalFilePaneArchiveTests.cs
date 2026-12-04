using ReactiveUI.Primitives;
using VelaShell.Core.Archives;
using VelaShell.Core.Resources;
using VelaShell.Core.Sftp;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;

namespace VelaShell.Tests.ViewModels;

/// <summary>
/// 本地栏右键「压缩为」「解压到」:弹窗里的名字怎么落成路径、什么时候拒绝或要确认、做完选中新包、
/// 多个包逐个解并汇总、缺工具时给安装命令、菜单项的显隐。执行用假服务(真正的压缩在 Core 的 LocalArchiveServiceTests 里验)。
/// </summary>
[TestClass]
[TestCategory("LocalFilePane")]
public sealed class LocalFilePaneArchiveTests
{
    private string _root = string.Empty;

    [TestInitialize]
    public void CreateRoot() =>
        _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "vela-pane-archive-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    [TestCleanup]
    public void RemoveRoot() => Directory.Delete(_root, recursive: true);

    private sealed class FakeArchiveService : ILocalArchiveService
    {
        public LocalArchiveCapabilities Capabilities { get; set; } = new(
            [LocalArchiveFormat.Zip, LocalArchiveFormat.Tar, LocalArchiveFormat.TarGz, LocalArchiveFormat.TarZst],
            new HashSet<LocalArchiveFormat> { LocalArchiveFormat.Zip, LocalArchiveFormat.Tar, LocalArchiveFormat.TarGz, LocalArchiveFormat.TarZst });

        public List<(LocalArchiveFormat Format, string Output, string[] Items)> Compressed { get; } = [];

        public List<(string Archive, string Destination)> Extracted { get; } = [];

        public List<ArchiveEncryption?> Encryptions { get; } = [];

        public List<(string Archive, string? Password)> PasswordAttempts { get; } = [];

        public Func<string, LocalArchiveOutcome> ExtractResult { get; set; } = _ => new(LocalArchiveStatus.Completed);

        /// <summary>设了就按(包, 密码)给结论,优先于 <see cref="ExtractResult" />。</summary>
        public Func<string, string?, LocalArchiveOutcome>? ExtractWithPassword { get; set; }

        public LocalArchiveCapabilities GetCapabilities() => Capabilities;

        public Task<LocalArchiveOutcome> CompressAsync(LocalArchiveFormat format, string outputPath, IReadOnlyList<string> items, ArchiveEncryption? encryption = null, CancellationToken cancellationToken = default)
        {
            Compressed.Add((format, outputPath, [.. items]));
            Encryptions.Add(encryption);
            File.WriteAllText(outputPath, "archive");
            return Task.FromResult(new LocalArchiveOutcome(LocalArchiveStatus.Completed));
        }

        public List<ArchiveConflictResolver?> Resolvers { get; } = [];

        public Task<LocalArchiveOutcome> ExtractAsync(string archivePath, string destinationDirectory, string? password = null, ArchiveConflictResolver? resolveConflict = null, CancellationToken cancellationToken = default)
        {
            Resolvers.Add(resolveConflict);
            Extracted.Add((archivePath, destinationDirectory));
            PasswordAttempts.Add((archivePath, password));
            return Task.FromResult(ExtractWithPassword?.Invoke(archivePath, password) ?? ExtractResult(archivePath));
        }
    }

    private async Task<(LocalFilePaneViewModel Vm, FakeArchiveService Service)> OpenAsync(Func<string, string, string?>? answer = null)
    {
        var service = new FakeArchiveService();
        LocalFilePaneViewModel vm = UnwatchedLocalFileSystem.NewPane();
        vm.ArchiveService = service;
        vm.PromptForText = (title, initial) => Task.FromResult<string?>(answer?.Invoke(title, initial) ?? initial);
        await vm.NavigateToAsync(_root);
        return (vm, service);
    }

    private static void Select(LocalFilePaneViewModel vm, params string[] names)
    {
        vm.SelectedEntries.Clear();
        foreach (string name in names)
        {
            vm.SelectedEntries.Add(vm.Entries.Single(e => e.Name == name));
        }
        vm.RefreshArchiveMenu();
    }

    [TestMethod]
    public async Task Compress_SuggestsTheFirstItemsName_CompressesTheMixedSelection_AndSelectsTheNewArchive()
    {
        Directory.CreateDirectory(Path.Combine(_root, "logs"));
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "n");
        string? suggested = null;
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync((_, initial) => suggested = initial);
        using (vm)
        {
            Select(vm, "logs", "notes.txt");

            await vm.CompressZipCommand.Execute().FirstAsync();

            Assert.AreEqual("logs.zip", suggested, "文件夹按全名、再接后缀。");
            (LocalArchiveFormat format, string output, string[] items) = service.Compressed.Single();
            Assert.AreEqual(LocalArchiveFormat.Zip, format);
            Assert.AreEqual(Path.Combine(_root, "logs.zip"), output, "相对名以当前目录为准。");
            Assert.AreSequenceEqual([Path.Combine(_root, "logs"), Path.Combine(_root, "notes.txt")], items, SequenceOrder.InAnyOrder);
            Assert.AreEqual("logs.zip", vm.SelectedEntries.Single().Name, "建好后选中新包,好接着上传。");
            Assert.IsNull(vm.ErrorMessage);
        }
    }

    [TestMethod]
    public async Task Compress_TypedSuffixWins_AndAPathPutsItElsewhere()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "a");
        Directory.CreateDirectory(Path.Combine(_root, "out"));
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync((_, _) => Path.Combine("out", "bundle.tgz"));
        using (vm)
        {
            Select(vm, "a.txt");

            await vm.CompressZipCommand.Execute().FirstAsync();

            (LocalArchiveFormat format, string output, _) = service.Compressed.Single();
            Assert.AreEqual(LocalArchiveFormat.TarGz, format, "选 ZIP 却写了 .tgz:以写的为准。");
            Assert.AreEqual(Path.Combine(_root, "out", "bundle.tgz"), output);
        }
    }

    [TestMethod]
    public async Task Compress_AFolderPath_UsesTheSuggestedNameInsideIt()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "a");
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync((_, _) => "out" + Path.DirectorySeparatorChar);
        using (vm)
        {
            Select(vm, "a.txt");
            await vm.CompressTarGzCommand.Execute().FirstAsync();
            Assert.AreEqual(Path.Combine(_root, "out", "a.tar.gz"), service.Compressed.Single().Output);
        }
    }

    [TestMethod]
    public async Task Compress_RefusesToPutTheArchiveInsideASelectedFolder()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync((_, _) => Path.Combine("src", "self.zip"));
        using (vm)
        {
            Select(vm, "src");

            await vm.CompressZipCommand.Execute().FirstAsync();

            Assert.IsEmpty(service.Compressed);
            Assert.AreEqual(Strings.Get("Sftp_ArchiveInsideSource"), vm.ErrorMessage);
        }
    }

    [TestMethod]
    public async Task Compress_AnExistingFile_AsksFirst_AndAFolderIsRefused()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "a");
        File.WriteAllText(Path.Combine(_root, "a.zip"), "old");
        Directory.CreateDirectory(Path.Combine(_root, "taken.zip"));
        string answer = "a.zip";
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync((_, _) => answer);
        using (vm)
        {
            string? asked = null;
            vm.ConfirmReplaceArchive = message =>
            {
                asked = message;
                return Task.FromResult(false);
            };
            Select(vm, "a.txt");

            await vm.CompressZipCommand.Execute().FirstAsync();
            Assert.AreEqual(Strings.Format("Sftp_ArchiveReplaceBody", "a.zip"), asked);
            Assert.IsEmpty(service.Compressed, "不替换就不压。");
            Assert.AreEqual("old", File.ReadAllText(Path.Combine(_root, "a.zip")));

            answer = "taken.zip";
            Select(vm, "a.txt");
            await vm.CompressZipCommand.Execute().FirstAsync();
            Assert.IsEmpty(service.Compressed);
            Assert.AreEqual(Strings.Format("Sftp_ArchiveTargetIsFolder", Path.Combine(_root, "taken.zip")), vm.ErrorMessage);
        }
    }

    [TestMethod]
    public async Task Compress_RejectsAnInvalidName()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "a");
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync((_, _) => "bad\0name");
        using (vm)
        {
            Select(vm, "a.txt");
            await vm.CompressZipCommand.Execute().FirstAsync();
            Assert.IsEmpty(service.Compressed);
            Assert.IsNotNull(vm.ErrorMessage);
        }
    }

    [TestMethod]
    public async Task Extract_ToNamedFolders_IgnoresNonArchives_AndReportsFailuresTogether()
    {
        foreach (string name in new[] { "site.tar.gz", "bad.zip", "readme.txt" })
        {
            File.WriteAllText(Path.Combine(_root, name), "x");
        }
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync();
        using (vm)
        {
            service.ExtractResult = archive => archive.EndsWith("bad.zip", StringComparison.Ordinal)
                ? new(LocalArchiveStatus.Failed, "corrupt\nmore")
                : new(LocalArchiveStatus.Completed);
            Select(vm, "site.tar.gz", "bad.zip", "readme.txt");

            await vm.ExtractToNamedFolderCommand.Execute().FirstAsync();

            Assert.AreSequenceEqual(
                [(Path.Combine(_root, "site.tar.gz"), Path.Combine(_root, "site")), (Path.Combine(_root, "bad.zip"), Path.Combine(_root, "bad"))], service.Extracted, SequenceOrder.InAnyOrder);
            Assert.AreEqual(Strings.Format("Sftp_ArchiveFailed", "bad.zip: corrupt"), vm.ErrorMessage, "坏包不拦住别的包,跑完一起报,只报第一行。");
        }
    }

    [TestMethod]
    public async Task Extract_ToAChosenFolder_ResolvesItAgainstTheCurrentFolder()
    {
        File.WriteAllText(Path.Combine(_root, "a.zip"), "x");
        string? suggested = null;
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync((_, initial) =>
        {
            suggested = initial;
            return "unpacked";
        });
        using (vm)
        {
            Select(vm, "a.zip");

            await vm.ExtractToCommand.Execute().FirstAsync();

            Assert.AreEqual(Path.Combine(_root, "a"), suggested, "单个包预填旁边的同名文件夹。");
            Assert.AreEqual(Path.Combine(_root, "unpacked"), service.Extracted.Single().Destination);
        }
    }

    [TestMethod]
    public async Task Extract_ToolMissing_ShowsTheInstallCommand_AndStops()
    {
        File.WriteAllText(Path.Combine(_root, "a.zip"), "x");
        File.WriteAllText(Path.Combine(_root, "b.zip"), "x");
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync();
        using (vm)
        {
            service.ExtractResult = _ => new(LocalArchiveStatus.ToolMissing, Missing: new RemoteToolMissing("unzip", "apt-get", RemoteInstallPrivilege.Sudo));
            (string Tool, string? Command)? shown = null;
            vm.ShowArchiveToolMissing = (tool, command) =>
            {
                shown = (tool, command);
                return Task.CompletedTask;
            };
            Select(vm, "a.zip", "b.zip");

            await vm.ExtractHereCommand.Execute().FirstAsync();

            Assert.AreEqual(("unzip", "sudo apt-get update && sudo apt-get install -y unzip"), shown);
            Assert.HasCount(1, service.Extracted, "缺工具换下一个包也一样:停下。");
            Assert.AreEqual(_root, service.Extracted[0].Destination);
        }
    }

    [TestMethod]
    public async Task Extract_SkippedEntries_AreReported()
    {
        File.WriteAllText(Path.Combine(_root, "a.zip"), "x");
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync();
        using (vm)
        {
            service.ExtractResult = _ => new(LocalArchiveStatus.Completed, Skipped: ["../evil", "con", "a:b", "link"]);
            Select(vm, "a.zip");

            await vm.ExtractHereCommand.Execute().FirstAsync();

            Assert.AreEqual(Strings.Format("Local_ArchiveSkippedEntries", 4, "../evil, con, a:b, …"), vm.ErrorMessage);
        }
    }

    [TestMethod]
    public async Task Extract_PassesTheConflictDialog_AndReportsMismatchedItems()
    {
        File.WriteAllText(Path.Combine(_root, "a.zip"), "x");
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync();
        using (vm)
        {
            var asked = new List<string>();
            vm.ResolveArchiveConflict = conflict =>
            {
                asked.Add(conflict.RelativePath);
                return Task.FromResult(ArchiveConflictChoice.Skip);
            };
            service.ExtractResult = _ => new(LocalArchiveStatus.Completed, Merge: new ArchiveMergeSummary(0, 1, ["logs"]));
            Select(vm, "a.zip");

            await vm.ExtractHereCommand.Execute().FirstAsync();

            ArchiveConflictResolver? resolver = service.Resolvers.Single();
            Assert.IsNotNull(resolver, "视图接了冲突弹窗:交给服务。");
            Assert.AreEqual(ArchiveConflictChoice.Skip, await resolver(new ArchiveConflict("x/readme.md", "e", "i"), CancellationToken.None));
            Assert.AreSequenceEqual(["x/readme.md"], asked);
            Assert.AreEqual(Strings.Format("Archive_MismatchedKept", 1, "logs"), vm.ErrorMessage);
        }
    }

    [TestMethod]
    public async Task Extract_WithoutTheDialog_KeepsTheOldOverwrite()
    {
        File.WriteAllText(Path.Combine(_root, "a.zip"), "x");
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync();
        using (vm)
        {
            Select(vm, "a.zip");
            await vm.ExtractHereCommand.Execute().FirstAsync();
            Assert.IsNull(service.Resolvers.Single());
        }
    }

    [TestMethod]
    public async Task Menu_FollowsTheServiceAndTheSelection()
    {
        File.WriteAllText(Path.Combine(_root, "a.rar"), "x");
        File.WriteAllText(Path.Combine(_root, "a.zip"), "x");
        File.WriteAllText(Path.Combine(_root, "a.txt"), "x");
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync();
        using (vm)
        {
            Select(vm, "a.txt");
            Assert.IsTrue(vm.IsCompressMenuVisible);
            Assert.IsTrue(vm.CanCompressSelection);
            Assert.IsFalse(vm.CanExtractSelection);
            Assert.IsFalse(vm.CanCompressRar);

            Select(vm, "a.rar");
            Assert.IsFalse(vm.CanExtractSelection, "没有 WinRAR 时不认 rar。");

            service.Capabilities = new(
                [LocalArchiveFormat.Zip, LocalArchiveFormat.Rar],
                new HashSet<LocalArchiveFormat> { LocalArchiveFormat.Zip, LocalArchiveFormat.Rar });
            vm.RefreshArchiveMenu();
            Assert.IsTrue(vm.CanExtractSelection, "菜单打开时重查:刚装上 WinRAR 就认得 rar。");
            Assert.IsTrue(vm.CanCompressRar);

            Select(vm);
            Assert.IsFalse(vm.CanCompressSelection);

            vm.ArchiveService = null;
            Assert.IsFalse(vm.IsCompressMenuVisible, "没接服务(本地路径选择框)时整组不出现。");
        }
    }

    [TestMethod]
    public async Task Compress_WithPassword_PassesTheEncryptionToTheService()
    {
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "n");
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync();
        using (vm)
        {
            ArchiveCompressPrompt? asked = null;
            vm.PromptCompress = prompt =>
            {
                asked = prompt;
                return Task.FromResult<ArchiveCompressAnswer?>(new(prompt.SuggestedPath, new ArchiveEncryption("pw", ArchiveEncryptionMethod.ZipCrypto)));
            };
            Select(vm, "notes.txt");
            await vm.CompressZipCommand.Execute().FirstAsync();

            Assert.IsNotNull(asked);
            Assert.AreEqual(ArchivePasswordSupport.Zip, asked.Password);
            Assert.IsFalse(asked.Remote);
            Assert.AreEqual(new ArchiveEncryption("pw", ArchiveEncryptionMethod.ZipCrypto), service.Encryptions.Single());
        }
    }

    [TestMethod]
    public async Task Compress_PasswordWithTarExtension_IsRefusedWithoutCallingTheService()
    {
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "n");
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync();
        using (vm)
        {
            vm.PromptCompress = _ => Task.FromResult<ArchiveCompressAnswer?>(new("notes.tar", new ArchiveEncryption("pw")));
            Select(vm, "notes.txt");
            await vm.CompressZipCommand.Execute().FirstAsync();

            Assert.IsEmpty(service.Compressed, "写了 .tar 又设了密码:tar 没有加密,不该悄悄压一个不加密的包。");
            Assert.AreEqual(Strings.Get("Archive_EncryptionNeedsZip"), vm.ErrorMessage);
        }
    }

    [TestMethod]
    public async Task Compress_TarFormat_OffersNoPassword()
    {
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "n");
        (LocalFilePaneViewModel vm, _) = await OpenAsync();
        using (vm)
        {
            ArchiveCompressPrompt? asked = null;
            vm.PromptCompress = prompt =>
            {
                asked = prompt;
                return Task.FromResult<ArchiveCompressAnswer?>(null);
            };
            Select(vm, "notes.txt");
            await vm.CompressTarGzCommand.Execute().FirstAsync();
            Assert.AreEqual(ArchivePasswordSupport.None, asked?.Password);
        }
    }

    [TestMethod]
    public async Task Extract_AsksForThePassword_RetriesOnAWrongOne_AndReusesTheGoodOneSilentlyForTheNextArchive()
    {
        File.WriteAllText(Path.Combine(_root, "a.zip"), "x");
        File.WriteAllText(Path.Combine(_root, "b.zip"), "x");
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync();
        using (vm)
        {
            service.ExtractWithPassword = (_, password) => password switch
            {
                null => new(LocalArchiveStatus.PasswordRequired),
                "right" => new(LocalArchiveStatus.Completed),
                _ => new(LocalArchiveStatus.WrongPassword),
            };
            var prompts = new List<ArchivePasswordPrompt>();
            var answers = new Queue<string?>(["wrong", "right"]);
            vm.PromptArchivePassword = prompt =>
            {
                prompts.Add(prompt);
                return Task.FromResult(answers.Dequeue());
            };
            Select(vm, "a.zip", "b.zip");
            await vm.ExtractHereCommand.Execute().FirstAsync();

            Assert.HasCount(2, prompts, "a.zip 问了两次(第二次因为密码错);b.zip 用上一个对的密码,不再问。");
            Assert.IsFalse(prompts[0].Retry);
            Assert.IsTrue(prompts[1].Retry);
            Assert.AreEqual("a.zip", prompts[0].ArchiveName);
            string[] tried = [.. service.PasswordAttempts.Select(a => $"{Path.GetFileName(a.Archive)}:{a.Password ?? "-"}")];
            Assert.AreSequenceEqual(["a.zip:-", "a.zip:wrong", "a.zip:right", "b.zip:-", "b.zip:right"], tried);
            Assert.IsNull(vm.ErrorMessage);
        }
    }

    [TestMethod]
    public async Task Extract_SilentRetryWithTheLastPasswordFails_AsksWithoutSayingWrongPassword()
    {
        File.WriteAllText(Path.Combine(_root, "a.zip"), "x");
        File.WriteAllText(Path.Combine(_root, "b.zip"), "x");
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync();
        using (vm)
        {
            service.ExtractWithPassword = (archive, password) => (Path.GetFileName(archive), password) switch
            {
                (_, null) => new(LocalArchiveStatus.PasswordRequired),
                ("a.zip", "one") or ("b.zip", "two") => new(LocalArchiveStatus.Completed),
                _ => new(LocalArchiveStatus.WrongPassword),
            };
            var prompts = new List<ArchivePasswordPrompt>();
            var answers = new Queue<string?>(["one", "two"]);
            vm.PromptArchivePassword = prompt =>
            {
                prompts.Add(prompt);
                return Task.FromResult(answers.Dequeue());
            };
            Select(vm, "a.zip", "b.zip");
            await vm.ExtractHereCommand.Execute().FirstAsync();

            Assert.HasCount(2, prompts);
            Assert.AreEqual("b.zip", prompts[1].ArchiveName);
            Assert.IsFalse(prompts[1].Retry, "悄悄试的是上一个包的密码,不是用户填错的,不提示「密码不正确」。");
            Assert.IsNull(vm.ErrorMessage);
        }
    }

    [TestMethod]
    public async Task Extract_CancellingThePasswordPrompt_SkipsOnlyThatArchive()
    {
        File.WriteAllText(Path.Combine(_root, "a.zip"), "x");
        File.WriteAllText(Path.Combine(_root, "b.zip"), "x");
        (LocalFilePaneViewModel vm, FakeArchiveService service) = await OpenAsync();
        using (vm)
        {
            service.ExtractWithPassword = (archive, password) =>
                Path.GetFileName(archive) == "a.zip" && password is null ? new(LocalArchiveStatus.PasswordRequired) : new(LocalArchiveStatus.Completed);
            vm.PromptArchivePassword = _ => Task.FromResult<string?>(null);
            Select(vm, "a.zip", "b.zip");
            await vm.ExtractHereCommand.Execute().FirstAsync();

            Assert.AreSequenceEqual(
                ["a.zip", "b.zip"], [.. service.Extracted.Select(e => Path.GetFileName(e.Archive))], "取消 a.zip 的密码只跳过它,b.zip 照解。");
            Assert.IsNull(vm.ErrorMessage, "用户自己取消的不算失败。");
        }
    }
}
