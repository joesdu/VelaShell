using VelaShell.Core.Ssh;

namespace VelaShell.Services;

/// <summary>
/// 按主机/会话作用域严格隔离的内存目录访问频次(Frecency)索引(L0 零网络开销数据源)。
/// </summary>
/// <remarks>
/// <para>
/// 每次切换服务器敲 <c>cd </c> 时,常去的子目录排到首位并立即给出行内幽灵文本,
/// 无需等待任何远端往返;A 主机的访问记录绝不泄露到 B 主机。
/// </para>
/// <para>
/// <b>内存硬上限</b>:全应用最多保留 <see cref="MaxScopes" /> 个主机作用域、每个作用域最多
/// <see cref="MaxEntriesPerScope" /> 条目录记录,超出按最久未用淘汰,总占用控制在百 KB 以内。
/// </para>
/// </remarks>
public sealed class DirectoryFrecencyCache
{
    internal const int MaxScopes = 64;
    internal const int MaxEntriesPerScope = 128;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, ScopeBucket> _scopes = new(StringComparer.OrdinalIgnoreCase);
    private long _clock;

    /// <summary>记录一次已确认属于该作用域的目录访问。</summary>
    public void RecordVisit(string scopeKey, string absolutePath, bool isWindows)
    {
        if (string.IsNullOrWhiteSpace(scopeKey) || string.IsNullOrWhiteSpace(absolutePath))
        {
            return;
        }
        if (!TryNormalizeAbsolute(absolutePath, isWindows, out string normalized))
        {
            return;
        }
        lock (_gate)
        {
            ScopeBucket bucket = GetOrCreateBucketLocked(scopeKey, isWindows);
            RecordLocked(bucket, normalized, weight: 1);
        }
    }

    /// <summary>
    /// 从已加载的全局命令历史按主机懒播种(每个作用域最多扫一次),让重开应用后的第一次切机也能立刻命中常去目录。
    /// </summary>
    public void SeedFromGlobalHistory(
        string scopeKey,
        Guid? profileId,
        string? hostDisplay,
        GlobalCommandHistoryService? history,
        bool isWindows)
    {
        if (history is null || string.IsNullOrWhiteSpace(scopeKey))
        {
            return;
        }
        lock (_gate)
        {
            ScopeBucket bucket = GetOrCreateBucketLocked(scopeKey, isWindows);
            if (bucket.Seeded)
            {
                return;
            }
            bucket.Seeded = true;

            IReadOnlyList<GlobalCommandHistoryEntry> entries = history.Entries;
            // 从新到旧扫最近 1000 条匹配记录即可,避免启动或首次按键扫描整张 1 万条历史表。
            int matched = 0;
            for (int i = entries.Count - 1; i >= 0 && matched < MaxEntriesPerScope * 2; i--)
            {
                GlobalCommandHistoryEntry entry = entries[i];
                if (!BelongsToScope(entry, profileId, hostDisplay))
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(entry.WorkingDirectory)
                    && TryNormalizeAbsolute(entry.WorkingDirectory, isWindows, out string normalized))
                {
                    RecordLocked(bucket, normalized, weight: 1);
                    matched++;
                }
            }
        }
    }

    /// <summary>
    /// 查询某父目录下曾访问过的直接子目录名及评分(按分数降序),供 0ms L0 预填与目录排序加权。
    /// </summary>
    public IReadOnlyList<(string ChildName, int Score)> GetDirectChildren(string scopeKey, string parentDirectory, bool isWindows)
    {
        if (string.IsNullOrWhiteSpace(scopeKey) || string.IsNullOrWhiteSpace(parentDirectory))
        {
            return [];
        }
        if (!TryNormalizeAbsolute(parentDirectory, isWindows, out string normalizedParent))
        {
            return [];
        }

        StringComparison comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        char separator = isWindows ? '\\' : '/';
        string expectedPrefix = normalizedParent.EndsWith(separator)
            ? normalizedParent
            : normalizedParent + separator;

        List<(string Name, int Score)>? hits = null;
        lock (_gate)
        {
            if (!_scopes.TryGetValue(scopeKey, out ScopeBucket? bucket))
            {
                return [];
            }
            bucket.LastUsedTick = ++_clock;
            long now = bucket.LastUsedTick;
            foreach (KeyValuePair<string, VisitEntry> kvp in bucket.Entries)
            {
                string full = kvp.Key;
                if (full.Length <= expectedPrefix.Length || !full.StartsWith(expectedPrefix, comparison))
                {
                    continue;
                }
                ReadOnlySpan<char> remainder = full.AsSpan(expectedPrefix.Length);
                int nextSep = remainder.IndexOf(separator);
                ReadOnlySpan<char> childSpan = nextSep >= 0 ? remainder[..nextSep] : remainder;
                if (childSpan.IsEmpty)
                {
                    continue;
                }
                // 直接访问本子目录比只路过其祖先得分更高。
                int directBonus = nextSep < 0 ? 40 : 10;
                int recency = (int)Math.Max(0, 30 - Math.Min(30, (now - kvp.Value.LastTick) / 4));
                int score = Math.Min(200, kvp.Value.Hits * 15) + directBonus + recency;
                string childName = childSpan.ToString();
                hits ??= [];
                MergeBest(hits, childName, score, comparison);
            }
        }

        if (hits is null || hits.Count == 0)
        {
            return [];
        }
        hits.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Name, b.Name);
        });
        return hits;
    }

    private static void MergeBest(List<(string Name, int Score)> list, string name, int score, StringComparison comparison)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Name, name, comparison))
            {
                if (score > list[i].Score)
                {
                    list[i] = (name, score);
                }
                return;
            }
        }
        list.Add((name, score));
    }

    private ScopeBucket GetOrCreateBucketLocked(string scopeKey, bool isWindows)
    {
        if (_scopes.TryGetValue(scopeKey, out ScopeBucket? existing))
        {
            existing.LastUsedTick = ++_clock;
            return existing;
        }
        if (_scopes.Count >= MaxScopes)
        {
            string? oldestKey = null;
            long oldestTick = long.MaxValue;
            foreach (KeyValuePair<string, ScopeBucket> kvp in _scopes)
            {
                if (kvp.Value.LastUsedTick < oldestTick)
                {
                    oldestTick = kvp.Value.LastUsedTick;
                    oldestKey = kvp.Key;
                }
            }
            if (oldestKey is not null)
            {
                _scopes.Remove(oldestKey);
            }
        }
        var created = new ScopeBucket(isWindows) { LastUsedTick = ++_clock };
        _scopes[scopeKey] = created;
        return created;
    }

    private void RecordLocked(ScopeBucket bucket, string normalizedPath, int weight)
    {
        long tick = ++_clock;
        bucket.LastUsedTick = tick;
        if (bucket.Entries.TryGetValue(normalizedPath, out VisitEntry existing))
        {
            bucket.Entries[normalizedPath] = new(Math.Min(1000, existing.Hits + weight), tick);
            return;
        }
        if (bucket.Entries.Count >= MaxEntriesPerScope)
        {
            string? victim = null;
            long victimScore = long.MaxValue;
            foreach (KeyValuePair<string, VisitEntry> kvp in bucket.Entries)
            {
                long rank = kvp.Value.LastTick + kvp.Value.Hits * 8L;
                if (rank < victimScore)
                {
                    victimScore = rank;
                    victim = kvp.Key;
                }
            }
            if (victim is not null)
            {
                bucket.Entries.Remove(victim);
            }
        }
        bucket.Entries[normalizedPath] = new(weight, tick);
    }

    private static bool BelongsToScope(GlobalCommandHistoryEntry entry, Guid? profileId, string? hostDisplay)
    {
        if (profileId is { } id)
        {
            return entry.ProfileId == id;
        }
        return !string.IsNullOrWhiteSpace(hostDisplay)
            && entry.ProfileId is null
            && string.Equals(entry.Host, hostDisplay, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryNormalizeAbsolute(string path, bool isWindows, out string normalized)
    {
        normalized = string.Empty;
        string trimmed = path.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }
        if (isWindows)
        {
            if (trimmed.Length >= 4 && trimmed[0] == '/' && char.IsAsciiLetter(trimmed[1]) && trimmed[2] == ':' && trimmed[3] is '/' or '\\')
            {
                trimmed = trimmed[1..];
            }
            if (trimmed.Length < 3 || !char.IsAsciiLetter(trimmed[0]) || trimmed[1] != ':' || trimmed[2] is not ('\\' or '/'))
            {
                return false;
            }
            normalized = DirectoryCompletionParser.NormalizeWindowsPath(trimmed);
            return true;
        }
        if (!trimmed.StartsWith('/'))
        {
            return false;
        }
        normalized = DirectoryCompletionParser.NormalizePosixPath(trimmed);
        return true;
    }

    private readonly record struct VisitEntry(int Hits, long LastTick);

    private sealed class ScopeBucket(bool isWindows)
    {
        public Dictionary<string, VisitEntry> Entries { get; } =
            new(isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        public long LastUsedTick { get; set; }

        public bool Seeded { get; set; }
    }
}
