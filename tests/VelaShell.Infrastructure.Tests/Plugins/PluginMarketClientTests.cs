using System.Net;
using System.Security.Cryptography;
using System.Text;
using VelaShell.Infrastructure.Plugins.Market;

namespace VelaShell.Infrastructure.Tests.Plugins;

/// <summary>
/// 插件商店只读客户端:响应解析、隐私边界(请求里带了什么)、以及包摘要不符时的拒收。
/// 全程经注入的 <see cref="HttpMessageHandler" /> 打桩,不碰网络。
/// </summary>
[TestClass]
[TestCategory("Plugins")]
public class PluginMarketClientTests : IDisposable
{
    private readonly string _dir;

    /// <summary>建一个本次用例专属的临时目录。</summary>
    public PluginMarketClientTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"velashell_market_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>按请求给出响应的打桩处理器;顺带把每条请求的地址记下来供断言。</summary>
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [TestMethod]
    public async Task SearchAsync_EncodesSearchAndReturnsPaginationWithoutCredentials()
    {
        StubHandler handler = new(request =>
        {
            Assert.IsNull(request.Headers.Authorization);
            Assert.IsFalse(request.Headers.Contains("Cookie"));
            Assert.AreEqual("?q=redis%20%26%20docker&sort=downloads&page=2&size=20", request.RequestUri!.Query);
            return Json("""{"total":21,"page":2,"size":20,"items":[{"id":"acme.redis","displayName":"Redis","latestVersion":"2.0.0"}]}""");
        });
        HttpPluginMarketClient client = new("https://market.test", new(handler));
        PluginMarketPage page = await client.SearchAsync(" redis & docker ", "downloads", 2);
        Assert.AreEqual(21L, page.Total);
        Assert.AreEqual("acme.redis", page.Items.Single().Id);
        Assert.ContainsSingle(handler.Requested);
    }

    [TestMethod]
    public async Task SearchAsync_SendsDistinctInstalledIdsAsOptionalRepeatedKeys()
    {
        StubHandler handler = new(_ => Json("""{"total":0,"page":1,"size":20,"items":[]}"""));
        HttpPluginMarketClient client = new("https://market.test", new(handler));
        await client.SearchAsync(installedIds: []);
        await client.SearchAsync(installedIds: ["acme.one", "", "acme.two&three", "acme.one"]);
        Assert.DoesNotContain("installedIds", handler.Requested[0]);
        Assert.EndsWith("&installedIds=acme.one&installedIds=acme.two%26three", handler.Requested[1]);
    }

    [TestMethod]
    public async Task SearchAsync_DistinguishesAnEmptyCatalogFromNetworkFailure()
    {
        HttpPluginMarketClient empty = new("https://market.test", new(new StubHandler(_ => Json("""{"total":0,"page":1,"size":20,"items":[]}"""))));
        Assert.IsEmpty((await empty.SearchAsync()).Items);
        HttpPluginMarketClient failed = new("https://market.test", new(new StubHandler(_ => new(HttpStatusCode.BadGateway))));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => failed.SearchAsync());
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("{\"total\":0,\"page\":1,\"size\":20,\"items\":null}")]
    [DataRow("{\"total\":0,\"page\":2,\"size\":20,\"items\":[]}")]
    public async Task SearchAsync_RejectsMalformedCatalogs(string json)
    {
        HttpPluginMarketClient client = new("https://market.test", new(new StubHandler(_ => Json(json))));
        await Assert.ThrowsExactlyAsync<System.Text.Json.JsonException>(() => client.SearchAsync());
    }

    [TestMethod]
    public async Task GetDetailAsync_ReadsVersionRequirementsWithoutRequestingADownload()
    {
        StubHandler handler = new(_ => Json("""
            {"id":"acme.redis","displayName":"Redis","descriptionMarkdown":"# Redis","versions":[
            {"version":"2.0.0","apiLevel":2,"minHostVersion":"1.0.0","minSdkVersion":"2.0.0","packageSize":2048}]}
            """));
        HttpPluginMarketClient client = new("https://market.test", new(handler));
        PluginMarketDetail detail = await client.GetDetailAsync("acme.redis");
        Assert.AreEqual("# Redis", detail.DescriptionMarkdown);
        Assert.AreEqual("2.0.0", detail.Versions.Single().MinSdkVersion);
        Assert.AreEqual("https://market.test/api/plugins/acme.redis", handler.Requested.Single());
        await Assert.ThrowsExactlyAsync<System.Text.Json.JsonException>(() => client.GetDetailAsync("acme.other"));
    }

    [TestMethod]
    public async Task BrowseAsync_RejectsPlainHttpAndPropagatesCancellation()
    {
        StubHandler handler = new(_ => Json("{}"));
        HttpPluginMarketClient plain = new("http://market.test", new(handler));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => plain.SearchAsync());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => plain.GetDetailAsync("acme.test"));
        Assert.IsEmpty(handler.Requested);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        HttpPluginMarketClient secure = new("https://market.test", new(handler));
        await Assert.ThrowsAsync<OperationCanceledException>(() => secure.SearchAsync(cancellationToken: cancelled.Token));
    }

    [TestMethod]
    public async Task SearchAsync_RejectsOversizedMetadataWithoutContentLength()
    {
        string prefix = """{"total":0,"page":1,"size":20,"items":[]}""";
        byte[] bytes = Encoding.UTF8.GetBytes(prefix.PadRight(512 * 1024 + 1));
        var handler = new StubHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StreamContent(new UnseekableStream(bytes))
        });
        var client = new HttpPluginMarketClient("https://market.test", new(handler));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.SearchAsync());
    }

    [TestMethod]
    public async Task DownloadAsync_RemovesPartialFileWhenTheStreamFails()
    {
        byte[] payload = Encoding.UTF8.GetBytes("partial package");
        string digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        var handler = new StubHandler(request => request.RequestUri!.Host == "market.test"
            ? Json($$"""{"url":"https://download.test/package.vpx","fileSha256":"{{digest}}"}""")
            : new(HttpStatusCode.OK) { Content = new StreamContent(new UnseekableStream(payload, failAfterRead: true)) });
        var client = new HttpPluginMarketClient("https://market.test", new(handler));
        string destination = Path.Combine(_dir, "interrupted.vpx");
        await Assert.ThrowsExactlyAsync<IOException>(() => client.DownloadAsync("acme.test", "1.0.0", destination));
        Assert.IsFalse(File.Exists(destination));
        Assert.IsFalse(File.Exists(destination + ".partial"));
    }

    private sealed class StreamClock : TimeProvider
    {
        private long _milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _milliseconds;
        public void Advance(long milliseconds) => _milliseconds += milliseconds;
    }

    private sealed class MeteredStream(byte[] bytes, StreamClock clock) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) clock.Advance(Position < 5 ? 50 : 100);
            return base.ReadAsync(buffer[..1], cancellationToken);
        }
    }

    private sealed class InlineProgress(Action<PluginDownloadProgress> report) : IProgress<PluginDownloadProgress>
    {
        public void Report(PluginDownloadProgress value) => report(value);
    }

    private static HttpPluginMarketClient MeteredClient(byte[] payload, int? contentLength, int ticketSize)
    {
        var clock = new StreamClock();
        string digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "market.test")
                return Json($$"""{"url":"https://download.test/package.vpx","fileSha256":"{{digest}}","packageSize":{{ticketSize}}}""");
            var content = new StreamContent(new MeteredStream(payload, clock));
            content.Headers.ContentLength = contentLength;
            return new(HttpStatusCode.OK) { Content = content };
        });
        return new("https://market.test", new(handler)) { Clock = clock };
    }

    [TestMethod]
    [DataRow(7, 42, 7)]
    [DataRow(null, 7, 7)]
    [DataRow(null, 0, null)]
    public async Task DownloadAsync_ReportsThrottledStreamBytesAndIntervalRate(int? contentLength, int ticketSize, int? expectedTotal)
    {
        byte[] payload = "abcdefg"u8.ToArray();
        HttpPluginMarketClient client = MeteredClient(payload, contentLength, ticketSize);
        string destination = Path.Combine(_dir, "metered.vpx");
        List<PluginDownloadProgress> snapshots = [];

        await client.DownloadAsync("acme.test", "1.0", destination, new InlineProgress(snapshots.Add));

        // 前 5 字节耗时 250 ms,余下 2 字节耗时 200 ms,未满采样间隔也要报尾数。
        Assert.AreSequenceEqual([new(5, expectedTotal, 20), new(7, expectedTotal, 10)], snapshots);
        Assert.AreSequenceEqual(payload, await File.ReadAllBytesAsync(destination));
    }

    [TestMethod]
    [DataRow(0, 0d)]
    [DataRow(2, 20d)]
    [DataRow(5, 20d)]
    public async Task DownloadAsync_ReportsShortOrEmptyTransferExactlyOnce(int size, double rate)
    {
        HttpPluginMarketClient client = MeteredClient(new byte[size], size, 0);
        List<PluginDownloadProgress> snapshots = [];
        await client.DownloadAsync("acme.test", "1.0", Path.Combine(_dir, "short.vpx"), new InlineProgress(snapshots.Add));
        Assert.AreEqual(new PluginDownloadProgress(size, size, rate), snapshots.Single());
    }

    [TestMethod]
    public async Task DownloadAsync_CancelledDuringProgress_RemovesPartialPackage()
    {
        HttpPluginMarketClient client = MeteredClient(new byte[7], null, 0);
        string destination = Path.Combine(_dir, "cancelled.vpx");
        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress(_ => cancellation.Cancel());
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            client.DownloadAsync("acme.test", "1.0", destination, progress, cancellation.Token));
        Assert.IsFalse(File.Exists(destination));
        Assert.IsFalse(File.Exists(destination + ".partial"));
    }

    private sealed class UnseekableStream(byte[] bytes, bool failAfterRead = false) : MemoryStream(bytes)
    {
        private bool _hasRead;
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_hasRead && failAfterRead) throw new IOException("Connection interrupted.");
            _hasRead = true;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private const string TwoPlugins = """
        { "plugins": {
            "acme.foo": { "version": "1.3.0", "apiLevel": 2, "minHostVersion": "0.4.0",
                          "minSdkVersion": "2.0.0", "hostMode": "isolated", "signature": "Trusted",
                          "publisherFingerprint": "SHA256:abc", "payloadSha256": "aa", "fileSha256": "bb",
                          "packageSize": 4096, "publishedAt": "2026-09-01T00:00:00Z" },
            "acme.bar": { "version": "0.9.0", "apiLevel": 1, "minHostVersion": null,
                          "minSdkVersion": null, "signature": "Unsigned",
                          "publisherFingerprint": null, "fileSha256": "cc", "packageSize": 512 } } }
        """;

    [TestMethod]
    public async Task GetLatestAsync_ReadsBackEveryFieldTheUpdateDecisionNeeds()
    {
        StubHandler handler = new(_ => Json(TwoPlugins));
        HttpPluginMarketClient client = new("https://market.test", new(handler));

        IReadOnlyDictionary<string, PluginMarketVersion> latest =
            await client.GetLatestAsync(["acme.foo", "acme.bar"]);

        Assert.HasCount(2, latest);
        PluginMarketVersion foo = latest["acme.foo"];
        Assert.AreEqual("1.3.0", foo.Version);
        Assert.AreEqual(2, foo.ApiLevel);
        Assert.AreEqual("0.4.0", foo.MinHostVersion, "宿主够不够新,全靠这一项判。");
        Assert.AreEqual("2.0.0", foo.MinSdkVersion);
        Assert.AreEqual("SHA256:abc", foo.PublisherFingerprint, "换没换发布者,靠它与钉住的指纹比。");
        Assert.AreEqual(4096, foo.PackageSize);
        // 未签名的那一条:指纹为空,界面据此走"完整确认流程"而不是直接装。
        Assert.IsNull(latest["acme.bar"].PublisherFingerprint);
    }

    [TestMethod]
    public async Task GetLatestAsync_SendsTheRequestedIdsAndNothingElse()
    {
        StubHandler handler = new(_ => Json("""{ "plugins": {} }"""));
        HttpPluginMarketClient client = new("https://market.test", new(handler));

        await client.GetLatestAsync(["acme.foo", "acme.bar"]);

        // 这条断言守的是 PRIVACY.md 里那句承诺:请求里除了"要查哪几个插件"之外不带别的。
        Assert.ContainsSingle(handler.Requested);
        string requested = handler.Requested[0];
        Assert.AreEqual("https://market.test/api/plugins/latest?ids=acme.foo%2Cacme.bar", requested);
    }

    [TestMethod]
    public async Task GetLatestAsync_WhenTheMarketplaceIsUnreachable_YieldsAnEmptyTable()
    {
        StubHandler handler = new(_ => throw new HttpRequestException("no route to host"));
        HttpPluginMarketClient client = new("https://market.test", new(handler));

        IReadOnlyDictionary<string, PluginMarketVersion> latest = await client.GetLatestAsync(["acme.foo"]);

        Assert.IsEmpty(latest, "查不到就是这次没查到,不该把异常抛到插件管理页上。");
    }

    [TestMethod]
    public async Task GetLatestAsync_OverPlainHttp_SendsNothingAtAll()
    {
        StubHandler handler = new(_ => Json(TwoPlugins));
        HttpPluginMarketClient client = new("http://market.test", new(handler));

        IReadOnlyDictionary<string, PluginMarketVersion> latest = await client.GetLatestAsync(["acme.foo"]);

        Assert.IsEmpty(latest);
        Assert.IsEmpty(handler.Requested,
            "明文取回的版本号与下载地址可被中间人换掉,而那头连着的是要在本机跑起来的代码。");
    }

    [TestMethod]
    public async Task DownloadAsync_WritesThePackageWhenTheDigestMatches()
    {
        byte[] payload = Encoding.ASCII.GetBytes("pretend-this-is-a-vpx");
        string digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        HttpPluginMarketClient client = new("https://market.test", new(TicketThen(payload, digest)));
        string destination = Path.Combine(_dir, "acme.foo-1.3.0.vpx");

        await client.DownloadAsync("acme.foo", "1.3.0", destination);

        Assert.AreEqual("pretend-this-is-a-vpx", await File.ReadAllTextAsync(destination));
        Assert.IsFalse(File.Exists(destination + ".partial"), "下完不该留半成品。");
    }

    /// <summary>
    /// 半成品的位置上预先放着一个链接(别的本机用户能写这个目录时就能这么干):不顺着它写,
    /// 它指向的文件一字不动,包落在自己新建的文件里;上次没下完的半成品同样先删再独占新建。
    /// </summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DownloadAsync_DoesNotWriteThroughAPlantedLink(bool symbolic)
    {
        byte[] payload = Encoding.ASCII.GetBytes("pretend-this-is-a-vpx");
        string digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        HttpPluginMarketClient client = new("https://market.test", new(TicketThen(payload, digest)));
        string destination = Path.Combine(_dir, "updates", "acme.foo-1.3.0.vpx");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string victim = Path.Combine(_dir, "victim.txt");
        await File.WriteAllTextAsync(victim, "do-not-touch");
        if (symbolic)
        {
            try
            {
                File.CreateSymbolicLink(destination + ".partial", victim);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Windows 上建符号链接要开发者模式或管理员;这个场景本来就出在 Linux 的共用 /tmp 上,CI 的 Linux / macOS 作业会跑到。
                Assert.Inconclusive($"[SKIP] cannot create a symbolic link here: {ex.Message}");
            }
        }
        else
        {
            await CreateHardLinkAsync(destination + ".partial", victim);
        }

        await client.DownloadAsync("acme.foo", "1.3.0", destination);

        Assert.AreEqual("do-not-touch", await File.ReadAllTextAsync(victim), "不能顺着链接把包写进别处");
        Assert.IsNull(new FileInfo(destination).LinkTarget, "落地的是自己新建的文件,不是那个链接");
        Assert.AreEqual("pretend-this-is-a-vpx", await File.ReadAllTextAsync(destination));
    }

    private static async Task CreateHardLinkAsync(string link, string target)
    {
        var start = new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "ln")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in OperatingSystem.IsWindows() ? ["/c", "mklink", "/H", link, target] : new[] { target, link })
        {
            start.ArgumentList.Add(argument);
        }
        using System.Diagnostics.Process process = System.Diagnostics.Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await Task.WhenAll(output, error);
        Assert.AreEqual(0, process.ExitCode, $"硬链接没建出来:{await error}");
    }

    /// <summary>Unix 上新建的下载目录只给自己(0700)、包只给自己读写(0600)。</summary>
    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")] // 告诉 CA1416:下面的 File.GetUnixFileMode 不会在 Windows 上跑。
    public async Task DownloadAsync_OnUnix_CreatesAPrivateDirectoryAndFile()
    {
        byte[] payload = Encoding.ASCII.GetBytes("pretend-this-is-a-vpx");
        string digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        HttpPluginMarketClient client = new("https://market.test", new(TicketThen(payload, digest)));
        string directory = Path.Combine(_dir, "fresh-updates");
        string destination = Path.Combine(directory, "acme.foo-1.3.0.vpx");

        await client.DownloadAsync("acme.foo", "1.3.0", destination);

        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(destination));
    }

    [TestMethod]
    public async Task DownloadAsync_WhenTheDigestDoesNotMatch_RejectsAndLeavesNothingBehind()
    {
        byte[] payload = Encoding.ASCII.GetBytes("tampered");
        HttpPluginMarketClient client = new("https://market.test",
            new(TicketThen(payload, new string('0', 64))));
        string destination = Path.Combine(_dir, "acme.foo-1.3.0.vpx");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => client.DownloadAsync("acme.foo", "1.3.0", destination));

        // 内容存疑的包一旦留在磁盘上,迟早有人(或某段重试逻辑)把它当成"已经下好了"直接装上去。
        Assert.IsFalse(File.Exists(destination));
    }

    /// <summary>
    /// 插件更新一律要摘要、一律走 https(维护者 2026-10-25 决定,#652 复审⑤):商店没给 <c>fileSha256</c>
    /// (或给的不是 64 位十六进制)就不下,票据里的下载地址是 http 也不下 —— 以前前者照装不核、后者照下。
    /// 两种都在发出下载请求之前拒绝,磁盘上什么都不留。
    /// </summary>
    [TestMethod]
    [DataRow("https://cdn.test/acme.foo-1.3.0.vpx", null, DisplayName = "没给摘要")]
    [DataRow("https://cdn.test/acme.foo-1.3.0.vpx", "", DisplayName = "摘要是空串")]
    [DataRow("https://cdn.test/acme.foo-1.3.0.vpx", "bb", DisplayName = "摘要不是 SHA-256")]
    [DataRow("http://cdn.test/acme.foo-1.3.0.vpx", "valid", DisplayName = "下载地址是明文 http")]
    public async Task DownloadAsync_WithoutADigestOrOverPlainHttp_RefusesBeforeDownloading(string url, string? digest)
    {
        byte[] payload = Encoding.ASCII.GetBytes("pretend-this-is-a-vpx");
        string declared = digest == "valid" ? Convert.ToHexStringLower(SHA256.HashData(payload)) : digest ?? "";
        string sha = digest is null ? "" : $"\"fileSha256\": \"{declared}\",";
        StubHandler handler = new(request => request.RequestUri!.AbsolutePath.EndsWith("/download", StringComparison.Ordinal)
            ? Json($$"""{ "url": "{{url}}", {{sha}} "packageSize": {{payload.Length}} }""")
            : new(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        HttpPluginMarketClient client = new("https://market.test", new(handler));
        string destination = Path.Combine(_dir, "acme.foo-1.3.0.vpx");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => client.DownloadAsync("acme.foo", "1.3.0", destination));

        Assert.HasCount(1, handler.Requested, "只取了票据,包一个字节都没下");
        Assert.IsFalse(File.Exists(destination));
        Assert.IsFalse(File.Exists(destination + ".partial"));
    }

    /// <summary>商店地址本身是 http 时连票据都不取(与查更新同一条规矩)。</summary>
    [TestMethod]
    public async Task DownloadAsync_FromAPlainHttpMarketplace_SendsNothingAtAll()
    {
        StubHandler handler = new(_ => Json("{}"));
        HttpPluginMarketClient client = new("http://market.test", new(handler));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => client.DownloadAsync("acme.foo", "1.3.0", Path.Combine(_dir, "x.vpx")));

        Assert.IsEmpty(handler.Requested);
    }

    /// <summary>先回下载票据,再回包体。</summary>
    private static StubHandler TicketThen(byte[] payload, string declaredDigest) =>
        new(request => request.RequestUri!.AbsolutePath.EndsWith("/download", StringComparison.Ordinal)
            ? Json($$"""
                { "url": "https://cdn.test/acme.foo-1.3.0.vpx", "payloadSha256": "unused",
                  "fileSha256": "{{declaredDigest}}", "packageSize": {{payload.Length}} }
                """)
            : new(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
}
