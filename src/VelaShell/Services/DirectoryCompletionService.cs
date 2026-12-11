using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Core.Resources;
using VelaShell.Core.Sftp;
using VelaShell.Core.Ssh;

namespace VelaShell.Services;

/// <summary>一次 <c>cd</c> 目录补全的上下文描述(由标签视图模型组装,不耦合 UI 控件)。</summary>
public sealed record DirectoryCompletionTarget(
    Guid SessionKey,
    Guid SshSessionId,
    string ScopeKey,
    Guid? ProfileId,
    string? HostDisplay,
    bool IsLocal,
    DirectoryCompletionShell Shell,
    RemoteShellKind RemoteShellKind,
    bool IsWindowsFileSystem,
    bool IsCaseSensitive,
    string? CurrentWorkingDirectory,
    string? WorkingDirectoryHost,
    string? ExpectedHostName,
    bool IsDirectoryContextFresh,
    bool IsNestedUserShell,
    Encoding? FileNameEncoding,
    Func<string, IReadOnlyList<string>?>? TryReadOpenFileBrowser,
    bool HasSessionSwitched = false);

/// <summary>目录补全查询的结果:展示切片 + 真实命中总数 + 截断标记 + 是否需要继续发后台枚举。</summary>
public sealed record DirectoryCompletionResult(
    IReadOnlyList<CommandSuggestion> Suggestions,
    int TotalMatchedCount,
    bool IsTruncated,
    bool NeedsRemoteFetch);

/// <summary>
/// 终端 <c>cd</c> 目录候选补全引擎:三级分级数据源(L0 零开销内存 → L1 已有 SFTP 快路径 → L2 受限流式 exec / 受保护本地枚举),
/// 配合有界 LRU 缓存、单飞合并、事件失效与会话级熔断,把卡顿与网络/内存开销压到最低。
/// </summary>
public sealed class DirectoryCompletionService
{
    private static readonly ILogger Log = AppLog.For("Suggest");

    internal const int MaxCachedDirectoriesPerSession = 24;
    internal const int MaxDirectoriesPerSnapshot = RemoteDirectoryListing.DefaultMaxDirectories;
    internal const int MaxScannedEntriesPerSftpDir = RemoteDirectoryListing.DefaultMaxScannedEntries;
    internal static readonly TimeSpan PositiveCacheTtl = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan RemoteFetchTimeout = TimeSpan.FromMilliseconds(3000);
    private static readonly TimeSpan DriveTypeCacheTtl = TimeSpan.FromSeconds(60);

    private readonly ISshConnectionService? _sshConnections;
    private readonly ISftpService? _sftpService;
    private readonly GlobalCommandHistoryService? _globalHistory;
    private readonly Func<string, int, CancellationToken, Task<RemoteDirectoryListResult?>>? _localEnumeratorOverride;
    private readonly Func<string, bool>? _isLocalDriveAllowedOverride;
    private readonly DirectoryFrecencyCache _frecency = new();
    private readonly ConcurrentDictionary<Guid, SessionCache> _sessions = new();
    private readonly ConcurrentDictionary<FetchKey, Task<CachedDirectory?>> _inFlight = new();
    private readonly ConcurrentDictionary<string, (bool Allowed, DateTimeOffset CheckedAt)> _driveSafety =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>创建目录补全调度服务;生产由主窗口注入 SSH/SFTP/历史服务,测试可注入替身。</summary>
    public DirectoryCompletionService(
        ISshConnectionService? sshConnections,
        ISftpService? sftpService,
        GlobalCommandHistoryService? globalHistory = null,
        Func<string, int, CancellationToken, Task<RemoteDirectoryListResult?>>? localEnumeratorOverride = null,
        Func<string, bool>? isLocalDriveAllowedOverride = null)
    {
        _sshConnections = sshConnections;
        _sftpService = sftpService;
        _globalHistory = globalHistory;
        _localEnumeratorOverride = localEnumeratorOverride;
        _isLocalDriveAllowedOverride = isLocalDriveAllowedOverride;
    }

    /// <summary>记录一次已确认属于本会话主机的目录访问,用于 L0 Frecency 排序与 0ms 幽灵补全。</summary>
    public void RecordVisit(string scopeKey, string absolutePath, bool isWindows) =>
        _frecency.RecordVisit(scopeKey, absolutePath, isWindows);

    /// <summary>定向使某个会话下单个目录的缓存失效(在 <c>mkdir</c>/<c>mv</c>/<c>rm</c> 等目录变更命令后调用)。</summary>
    public void InvalidateDirectory(Guid sessionKey, string directory)
    {
        if (sessionKey == Guid.Empty || string.IsNullOrWhiteSpace(directory))
        {
            return;
        }
        if (_sessions.TryGetValue(sessionKey, out SessionCache? session))
        {
            session.RemoveDirectory(directory);
        }
    }

    /// <summary>会话断开或标签关闭时释放该会话的全部缓存与熔断状态,不留内存占用。</summary>
    public void EvictSession(Guid sessionKey)
    {
        if (sessionKey != Guid.Empty && _sessions.TryRemove(sessionKey, out SessionCache? session))
        {
            session.Dispose();
        }
    }

    /// <summary>
    /// 0ms 同步热路径:仅读内存(已打开的文件栏快照 + 会话 LRU 缓存 + 本主机 Frecency),绝不阻塞或发网络请求。
    /// 返回 <see langword="null" /> 表示当前输入不是可补全的 <c>cd</c> 命令或当前上下文不安全(应回退常规命令建议)。
    /// </summary>
    public DirectoryCompletionResult? TrySuggestSync(string input, DirectoryCompletionTarget target, int max)
    {
        if (!TryPrepareQuery(input, target, out DirectoryCompletionQuery query))
        {
            return null;
        }

        _frecency.SeedFromGlobalHistory(
            target.ScopeKey,
            target.ProfileId,
            target.HostDisplay,
            _globalHistory,
            target.IsWindowsFileSystem);

        // 1) L0: 若当前标签的文件栏正好停在目标父目录,直接零开销读内存目录项。
        if (!query.UsesTildeHome
            && target.TryReadOpenFileBrowser is { } readBrowser
            && readBrowser(query.TargetDirectory) is { } browserDirs)
        {
            string[] prepared = PrepareSortedNames(browserDirs, target.IsCaseSensitive);
            return BuildResult(query, target, prepared, isTruncated: false, needsRemoteFetch: false, max);
        }

        // 2) 会话 LRU 缓存命中检查。
        SessionCache session = _sessions.GetOrAdd(target.SessionKey, static _ => new SessionCache());
        DateTimeOffset now = DateTimeOffset.UtcNow;

        if (session.TryGet(query.TargetDirectory, prefixFilter: null, now, out CachedDirectory? cached))
        {
            if (cached.IsNegative)
            {
                return BuildFromFrecencyOnly(query, target, needsRemoteFetch: false, max);
            }
            DirectoryCompletionResult result = BuildResult(query, target, cached.Names, cached.IsTruncated, needsRemoteFetch: false, max);

            // 超大目录在服务端截断后,用户输入 ≥ 2 个前缀字符且本地切片无命中:
            // 先查是否已有该前缀的细化缓存,否则标记需要一次按前缀的精准查询。
            if (cached.IsTruncated && result.TotalMatchedCount == 0 && query.Prefix.Length >= 2)
            {
                if (session.TryGet(query.TargetDirectory, query.Prefix, now, out CachedDirectory? refined))
                {
                    return refined.IsNegative
                        ? new([], 0, false, false)
                        : BuildResult(query, target, refined.Names, refined.IsTruncated, needsRemoteFetch: false, max);
                }
                bool canRefine = !target.IsLocal && !session.ExecDisabled && CanUseRemoteExec(target);
                return result with { NeedsRemoteFetch = canRefine };
            }
            return result;
        }

        // 3) 缓存未命中:立刻用 L0 本主机访问历史给出 0ms 幽灵候选,并告知调用方防抖后发异步列举。
        bool canFetch = CanAttemptBackendFetch(target, session, query);
        return BuildFromFrecencyOnly(query, target, needsRemoteFetch: canFetch, max);
    }

    /// <summary>
    /// 后台异步路径(在防抖到期且缓存未命中时调用):单飞合并、受限条数、硬超时、后台预排序。
    /// </summary>
    public async Task<DirectoryCompletionResult?> FetchAndSuggestAsync(
        string input,
        DirectoryCompletionTarget target,
        int max,
        CancellationToken cancellationToken)
    {
        if (!TryPrepareQuery(input, target, out DirectoryCompletionQuery query))
        {
            return null;
        }

        SessionCache session = _sessions.GetOrAdd(target.SessionKey, static _ => new SessionCache());
        DateTimeOffset now = DateTimeOffset.UtcNow;

        // 决定是首次拉取父目录,还是超大截断目录的二次前缀精准查询。
        string? refinedPrefix = null;
        if (session.TryGet(query.TargetDirectory, prefixFilter: null, now, out CachedDirectory? existing))
        {
            if (existing.IsNegative)
            {
                return BuildFromFrecencyOnly(query, target, needsRemoteFetch: false, max);
            }
            DirectoryCompletionResult local = BuildResult(query, target, existing.Names, existing.IsTruncated, needsRemoteFetch: false, max);
            if (!existing.IsTruncated || local.TotalMatchedCount > 0 || query.Prefix.Length < 2)
            {
                return local;
            }
            refinedPrefix = query.Prefix;
            if (session.TryGet(query.TargetDirectory, refinedPrefix, now, out CachedDirectory? cachedRefined))
            {
                return cachedRefined.IsNegative
                    ? new([], 0, false, false)
                    : BuildResult(query, target, cachedRefined.Names, cachedRefined.IsTruncated, needsRemoteFetch: false, max);
            }
        }

        if (!CanAttemptBackendFetch(target, session, query))
        {
            return BuildFromFrecencyOnly(query, target, needsRemoteFetch: false, max);
        }

        var key = new FetchKey(target.SessionKey, query.TargetDirectory, refinedPrefix ?? string.Empty);
        Task<CachedDirectory?> shared = _inFlight.GetOrAdd(
            key,
            _ => FetchAndStoreAsync(session, target, query, refinedPrefix));

        CachedDirectory? fetched;
        try
        {
            fetched = await shared.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (shared.IsCompleted)
            {
                _inFlight.TryRemove(new KeyValuePair<FetchKey, Task<CachedDirectory?>>(key, shared));
            }
        }

        if (fetched is null || fetched.IsNegative)
        {
            return BuildFromFrecencyOnly(query, target, needsRemoteFetch: false, max);
        }

        return BuildResult(query, target, fetched.Names, fetched.IsTruncated, needsRemoteFetch: false, max);
    }

    private async Task<CachedDirectory?> FetchAndStoreAsync(
        SessionCache session,
        DirectoryCompletionTarget target,
        DirectoryCompletionQuery query,
        string? refinedPrefix)
    {
        try
        {
            RemoteDirectoryListResult? raw;
            bool isNotFound = false;

            if (target.IsLocal)
            {
                raw = await FetchLocalAsync(session, query.TargetDirectory).ConfigureAwait(false);
            }
            else
            {
                (raw, isNotFound) = await FetchRemoteAsync(session, target, query, refinedPrefix).ConfigureAwait(false);
            }

            if (raw is null)
            {
                if (isNotFound)
                {
                    var negative = new CachedDirectory([], IsTruncated: false, IsNegative: true, DateTimeOffset.UtcNow);
                    session.Put(query.TargetDirectory, refinedPrefix, negative);
                    return negative;
                }
                return null;
            }

            // 后台线程一次性去重并预排序(非隐藏目录在前、隐藏目录在后),UI 线程按键零重排。
            string[] sorted = PrepareSortedNames(raw.Names, target.IsCaseSensitive);
            var snapshot = new CachedDirectory(sorted, raw.IsTruncated, IsNegative: false, DateTimeOffset.UtcNow);
            session.Put(query.TargetDirectory, refinedPrefix, snapshot);
            return snapshot;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.LogDebug("[dir-fetch] session={SessionId} dir=\"{Dir}\" failed: {Error}",
                target.SessionKey, query.TargetDirectory, ex.Message);
            return null;
        }
    }

    private async Task<(RemoteDirectoryListResult? Result, bool IsNotFound)> FetchRemoteAsync(
        SessionCache session,
        DirectoryCompletionTarget target,
        DirectoryCompletionQuery query,
        string? refinedPrefix)
    {
        using var timeout = new CancellationTokenSource(RemoteFetchTimeout);

        // L1: 若会话已打开 SFTP 通道且不需要按前缀细查截断目录或 ~ 展开,优先复用已有 SFTP 通道(零进程 fork、不追全量链接)。
        if (_sftpService is not null
            && !session.SftpDisabled
            && refinedPrefix is null
            && !query.UsesTildeHome)
        {
            string? sftpPath = ToSftpPath(query.TargetDirectory, target.IsWindowsFileSystem);
            if (sftpPath is not null)
            {
                try
                {
                    RemoteDirectoryListResult? sftpResult = await _sftpService
                        .TryListSubdirectoryNamesIfConnectedAsync(
                            target.SshSessionId,
                            sftpPath,
                            MaxDirectoriesPerSnapshot,
                            MaxScannedEntriesPerSftpDir,
                            timeout.Token)
                        .ConfigureAwait(false);
                    if (sftpResult is not null)
                    {
                        return (sftpResult, false);
                    }
                }
                catch (VelaSftpPathNotFoundException)
                {
                    return (null, true);
                }
                catch (VelaSftpPermissionDeniedException)
                {
                    return (null, true);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    return (null, false);
                }
                catch (NotSupportedException)
                {
                    session.SftpDisabled = true;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.LogDebug("[dir-sftp] fallback after error: {Error}", ex.Message);
                    // 不立即熔断 SFTP(可能只是通道刚关闭),交由 L2 兜底。
                }
            }
        }

        // L2: SFTP 未打开(或需 ~ 展开 / 大目录前缀细查) → 走受限流式 exec(不拉起常驻 SFTP 通道)。
        if (session.ExecDisabled || !CanUseRemoteExec(target) || _sshConnections is null)
        {
            return (null, false);
        }
        ISshClientWrapper? client = _sshConnections.GetClient(target.SshSessionId);
        if (client is not { IsConnected: true })
        {
            return (null, false);
        }

        string command = RemoteDirectoryListing.BuildCommand(
            query.TargetDirectory,
            refinedPrefix,
            MaxDirectoriesPerSnapshot,
            target.RemoteShellKind,
            target.FileNameEncoding);

        List<string> names = [];
        bool truncated = false;
        using var full = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, full.Token);

        try
        {
            RemoteCommandStreamResult streamResult = await client.StreamCommandRecordsAsync(
                command,
                separator: 0,
                async bytes =>
                {
                    if (truncated)
                    {
                        return;
                    }
                    if (!RemoteDirectoryListing.TryParseRecord(bytes.Span, target.FileNameEncoding, out string name))
                    {
                        return;
                    }
                    if (names.Count >= MaxDirectoriesPerSnapshot)
                    {
                        truncated = true;
                        await full.CancelAsync().ConfigureAwait(false);
                        return;
                    }
                    names.Add(name);
                },
                linked.Token).ConfigureAwait(false);

            session.ResetExecTimeouts();
            if (streamResult.ExitCode == 2 && names.Count == 0)
            {
                return (null, true);
            }
            if (streamResult.ExitCode == 127 && names.Count == 0)
            {
                session.ExecDisabled = true;
                return (null, false);
            }
            return (new RemoteDirectoryListResult(names, truncated), false);
        }
        catch (OperationCanceledException) when (truncated)
        {
            session.ResetExecTimeouts();
            return (new RemoteDirectoryListResult(names, true), false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            session.RecordExecTimeout();
            return (null, false);
        }
        catch (NotSupportedException)
        {
            session.ExecDisabled = true;
            return (null, false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // exec 通道被服务端禁用 / MaxSessions 拒绝:会话级熔断,避免每次敲 cd 反复打失败通道。
            session.ExecDisabled = true;
            Log.LogDebug("[dir-exec] disabled for session={SessionId}: {Error}", target.SessionKey, ex.Message);
            return (null, false);
        }
    }

    private async Task<RemoteDirectoryListResult?> FetchLocalAsync(SessionCache session, string targetDirectory)
    {
        if (!IsLocalDirectorySafeToEnumerate(targetDirectory))
        {
            return null;
        }
        // 每会话最多 1 个在途本地枚举:防止慢盘或离线网络盘把线程池线程越堵越多。
        if (!session.LocalEnumGate.Wait(0))
        {
            return null;
        }
        try
        {
            if (_localEnumeratorOverride is not null)
            {
                using var overrideCts = new CancellationTokenSource(RemoteFetchTimeout);
                return await _localEnumeratorOverride(targetDirectory, MaxDirectoriesPerSnapshot, overrideCts.Token)
                    .ConfigureAwait(false);
            }
            return await Task.Run(() => EnumerateLocalBounded(targetDirectory, MaxDirectoriesPerSnapshot))
                .ConfigureAwait(false);
        }
        finally
        {
            try
            {
                session.LocalEnumGate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static RemoteDirectoryListResult? EnumerateLocalBounded(string path, int maxDirectories)
    {
        if (!Directory.Exists(path))
        {
            return null;
        }
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            // 跳过 Windows 系统隐藏目录($Recycle.Bin、System Volume Information 等)。
            AttributesToSkip = FileAttributes.System,
        };
        List<string> names = [];
        bool truncated = false;
        try
        {
            foreach (string fullPath in Directory.EnumerateDirectories(path, "*", options))
            {
                string name = Path.GetFileName(fullPath);
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }
                if (names.Count >= maxDirectories)
                {
                    truncated = true;
                    break;
                }
                names.Add(name);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return new RemoteDirectoryListResult(names, truncated);
    }

    internal bool IsLocalDirectorySafeToEnumerate(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }
        if (directory.StartsWith(@"\\", StringComparison.Ordinal)
            || directory.StartsWith("//", StringComparison.Ordinal)
            || directory.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return false;
        }
        if (_isLocalDriveAllowedOverride is not null)
        {
            return _isLocalDriveAllowedOverride(directory);
        }
        if (!OperatingSystem.IsWindows())
        {
            return directory.StartsWith('/');
        }
        if (directory.Length < 3 || !char.IsAsciiLetter(directory[0]) || directory[1] != ':' || directory[2] is not ('\\' or '/'))
        {
            return false;
        }
        string root = string.Concat(char.ToUpperInvariant(directory[0]).ToString(), @":\");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_driveSafety.TryGetValue(root, out (bool Allowed, DateTimeOffset CheckedAt) cached)
            && now - cached.CheckedAt < DriveTypeCacheTtl)
        {
            return cached.Allowed;
        }
        bool allowed;
        try
        {
            DriveType type = new DriveInfo(root).DriveType;
            // 严禁自动枚举网络映射盘(DriveType.Network)与光驱/未知卷:离线 SMB 会卡死线程几十秒且无法取消。
            allowed = type is DriveType.Fixed or DriveType.Removable or DriveType.Ram;
        }
        catch
        {
            allowed = false;
        }
        _driveSafety[root] = (allowed, now);
        return allowed;
    }

    private static bool TryPrepareQuery(string input, DirectoryCompletionTarget target, out DirectoryCompletionQuery query)
    {
        query = default;
        if (!IsContextTrusted(target, out bool allowAbsoluteOnly))
        {
            if (Log.IsEnabled(LogLevel.Debug))
            {
                Log.LogDebug(
                    "[dir-skip] untrusted local={IsLocal} fresh={Fresh} switched={Switched} host={Host} expected={Expected} cwd={Cwd}",
                    target.IsLocal, target.IsDirectoryContextFresh, target.HasSessionSwitched,
                    target.WorkingDirectoryHost ?? "<null>", target.ExpectedHostName ?? "<null>",
                    target.CurrentWorkingDirectory ?? "<null>");
            }
            return false;
        }

        string? resolvedCwd = allowAbsoluteOnly ? null : target.CurrentWorkingDirectory;
        if (!DirectoryCompletionParser.TryParse(input, resolvedCwd, target.Shell, target.IsWindowsFileSystem, out query))
        {
            return false;
        }
        if (allowAbsoluteOnly && !query.IsAbsolutePath)
        {
            return false;
        }

        // 本地 ~ 展开为本机用户目录(仅本地非 Windows / 支持 ~ 的 shell)。
        if (target.IsLocal && query.UsesTildeHome)
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
            {
                return false;
            }
            string sub = query.TargetDirectory.Length > 2 ? query.TargetDirectory[2..] : string.Empty;
            string expanded = string.IsNullOrEmpty(sub) ? home : Path.Combine(home, sub);
            query = query with { TargetDirectory = expanded, UsesTildeHome = false };
        }

        return true;
    }

    private static bool IsContextTrusted(DirectoryCompletionTarget target, out bool allowAbsoluteOnly)
    {
        allowAbsoluteOnly = false;
        if (target.HasSessionSwitched)
        {
            return false;
        }
        if (target.IsLocal)
        {
            if (!IsLocalHostName(target.WorkingDirectoryHost))
            {
                return false;
            }
            // 本地终端如果用户刚切进了 ssh/wsl 等会话且未回到本机提示符,直接暂停本地枚举。
            return target.IsDirectoryContextFresh;
        }

        // SSH 会话:若 OSC 7 报回来的主机名与本连接基线主机不符(例如在 A 机里 ssh B),一律停用。
        if (!string.IsNullOrWhiteSpace(target.WorkingDirectoryHost)
            && !string.IsNullOrWhiteSpace(target.ExpectedHostName)
            && !HostsMatch(target.WorkingDirectoryHost, target.ExpectedHostName))
        {
            return false;
        }

        if (target.IsDirectoryContextFresh)
        {
            return true;
        }

        // 尚未收到过 OSC 7(例如关闭了目录上报、或刚连上还在等 300ms 注入):
        // 未执行过跨会话命令且未发现主机不匹配时,至少放行显式绝对路径(cd /var/、cd ~/)。
        allowAbsoluteOnly = true;
        return true;
    }

    /// <summary>比较两个主机名是否指向同一台机器(取首段、忽略大小写、忽略 localhost)。</summary>
    internal static bool HostsMatch(string reported, string expected)
    {
        string a = ShortHostLabel(reported);
        string b = ShortHostLabel(expected);
        if (a.Length == 0 || b.Length == 0)
        {
            return true;
        }
        if (string.Equals(a, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>校验 OSC 7 上报的主机名是否属于本机(空、localhost、MachineName 或 Dns.GetHostName 首段)。</summary>
    internal static bool IsLocalHostName(string? reportedHost)
    {
        if (string.IsNullOrWhiteSpace(reportedHost))
        {
            return true;
        }
        string label = ShortHostLabel(reportedHost);
        if (label.Length == 0 || string.Equals(label, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.Equals(label, ShortHostLabel(Environment.MachineName), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        try
        {
            return string.Equals(label, ShortHostLabel(Dns.GetHostName()), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string ShortHostLabel(string host)
    {
        string trimmed = host.Trim();
        int dot = trimmed.IndexOf('.');
        return dot > 0 ? trimmed[..dot] : trimmed;
    }

    private bool CanAttemptBackendFetch(DirectoryCompletionTarget target, SessionCache session, in DirectoryCompletionQuery query)
    {
        if (target.IsLocal)
        {
            return IsLocalDirectorySafeToEnumerate(query.TargetDirectory);
        }
        bool hasOpenSftp = _sftpService is not null
            && !session.SftpDisabled
            && !query.UsesTildeHome
            && _sftpService.HasConnectedClient(target.SshSessionId);
        bool canExec = !session.ExecDisabled && CanUseRemoteExec(target) && _sshConnections is not null;
        return hasOpenSftp || canExec;
    }

    private static bool CanUseRemoteExec(DirectoryCompletionTarget target) =>
        target.RemoteShellKind is RemoteShellKind.Bash or RemoteShellKind.Zsh or RemoteShellKind.Fish or RemoteShellKind.PosixSh;

    private static string? ToSftpPath(string targetDirectory, bool isWindowsRemote)
    {
        if (!isWindowsRemote)
        {
            return targetDirectory.StartsWith('/') ? targetDirectory : null;
        }
        // Windows OpenSSH 的 SFTP 路径写作 /C:/Users/...
        if (targetDirectory.Length >= 3 && char.IsAsciiLetter(targetDirectory[0]) && targetDirectory[1] == ':')
        {
            return "/" + targetDirectory.Replace('\\', '/');
        }
        return null;
    }

    private DirectoryCompletionResult BuildFromFrecencyOnly(
        in DirectoryCompletionQuery query,
        DirectoryCompletionTarget target,
        bool needsRemoteFetch,
        int max)
    {
        if (query.UsesTildeHome)
        {
            return new([], 0, false, needsRemoteFetch);
        }
        IReadOnlyList<(string ChildName, int Score)> frequent = _frecency.GetDirectChildren(
            target.ScopeKey,
            query.TargetDirectory,
            target.IsWindowsFileSystem);
        if (frequent.Count == 0)
        {
            return new([], 0, false, needsRemoteFetch);
        }

        StringComparison comparison = target.IsCaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        bool showHidden = query.Prefix.StartsWith('.');
        string frequentSource = Strings.Get("Svc_FrequentDir");
        var list = new List<CommandSuggestion>(Math.Min(max, frequent.Count));
        int totalMatched = 0;

        foreach ((string name, _) in frequent)
        {
            if (!showHidden && name.StartsWith('.'))
            {
                continue;
            }
            if (query.Prefix.Length > 0 && !name.StartsWith(query.Prefix, comparison))
            {
                continue;
            }
            string? text = DirectoryCompletionParser.BuildCandidateText(query, name, target.Shell);
            if (text is null)
            {
                continue;
            }
            totalMatched++;
            if (list.Count < max)
            {
                list.Add(new CommandSuggestion(text, null, frequentSource));
            }
        }
        return new DirectoryCompletionResult(list, totalMatched, IsTruncated: false, NeedsRemoteFetch: needsRemoteFetch);
    }

    private DirectoryCompletionResult BuildResult(
        in DirectoryCompletionQuery query,
        DirectoryCompletionTarget target,
        string[] sortedNames,
        bool isTruncated,
        bool needsRemoteFetch,
        int max)
    {
        if (sortedNames.Length == 0)
        {
            return new([], 0, isTruncated, needsRemoteFetch);
        }

        StringComparison comparison = target.IsCaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        bool showHidden = query.Prefix.StartsWith('.');
        string dirSource = Strings.Get("Svc_Directory");
        string frequentSource = Strings.Get("Svc_FrequentDir");

        // Frecency 加权:只查一次当前父目录(通常只有 0~10 条记录),零分配大字典。
        Dictionary<string, int>? frecencyBoost = null;
        if (!query.UsesTildeHome)
        {
            IReadOnlyList<(string ChildName, int Score)> frequent = _frecency.GetDirectChildren(
                target.ScopeKey,
                query.TargetDirectory,
                target.IsWindowsFileSystem);
            if (frequent.Count > 0)
            {
                frecencyBoost = new Dictionary<string, int>(
                    frequent.Count,
                    target.IsCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
                foreach ((string childName, int score) in frequent)
                {
                    frecencyBoost[childName] = score;
                }
            }
        }

        List<(int Boost, CommandSuggestion Item)>? boosted = null;
        var regular = new List<CommandSuggestion>(Math.Min(max, sortedNames.Length));
        int totalMatched = 0;

        // 若目录中存在普通目录,未输入 '.' 前缀时隐藏 .cache/.git 等点目录;
        // 但若当前目录下完全没有普通子目录(如全新 Linux 服务器的 /root 只有 .ssh/.config/.local),
        // 空前缀 "cd " 兜底展示隐藏目录,避免用户看到空结果误以为目录补全失效。
        for (int pass = 0; pass < 2; pass++)
        {
            bool includeHidden = showHidden || pass == 1;
            for (int i = 0; i < sortedNames.Length; i++)
            {
                string name = sortedNames[i];
                bool isHidden = name.StartsWith('.');
                if (!includeHidden && isHidden)
                {
                    // sortedNames 已经把隐藏目录排在最后:未输入 '.' 前缀时遇到第一个隐藏项即可提前结束扫描。
                    break;
                }
                if (pass == 1 && !isHidden)
                {
                    continue;
                }
                if (query.Prefix.Length > 0 && !name.StartsWith(query.Prefix, comparison))
                {
                    continue;
                }
                string? text = DirectoryCompletionParser.BuildCandidateText(query, name, target.Shell);
                if (text is null)
                {
                    continue;
                }
                totalMatched++;
                if (frecencyBoost is not null && frecencyBoost.TryGetValue(name, out int score))
                {
                    boosted ??= [];
                    boosted.Add((score, new CommandSuggestion(text, null, frequentSource)));
                }
                else if (regular.Count < max)
                {
                    regular.Add(new CommandSuggestion(text, null, dirSource));
                }
            }
            if (totalMatched > 0 || showHidden || query.Prefix.Length > 0)
            {
                break;
            }
        }

        if (boosted is null || boosted.Count == 0)
        {
            return new DirectoryCompletionResult(regular, totalMatched, isTruncated, needsRemoteFetch);
        }

        boosted.Sort(static (a, b) =>
        {
            int cmp = b.Boost.CompareTo(a.Boost);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Item.Text, b.Item.Text);
        });

        var merged = new List<CommandSuggestion>(Math.Min(max, boosted.Count + regular.Count));
        foreach ((_, CommandSuggestion item) in boosted)
        {
            if (merged.Count >= max)
            {
                break;
            }
            merged.Add(item);
        }
        foreach (CommandSuggestion item in regular)
        {
            if (merged.Count >= max)
            {
                break;
            }
            merged.Add(item);
        }
        return new DirectoryCompletionResult(merged, totalMatched, isTruncated, needsRemoteFetch);
    }

    /// <summary>后台一次性去重并预排序:普通目录字典序在前,隐藏目录('.' 开头)字典序在后。</summary>
    internal static string[] PrepareSortedNames(IEnumerable<string> rawNames, bool caseSensitive)
    {
        StringComparer dedupComparer = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var seen = new HashSet<string>(dedupComparer);
        var list = new List<string>();
        foreach (string raw in rawNames)
        {
            if (!string.IsNullOrEmpty(raw) && raw is not "." and not ".." && seen.Add(raw))
            {
                list.Add(raw);
            }
        }
        if (list.Count == 0)
        {
            return [];
        }
        StringComparer sortComparer = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        list.Sort((a, b) =>
        {
            bool aHidden = a[0] == '.';
            bool bHidden = b[0] == '.';
            if (aHidden != bHidden)
            {
                return aHidden ? 1 : -1;
            }
            return sortComparer.Compare(a, b);
        });
        return [.. list];
    }

    private readonly record struct FetchKey(Guid Session, string Directory, string Prefix);

    private sealed record CachedDirectory(string[] Names, bool IsTruncated, bool IsNegative, DateTimeOffset LoadedAtUtc)
    {
        public long LastAccessedTick { get; set; }
    }

    private sealed class SessionCache : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<(string Dir, string Prefix), CachedDirectory> _entries = new();
        private long _tick;
        private int _consecutiveExecTimeouts;

        public SemaphoreSlim LocalEnumGate { get; } = new(1, 1);

        public volatile bool ExecDisabled;
        public volatile bool SftpDisabled;

        public bool TryGet(string directory, string? prefixFilter, DateTimeOffset now, out CachedDirectory entry)
        {
            var key = (directory, prefixFilter ?? string.Empty);
            lock (_gate)
            {
                if (_entries.TryGetValue(key, out CachedDirectory? found))
                {
                    TimeSpan ttl = found.IsNegative ? NegativeCacheTtl : PositiveCacheTtl;
                    if (now - found.LoadedAtUtc < ttl)
                    {
                        found.LastAccessedTick = ++_tick;
                        entry = found;
                        return true;
                    }
                    _entries.Remove(key);
                }
            }
            entry = null!;
            return false;
        }

        public void Put(string directory, string? prefixFilter, CachedDirectory entry)
        {
            var key = (directory, prefixFilter ?? string.Empty);
            lock (_gate)
            {
                entry.LastAccessedTick = ++_tick;
                if (!_entries.ContainsKey(key) && _entries.Count >= MaxCachedDirectoriesPerSession)
                {
                    (string Dir, string Prefix)? victim = null;
                    long oldest = long.MaxValue;
                    foreach (KeyValuePair<(string Dir, string Prefix), CachedDirectory> kvp in _entries)
                    {
                        if (kvp.Value.LastAccessedTick < oldest)
                        {
                            oldest = kvp.Value.LastAccessedTick;
                            victim = kvp.Key;
                        }
                    }
                    if (victim is { } v)
                    {
                        _entries.Remove(v);
                    }
                }
                _entries[key] = entry;
            }
        }

        public void RemoveDirectory(string directory)
        {
            lock (_gate)
            {
                List<(string Dir, string Prefix)>? toRemove = null;
                foreach ((string Dir, string Prefix) key in _entries.Keys)
                {
                    if (string.Equals(key.Dir, directory, StringComparison.OrdinalIgnoreCase))
                    {
                        toRemove ??= [];
                        toRemove.Add(key);
                    }
                }
                if (toRemove is null)
                {
                    return;
                }
                foreach ((string Dir, string Prefix) key in toRemove)
                {
                    _entries.Remove(key);
                }
            }
        }

        public void RecordExecTimeout()
        {
            if (Interlocked.Increment(ref _consecutiveExecTimeouts) >= 3)
            {
                ExecDisabled = true;
            }
        }

        public void ResetExecTimeouts() => Interlocked.Exchange(ref _consecutiveExecTimeouts, 0);

        public void Dispose()
        {
            lock (_gate)
            {
                _entries.Clear();
            }
            LocalEnumGate.Dispose();
        }
    }
}
