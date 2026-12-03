// Development: dotnet run scripts/perf/measure.cs -c Debug -- comparison
// Final Release measurement: add -c Release -p:SignAssembly=false after Debug validation.
#:property PublishAot=false
#:property SelfContained=$(Configuration.StartsWith('Release'))
#:project ../../src/VelaShell/VelaShell.csproj
#:project ../../plugins/VelaShell.Plugin.Ai/VelaShell.Plugin.Ai.csproj

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VelaShell.Core.Services;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.Terminal.Semantics;
using VelaShell.ViewModels;

string phase = args.FirstOrDefault() ?? "measurement";
string dense = string.Concat(Enumerable.Repeat("error 123 warning --flag https://host/path ", 500));
Measure("original-semantic-dense", 100, () => OriginalSemanticMatcher.Match(dense).Count);
Measure("semantic-dense", 100, () => SemanticMatcher.Match(dense).Count);
Measure("original-semantic-plain", 20_000, () => OriginalSemanticMatcher.Match("plain terminal output without special tokens").Count);
Measure("semantic-plain", 20_000, () => SemanticMatcher.Match("plain terminal output without special tokens").Count);

string before = string.Join('\n', Enumerable.Range(0, 10_000).Select(i => $"line {i}"));
string after = string.Join('\n', Enumerable.Range(0, 10_000).Select(i => i % 20 == 0 ? $"changed {i}" : $"line {i}"));
LineDiffResult diff = LineDiff.Compute(before, after);
string unified = diff.ToUnified(0);
Console.WriteLine(JsonSerializer.Serialize(new { phase, @case = "diff-output", sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(unified))) }));
Measure("diff-hunks", 50, () => diff.ToUnified(0).Length);
Measure("diff-wide-context", 100, () => diff.Collapse(2000).Count);

var vm = new ResourceMonitorViewModel(new Metrics(), Guid.Empty, "benchmark");
await vm.RefreshAsync();
if (!vm.IsAvailable) throw new InvalidOperationException("The metrics benchmark fixture must be available.");
Measure("resource-bindings", 20_000, () => vm.CpuLabel.Length + vm.CpuText.Length + vm.RamText.Length + vm.DiskText.Length + vm.Disks.Count);
int notifications = 0;
vm.PropertyChanged += (_, _) => notifications++;
for (int i = 0; i < 1000; i++) await vm.RefreshAsync();
Console.WriteLine(JsonSerializer.Serialize(new { phase, @case = "unchanged-metrics", notifications }));

void Measure(string name, int iterations, Func<int> action)
{
    for (int i = 0; i < 100; i++) action();
    GC.Collect();
    GC.WaitForPendingFinalizers();
    long allocated = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    long checksum = 0;
    for (int i = 0; i < iterations; i++) checksum += action();
    double milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
    Console.WriteLine(JsonSerializer.Serialize(new { phase, @case = name, iterations, milliseconds, allocatedBytes = allocated, checksum }));
}

sealed class Metrics : ISessionMetricsService
{
    public Task<SessionMetrics?> GetMetricsAsync(Guid sessionId, CancellationToken cancellationToken = default) => Task.FromResult(SessionMetrics.Parse(
        "__P__\n8\n__L__\n0.96 0.80 0.70\n__M__\n17179869184 4509715660\n__D__\n549755813888 128849018880\n__O__\nLinux\n__K__\n6.8\n"));
    public Task<SessionMetrics?> GetMetricsAsync(Guid sessionId, MetricsScope scope, CancellationToken cancellationToken = default) => GetMetricsAsync(sessionId, cancellationToken);
    public Task<SessionStaticInfo?> GetStaticInfoAsync(Guid sessionId, CancellationToken cancellationToken = default) => Task.FromResult<SessionStaticInfo?>(null);
    public Task<TimeSpan?> MeasureRoundTripAsync(Guid sessionId, CancellationToken cancellationToken = default) => Task.FromResult<TimeSpan?>(null);
}

// Control copied from baseline commit 7524b267; benchmark-only, excluded from app builds.
/// <summary>Unmodified semantic matcher from commit 7524b267, used only as a benchmark control.</summary>
internal sealed partial class OriginalSemanticMatcher
{
    [GeneratedRegex(@"\bhttps?://[^\s""'<>()\[\]]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b")]
    private static partial Regex IpRegex();

    // no 一并算作否定态:大量工具的表格输出(sshd -T、systemctl show、docker inspect)用 yes/no
    // 成对表达开关,把 no 标红后一眼能看出哪一项没开(yes 见 SuccessRegex)。
    [GeneratedRegex(@"\b(?:error|errors|failed|failure|fatal|panic|exception|denied|no|unhealthy|offline|disconnected|disabled)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorRegex();

    [GeneratedRegex(@"\b(?:warn|warning|warnings|deprecated|caution|notice)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WarningRegex();

    [GeneratedRegex(@"\b(?:success|successful|successfully|succeeded|ok|done|yes|enabled|active|running|started|listening|pass|passed|ready|healthy|online|connected)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SuccessRegex();

    // 命令行选项标志,如 -x、--now、--color=auto。做了锚定,因此绝不会在一个单词或带连字符的词内误触发(如 well-known、re-run)。
    [GeneratedRegex(@"(?<![\w-])--?[A-Za-z][\w-]*")]
    private static partial Regex OptionRegex();

    // 独立的数字,包括点分/冒号分组(端口、计数、时间戳如 22:37:41)。
    // IP 地址因优先级更高而胜出,因此不会被拆成多个数字。
    [GeneratedRegex(@"\b\d+(?:[.:]\d+)*\b")]
    private static partial Regex NumberRegex();

    /// <summary>
    /// 返回该行中互不重叠的区域,按起始偏移排序。当区域重叠时
    /// (例如 IP 内的数字,或 URL 内的 IP),优先级更高的类别胜出:
    /// Url &gt; IpAddress &gt; Error &gt; Warning &gt; Success &gt; Option &gt; Number。
    /// </summary>
    public static IReadOnlyList<SemanticSpan> Match(string? line) => Match(line.AsSpan());

    /// <inheritdoc cref="Match(string?)" />
    /// <remarks>
    /// Span 重载是渲染热路径的入口(<c>VelaTerminalControl.ComputeSemanticColumns</c> 逐行调用),
    /// 让调用方不必为了匹配而先把行文本物化成 string。
    /// </remarks>
    public static IReadOnlyList<SemanticSpan> Match(ReadOnlySpan<char> line)
    {
        if (line.IsEmpty)
        {
            return [];
        }
        var raw = new List<SemanticSpan>();
        Collect(raw, UrlRegex(), line, SemanticKind.Url);
        Collect(raw, IpRegex(), line, SemanticKind.IpAddress);
        Collect(raw, ErrorRegex(), line, SemanticKind.Error);
        Collect(raw, WarningRegex(), line, SemanticKind.Warning);
        Collect(raw, SuccessRegex(), line, SemanticKind.Success);
        Collect(raw, OptionRegex(), line, SemanticKind.Option);
        Collect(raw, NumberRegex(), line, SemanticKind.Number);

        // 优先级高者在前,其次起始更早,便于下方贪心遍历保留最佳匹配。
        raw.Sort((a, b) =>
        {
            int byKind = Priority(a.Kind).CompareTo(Priority(b.Kind));
            return byKind != 0 ? byKind : a.Start.CompareTo(b.Start);
        });
        var chosen = new List<SemanticSpan>();
        // 手写重叠检测:此方法在渲染热路径上按行调用,LINQ Any 的委托 + 枚举器分配
        // 会随行数 × 帧率放大;span 数量很小,平方级比较本身无碍。
        foreach (SemanticSpan span in raw)
        {
            bool overlaps = false;
            for (int i = 0; i < chosen.Count; i++)
            {
                SemanticSpan kept = chosen[i];
                if (span.Start < kept.End && kept.Start < span.End)
                {
                    overlaps = true;
                    break;
                }
            }
            if (!overlaps)
            {
                chosen.Add(span);
            }
        }
        chosen.Sort((a, b) => a.Start.CompareTo(b.Start));
        return chosen;
    }

    /// <summary>返回给定字符偏移处的 URL,若没有则返回 null。</summary>
    public static string? UrlAt(string? line, int offset)
    {
        if (string.IsNullOrEmpty(line) || offset < 0 || offset >= line.Length)
        {
            return null;
        }
        foreach (ValueMatch m in UrlRegex().EnumerateMatches(line))
        {
            if (offset >= m.Index && offset < m.Index + m.Length)
            {
                return line.Substring(m.Index, m.Length);
            }
        }
        return null;
    }

    /// <remarks>
    /// 用 <see cref="Regex.EnumerateMatches(ReadOnlySpan{char})" /> 而非 <c>Matches</c>:
    /// 后者每个命中都要实例化一个 <see cref="System.Text.RegularExpressions.Match" />
    /// (还挂着 Group/Capture 集合),而这里只用
    /// 到 Index/Length —— 正是 <see cref="ValueMatch" /> 结构体给的两个字段。七条正则 × 每行 ×
    /// 帧率下,这是纯白扔的对象。
    /// </remarks>
    private static void Collect(List<SemanticSpan> into, Regex regex, ReadOnlySpan<char> line, SemanticKind kind)
    {
        foreach (ValueMatch m in regex.EnumerateMatches(line))
        {
            if (m.Length > 0)
            {
                into.Add(new(m.Index, m.Length, kind));
            }
        }
    }

    private static int Priority(SemanticKind kind) =>
        kind switch
        {
            SemanticKind.Url => 0,
            SemanticKind.IpAddress => 1,
            SemanticKind.Error => 2,
            SemanticKind.Warning => 3,
            SemanticKind.Success => 4,
            SemanticKind.Option => 5,
            _ => 6 // Number
        };
}
