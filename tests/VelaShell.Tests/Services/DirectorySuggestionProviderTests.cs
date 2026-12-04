using VelaShell.Services;

namespace VelaShell.Tests.Services;

[TestClass]
[TestCategory("CommandSuggestions")]
public sealed class DirectorySuggestionProviderTests
{
    private static readonly string[] Names = ["aaa", "aaaa", "aaaaa", "aabbb", "abbbb", "aaabbb"];

    [TestMethod]
    [DataRow("cd ", 6)]
    [DataRow("cd a", 6)]
    [DataRow("cd aa", 5)]
    [DataRow("cd aaa", 3)]
    [DataRow("cd aaaaaaaaaaaa", 0)]
    public async Task Directories_AreStrictlyNarrowedByTheTypedPrefix(string input, int expected)
    {
        using var provider = new DirectorySuggestionProvider(() => "/work",
            (_, _) => Task.FromResult<IReadOnlyList<string>>(Names));
        IReadOnlyList<CommandSuggestion>? result = await provider.GetSuggestionsAsync(input, 20);
        Assert.IsNotNull(result);
        Assert.HasCount(expected, result);
        Assert.IsTrue(result.All(item => item.Text.StartsWith(input, StringComparison.Ordinal)
            && item.Text.Length > input.Length));
    }

    [TestMethod]
    public async Task EditingBackToShorterPrefixes_ReusesTheCompleteDirectorySnapshot()
    {
        int calls = 0;
        using var provider = new DirectorySuggestionProvider(() => "/work", (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<IReadOnlyList<string>>(Names);
        });
        foreach ((string? input, int count) in new[] { ("cd a", 6), ("cd aaa", 3), ("cd aaaaaaaaaaaa", 0), ("cd aa", 5), ("cd ", 6) })
        {
            IReadOnlyList<CommandSuggestion>? result = await provider.GetSuggestionsAsync(input, 20);
            Assert.HasCount(count, result!);
        }
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    [DataRow("cd child/a", "/work/child/")]
    [DataRow("cd ../a", "/work/../")]
    [DataRow("cd /tmp/a", "/tmp/")]
    [DataRow("cd ~/a", "~/")]
    public async Task PathContext_EnumeratesTheArgumentParent(string input, string parent)
    {
        string? requested = null;
        using var provider = new DirectorySuggestionProvider(() => "/work", (path, _) =>
        {
            requested = path;
            return Task.FromResult<IReadOnlyList<string>>(Names);
        });
        IReadOnlyList<CommandSuggestion>? result = await provider.GetSuggestionsAsync(input, 20);
        Assert.IsNotNull(result);
        Assert.AreEqual(parent, requested);
    }

    [TestMethod]
    [DataRow("cd my", "cd my\\ folder")]
    [DataRow("cd 'my", "cd 'my folder'")]
    [DataRow("cd \"my", "cd \"my folder\"")]
    public async Task NamesWithSpaces_AreEscapedForTheShell(string input, string expected)
    {
        using var provider = new DirectorySuggestionProvider(() => "/work",
            (_, _) => Task.FromResult<IReadOnlyList<string>>(["my folder"]));
        IReadOnlyList<CommandSuggestion>? result = await provider.GetSuggestionsAsync(input, 20);
        Assert.AreEqual(expected, result!.Single().Text);
    }

    /// <summary>
    /// 远端或本机目录名不受用户控制(克隆下来的仓库、共享主机的 /tmp):写进命令行之前必须编码到不会被 shell 另作解释,编不了就不当候选。
    /// PowerShell 会把弯引号当成字符串结束符,fish 的单引号里 \ 仍是转义符,bash 的双引号里 ! 仍做历史展开。
    /// </summary>
    [TestMethod]
    [DataRow(DirectoryCompletionStyle.PowerShell, "cd 'x", "x’;Write-Output PWNED;’")]
    [DataRow(DirectoryCompletionStyle.PowerShell, "cd \"x", "x”;Write-Output PWNED;“")]
    [DataRow(DirectoryCompletionStyle.PowerShell, "cd x", "x‘")]
    [DataRow(DirectoryCompletionStyle.Posix, "cd 'x", "x\\';touch PWNED #")]
    [DataRow(DirectoryCompletionStyle.Posix, "cd \"x", "x!-1")]
    [DataRow(DirectoryCompletionStyle.WindowsRemote, "cd x", "x;calc")]
    [DataRow(DirectoryCompletionStyle.WindowsRemote, "cd \"x", "x$(calc)")]
    [DataRow(DirectoryCompletionStyle.WindowsRemote, "cd \"x", "x`\"")]
    [DataRow(DirectoryCompletionStyle.Posix, "cd x", "x\u202Etxt.exe")]
    [DataRow(DirectoryCompletionStyle.Posix, "cd x", "x\u2028y")]
    public async Task NamesTheShellWouldReinterpret_AreNotOffered(DirectoryCompletionStyle style, string input, string name)
    {
        using var provider = new DirectorySuggestionProvider(() => "/work",
            (_, _) => Task.FromResult<IReadOnlyList<string>>([name, "xsafe"]), () => style);
        IReadOnlyList<CommandSuggestion>? result = await provider.GetSuggestionsAsync(input, 20);
        Assert.IsNotNull(result);
        Assert.ContainsSingle(result, "只剩安全的那一个。");
        Assert.Contains("xsafe", result.Single().Text);
    }

    [TestMethod]
    [DataRow(DirectoryCompletionStyle.PowerShell, "cd x", "x,y", "cd x`,y")]
    [DataRow(DirectoryCompletionStyle.PowerShell, "cd \"x", "x$y", "cd \"x`$y\"")]
    [DataRow(DirectoryCompletionStyle.WindowsRemote, "cd \"x", "x y.1", "cd \"x y.1\"")]
    [DataRow(DirectoryCompletionStyle.Cmd, "cd /d x", "xyz", "cd /d xyz")]
    [DataRow(DirectoryCompletionStyle.Posix, "cd 'x", "x'y", "cd 'x'\\''y'")]
    public async Task OrdinaryNames_AreEncodedForTheShell(DirectoryCompletionStyle style, string input, string name, string expected)
    {
        using var provider = new DirectorySuggestionProvider(() => "/work",
            (_, _) => Task.FromResult<IReadOnlyList<string>>([name]), () => style);
        IReadOnlyList<CommandSuggestion>? result = await provider.GetSuggestionsAsync(input, 20);
        Assert.AreEqual(expected, result!.Single().Text);
    }

    [TestMethod]
    public async Task IndependentWaiters_ShareOneListing_AndCancellationDoesNotPoisonIt()
    {
        int calls = 0;
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var provider = new DirectorySuggestionProvider(() => "/work", (_, _) =>
        {
            Interlocked.Increment(ref calls);
            started.SetResult(true);
            return response.Task;
        });
        using var cancel = new CancellationTokenSource();
        Task<IReadOnlyList<CommandSuggestion>?> first = provider.GetSuggestionsAsync("cd a", 20, cancel.Token);
        Task<IReadOnlyList<CommandSuggestion>?> second = provider.GetSuggestionsAsync("cd aa", 20);
        await started.Task;
        cancel.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => first);
        response.SetResult(Names);
        IReadOnlyList<CommandSuggestion>? result = await second;
        Assert.HasCount(5, result!);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task Reset_DropsLateResults_AndReleasesThePreviousSnapshot()
    {
        var response = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var provider = new DirectorySuggestionProvider(() => "/work", (_, _) =>
        {
            started.TrySetResult(true);
            return response.Task;
        });
        Task<IReadOnlyList<CommandSuggestion>?> request = provider.GetSuggestionsAsync("cd a", 20);
        await started.Task;
        provider.Reset();
        response.SetResult(Names);
        IReadOnlyList<CommandSuggestion>? result = await request;
        Assert.IsNull(result);
    }

    [TestMethod]
    public async Task UnavailableOrAmbiguousDirectoryContext_FallsBackWithoutQueryingTheHost()
    {
        int calls = 0;
        using var provider = new DirectorySuggestionProvider(() => "/work", (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<IReadOnlyList<string>>(Names);
        });
        IReadOnlyList<CommandSuggestion>? sudo = await provider.GetSuggestionsAsync("sudo ", 20);
        IReadOnlyList<CommandSuggestion>? compound = await provider.GetSuggestionsAsync("cd a; echo unsafe", 20);
        IReadOnlyList<CommandSuggestion>? expansion = await provider.GetSuggestionsAsync("cd $HOME/a", 20);
        Assert.IsNull(sudo);
        Assert.IsNull(compound);
        Assert.IsNull(expansion);
        Assert.AreEqual(0, calls);
        using var unknown = new DirectorySuggestionProvider(() => null,
            (_, _) => throw new AssertFailedException("No query without the terminal cwd."));
        IReadOnlyList<CommandSuggestion>? missingContext = await unknown.GetSuggestionsAsync("cd a", 20);
        Assert.IsNull(missingContext);
    }
}
