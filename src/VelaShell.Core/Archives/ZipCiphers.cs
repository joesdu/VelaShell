using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace VelaShell.Core.Archives;

/// <summary>就地变换一段字节(加密或解密)。</summary>
internal delegate void ByteTransform(Span<byte> data);

/// <summary>zip 用的 CRC-32(IEEE 802.3 多项式,与 zlib 相同)。.NET 只在 NuGet 包 System.IO.Hashing 里有,这里不为一张表多引一个包。</summary>
internal static class Crc32
{
    private static readonly uint[] Table = CreateTable();

    /// <summary>接着 <paramref name="crc" /> 往后算(初值 0)。</summary>
    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        uint c = ~crc;
        foreach (byte b in data)
        {
            c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
        }
        return ~c;
    }

    /// <summary>不取反的单字节一步(传统加密的密钥更新用这个)。</summary>
    public static uint Step(uint value, byte b) => Table[(value ^ b) & 0xFF] ^ (value >> 8);

    private static uint[] CreateTable()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            table[n] = c;
        }
        return table;
    }
}

/// <summary>
/// 传统 PKWARE 加密(APPNOTE 6.1)。每个条目一份:数据前是 12 字节加密头(11 字节随机 + 1 字节校验),
/// 校验字节是 CRC 的高字节,条目用数据描述符(标志位 3)时改用修改时间的高字节。
/// </summary>
internal sealed class ZipCryptoCipher
{
    /// <summary>加密头的长度。</summary>
    public const int HeaderLength = 12;

    private uint _k0 = 0x12345678;
    private uint _k1 = 0x23456789;
    private uint _k2 = 0x34567890;

    public ZipCryptoCipher(ReadOnlySpan<byte> password)
    {
        foreach (byte b in password)
        {
            UpdateKeys(b);
        }
    }

    public void Encrypt(Span<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            byte plain = data[i];
            data[i] = (byte)(plain ^ KeyByte());
            UpdateKeys(plain);
        }
    }

    public void Decrypt(Span<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            byte plain = (byte)(data[i] ^ KeyByte());
            data[i] = plain;
            UpdateKeys(plain);
        }
    }

    private byte KeyByte()
    {
        uint temp = (_k2 | 2) & 0xFFFF;
        return (byte)((temp * (temp ^ 1)) >> 8);
    }

    private void UpdateKeys(byte plain)
    {
        unchecked
        {
            _k0 = Crc32.Step(_k0, plain);
            _k1 = ((_k1 + (_k0 & 0xFF)) * 134775813) + 1;
            _k2 = Crc32.Step(_k2, (byte)(_k1 >> 24));
        }
    }
}

/// <summary>
/// WinZip AES(AE-1 / AE-2):PBKDF2-HMAC-SHA1(1000 轮)从密码与每个条目自己的随机盐派生出 AES 密钥、HMAC 密钥与 2 字节口令校验值;
/// 内容(先压缩后加密)用 AES-CTR,计数器是从 1 起的 128 位小端整数;密文后面跟 HMAC-SHA1 的前 10 字节。
/// </summary>
/// <remarks>
/// SHA-1、1000 轮与 ECB 原语都是 WinZip 规范定死的(ECB 只用来加密计数器块,即 CTR 模式),改了别的工具就解不开。
/// </remarks>
internal sealed class WinZipAesCipher : IDisposable
{
    /// <summary>口令校验值的长度。</summary>
    public const int VerifierLength = 2;

    /// <summary>认证码的长度。</summary>
    public const int AuthCodeLength = 10;

    /// <summary>AES-256 在 AES 扩展字段里的强度值。</summary>
    public const int Strength256 = 3;

    private const int Iterations = 1000;
    private const int BlocksPerRefill = 256;

    private readonly Aes _aes;
    private readonly IncrementalHash _hmac;
    private readonly byte[] _counterBlocks = new byte[BlocksPerRefill * 16];
    private readonly byte[] _keystream = new byte[BlocksPerRefill * 16];
    private ulong _counter;
    private int _position = BlocksPerRefill * 16;

    private WinZipAesCipher(byte[] aesKey, byte[] hmacKey)
    {
        _aes = Aes.Create();
        _aes.Key = aesKey;
        _hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA1, hmacKey);
    }

    /// <summary>各强度的盐长:AES-128 / 192 / 256 依次是 8 / 12 / 16 字节;认不得的强度为 0。</summary>
    public static int SaltLength(int strength) => strength switch
    {
        1 => 8,
        2 => 12,
        3 => 16,
        _ => 0,
    };

    /// <summary>派生密钥;<paramref name="verifier" /> 是这个密码与盐对应的 2 字节口令校验值。</summary>
    public static WinZipAesCipher Create(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, int strength, out byte[] verifier)
    {
        int keyLength = strength switch
        {
            1 => 16,
            2 => 24,
            3 => 32,
            _ => throw new ArgumentOutOfRangeException(nameof(strength), strength, "Unknown WinZip AES strength."),
        };
        byte[] derived = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA1, (keyLength * 2) + VerifierLength);
        try
        {
            verifier = derived[(keyLength * 2)..];
            return new WinZipAesCipher(derived[..keyLength], derived[keyLength..(keyLength * 2)]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    /// <summary>加密一段明文;认证码按密文算。</summary>
    public void Encrypt(Span<byte> data)
    {
        Transform(data);
        _hmac.AppendData(data);
    }

    /// <summary>解密一段密文;认证码按密文算。</summary>
    public void Decrypt(Span<byte> data)
    {
        _hmac.AppendData(data);
        Transform(data);
    }

    /// <summary>到目前为止全部密文的认证码(HMAC-SHA1 的前 10 字节)。</summary>
    public byte[] AuthCode()
    {
        byte[] hash = _hmac.GetHashAndReset();
        return hash[..AuthCodeLength];
    }

    public void Dispose()
    {
        _aes.Dispose();
        _hmac.Dispose();
    }

    private void Transform(Span<byte> data)
    {
        int done = 0;
        while (done < data.Length)
        {
            if (_position == _keystream.Length)
            {
                Refill();
            }
            int count = Math.Min(data.Length - done, _keystream.Length - _position);
            Xor(data.Slice(done, count), _keystream.AsSpan(_position, count));
            done += count;
            _position += count;
        }
    }

    private void Refill()
    {
        for (int block = 0; block < BlocksPerRefill; block++)
        {
            _counter++;
            // 低 8 字节是小端计数器,高 8 字节一直是 0(2^64 个块,用不完)。
            BinaryPrimitives.WriteUInt64LittleEndian(_counterBlocks.AsSpan(block * 16, 8), _counter);
        }
        _aes.EncryptEcb(_counterBlocks, _keystream, PaddingMode.None);
        _position = 0;
    }

    private static void Xor(Span<byte> data, ReadOnlySpan<byte> key)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            for (; i <= data.Length - Vector<byte>.Count; i += Vector<byte>.Count)
            {
                (new Vector<byte>(data[i..]) ^ new Vector<byte>(key[i..])).CopyTo(data[i..]);
            }
        }
        for (; i < data.Length; i++)
        {
            data[i] ^= key[i];
        }
    }
}
