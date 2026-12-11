using VelaShell.Core.Sftp;
using VelaShell.Services;

namespace VelaShell.Tests.Services;

/// <summary>
/// 目录候选的开销上限:一个目录列一次、逐字符只在内存里收窄,回车作废,失败不反复重试。
/// </summary>
[TestClass]
[TestCategory("CommandSuggestions")]
public sealed class DirectorySuggestionProviderTests
{
    private static DirectoryCompletionContext Posix(string cwd = "/work") =>
        new(cwd, DirectoryCompletionStyle.Posix, WindowsPaths: false, IgnoreCase: false);

    [TestMethod]
    public async Task OneListingPerDirectory_EveryKeystrokeFiltersInMemory()
    {
        var source = new FakeSource { ["/work/"] = ["src", "scripts", "docs"] };
        using var provider = new DirectorySuggestionProvider(() => Posix(), source.ListAsync);

        IReadOnlyList<CommandSuggestion>? first = await GetAsync(provider, "cd ");
        Assert.AreSequenceEqual(["cd docs/", "cd scripts/", "cd src/"], [.. first!.Select(item => item.Text)]);
        Assert.AreSequenceEqual(["docs/", "scripts/", "src/"], [.. first!.Select(item => item.DisplayText)]);

        foreach (string input in new[] { "cd s", "cd sc", "cd s", "cd sr" })
        {
            Assert.IsTrue(provider.TryGetSuggestions(provider.Parse(input)!, 50, out _), "列过的目录同步给出,不再等");
        }
        provider.TryGetSuggestions(provider.Parse("cd sr")!, 50, out IReadOnlyList<CommandSuggestion>? narrowed);
        Assert.AreSequenceEqual(["cd src/"], [.. narrowed!.Select(item => item.Text)]);
        Assert.AreEqual(1, source.Calls, "同一目录只列一次");
    }

    [TestMethod]
    public async Task Invalidate_ListsAgain()
    {
        var source = new FakeSource { ["/work/"] = ["a"] };
        using var provider = new DirectorySuggestionProvider(() => Posix(), source.ListAsync);
        await GetAsync(provider, "cd ");

        provider.Invalidate();
        source["/work/"] = ["a", "b"];
        IReadOnlyList<CommandSuggestion>? items = await GetAsync(provider, "cd ");

        Assert.AreEqual(2, source.Calls);
        Assert.HasCount(2, items!);
    }

    [TestMethod]
    public async Task HiddenDirectories_OnlyAfterTypingADot()
    {
        var source = new FakeSource { ["/work/"] = [".cache", ".config", "app"] };
        using var provider = new DirectorySuggestionProvider(() => Posix(), source.ListAsync);

        Assert.AreSequenceEqual(["cd app/"], [.. (await GetAsync(provider, "cd "))!.Select(item => item.Text)]);
        Assert.AreSequenceEqual(["cd .cache/", "cd .config/"], [.. (await GetAsync(provider, "cd ."))!.Select(item => item.Text)]);
    }

    [TestMethod]
    public async Task CaseRules_PosixExact_WindowsKeepsWhatWasTyped()
    {
        var source = new FakeSource { ["/work/"] = ["Src", "scripts"], [@"C:\work/"] = ["Users", "util"] };
        using var posix = new DirectorySuggestionProvider(() => Posix(), source.ListAsync);
        using var windows = new DirectorySuggestionProvider(
            () => new(@"C:\work", DirectoryCompletionStyle.PowerShell, WindowsPaths: true, IgnoreCase: true), source.ListAsync);

        Assert.AreSequenceEqual(["cd scripts/"], [.. (await GetAsync(posix, "cd s"))!.Select(item => item.Text)]);
        IReadOnlyList<CommandSuggestion>? items = await GetAsync(windows, "cd u");
        Assert.AreSequenceEqual([@"cd users\", @"cd util\"], [.. items!.Select(item => item.Text)]);
        Assert.AreEqual(@"Users\", items![0].DisplayText, "列表里显示真实的名字");
    }

    [TestMethod]
    public async Task UnsafeNames_AreDroppedBeforeTheyReachTheCache()
    {
        var source = new FakeSource { ["/work/"] = ["ok", "my dir", "$(reboot)", "-rf", "a\u202Eb"] };
        using var provider = new DirectorySuggestionProvider(() => Posix(), source.ListAsync);

        Assert.AreSequenceEqual(["cd ok/"], [.. (await GetAsync(provider, "cd "))!.Select(item => item.Text)]);
    }

    [TestMethod]
    public async Task ManyDirectories_BinarySearchFindsThePrefixRange()
    {
        var source = new FakeSource { ["/work/"] = [.. Enumerable.Range(0, 5000).Select(i => $"d{i:0000}"), "zeta"] };
        using var provider = new DirectorySuggestionProvider(() => Posix(), source.ListAsync);
        await GetAsync(provider, "cd ");

        Assert.IsTrue(provider.TryGetSuggestions(provider.Parse("cd d42")!, 200, out IReadOnlyList<CommandSuggestion>? items));
        Assert.AreSequenceEqual(
            [.. Enumerable.Range(4200, 100).Select(i => $"cd d{i}/")],
            [.. items!.Select(item => item.Text)],
            "d42 只命中 d4200–d4299(d0042 之类不以 d42 开头)");

        provider.TryGetSuggestions(provider.Parse("cd d")!, 200, out IReadOnlyList<CommandSuggestion>? capped);
        Assert.HasCount(200, capped!, "列表最多给调用方要的那么多");
    }

    [TestMethod]
    public async Task UnreadableDirectory_IsRememberedButDoesNotDisableTheSource()
    {
        var source = new FakeSource { ["/work/"] = ["a"] };
        source.Failures["/work/locked/"] = new IOException("permission denied");
        using var provider = new DirectorySuggestionProvider(() => Posix(), source.ListAsync);

        for (int i = 0; i < 5; i++)
        {
            Assert.IsNull(await GetAsync(provider, "cd locked/"));
        }
        Assert.AreEqual(1, source.Calls, "读不了的目录记住了,不每次按键重试");
        Assert.IsNotNull(await GetAsync(provider, "cd "), "别的目录照常");
    }

    [TestMethod]
    public async Task SourceFailingRepeatedly_IsDisabledUntilReset()
    {
        var source = new FakeSource();
        foreach (string parent in new[] { "/work/a/", "/work/b/", "/work/c/" })
        {
            source.Failures[parent] = new InvalidOperationException("subsystem request failed");
        }
        source["/work/"] = ["a"];
        using var provider = new DirectorySuggestionProvider(() => Posix(), source.ListAsync);

        await GetAsync(provider, "cd a/");
        await GetAsync(provider, "cd b/");
        await GetAsync(provider, "cd c/");

        Assert.IsNull(provider.Parse("cd "), "连着失败三次就停用,不再每次按键都去开通道");
        provider.Reset();
        Assert.IsNotNull(await GetAsync(provider, "cd "));
    }

    [TestMethod]
    public async Task BusySource_IsNotCachedAsAFailure()
    {
        var source = new FakeSource { ["/work/"] = ["a"] };
        source.Failures["/work/"] = new DirectorySourceBusyException("busy");
        using var provider = new DirectorySuggestionProvider(() => Posix(), source.ListAsync);

        Assert.IsNull(await GetAsync(provider, "cd "));
        source.Failures.Remove("/work/");
        Assert.IsNotNull(await GetAsync(provider, "cd "), "上一次只是忙,下一次照常列");
    }

    [TestMethod]
    public async Task SwitchingDirectory_CancelsTheListingInFlight()
    {
        var gate = new TaskCompletionSource();
        CancellationToken observed = default;
        using var provider = new DirectorySuggestionProvider(() => Posix(), async (parent, _, token) =>
        {
            if (parent == "/work/slow/")
            {
                observed = token;
                await gate.Task.WaitAsync(token);
            }
            return new RemoteSubdirectoryNames(["x"], false);
        });

        Assert.IsFalse(provider.TryGetSuggestions(provider.Parse("cd slow/")!, 50, out _));
        for (int i = 0; i < 100 && !observed.CanBeCanceled; i++)
        {
            await Task.Delay(10);
        }
        Assert.IsNotNull(await GetAsync(provider, "cd "));

        Assert.IsTrue(observed.IsCancellationRequested, "换了目录,上一个还没列完的就取消");
    }

    [TestMethod]
    public void NoContext_NothingIsParsed()
    {
        using var provider = new DirectorySuggestionProvider(() => null, (_, _, _) => throw new AssertFailedException("不该去列"));

        Assert.IsNull(provider.Parse("cd "));
    }

    private static async Task<IReadOnlyList<CommandSuggestion>?> GetAsync(DirectorySuggestionProvider provider, string input)
    {
        DirectoryQuery query = provider.Parse(input) ?? throw new AssertFailedException($"\"{input}\" 应能解析");
        return await provider.GetSuggestionsAsync(query, 200, CancellationToken.None);
    }

    private sealed class FakeSource : Dictionary<string, string[]>
    {
        public Dictionary<string, Exception> Failures { get; } = [];

        public int Calls { get; private set; }

        public Task<RemoteSubdirectoryNames> ListAsync(string parent, DirectoryCompletionContext context, CancellationToken token)
        {
            Calls++;
            if (Failures.TryGetValue(parent, out Exception? failure))
            {
                return Task.FromException<RemoteSubdirectoryNames>(failure);
            }
            return Task.FromResult(new RemoteSubdirectoryNames(TryGetValue(parent, out string[]? names) ? names : [], false));
        }
    }
}
