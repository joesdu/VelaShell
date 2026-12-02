// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
// draft-ietf-sshm-composite-sigs-01 §§4–6 and the example key in its appendix.

using System.Buffers;
using System.Security.Cryptography;
using VelaShell.Ssh.Auth;
using VelaShell.Ssh.Crypto;
using VelaShell.Ssh.HostKeys;
using VelaShell.Ssh.Keys;
using VelaShell.Ssh.Protocol;
using VelaShell.Ssh.Session;
using VelaShell.Ssh.Tests.TestKit;

namespace VelaShell.Ssh.Tests.Keys;

[TestClass]
[TestCategory("Keys")]
public sealed class CompositeIdentityTests
{
    private const string Plain = SshAlgorithmNames.MlDsa44Ed25519;
    private const string Cert = SshAlgorithmNames.MlDsa44Ed25519Cert;
    private const string Host = "fixture.invalid";
    private static byte[] ExampleSeeds => SHA512.HashData("Astride of a grave and a difficult birth"u8);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task PublishedKeyAndBothSignatureComponents()
    {
        byte[] seeds = ExampleSeeds;
        using var signer = InMemorySshSigner.FromCompositeSeeds(seeds);
        Array.Clear(seeds);
        SshPublicKey key = signer.PublicKey;
        Assert.AreEqual("2EB99BDC32F68032042D5E9865FAC1B6A90496FFE7F5F1099C46822FA2287928",
            Convert.ToHexString(SHA256.HashData(key.Blob.Span)));
        byte[] data = [0, 1, 0xff];
        byte[] sig = await signer.SignAsync(data, Plain, TestContext.CancellationToken);
        var r = new SshDataReader(new ReadOnlySequence<byte>(sig));
        Assert.AreEqual(Plain, r.ReadUtf8String(64));
        byte[] raw = r.ReadStringAsArray(2484);
        Assert.HasCount(2484, raw);
        Assert.IsTrue(r.IsEmpty);
        Assert.IsTrue(key.VerifySignature(sig, data, Plain));
        Assert.IsFalse(key.VerifySignature(sig, [0, 1], Plain));
        Assert.IsFalse(key.VerifySignature(sig, data, SshAlgorithmNames.SshEd25519));
        Assert.IsFalse(key.VerifySignature(sig, data, Plain + SshAlgorithmNames.CertificateSuffix));
        Assert.IsFalse(key.VerifySignature([.. sig, 0], data, Plain));
        Assert.IsFalse(key.VerifySignature(Envelope(raw[..^1]), data, Plain));
        Assert.IsFalse(key.VerifySignature(Envelope([.. raw, 0]), data, Plain));
        foreach (int offset in new[] { 0, 2420 })
        {
            raw[offset] ^= 1;
            Assert.IsFalse(key.VerifySignature(Envelope(raw), data, Plain));
            raw[offset] ^= 1;
        }
        foreach (int size in new[] { 1343, 1345 })
        {
            Assert.ThrowsExactly<SshPublicKeyException>(() => SshPublicKey.Decode(Envelope(new byte[size])));
        }
        Assert.ThrowsExactly<SshPublicKeyException>(() => SshPublicKey.Decode((byte[])[.. key.Blob.Span, 0]));
        signer.Dispose();
        Assert.IsTrue(signer.IsKeyMaterialCleared);
        Assert.ThrowsExactly<ObjectDisposedException>(() => signer.WriteAgentPrivateKey(new ArrayBufferWriter<byte>()));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => signer.SignAsync(data, Plain, TestContext.CancellationToken).AsTask());
    }

    private static byte[] Envelope(byte[] field)
    {
        ArrayBufferWriter<byte> buffer = new();
        SshDataWriter w = new(buffer);
        w.WriteUtf8String(Plain);
        w.WriteString(field);
        return buffer.WrittenSpan.ToArray();
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("test passphrase")]
    public async Task PrivateFileAndAgentFieldsRoundTrip(string passphrase)
    {
        using var key = InMemorySshSigner.FromCompositeSeeds(ExampleSeeds);
        string pem = SshPrivateKeyFile.Format(key, passphrase, "composite", kdfRounds: 1);
        using InMemorySshSigner imported = SshPrivateKeyFile.Parse(pem, passphrase);
        Assert.AreEqual(key.PublicKey, imported.PublicKey);
        var output = new ArrayBufferWriter<byte>();
        imported.WriteAgentPrivateKey(output);
        SshDataReader r = new(new ReadOnlySequence<byte>(output.WrittenMemory));
        Assert.AreEqual(Plain, r.ReadUtf8String(64));
        Assert.AreSequenceEqual(key.PublicKey.Blob.Span[^1344..].ToArray(), r.ReadStringAsArray(1344));
        Assert.AreSequenceEqual(ExampleSeeds, r.ReadStringAsArray(64));
        Assert.IsTrue(r.IsEmpty);
        byte[] signature = await imported.SignAsync(new byte[3], Plain, TestContext.CancellationToken);
        Assert.IsTrue(key.PublicKey.VerifySignature(signature, new byte[3], Plain));
    }

    [TestMethod]
    public void PrivateImportRejectsMismatchedInnerAndOuterPublicFields()
    {
        using var key = InMemorySshSigner.FromCompositeSeeds(ExampleSeeds);
        string[] pem = SshPrivateKeyFile.Format(key).Trim().Split('\n');
        byte[] container = Convert.FromBase64String(string.Concat(pem[1..^1]));
        ReadOnlySpan<byte> raw = key.PublicKey.Blob.Span[^1344..];
        int outer = container.AsSpan().IndexOf(raw), inner = container.AsSpan().LastIndexOf(raw);
        Assert.IsTrue(outer >= 0 && inner > outer);
        foreach (int offset in new[] { outer, inner, container.AsSpan().IndexOf(ExampleSeeds) })
        {
            Assert.IsGreaterThanOrEqualTo(0, offset);
            container[offset] ^= 1;
            string corrupted = string.Join('\n', pem[0], Convert.ToBase64String(container), pem[^1]);
            Assert.ThrowsExactly<SshPrivateKeyException>(() => SshPrivateKeyFile.Parse(corrupted));
            container[offset] ^= 1;
        }
    }

    [TestMethod]
    public void OpenSshHostCertificateUsesCompositeSubjectAndCompositeCa()
    {
        static SshPublicKey Load(string name) => SshPublicKey.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Keys", "Fixtures", "composite", name)));
        SshPublicKey cert = Load("host-cert.pub"), ca = Load("ca.pub"), subject = Load("host.pub");
        Assert.AreEqual(subject, cert.PlainKey);
        Assert.AreEqual(ca, cert.Certificate!.SignatureKey);
        Assert.AreSequenceEqual([Cert], cert.SignatureAlgorithms);
        IReadOnlyList<KnownHostEntry> entries = KnownHostsFile.Parse($"@cert-authority * {ca}");
        Assert.Contains(Cert, KnownHostsFile.KnownKeyTypes(entries, Host, 22));
        Assert.AreEqual(KnownHostStatus.Known, KnownHostsFile.Lookup(entries, Host, 22, cert).Status);
        Assert.AreEqual(KnownHostStatus.Revoked, KnownHostsFile.Lookup(KnownHostsFile.Parse($"@revoked * {ca}"), Host, 22, cert).Status);
        Assert.AreEqual(KnownHostStatus.CertificateInvalid, KnownHostsFile.Lookup(entries, "other.invalid", 22, cert).Status);
        foreach (int fromEnd in new[] { 2484, 64 })
        {
            byte[] corrupted = cert.Blob.ToArray();
            corrupted[^fromEnd] ^= 1;
            Assert.AreEqual(KnownHostStatus.CertificateInvalid,
                KnownHostsFile.Lookup(entries, Host, 22, SshPublicKey.Decode(corrupted)).Status);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NegotiateAuthenticateAndRekey(bool certified)
    {
        using var hostKey = InMemorySshSigner.GenerateMlDsa44Ed25519();
        using var user = InMemorySshSigner.FromCompositeSeeds(ExampleSeeds);
        using var ca = InMemorySshSigner.GenerateMlDsa44Ed25519();
        SshPublicKey hostIdentity = certified ? await IssueAsync(hostKey, ca, SshCertificateType.Host) : hostKey.PublicKey;
        SshPublicKey? userCertificate = certified ? await IssueAsync(user, ca, SshCertificateType.User) : null;
        using InMemorySshSigner? certificateKey = userCertificate is null ? null : InMemorySshSigner.FromCompositeSeeds(ExampleSeeds, userCertificate);
        using InMemorySshSigner? imported = certificateKey is null ? null : SshPrivateKeyFile.Parse(SshPrivateKeyFile.Format(certificateKey));
        if (imported is not null)
        {
            Assert.AreEqual(certificateKey!.PublicKey, imported.PublicKey);
            ArrayBufferWriter<byte> output = new();
            user.WriteAgentPrivateKey(output, imported.PublicKey);
            SshDataReader r = new(new ReadOnlySequence<byte>(output.WrittenMemory));
            Assert.AreEqual(Cert, r.ReadUtf8String(64));
            Assert.AreSequenceEqual(imported.PublicKey.Blob.ToArray(), r.ReadStringAsArray(65536));
            Assert.AreSequenceEqual(ExampleSeeds, r.ReadStringAsArray(64));
            Assert.IsTrue(r.IsEmpty);
            using var wrapped = SshCertificateSigner.Create(imported.PublicKey.Certificate!, user, ownsSigner: false);
            byte[] sig = await wrapped.SignAsync(new byte[1], Cert, TestContext.CancellationToken);
            Assert.IsTrue(imported.PublicKey.VerifySignature(sig, new byte[1], Cert));
        }
        using var serverKey = TestHostKey.FromSigner(hostKey, hostIdentity.Blob.ToArray(), [hostIdentity.KeyType]);
        await using TestSshServerHost server = await TestSshServerHost.StartAsync(hostKey: serverKey, userKey: imported ?? user);
        Assert.AreEqual(hostIdentity.KeyType, server.Connection.Algorithms!.HostKey);
        await server.Channels.RequestRekeyAsync().WaitAsync(server.Token);
        await server.Connection.RunAsync("ok", cancellationToken: server.Token);
        Assert.AreEqual(1, server.Connection.RekeyCount);
    }

    private async Task<SshPublicKey> IssueAsync(InMemorySshSigner subject, InMemorySshSigner ca, SshCertificateType type)
    {
        ArrayBufferWriter<byte> b = new();
        SshDataWriter w = new(b);
        w.WriteUtf8String(Cert);
        w.WriteString(RandomNumberGenerator.GetBytes(32));
        w.WriteString(subject.PublicKey.Blob.Span[^1344..]);
        w.WriteUInt64(1);
        w.WriteUInt32((uint)type);
        w.WriteUtf8String("test");
        ArrayBufferWriter<byte> principals = new();
        new SshDataWriter(principals).WriteUtf8String(type == SshCertificateType.Host ? "test.invalid" : "joe");
        w.WriteString(principals.WrittenSpan);
        w.WriteUInt64(0);
        w.WriteUInt64(ulong.MaxValue);
        w.WriteString([]); // critical options
        w.WriteString([]); // extensions
        w.WriteString([]); // reserved
        w.WriteString(ca.PublicKey.Blob.Span);
        byte[] signature = await ca.SignAsync(b.WrittenMemory, Plain, TestContext.CancellationToken);
        new SshDataWriter(b).WriteString(signature);
        return SshPublicKey.Decode(b.WrittenMemory);
    }

    [TestMethod]
    public void DefaultAllowsCompositeWithoutWideningRestrictedPolicy()
    {
        Assert.IsTrue(CompositeEd25519Key.Probe(native: false), "Managed ML-DSA must work even without an OS provider.");
        TestContext.WriteLine($"Native ML-DSA available: {MLDsa.IsSupported}; initialized with context: {MLDsa.IsSupported && CompositeEd25519Key.Probe(true)}");
        var defaults = SshAlgorithmSet.Default.HostKey.ToList();
        Assert.IsGreaterThan(defaults.IndexOf(SshAlgorithmNames.RsaSha256), defaults.IndexOf(Plain));
        Assert.IsGreaterThan(defaults.IndexOf(SshAlgorithmNames.RsaSha256CertV01), defaults.IndexOf(Cert));
        Assert.DoesNotContain(Plain, SshAlgorithmSet.FipsApprovedOnly.HostKey);
        Assert.DoesNotContain(Cert, SshAlgorithmSet.FipsApprovedOnly.HostKey);
        Assert.IsFalse(SshAlgorithmCatalog.IsImplemented(SshAlgorithmCategory.KeyExchange, Plain));
        Assert.IsFalse(SshAlgorithmCatalog.IsImplemented(SshAlgorithmCategory.HostKey, Plain + SshAlgorithmNames.CertificateSuffix));
    }
}
