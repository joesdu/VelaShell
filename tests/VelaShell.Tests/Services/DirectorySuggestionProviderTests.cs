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
        var result = await provider.GetSuggestionsAsync(input, 20);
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
        foreach (var (input, count) in new[] { ("cd a", 6), ("cd aaa", 3), ("cd aaaaaaaaaaaa", 0), ("cd aa", 5), ("cd ", 6) })
        {
            var result = await provider.GetSuggestionsAsync(input, 20);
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
        var result = await provider.GetSuggestionsAsync(input, 20);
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
        var result = await provider.GetSuggestionsAsync(input, 20);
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
        var first = provider.GetSuggestionsAsync("cd a", 20, cancel.Token);
        var second = provider.GetSuggestionsAsync("cd aa", 20);
        await started.Task;
        cancel.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => first);
        response.SetResult(Names);
        var result = await second;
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
        var request = provider.GetSuggestionsAsync("cd a", 20);
        await started.Task;
        provider.Reset();
        response.SetResult(Names);
        var result = await request;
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
        var sudo = await provider.GetSuggestionsAsync("sudo ", 20);
        var compound = await provider.GetSuggestionsAsync("cd a; echo unsafe", 20);
        var expansion = await provider.GetSuggestionsAsync("cd $HOME/a", 20);
        Assert.IsNull(sudo);
        Assert.IsNull(compound);
        Assert.IsNull(expansion);
        Assert.AreEqual(0, calls);
        using var unknown = new DirectorySuggestionProvider(() => null,
            (_, _) => throw new AssertFailedException("No query without the terminal cwd."));
        var missingContext = await unknown.GetSuggestionsAsync("cd a", 20);
        Assert.IsNull(missingContext);
    }
}
