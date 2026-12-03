using NSubstitute;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Services;

namespace VelaShell.Tests.Services;

[TestClass]
[TestCategory("CommandSuggestions")]
public class CommandSuggestionProviderTests
{
    /// <summary>
    /// 取一条内置命令与它的前缀当样本。刻意不写死某条具体命令(旧版写死 htop,内置目录
    /// 一改这些测试就集体失效):要测的是“前缀能命中内置目录”,不是目录里有什么。
    /// </summary>
    private static QuickCommand SampleBuiltIn => QuickCommandCatalog.BuiltIns[0];

    [TestMethod]
    public async Task CommandHistory_ContainsOnlySubmittedHistory_InRecentOrder()
    {
        CommandSuggestionProvider provider = CreateProvider(out CommandHistoryService history);
        history.Record("cd aaaaa");
        history.Record("sudo systemctl restart nginx");
        var all = await provider.GetHistorySuggestionsAsync("", 500);
        Assert.HasCount(2, all);
        Assert.AreEqual("sudo systemctl restart nginx", all[0].Text);
        Assert.IsTrue(all.All(item => item.Source == Strings.Get("Svc_History")));
        var filtered = await provider.GetHistorySuggestionsAsync("aaaa", 500);
        Assert.AreEqual("cd aaaaa", filtered.Single().Text);
    }

    private static string SamplePrefix => SampleBuiltIn.CommandText[..3];

    private static CommandSuggestionProvider CreateProvider(out CommandHistoryService history)
    {
        history = new(null);
        return new(history, null);
    }

    [TestMethod]
    public async Task Prefix_MatchesBuiltInQuickCommand()
    {
        CommandSuggestionProvider provider = CreateProvider(out _);
        IReadOnlyList<CommandSuggestion> items = await provider.GetSuggestionsAsync(SamplePrefix, 8);
        Assert.Contains(s => s.Text == SampleBuiltIn.CommandText, items, $"内置快捷命令应命中前缀 {SamplePrefix}");
    }

    [TestMethod]
    public async Task Prefix_IsCaseInsensitive()
    {
        CommandSuggestionProvider provider = CreateProvider(out _);
        IReadOnlyList<CommandSuggestion> items = await provider.GetSuggestionsAsync(SamplePrefix.ToUpperInvariant(), 8);
        Assert.Contains(s => s.Text == SampleBuiltIn.CommandText, items);
    }

    [TestMethod]
    public async Task History_PrefixMatch_RanksFirst()
    {
        CommandSuggestionProvider provider = CreateProvider(out CommandHistoryService history);
        history.Record("sudo apt update");
        IReadOnlyList<CommandSuggestion> items = await provider.GetSuggestionsAsync("sudo ", 8);
        Assert.IsNotEmpty(items);
        Assert.AreEqual("sudo apt update", items[0].Text);
        Assert.AreEqual(Strings.Get("Svc_History"), items[0].Source);
    }

    [TestMethod]
    public async Task History_MostRecentFirst_AndDeduplicated()
    {
        CommandSuggestionProvider provider = CreateProvider(out CommandHistoryService history);
        history.Record("sudo apt update");
        history.Record("sudo systemctl restart nginx");
        history.Record("sudo apt update"); // 重复执行 → 移到最前,不重复。
        IReadOnlyList<CommandSuggestion> items = await provider.GetSuggestionsAsync("sudo", 8);
        Assert.AreEqual("sudo apt update", items[0].Text);
        Assert.AreEqual("sudo systemctl restart nginx", items[1].Text);
        Assert.ContainsSingle(s => s.Text == "sudo apt update", items);
    }

    [TestMethod]
    public async Task QuickCommand_DescriptionContains_AlsoMatches()
    {
        CommandSuggestionProvider provider = CreateProvider(out _);
        // 内置 journalctl -f 的描述是 "Follow system journal"。
        IReadOnlyList<CommandSuggestion> items = await provider.GetSuggestionsAsync("journal", 8);
        Assert.Contains(s => s.Text == "journalctl -f", items);
    }

    [TestMethod]
    public async Task EmptyPrefix_ReturnsQuickCommandsAndRecentHistory()
    {
        CommandSuggestionProvider provider = CreateProvider(out CommandHistoryService history);
        history.Record("tail -f /var/log/syslog");

        // max 需容纳全部内置命令再留出历史名额,内置目录扩充时本测试不应跟着挂。
        IReadOnlyList<CommandSuggestion> items = await provider.GetSuggestionsAsync(
            string.Empty,
            QuickCommandCatalog.BuiltIns.Count + 5
        );
        Assert.Contains(s => s.Source == Strings.Get("QuickCommands"), items);
        Assert.Contains(s => s.Text == "tail -f /var/log/syslog", items);
    }

    [TestMethod]
    public async Task SameTextInHistoryAndQuickCommands_AppearsOnce()
    {
        CommandSuggestionProvider provider = CreateProvider(out CommandHistoryService history);

        // 同一条命令既在历史里又在内置目录里 —— 两个来源都会产出它,结果里只该留一条。
        history.Record(SampleBuiltIn.CommandText);
        IReadOnlyList<CommandSuggestion> items = await provider.GetSuggestionsAsync(SamplePrefix, 8);
        Assert.ContainsSingle(s => s.Text == SampleBuiltIn.CommandText, items);
    }

    [TestMethod]
    public async Task ContextUsage_CompletesGitSubcommand()
    {
        CommandSuggestionProvider provider = CreateProvider(out _);
        IReadOnlyList<CommandSuggestion> items = await provider.GetSuggestionsAsync("git che", 8);
        Assert.Contains(s => s.Text == "git checkout", items);
        Assert.Contains(s => s.Text == "git checkout -b", items);
        Assert.Contains(s => s.Source == Strings.Get("Svc_CommonUsage"), items);
    }

    [TestMethod]
    public async Task ContextUsage_HistoryPrefixStillOutranksIt()
    {
        CommandSuggestionProvider provider = CreateProvider(out CommandHistoryService history);
        history.Record("git checkout dev");
        IReadOnlyList<CommandSuggestion> items = await provider.GetSuggestionsAsync("git che", 8);

        // 真实用过的历史(100+recency)排在通用用法表(90)之前。
        Assert.AreEqual("git checkout dev", items[0].Text);
    }

    /// <summary>#555:用户删掉的内置命令不再补全;改过的补全改后的正文,原样那条不再出现。</summary>
    [TestMethod]
    public async Task DeletedAndEditedBuiltIns_FollowTheOverlay()
    {
        QuickCommand deleted = QuickCommandCatalog.BuiltIns[0];
        QuickCommand edited = QuickCommandCatalog.BuiltIns[1];
        CommandSuggestionProvider provider = CreateProvider(new QuickCommandData
        {
            HiddenBuiltInIds = [deleted.Id],
            Commands = [new() { Id = edited.Id, Name = edited.Name, CommandText = "edited-" + edited.CommandText }],
        });

        IReadOnlyList<CommandSuggestion> items = await provider.GetSuggestionsAsync(
            string.Empty,
            QuickCommandCatalog.BuiltIns.Count + 5
        );

        Assert.DoesNotContain(s => s.Text == deleted.CommandText, items);
        Assert.DoesNotContain(s => s.Text == edited.CommandText, items);
        Assert.Contains(s => s.Text == "edited-" + edited.CommandText, items);
    }

    /// <summary>补全是按已键入的前缀续写一行,接受一条多行候选等于替用户敲了回车 —— 多行命令不进补全。</summary>
    [TestMethod]
    public async Task MultilineQuickCommands_AreNotSuggested()
    {
        CommandSuggestionProvider provider = CreateProvider(new QuickCommandData
        {
            Commands =
            [
                new() { Name = "deploy", CommandText = "deploy-step-one\ndeploy-step-two" },
                new() { Name = "single", CommandText = "deploy-single" },
            ],
        });

        IReadOnlyList<CommandSuggestion> items = await provider.GetSuggestionsAsync("deploy", 8);

        Assert.Contains(s => s.Text == "deploy-single", items);
        Assert.DoesNotContain(s => s.Text.Contains('\n'), items);
    }

    private static CommandSuggestionProvider CreateProvider(QuickCommandData data)
    {
        IQuickCommandRepository repository = Substitute.For<IQuickCommandRepository>();
        repository.LoadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new QuickCommandLoadResult(data)));
        return new(new CommandHistoryService(null), repository);
    }

    [TestMethod]
    public void CommonUsageCatalog_RequiresCompleteFirstToken()
    {
        // 首词未敲完(无空格)不出上下文候选,交给历史/快捷命令。
        Assert.IsEmpty(CommonUsageCatalog.Complete("git"));
        Assert.IsNotEmpty(CommonUsageCatalog.Complete("git "));
        Assert.IsEmpty(CommonUsageCatalog.Complete("notool sub"));
    }

    [TestMethod]
    public void CommonUsageCatalog_CandidatesExtendThePrefix()
    {
        foreach (string candidate in CommonUsageCatalog.Complete("docker lo"))
        {
            Assert.StartsWith("docker lo", candidate);
            Assert.IsGreaterThan("docker lo".Length, candidate.Length);
        }
    }
}
