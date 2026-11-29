// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
// draft-ietf-sshm-composite-sigs-01 §§4.1.1, 4.2.2 and 5.2; FIPS 204; RFC 8032 §5.1.

using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math.EC.Rfc8032;
using VelaShell.Ssh.Protocol;

namespace VelaShell.Ssh.Crypto;

internal sealed class CompositeEd25519Key : IDisposable
{
    private const int MlPublicSize = 1312;
    private const int MlSignatureSize = 2420;
    internal const int PublicSize = MlPublicSize + 32;
    internal const int SeedSize = 64;
    private const int SignatureSize = MlSignatureSize + 64;
    private static ReadOnlySpan<byte> Label => "COMPSIG-MLDSA44-Ed25519-SHA512"u8;

    // Advertise only a provider that can import seeds and use the draft's nonempty ML-DSA context.
    // Cache the decision, never a probe key or signing state.
    private enum Provider { Unavailable, Native, Managed }
    private static readonly Lazy<Provider> Preferred = new(() =>
        MLDsa.IsSupported && Probe(true) ? Provider.Native : Probe(false) ? Provider.Managed : Provider.Unavailable);
    internal static bool IsSupported => Preferred.Value != Provider.Unavailable;

    internal static bool Probe(bool native)
    {
        try
        {
            using var probe = new CompositeEd25519Key(new byte[SeedSize], native);
            return Verify(probe.PublicBytes, probe.Sign([]), [], native);
        }
        catch (Exception ex) when (ex is CryptographicException or NotSupportedException or Org.BouncyCastle.Crypto.CryptoException)
        {
            return false;
        }
    }

    private readonly bool _native;
    private readonly Lock _gate = new();
    private readonly byte[] _seeds;
    private readonly byte[] _public = new byte[PublicSize];
    private bool _disposed;

    internal CompositeEd25519Key(ReadOnlySpan<byte> seeds) : this(seeds, Preferred.Value switch
    {
        Provider.Native => true,
        Provider.Managed => false,
        _ => throw new PlatformNotSupportedException("No usable ML-DSA-44/Ed25519 provider."),
    })
    {
    }

    private CompositeEd25519Key(ReadOnlySpan<byte> seeds, bool native)
    {
        _native = native;
        if (seeds.Length != SeedSize)
        {
            throw new ArgumentException("Expected two 32-byte seeds.", nameof(seeds));
        }
        _seeds = seeds.ToArray();
        try
        {
            if (_native)
            {
                using var key = MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa44, _seeds.AsSpan(0, 32));
                key.ExportMLDsaPublicKey(_public.AsSpan(0, MlPublicSize));
            }
            else
            {
                ExpandMlKey().GetPublicKeyEncoded().CopyTo(_public, 0);
            }
            Ed25519.GeneratePublicKey(_seeds.AsSpan(32), _public.AsSpan(MlPublicSize));
        }
        catch
        {
            CryptographicOperations.ZeroMemory(_seeds);
            throw;
        }
    }

    internal ReadOnlySpan<byte> PublicBytes => _public;

    private MLDsaPrivateKeyParameters ExpandMlKey()
    {
        byte[] seed = _seeds[..32];
        try
        {
            return MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_44, seed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    internal void WritePrivateFields(ref SshDataWriter writer, bool withCertificate)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!withCertificate)
            {
                writer.WriteUtf8String(SshAlgorithmNames.MlDsa44Ed25519);
                writer.WriteString(_public);
            }
            writer.WriteString(_seeds);
        }
    }

    private static byte[] Representative(ReadOnlySpan<byte> data) =>
        [.. "CompositeAlgorithmSignatures2025"u8, .. Label, 0, .. SHA512.HashData(data)];

    internal byte[] Sign(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            byte[] message = Representative(data);
            byte[] raw = new byte[SignatureSize];
            if (_native)
            {
                using var key = MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa44, _seeds.AsSpan(0, 32));
                key.SignData(message, raw.AsSpan(0, MlSignatureSize), Label);
            }
            else
            {
                MLDsaSigner signer = new(MLDsaParameters.ml_dsa_44, deterministic: false);
                signer.Init(true, new ParametersWithContext(ExpandMlKey(), Label));
                signer.BlockUpdate(message);
                signer.GenerateSignature().CopyTo(raw, 0);
            }
            Ed25519.Sign(_seeds.AsSpan(32), _public.AsSpan(MlPublicSize), message, raw.AsSpan(MlSignatureSize));
            return raw;
        }
    }

    internal static bool Verify(ReadOnlySpan<byte> key, ReadOnlySpan<byte> sig, ReadOnlySpan<byte> data)
    {
        try
        {
            return IsSupported && Verify(key, sig, data, Preferred.Value == Provider.Native);
        }
        catch (CryptographicException)
        {
            // A native provider can reject malformed peer input during import or verification.
            return false;
        }
    }

    private static bool Verify(ReadOnlySpan<byte> key, ReadOnlySpan<byte> sig, ReadOnlySpan<byte> data, bool native)
    {
        if (key.Length != PublicSize || sig.Length != SignatureSize)
        {
            return false;
        }
        byte[] message = Representative(data);
        bool mlValid;
        if (native)
        {
            using var ml = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa44, key[..MlPublicSize]);
            mlValid = ml.VerifyData(message, sig[..MlSignatureSize], Label);
        }
        else
        {
            var ml = MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_44, key[..MlPublicSize].ToArray());
            MLDsaSigner verifier = new(MLDsaParameters.ml_dsa_44, deterministic: false);
            verifier.Init(false, new ParametersWithContext(ml, Label));
            verifier.BlockUpdate(message);
            mlValid = verifier.VerifySignature(sig[..MlSignatureSize].ToArray());
        }
        return Ed25519.Verify(sig[MlSignatureSize..], key[MlPublicSize..], message) && mlValid;
    }

    internal bool IsCleared => _disposed && _seeds.AsSpan().IndexOfAnyExcept((byte)0) < 0;

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CryptographicOperations.ZeroMemory(_seeds);
        }
    }
}
