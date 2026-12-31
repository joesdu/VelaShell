using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VelaShell.PluginSdk;

namespace VelaShell.Plugin.Ai.Interop;

/// <summary>
/// 把 VelaShell 的工具对外开成一个 MCP 服务端,让 Claude Code / Codex / Cursor
/// 这类外部 agent 能连进来用。
/// </summary>
/// <remarks>
/// <b>传输选的是 Streamable HTTP,不是 stdio。</b>stdio 的前提是"客户端能把服务端拉起来",
/// 而 VelaShell 是一个已经开着的桌面程序 —— 外部 agent 拉不起它,也不该拉起第二个。
/// HTTP 只需要用户在自己的 agent 配置里填一行地址。协议允许对一次 POST 直接回一个 JSON
/// 响应(不必开 SSE 流),而 MCP 的请求-响应本来就都是一问一答,所以这里只实现 JSON 那条路。
///
/// <para><b>只绑 127.0.0.1,且必须带令牌。</b>本机监听不等于安全:同机任何进程,包括浏览器里的
/// 网页,都能往本地端口发请求。令牌是这条路上唯一的门,见
/// <see cref="McpServerSettingsStore.TokenAsync" />。</para>
///
/// <para>配置方法(Claude Code):
/// <c>claude mcp add --transport http velashell http://127.0.0.1:8391/mcp --header "Authorization: Bearer &lt;令牌&gt;"</c>
/// </para>
/// </remarks>
public sealed class McpEndpoint(IPluginContext context, McpServerSettingsStore store,
    Configuration.AiSettingsStore? aiStore = null) : IAsyncDisposable
{
    /// <summary>向宿主实时投递 MCP 监听与客户端会话快照的约定内存键(宿主侧拦截转发,不落盘)。</summary>
    public const string RuntimeStateStorageKey = "mcp-server:runtime-live";

    /// <summary>本实现对齐的最新协议版本。</summary>
    private const string LatestProtocolVersion = "2025-11-25";

    /// <summary>仍兼容上一版 HTTP 会话客户端。</summary>
    private static readonly string[] SupportedProtocolVersions = [LatestProtocolVersion, "2025-06-18"];

    /// <summary>一个外部会话闲置多久后丢掉。</summary>
    private static readonly TimeSpan SessionIdleTimeout = TimeSpan.FromHours(2);

    // ———————————————————— 资源预算 ————————————————————
    //
    // 这几条以前一条都没有。合法的本机客户端也会误用(脚本跑飞、把整个仓库塞进一个
    // tools/call、并发压测),而这里跑在用户的桌面程序进程里 —— 撑爆的是他正在用的终端。

    /// <summary>请求正文上限。超过直接 413,<b>不先整份读进内存再判断</b>。</summary>
    private const int MaxRequestBytes = 4 * 1024 * 1024;

    /// <summary>同时处理的请求数上限。超出回 503,让客户端自己退避。</summary>
    private const int MaxConcurrentRequests = 8;

    /// <summary>单个请求的处理时限。tools/call 可能是一条远程命令,给得宽,但不能没有。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(5);

    /// <summary>防止异常大的工具输出一次性塞进客户端和模型上下文。</summary>
    private const int MaxToolResultCharacters = 256 * 1024;

    /// <summary>同时保有的外部会话数上限。</summary>
    private const int MaxSessions = 32;

    /// <summary>闲置会话的清扫间隔(以前只在 initialize 时顺带扫一次)。</summary>
    private static readonly TimeSpan SessionSweepInterval = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, McpToolHost> _sessions = new();
    private readonly SemaphoreSlim _reloadGate = new(1, 1);

    /// <summary>并发请求闸。</summary>
    private readonly SemaphoreSlim _requestSlots = new(MaxConcurrentRequests, MaxConcurrentRequests);

    /// <summary>在跑的请求处理任务;停端点时要等它们收completed,不能把监听一关就走人。</summary>
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Timer? _sweeper;
    private McpServerSettings _settings = new();
    private string _token = "";
    private readonly Lock _publishGate = new();
    private Task _publishChain = Task.CompletedTask;

    /// <summary>此刻在不在监听。</summary>
    public bool IsRunning => _listener?.IsListening == true;

    /// <summary>监听端口。</summary>
    public int Port => _settings.Port;

    /// <summary>给设置页显示的接入地址(没开时为 null)。</summary>
    public string? Url => IsRunning ? $"http://127.0.0.1:{_settings.Port}/mcp" : null;

    /// <summary>读设置并把服务端调到该有的样子。</summary>
    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        await _reloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            McpServerSettings settings = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            await StopCoreAsync().ConfigureAwait(false);
            if (!settings.Enabled)
            {
                return;
            }
            _settings = settings;
            _token = await store.TokenAsync(cancellationToken).ConfigureAwait(false);
            var listener = new HttpListener();
            // 只在回环上开。这里刻意不提供"绑 0.0.0.0"的选项 —— 把一个能在生产机上敲命令的
            // 接口开到局域网上,不是一个应该由勾选框决定的事。
            listener.Prefixes.Add($"http://127.0.0.1:{settings.Port}/");
            listener.Start();
            _listener = listener;
            _cts = new CancellationTokenSource();
            _loop = AcceptLoopAsync(listener, _cts.Token);
            // 闲置会话以前只在 initialize 里顺带扫 —— 一个再也不来的客户端留下的会话
            // 因此永远不会被清掉。改成定时扫。
            _sweeper = new Timer(_ => Track(EvictIdleSessionsAsync()), null, SessionSweepInterval, SessionSweepInterval);
            context.Log.Info($"MCP server listening on {Url} (mode {settings.Mode}, approval {settings.Approval}).");
            PublishRuntimeSnapshot();
        }
        catch (HttpListenerException ex)
        {
            context.Log.Error($"MCP server could not listen on port {_settings.Port}: {ex.Message}");
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    /// <summary>停掉服务端。</summary>
    public async Task StopAsync()
    {
        await _reloadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        if (_sweeper is { } sweeper)
        {
            await sweeper.DisposeAsync().ConfigureAwait(false);
            _sweeper = null;
        }
        if (_cts is { } cts)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }
        _listener?.Close();
        _listener = null;
        if (_loop is { } loop)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException)
            {
                // 关监听时的正常收摊
            }
        }
        _loop = null;

        // 在跑的请求要等完。以前只等 accept 循环 —— 于是"停掉 MCP 服务"之后,
        // 已经进来的 tools/call 还在后台继续在用户的机器上执行命令。
        Task[] pending = [.. _inFlight.Keys];
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                context.Log.Warn("MCP server: some in-flight requests did not finish within the stop budget.");
            }
        }
        _inFlight.Clear();

        _cts?.Dispose();
        _cts = null;
        foreach (string id in _sessions.Keys)
        {
            if (_sessions.TryRemove(id, out McpToolHost? host))
                await host.DisposeAsync().ConfigureAwait(false);
        }
        await PublishRuntimeSnapshotAsync().ConfigureAwait(false);
    }

    /// <summary>主动断开一个已建立的外部 MCP 会话。</summary>
    public async Task<bool> DisconnectSessionAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryRemove(sessionId, out McpToolHost? host))
        {
            return false;
        }
        host.StateChanged = null;
        await host.DisposeAsync().ConfigureAwait(false);
        await PublishRuntimeSnapshotAsync().ConfigureAwait(false);
        return true;
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && listener.IsListening)
        {
            // 停端点是先取消、再关监听、再等这个循环:等待本身得听令牌,只靠关监听唤醒会丢(见 AcceptAsync)
            if (await listener.AcceptAsync(cancellationToken).ConfigureAwait(false) is not { } http)
            {
                return; // 停端点了,或者监听被关掉了
            }
            // 一次请求一个任务:tools/call 可能跑几十秒(一条远程命令),不能占着 accept 循环。
            // 任务要**登记**下来:停端点时得等它们收完,不能把监听一关就当结束了。
            Task worker = ServeAsync(http, cancellationToken);
            Track(worker);
        }
    }

    /// <summary>
    /// 处理一个请求:先抢并发名额,再加单请求时限,最后一定关掉响应。
    /// </summary>
    private void Track(Task worker)
    {
        _inFlight[worker] = 0;
        _ = ObserveAsync(worker);
    }

    private async Task ObserveAsync(Task worker)
    {
        try { await worker.ConfigureAwait(false); }
        catch (Exception ex) { context.Log.Warn($"MCP lifecycle cleanup failed: {ex.Message}"); }
        finally { _inFlight.TryRemove(worker, out _); }
    }

    private async Task ServeAsync(HttpListenerContext http, CancellationToken cancellationToken)
    {
        bool slotHeld = false;
        try
        {
            // 名额满了就当场回绝,而不是把请求攒在进程里 —— 攒着的每一个都占着一个
            // HttpListenerContext 和一份正文缓冲。
            slotHeld = await _requestSlots.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            if (!slotHeld)
            {
                http.Response.StatusCode = 503;
                http.Response.AddHeader("Retry-After", "1");
                await WriteAsync(http.Response, """{"error":"server busy"}""", cancellationToken).ConfigureAwait(false);
                return;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(RequestTimeout);
            await HandleAsync(http, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 停端点或请求超时:连接关掉即可,客户端会自己看到断开。
        }
        catch (Exception ex)
        {
            context.Log.Warn($"MCP server: request failed: {ex.Message}");
            try
            {
                http.Response.StatusCode = 500;
                await WriteAsync(http.Response, Error(null, -32603, "Internal server error."), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 响应头已发出或客户端已断开时不可再写,由 finally 关闭响应。
            }
        }
        finally
        {
            if (slotHeld)
            {
                _requestSlots.Release();
            }
            try
            {
                http.Response.Close();
            }
            catch (Exception)
            {
                // 客户端先断了
            }
        }
    }

    private async Task HandleAsync(HttpListenerContext http, CancellationToken cancellationToken)
    {
        HttpListenerRequest request = http.Request;
        HttpListenerResponse response = http.Response;
        if (!IsAllowedHost(request) || !IsAllowedOrigin(request))
        {
            await DrainBodyAsync(request, cancellationToken).ConfigureAwait(false);
            response.StatusCode = 403;
            await WriteAsync(response, """{"error":"forbidden origin or host"}""", cancellationToken).ConfigureAwait(false);
            return;
        }
        if (!Authorized(request))
        {
            await DrainBodyAsync(request, cancellationToken).ConfigureAwait(false);
            response.StatusCode = 401;
            response.AddHeader("WWW-Authenticate", "Bearer");
            await WriteAsync(response, """{"error":"unauthorized"}""", cancellationToken).ConfigureAwait(false);
            return;
        }
        switch (request.HttpMethod)
        {
            case "DELETE":
                string? ending = SessionId(request);
                if (string.IsNullOrEmpty(ending) || !_sessions.TryGetValue(ending, out McpToolHost? endingHost))
                {
                    await WriteSessionErrorAsync(response, ending, null, cancellationToken).ConfigureAwait(false);
                    return;
                }
                if (!await ValidateProtocolHeaderAsync(request, endingHost.NegotiatedProtocolVersion, response, null, cancellationToken)
                        .ConfigureAwait(false))
                {
                    return;
                }
                if (!_sessions.TryRemove(ending, out endingHost))
                {
                    await WriteSessionErrorAsync(response, ending, null, cancellationToken).ConfigureAwait(false);
                    return;
                }
                endingHost.StateChanged = null;
                await endingHost.DisposeAsync().ConfigureAwait(false);
                PublishRuntimeSnapshot();
                response.StatusCode = 200;
                return;

            case "GET":
                string? listening = SessionId(request);
                if (string.IsNullOrEmpty(listening) || !_sessions.TryGetValue(listening, out McpToolHost? listeningHost))
                {
                    await WriteSessionErrorAsync(response, listening, null, cancellationToken).ConfigureAwait(false);
                    return;
                }
                if (!await ValidateProtocolHeaderAsync(request, listeningHost.NegotiatedProtocolVersion, response, null, cancellationToken)
                        .ConfigureAwait(false))
                {
                    return;
                }
                // 服务端不主动推消息,所以不开 SSE 流。协议允许这么回。
                response.StatusCode = 405;
                response.AddHeader("Allow", "POST, DELETE");
                return;

            case "POST":
                break;

            default:
                response.StatusCode = 405;
                response.AddHeader("Allow", "POST, GET, DELETE");
                return;
        }

        // 正文有上限,而且**先看声明的长度再读**:整份读进来之后才判断,等于让任何本机进程
        // 都能凭一个请求把桌面程序的内存顶上去。没有 Content-Length 的分块请求由下面的
        // 限长读兜底。
        if (request.ContentLength64 > MaxRequestBytes)
        {
            response.StatusCode = 413;
            await WriteAsync(response, """{"error":"request body too large"}""", cancellationToken).ConfigureAwait(false);
            return;
        }
        if (!Accepts(request, "application/json", "text/event-stream"))
        {
            response.StatusCode = 406;
            await WriteAsync(response, """{"error":"Accept must include application/json and text/event-stream"}""", cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        if (!IsJsonContentType(request))
        {
            response.StatusCode = 415;
            await WriteAsync(response, """{"error":"Content-Type must be application/json"}""", cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        string? body = await ReadBodyAsync(request, cancellationToken).ConfigureAwait(false);
        if (body is null)
        {
            response.StatusCode = 413;
            await WriteAsync(response, """{"error":"request body too large"}""", cancellationToken).ConfigureAwait(false);
            return;
        }
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            response.StatusCode = 400;
            await WriteAsync(response, Error(null, -32700, $"Parse error: {ex.Message}"), cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                // 批量请求:MCP 客户端极少用,不支持也要说清楚而不是静默失败
                response.StatusCode = 400;
                await WriteAsync(response, Error(null, -32600, "Batched requests are not supported."), cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            await DispatchAsync(http, root, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DispatchAsync(HttpListenerContext http, JsonElement request, CancellationToken cancellationToken)
    {
        HttpListenerResponse response = http.Response;
        string method = request.TryGetProperty("method", out JsonElement m) ? m.GetString() ?? "" : "";
        JsonElement? id = request.TryGetProperty("id", out JsonElement idElement) ? idElement : null;
        JsonElement parameters = request.TryGetProperty("params", out JsonElement p) ? p : default;

        string? requestedSession = SessionId(http.Request);
        McpToolHost? session = null;
        if (method != "initialize" && (string.IsNullOrEmpty(requestedSession) || !_sessions.TryGetValue(requestedSession, out session)))
        {
            await WriteSessionErrorAsync(response, requestedSession, id, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (method != "initialize" && session is not null
            && !await ValidateProtocolHeaderAsync(http.Request, session.NegotiatedProtocolVersion, response, id, cancellationToken)
                .ConfigureAwait(false))
        {
            return;
        }
        // 已接受的通知没有响应体。
        if (id is null)
        {
            response.StatusCode = 202;
            return;
        }

        switch (method)
        {
            case "initialize":
                {
                    // 先扫一遍闲置的,再判上限:满了就明确回绝,而不是让会话字典一路涨下去。
                    await EvictIdleSessionsAsync().ConfigureAwait(false);
                    if (_sessions.Count >= MaxSessions)
                    {
                        response.StatusCode = 503;
                        await WriteAsync(response, Error(id, -32000, "Too many MCP sessions are open. Close some and retry."),
                            cancellationToken).ConfigureAwait(false);
                        return;
                    }
                    string sessionId = Guid.NewGuid().ToString("n");
                    McpToolHost host = await McpToolHost.CreateAsync(context, _settings, aiStore, cancellationToken).ConfigureAwait(false);
                    (string rawName, string displayName, string clientVersion) = ParseClientInfo(parameters);
                    host.ClientRawName = rawName;
                    host.ClientDisplayName = displayName;
                    host.ClientVersion = clientVersion;
                    try
                    {
                        await host.AutoSelectAsync(cancellationToken).ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        host.StateChanged = PublishRuntimeSnapshot;
                        _sessions[sessionId] = host;
                    }
                    catch
                    {
                        await host.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                    string version = NegotiateProtocolVersion(parameters);
                    host.NegotiatedProtocolVersion = version;
                    PublishRuntimeSnapshot();
                    response.AddHeader("Mcp-Session-Id", sessionId);
                    await WriteAsync(response, Result(id.Value, new
                    {
                        protocolVersion = version,
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "velashell", title = "VelaShell Copilot", version = context.PluginVersion },
                        instructions = host.Instructions
                    }), cancellationToken).ConfigureAwait(false);
                    return;
                }

            case "ping":
                await WriteAsync(response, Result(id.Value, new { }), cancellationToken).ConfigureAwait(false);
                return;

            case "tools/list":
                {
                    object[] tools =
                    [
                        .. session!.Tools.Select(t => new
                    {
                        name = t.Name,
                        description = t.Description,
                        inputSchema = t.JsonSchema
                    })
                    ];
                    await WriteAsync(response, Result(id.Value, new { tools }), cancellationToken).ConfigureAwait(false);
                    return;
                }

            case "tools/call":
                {
                    string name = parameters.ValueKind == JsonValueKind.Object
                                  && parameters.TryGetProperty("name", out JsonElement n)
                        ? n.GetString() ?? ""
                        : "";
                    var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
                    if (parameters.ValueKind == JsonValueKind.Object
                        && parameters.TryGetProperty("arguments", out JsonElement args)
                        && args.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty property in args.EnumerateObject())
                        {
                            arguments[property.Name] = property.Value;
                        }
                    }
                    try
                    {
                        string text = LimitToolResult(await session!.CallAsync(name, arguments, cancellationToken, id.Value.GetRawText())
                            .ConfigureAwait(false));
                        await WriteAsync(response, Result(id.Value, new
                        {
                            content = new[] { new { type = "text", text } },
                            isError = false
                        }), cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // 工具出错走 isError,不走 JSON-RPC 错误 —— 前者模型看得到并能改正,
                        // 后者多数客户端会直接把整轮判失败。
                        await WriteAsync(response, Result(id.Value, new
                        {
                            content = new[] { new { type = "text", text = ex.Message } },
                            isError = true
                        }), cancellationToken).ConfigureAwait(false);
                    }
                    return;
                }

            default:
                await WriteAsync(response, Error(id, -32601, $"Method not found: {method}"), cancellationToken)
                    .ConfigureAwait(false);
                return;
        }
    }

    private static bool IsAllowedHost(HttpListenerRequest request)
    {
        string host = request.Url?.Host ?? "";
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(host, out IPAddress? address) && IPAddress.IsLoopback(address);
    }

    private static bool IsAllowedOrigin(HttpListenerRequest request)
    {
        string? origin = request.Headers["Origin"];
        if (string.IsNullOrWhiteSpace(origin))
        {
            return true;
        }
        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? value)
            || value.AbsolutePath != "/"
            || value.UserInfo.Length > 0)
        {
            return false;
        }
        return (value.Scheme == Uri.UriSchemeHttp || value.Scheme == Uri.UriSchemeHttps)
            && (value.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || IPAddress.TryParse(value.Host, out IPAddress? address) && IPAddress.IsLoopback(address));
    }

    private static bool Accepts(HttpListenerRequest request, params string[] mediaTypes)
    {
        string[] accepted = [.. (request.Headers["Accept"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static item => item.Split(';', 2)[0].Trim())];
        return mediaTypes.All(mediaType => accepted.Any(item => item == "*/*"
            || item.Equals(mediaType, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsJsonContentType(HttpListenerRequest request)
        => (request.ContentType ?? "").Split(';', 2)[0].Trim()
            .Equals("application/json", StringComparison.OrdinalIgnoreCase);

    private static string NegotiateProtocolVersion(JsonElement parameters)
    {
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("protocolVersion", out JsonElement requested)
            && requested.ValueKind == JsonValueKind.String
            && requested.GetString() is string version
            && SupportedProtocolVersions.Contains(version, StringComparer.Ordinal))
        {
            return version;
        }
        // Clients predating the protocol-version field are kept on the legacy wire behavior.
        return parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("protocolVersion", out _)
            ? LatestProtocolVersion
            : "2025-06-18";
    }

    private static async Task<bool> ValidateProtocolHeaderAsync(HttpListenerRequest request, string negotiated,
        HttpListenerResponse response, JsonElement? id, CancellationToken cancellationToken)
    {
        string? header = request.Headers["MCP-Protocol-Version"];
        if (string.IsNullOrEmpty(header) && negotiated == "2025-06-18")
        {
            return true;
        }
        if (header == negotiated)
        {
            return true;
        }
        response.StatusCode = 400;
        await WriteAsync(response, Error(id, -32600,
            string.IsNullOrEmpty(header)
                ? $"Missing MCP-Protocol-Version; expected {negotiated}."
                : $"Unsupported or mismatched MCP-Protocol-Version: {header}."), cancellationToken)
            .ConfigureAwait(false);
        return false;
    }

    private static Task WriteSessionErrorAsync(HttpListenerResponse response, string? sessionId, JsonElement? id,
        CancellationToken cancellationToken)
    {
        // Streamable HTTP 客户端靠 404 触发重新初始化;只在 200 的正文里报错会让它继续复用旧 ID。
        bool missing = string.IsNullOrEmpty(sessionId);
        response.StatusCode = missing ? 400 : 404;
        return WriteAsync(response, Error(id, -32001, missing
            ? "Missing Mcp-Session-Id; call initialize first."
            : "Unknown or expired session; call initialize first."), cancellationToken);
    }

    /// <summary>
    /// 限长读取请求正文;超过 <see cref="MaxRequestBytes" /> 返回 <see langword="null" />。
    /// </summary>
    private static async Task<string?> ReadBodyAsync(HttpListenerRequest request, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        byte[] chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.InputStream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxRequestBytes)
            {
                return null;
            }
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>
    /// 拒绝请求前先把正文读掉(最多 <see cref="MaxRequestBytes" />)。Linux/macOS 上的托管 HttpListener
    /// 遇到没读完的正文会直接关连接,客户端还在发正文就会撞上 Broken pipe,拿不到 401/403。
    /// </summary>
    private static async Task DrainBodyAsync(HttpListenerRequest request, CancellationToken cancellationToken)
    {
        if (!request.HasEntityBody)
        {
            return;
        }
        byte[] chunk = new byte[16 * 1024];
        long total = 0;
        try
        {
            int read;
            while (total <= MaxRequestBytes
                   && (read = await request.InputStream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
            }
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException)
        {
            // 客户端先断了,照常回拒绝即可
        }
    }

    private async Task EvictIdleSessionsAsync()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - SessionIdleTimeout;
        bool evicted = false;
        foreach (KeyValuePair<string, McpToolHost> entry in _sessions)
        {
            if (entry.Value.LastActivity < cutoff && !entry.Value.HasActiveTransfers && !entry.Value.HasActiveSubagents)
            {
                if (_sessions.TryRemove(entry.Key, out McpToolHost? host))
                {
                    host.StateChanged = null;
                    await host.DisposeAsync().ConfigureAwait(false);
                    evicted = true;
                }
            }
        }
        if (evicted)
        {
            PublishRuntimeSnapshot();
        }
    }

    /// <summary>解析 initialize 请求里的 clientInfo,并将常见外部 Agent 归一化为简短友好名。</summary>
    internal static (string RawName, string DisplayName, string Version) ParseClientInfo(JsonElement parameters)
    {
        string rawName = "";
        string title = "";
        string version = "";
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("clientInfo", out JsonElement info)
            && info.ValueKind == JsonValueKind.Object)
        {
            if (info.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String)
                rawName = (n.GetString() ?? "").Trim();
            if (info.TryGetProperty("title", out JsonElement t) && t.ValueKind == JsonValueKind.String)
                title = (t.GetString() ?? "").Trim();
            if (info.TryGetProperty("version", out JsonElement v) && v.ValueKind == JsonValueKind.String)
                version = (v.GetString() ?? "").Trim();
        }
        string display = FriendlyClientName(rawName, title);
        return (rawName.Length > 0 ? rawName : display, display, version);
    }

    internal static string FriendlyClientName(string rawName, string title = "")
    {
        string probe = $"{rawName} {title}";
        if (probe.Contains("codex", StringComparison.OrdinalIgnoreCase)) return "Codex";
        if (probe.Contains("claude", StringComparison.OrdinalIgnoreCase)) return "Claude Code";
        if (probe.Contains("cursor", StringComparison.OrdinalIgnoreCase)) return "Cursor";
        if (probe.Contains("windsurf", StringComparison.OrdinalIgnoreCase)) return "Windsurf";
        if (probe.Contains("cline", StringComparison.OrdinalIgnoreCase)) return "Cline";
        if (probe.Contains("antigravity", StringComparison.OrdinalIgnoreCase)) return "Antigravity";
        if (!string.IsNullOrWhiteSpace(title)) return title.Trim();
        if (!string.IsNullOrWhiteSpace(rawName)) return rawName.Trim();
        return "MCP Client";
    }

    private object BuildRuntimeSnapshotPayload()
    {
        object[] clients =
        [
            .. _sessions
                .OrderByDescending(pair => pair.Value.LastActivity)
                .Select(pair => new
                {
                    sessionId = pair.Key,
                    displayName = pair.Value.ClientDisplayName,
                    rawName = pair.Value.ClientRawName,
                    version = pair.Value.ClientVersion,
                    selectedSessionId = pair.Value.SelectedSessionId,
                    target = pair.Value.CurrentTarget,
                    lastTool = pair.Value.LastToolName,
                    isExecuting = pair.Value.IsExecuting,
                    connectedAtUtc = pair.Value.ConnectedAtUtc,
                    lastActivityUtc = pair.Value.LastActivity,
                })
        ];
        return new
        {
            isRunning = IsRunning,
            port = _settings.Port,
            mode = _settings.Mode.ToString(),
            clients,
        };
    }

    private void PublishRuntimeSnapshot() => _ = PublishRuntimeSnapshotAsync();

    private Task PublishRuntimeSnapshotAsync()
    {
        object payload = BuildRuntimeSnapshotPayload();
        lock (_publishGate)
        {
            _publishChain = PushAfterAsync(_publishChain, payload);
            return _publishChain;
        }
    }

    private async Task PushAfterAsync(Task previous, object payload)
    {
        try { await previous.ConfigureAwait(false); }
        catch { /* 忽略上一拍异常 */ }
        try
        {
            await context.Storage.SetAsync(RuntimeStateStorageKey, payload, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 状态栏实时回显失败不影响 MCP 协议服务本身。
        }
    }

    private static string? SessionId(HttpListenerRequest request) => request.Headers["Mcp-Session-Id"];

    /// <summary>令牌比对走定时安全比较 —— 本地端口谁都能敲,不给逐字节试探留缝。</summary>
    private bool Authorized(HttpListenerRequest request)
    {
        string? header = request.Headers["Authorization"];
        if (header is null || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        byte[] presented = Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim());
        byte[] expected = Encoding.UTF8.GetBytes(_token);
        return presented.Length == expected.Length && CryptographicOperations.FixedTimeEquals(presented, expected);
    }

    private static string LimitToolResult(string text)
        => text.Length <= MaxToolResultCharacters
            ? text
            : text[..MaxToolResultCharacters]
              + $"\n[Output truncated at {MaxToolResultCharacters:N0} characters by VelaShell MCP.]";

    private static string Result(JsonElement id, object result)
        => JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result });

    private static string Error(JsonElement? id, int code, string message)
        => JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } });

    private static async Task WriteAsync(HttpListenerResponse response, string payload,
        CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        response.ContentType = "application/json";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _reloadGate.Dispose();
    }
}
