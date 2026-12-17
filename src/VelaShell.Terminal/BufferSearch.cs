using System.Text.RegularExpressions;
using VelaShell.Terminal.Emulation;

namespace VelaShell.Terminal;

/// <summary>
/// 终端缓冲区内的一次搜索命中,采用绝对行 + **屏幕列**坐标。
/// </summary>
/// <remarks>
/// <see cref="StartCol" /> 与 <see cref="Length" /> 都以列计,不是行文本里的字符下标 ——
/// 渲染层拿它们直接画高亮、拉选区,单位错了就是整体错位。两者的换算见
/// <see cref="TerminalRow.CopyTextTo(Span{char}, Span{int})" />。
/// </remarks>
/// <param name="Row">缓冲区内的绝对行号(含回滚区)。</param>
/// <param name="StartCol">命中起始屏幕列。</param>
/// <param name="Length">命中覆盖的屏幕列数(宽字符按 2 列计)。</param>
public readonly record struct BufferSearchHit(int Row, int StartCol, int Length);

/// <summary>终端内搜索的匹配选项。</summary>
/// <param name="MatchCase">是否区分大小写。</param>
/// <param name="WholeWord">是否仅匹配整词边界。</param>
/// <param name="UseRegex">是否按 .NET 正则表达式匹配(带 200ms 防回溯超时)。</param>
public readonly record struct BufferSearchOptions(
    bool MatchCase = false,
    bool WholeWord = false,
    bool UseRegex = false)
{
    /// <summary>默认选项:不区分大小写、普通子串。</summary>
    public static BufferSearchOptions Default => default;
}

/// <summary>
/// 终端搜索的一处逻辑命中:当匹配跨越自动换行(<see cref="TerminalRow.Wrapped" />)时,
/// 一处逻辑命中包含按物理行切分的多个 <see cref="BufferSearchHit" />,但搜索计数只算 1 处。
/// </summary>
public sealed class BufferSearchMatch
{
    /// <summary>由至少一段物理行命中构造一处逻辑命中。</summary>
    public BufferSearchMatch(IReadOnlyList<BufferSearchHit> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Count == 0)
        {
            throw new ArgumentException("A match must contain at least one segment.", nameof(segments));
        }
        Segments = segments;
    }

    /// <summary>该逻辑命中覆盖的各物理行列区间(按行号升序)。</summary>
    public IReadOnlyList<BufferSearchHit> Segments { get; }

    /// <summary>首段物理行命中。</summary>
    public BufferSearchHit Primary => Segments[0];

    /// <summary>末段物理行命中。</summary>
    public BufferSearchHit Last => Segments[^1];

    /// <summary>起始绝对行号。</summary>
    public int FirstRow => Segments[0].Row;

    /// <summary>结束绝对行号。</summary>
    public int LastRow => Segments[^1].Row;
}

/// <summary>一次终端缓冲区搜索的完整结果(含正则语法错误与超时状态)。</summary>
/// <param name="Matches">按缓冲区顺序排列的全部逻辑命中。</param>
/// <param name="RegexError">启用正则且表达式非法时为 <see langword="true" />。</param>
/// <param name="RegexTimedOut">正则匹配触发超时保护时为 <see langword="true" />。</param>
public sealed record BufferSearchResult(
    IReadOnlyList<BufferSearchMatch> Matches,
    bool RegexError = false,
    bool RegexTimedOut = false)
{
    /// <summary>空结果。</summary>
    public static BufferSearchResult Empty { get; } = new([]);
}

/// <summary>
/// 终端搜索的导航与位置对账纯逻辑(无 UI 依赖):
/// <list type="bullet">
///   <item>从视口锚点行向下定位首个命中,下方无命中时回绕到开头;</item>
///   <item>支持前后循环步进并报告是否发生首尾回绕;</item>
///   <item>在实时输出或回滚区满驱逐旧行后,平滑对齐到同一处命中而不把用户拽离当前视口。</item>
/// </list>
/// </summary>
public static class BufferSearchNavigator
{
    /// <summary>
    /// 给定按起始行升序排列的 <paramref name="matches" /> 与视口锚点行 <paramref name="anchorRow" />,
    /// 返回首个 <c>FirstRow &gt;= anchorRow</c> 的命中索引;下方无命中时回绕到 <c>0</c>,空集返回 <c>-1</c>。
    /// </summary>
    public static int SelectInitialIndex(IReadOnlyList<BufferSearchMatch> matches, int anchorRow)
    {
        if (matches.Count == 0)
        {
            return -1;
        }
        if (anchorRow <= 0)
        {
            return 0;
        }
        // 二分查找首个 FirstRow >= anchorRow 的命中。
        int lo = 0;
        int hi = matches.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (matches[mid].FirstRow < anchorRow)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        return lo < matches.Count ? lo : 0;
    }

    /// <summary>
    /// 导航结果:下一个命中索引及是否跨过首尾发生回绕。
    /// </summary>
    /// <param name="Index">目标命中索引(空集为 -1)。</param>
    /// <param name="Wrapped">向前从末尾绕回开头、或向后从开头绕回末尾时为 <see langword="true" />。</param>
    public readonly record struct StepResult(int Index, bool Wrapped);

    /// <summary>按 <paramref name="delta" />(+1 下一处 / -1 上一处)在命中集内循环步进。</summary>
    public static StepResult Step(int currentIndex, int count, int delta)
    {
        if (count <= 0)
        {
            return new(-1, false);
        }
        if (currentIndex < 0 || currentIndex >= count)
        {
            return new(delta >= 0 ? 0 : count - 1, false);
        }
        int raw = currentIndex + delta;
        bool wrapped = count > 1 && (raw < 0 || raw >= count);
        int next = ((raw % count) + count) % count;
        return new(next, wrapped);
    }

    /// <summary>
    /// 终端产生新输出(可能伴随回滚区驱逐 <paramref name="evictedDelta" /> 行)并重新搜索后,
    /// 尽量保持在用户原先查看的同一处命中上;该命中已消失时再按偏移后的锚点行重新定位。
    /// </summary>
    public static int ReconcileIndexAfterBufferUpdate(
        IReadOnlyList<BufferSearchMatch> oldMatches,
        int oldIndex,
        IReadOnlyList<BufferSearchMatch> newMatches,
        int anchorRow,
        long evictedDelta)
    {
        if (newMatches.Count == 0)
        {
            return -1;
        }
        long shift = Math.Max(0, evictedDelta);
        if (oldIndex >= 0 && oldIndex < oldMatches.Count)
        {
            BufferSearchHit prev = oldMatches[oldIndex].Primary;
            long expectedRowLong = prev.Row - shift;
            if (expectedRowLong >= 0 && expectedRowLong <= int.MaxValue)
            {
                int expectedRow = (int)expectedRowLong;
                int start = SelectInitialIndex(newMatches, expectedRow);
                // 扫描 expectedRow 这一行上的全部命中,精确匹配同一列。
                for (int i = start; i < newMatches.Count && newMatches[i].FirstRow == expectedRow; i++)
                {
                    if (newMatches[i].Primary.StartCol == prev.StartCol)
                    {
                        return i;
                    }
                }
            }
        }
        int adjustedAnchor = (int)Math.Max(0, anchorRow - shift);
        return SelectInitialIndex(newMatches, adjustedAnchor);
    }
}

/// <summary>
/// 对终端缓冲区(回滚历史 + 当前屏幕)进行搜索,供终端内搜索栏(规范 §5.3)与选区匹配高亮使用。
/// 纯逻辑实现,不依赖任何 UI。
/// </summary>
public static class BufferSearch
{
    private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// 在整个终端缓冲区(回滚历史 + 当前屏幕)中返回 <paramref name="query" /> 的全部不区分大小写纯文本匹配项;
    /// 空查询不会产生任何命中。
    /// </summary>
    public static IReadOnlyList<BufferSearchHit> FindAll(TerminalScreen screen, string query) =>
        FindCore(screen, query, [], allRows: true);

    /// <summary>
    /// 按逻辑行(自动拼接 <see cref="TerminalRow.Wrapped" /> 折行)在整个终端缓冲区内搜索,
    /// 支持区分大小写、整词匹配与正则表达式。
    /// </summary>
    public static BufferSearchResult FindMatches(
        TerminalScreen screen,
        string query,
        BufferSearchOptions options = default)
    {
        if (string.IsNullOrEmpty(query))
        {
            return BufferSearchResult.Empty;
        }

        Regex? regex = null;
        if (options.UseRegex)
        {
            RegexOptions rxOptions = RegexOptions.CultureInvariant
                | (options.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase);
            try
            {
                regex = new Regex(query, rxOptions, RegexMatchTimeout);
            }
            catch (ArgumentException)
            {
                return new BufferSearchResult([], RegexError: true);
            }
        }

        var matches = new List<BufferSearchMatch>();
        int totalRows = screen.TotalRows;
        char[] buffer = new char[Math.Max(256, screen.Columns * 2)];
        int[] columnOfChar = new int[buffer.Length];
        var segment = new List<(int Row, int Start)>(2);
        int length = 0;
        bool timedOut = false;

        for (int row = 0; row < totalRows; row++)
        {
            TerminalRow line = screen.ViewLine(row);
            int written;
            while ((written = line.CopyTextTo(buffer.AsSpan(length), columnOfChar.AsSpan(length))) < 0)
            {
                Array.Resize(ref buffer, buffer.Length * 2);
                Array.Resize(ref columnOfChar, buffer.Length);
            }
            segment.Add((row, length));
            length += written;

            // 自动换行折开的相邻物理行属于同一逻辑行:继续拼完再搜,使跨折行的长 URL/JSON/报错可被搜到。
            if (line.Wrapped && row + 1 < totalRows)
            {
                continue;
            }

            if (regex is not null)
            {
                if (!CollectRegexMatches(screen, regex, options.WholeWord, buffer.AsSpan(0, length), columnOfChar, segment, matches))
                {
                    timedOut = true;
                    break;
                }
            }
            else
            {
                StringComparison comparison = options.MatchCase
                    ? StringComparison.Ordinal
                    : StringComparison.OrdinalIgnoreCase;
                CollectPlainMatches(screen, query, comparison, options.WholeWord, buffer.AsSpan(0, length), columnOfChar, segment, matches);
            }

            segment.Clear();
            length = 0;
        }

        return new BufferSearchResult(matches, RegexError: false, RegexTimedOut: timedOut);
    }

    /// <summary>只搜索给定的可见绝对行;-1 表示视口中的空行(供选区匹配高亮用)。</summary>
    internal static IReadOnlyList<BufferSearchHit> FindVisible(
        TerminalScreen screen, string query, ReadOnlySpan<int> visibleRows) =>
        FindCore(screen, query, visibleRows, allRows: false);

    private static List<BufferSearchHit> FindCore(
        TerminalScreen screen, string query, ReadOnlySpan<int> visibleRows, bool allRows)
    {
        if (string.IsNullOrEmpty(query))
        {
            return [];
        }
        var hits = new List<BufferSearchHit>();
        int totalRows = screen.TotalRows;

        char[] buffer = new char[Math.Max(256, screen.Columns * 2)];
        int[] columnOfChar = new int[buffer.Length];
        var segment = new List<(int Row, int Start)>(1);
        int length = 0;
        int count = allRows ? totalRows : visibleRows.Length;
        for (int i = 0; i < count; i++)
        {
            int row = allRows ? i : visibleRows[i];
            if (row < 0 || row >= totalRows)
            {
                continue;
            }
            TerminalRow line = screen.ViewLine(row);
            int written;
            while ((written = line.CopyTextTo(buffer.AsSpan(length), columnOfChar.AsSpan(length))) < 0)
            {
                Array.Resize(ref buffer, buffer.Length * 2);
                Array.Resize(ref columnOfChar, buffer.Length);
            }
            segment.Add((row, length));
            length += written;
            if (!allRows && line.Wrapped && i + 1 < count && visibleRows[i + 1] == row + 1)
            {
                continue;
            }
            Collect(screen, query, buffer.AsSpan(0, length), columnOfChar, segment, hits);
            segment.Clear();
            length = 0;
        }
        return hits;
    }

    private static void CollectPlainMatches(
        TerminalScreen screen,
        string query,
        StringComparison comparison,
        bool wholeWord,
        ReadOnlySpan<char> text,
        int[] columnOfChar,
        List<(int Row, int Start)> segment,
        List<BufferSearchMatch> matches)
    {
        int index = 0;
        while (index < text.Length)
        {
            int found = text[index..].IndexOf(query, comparison);
            if (found < 0)
            {
                break;
            }
            found += index;
            int end = found + query.Length;
            if (!wholeWord || IsWholeWordMatch(text, found, end))
            {
                List<BufferSearchHit> hitSegments = BuildHitSegments(screen, found, end, columnOfChar, segment);
                if (hitSegments.Count > 0)
                {
                    matches.Add(new BufferSearchMatch(hitSegments));
                }
                index = found + Math.Max(1, query.Length);
            }
            else
            {
                index = found + 1;
            }
        }
    }

    private static bool CollectRegexMatches(
        TerminalScreen screen,
        Regex regex,
        bool wholeWord,
        ReadOnlySpan<char> text,
        int[] columnOfChar,
        List<(int Row, int Start)> segment,
        List<BufferSearchMatch> matches)
    {
        try
        {
            foreach (ValueMatch m in regex.EnumerateMatches(text))
            {
                if (m.Length <= 0)
                {
                    continue;
                }
                int found = m.Index;
                int end = found + m.Length;
                if (wholeWord && !IsWholeWordMatch(text, found, end))
                {
                    continue;
                }
                List<BufferSearchHit> hitSegments = BuildHitSegments(screen, found, end, columnOfChar, segment);
                if (hitSegments.Count > 0)
                {
                    matches.Add(new BufferSearchMatch(hitSegments));
                }
            }
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool IsWholeWordMatch(ReadOnlySpan<char> text, int start, int end)
    {
        if (start >= end || start < 0 || end > text.Length)
        {
            return false;
        }
        bool leftOk = start == 0 || !IsWordChar(text[start]) || !IsWordChar(text[start - 1]);
        bool rightOk = end == text.Length || !IsWordChar(text[end - 1]) || !IsWordChar(text[end]);
        return leftOk && rightOk;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static List<BufferSearchHit> BuildHitSegments(
        TerminalScreen screen,
        int found,
        int end,
        int[] columnOfChar,
        List<(int Row, int Start)> segment)
    {
        var hitSegments = new List<BufferSearchHit>(1);
        int k = 0;
        while (k + 1 < segment.Count && segment[k + 1].Start <= found)
        {
            k++;
        }
        for (int start = found; start < end && k < segment.Count; k++)
        {
            int rowEnd = k + 1 < segment.Count ? segment[k + 1].Start : end;
            if (rowEnd <= start)
            {
                continue;
            }
            int last = Math.Min(end, rowEnd) - 1;
            int row = segment[k].Row;
            int startCol = columnOfChar[start];
            int endColExclusive = columnOfChar[last] + 1;
            if (screen.ViewLine(row)[endColExclusive].IsWideTrailing)
            {
                endColExclusive++;
            }
            hitSegments.Add(new(row, startCol, endColExclusive - startCol));
            start = last + 1;
        }
        return hitSegments;
    }

    private static void Collect(
        TerminalScreen screen,
        string query,
        ReadOnlySpan<char> text,
        int[] columnOfChar,
        List<(int Row, int Start)> segment,
        List<BufferSearchHit> hits)
    {
        int index = 0;
        while (index < text.Length)
        {
            int found = text[index..].IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                break;
            }
            found += index;
            int end = found + query.Length;
            List<BufferSearchHit> hitSegments = BuildHitSegments(screen, found, end, columnOfChar, segment);
            hits.AddRange(hitSegments);
            index = found + Math.Max(1, query.Length);
        }
    }
}
