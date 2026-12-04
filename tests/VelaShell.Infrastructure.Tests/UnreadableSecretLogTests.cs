using VelaShell.Core.Credentials;
using VelaShell.Core.Models;
using VelaShell.Infrastructure.Persistence;
using VelaShell.Infrastructure.Tests.TestSupport;

namespace VelaShell.Infrastructure.Tests;

/// <summary>
/// 存着的机密解不开时的日志:保护器记密文编号,仓储记是哪个连接 / 共享凭据的哪个字段;
/// 同一件事只记一次,日志里不出现密文、明文。
/// </summary>
[TestClass]
[TestCategory("DataStore")]
public sealed class UnreadableSecretLogTests : IDisposable
{
    private readonly string _root;
    private readonly SonnetDbEngine _engine;

    public UnreadableSecretLogTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "velashell-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _engine = SonnetDbTestTemplate.Open(Path.Combine(_root, "sonnetdb"));
    }

    public void Dispose()
    {
        _engine.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // 留给临时目录清理。
        }
    }

    /// <summary>另一台机器(另一把密钥)加密的密文:返回 false,写一条带编号的警告,再解一次不重复写。</summary>
    [TestMethod]
    public void Protector_LogsTheFingerprintOnce_WithoutTheCiphertext()
    {
        string cipher = new AesSecretProtector(Path.Combine(_root, "a.key")).Protect("hunter2-" + Guid.NewGuid())!;
        var other = new AesSecretProtector(Path.Combine(_root, "b.key"));
        string fingerprint = UnreadableSecretLog.Fingerprint(cipher);
        using var log = new LogCapture("Secrets");

        Assert.IsFalse(other.TryUnprotect(cipher, out string? plaintext));
        Assert.IsNull(plaintext);
        Assert.AreEqual(cipher, other.Unprotect(cipher), "解不开照旧原样交回密文。");

        string[] lines = [.. log.Lines.Where(l => l.Contains(fingerprint, StringComparison.Ordinal))];
        string line = Assert.ContainsSingle(lines);
        Assert.Contains("could not be decrypted with any of the 1 key(s)", line);
        Assert.DoesNotContain(cipher["enc1:".Length..], line);
        Assert.DoesNotContain("hunter2", line);
    }

    [TestMethod]
    public void Protector_LogsMalformedCiphertext()
    {
        var protector = new AesSecretProtector(Path.Combine(_root, "a.key"));
        string bad = "enc1:not*base64*" + Guid.NewGuid().ToString("N");
        using var log = new LogCapture("Secrets");

        Assert.IsFalse(protector.TryUnprotect(bad, out _));

        string line = Assert.ContainsSingle(log.Lines.Where(l => l.Contains(UnreadableSecretLog.Fingerprint(bad), StringComparison.Ordinal)));
        Assert.Contains("is malformed", line);
    }

    /// <summary>连接配置里的密码解不开:日志写出是哪个连接(编号)的哪个字段,编号与保护器那一条对得上。</summary>
    [TestMethod]
    public async Task SessionRepository_NamesTheConnectionAndField()
    {
        var session = new SessionProfile { Name = "web", Host = "web", Username = "root", Password = "pw-" + Guid.NewGuid() };
        await new SonnetDbSessionRepository(_engine, new AesSecretProtector(Path.Combine(_root, "a.key"))).SaveSessionAsync(session);
        string stored = await _engine.WithCollectionAsync(SonnetDbEngine.ProfilesCollection,
            store => SonnetDbJson.Deserialize<SessionProfile>(store.Get(session.Id.ToString("D"))!.Json)!.Password!);
        using var log = new LogCapture("Secrets");

        SessionProfile? loaded = await new SonnetDbSessionRepository(_engine, new AesSecretProtector(Path.Combine(_root, "b.key")))
            .GetSessionAsync(session.Id);

        Assert.AreEqual(stored, loaded!.Password, "解不开原样交回密文(与以前一致)。");
        string line = Assert.ContainsSingle(log.Lines.Where(l => l.Contains(session.Id.ToString(), StringComparison.Ordinal)));
        Assert.Contains("The saved password of connection", line);
        Assert.Contains(UnreadableSecretLog.Fingerprint(stored), line);
    }

    [TestMethod]
    public async Task SharedCredentialRepository_NamesTheCredentialAndField()
    {
        var credential = new SharedCredential { Name = "ops", Username = "root", AuthMethod = AuthMethod.Password, Password = "pw" };
        await new SonnetDbSharedCredentialRepository(_engine, new AesSecretProtector(Path.Combine(_root, "a.key"))).SaveAsync(credential);
        using var log = new LogCapture("Secrets");

        _ = await new SonnetDbSharedCredentialRepository(_engine, new AesSecretProtector(Path.Combine(_root, "b.key"))).GetAllAsync();

        string line = Assert.ContainsSingle(log.Lines.Where(l => l.Contains(credential.Id.ToString(), StringComparison.Ordinal)));
        Assert.Contains("The saved password of shared credential", line);
    }
}
