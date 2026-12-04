using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace VelaShell.Core.Archives;

/// <summary>
/// 写加密 zip。<see cref="ZipArchive" /> 写不了加密条目(没有压缩方法 99、没有加密标志),这里按 APPNOTE 与 WinZip AES 规范自己写。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>AES-256</b>(AE-2):方法 99 + AES 扩展字段(0x9901),实际压缩方法 deflate;CRC 记 0(AE-2 不记,免得泄露内容)。
///   本地头先写占位,数据写完再回填大小(输出必须可定位,本地栏写的是临时文件)。</item>
///   <item><b>传统加密</b>:方法 deflate + 加密标志;用数据描述符(标志位 3),校验字节取修改时间的高字节 ——
///   这样不必先把文件读一遍算 CRC。Info-ZIP 的 <c>zip</c> 流式输出也是这种写法,各家解压工具都认。</item>
///   <item>文件夹条目不加密(没有内容);文件名不加密(zip 格式所限)。名字有非 ASCII 字符时按 UTF-8 写并打标志位 11。</item>
///   <item>Zip64:单个文件接近 4 GB 时本地头带 Zip64 扩展字段;中央目录里溢出的字段写进 Zip64 扩展;条目超过 65535 个或
///   中央目录越过 4 GB 时写 Zip64 结束记录与定位符。</item>
/// </list>
/// </remarks>
internal sealed class EncryptedZipWriter
{
    private const uint LocalHeaderSignature = 0x04034B50;
    private const uint DataDescriptorSignature = 0x08074B50;
    private const uint CentralHeaderSignature = 0x02014B50;
    private const uint EndSignature = 0x06054B50;
    private const uint Zip64EndSignature = 0x06064B50;
    private const uint Zip64LocatorSignature = 0x07064B50;

    private const ushort FlagEncrypted = 0x0001;
    private const ushort FlagDataDescriptor = 0x0008;
    private const ushort FlagUtf8 = 0x0800;

    private const ushort MethodStored = 0;
    private const ushort MethodDeflate = 8;
    private const ushort MethodAes = 99;

    /// <summary>超过这个大小的文件在本地头里预留 Zip64 字段(留足 deflate 撑大的余量)。</summary>
    private const long Zip64Threshold = 0xFFFF_0000L;

    private const int CopyBufferSize = 81920;

    /// <summary>deflate 级别:6 是 zlib 的默认,也是 <c>CompressionLevel.Optimal</c> 对应的级别(与不加密的 zip 一致)。</summary>
    private const int DeflateLevel = 6;

    private readonly Stream _output;
    private readonly ArchiveEncryptionMethod _method;
    private readonly byte[] _password;
    private readonly bool _unixHost;
    private readonly List<CentralRecord> _entries = [];

    /// <param name="output">可定位的输出流(从 0 开始写)。</param>
    /// <param name="encryption">加密设置;密码按 UTF-8 转字节(7-Zip、WinRAR 对 AES 也是 UTF-8)。</param>
    /// <param name="unixHost">外部属性记的是 Unix 的 <c>st_mode</c>(「创建者」写 Unix)。</param>
    public EncryptedZipWriter(Stream output, ArchiveEncryption encryption, bool unixHost)
    {
        if (!output.CanSeek || !output.CanWrite)
        {
            throw new ArgumentException("The output must be writable and seekable.", nameof(output));
        }
        _output = output;
        _method = encryption.Method;
        _password = Encoding.UTF8.GetBytes(encryption.Password);
        _unixHost = unixHost;
    }

    private sealed record CentralRecord(
        byte[] Name,
        ushort VersionNeeded,
        ushort Flags,
        ushort Method,
        uint DosDateTime,
        uint Crc,
        long CompressedSize,
        long Size,
        long LocalHeaderOffset,
        uint ExternalAttributes,
        bool Aes);

    /// <summary>文件夹条目(名字以 <c>/</c> 结尾;不加密)。</summary>
    public async Task AddDirectoryAsync(string name, DateTime modified, uint externalAttributes, CancellationToken ct)
    {
        string entryName = name.EndsWith('/') ? name : name + "/";
        byte[] nameBytes = NameBytes(entryName, out ushort utf8);
        uint dos = ToDosDateTime(modified);
        long offset = _output.Position;
        byte[] header = LocalHeader(20, utf8, MethodStored, dos, 0, 0, 0, nameBytes, []);
        await _output.WriteAsync(header, ct);
        _entries.Add(new CentralRecord(nameBytes, 20, utf8, MethodStored, dos, 0, 0, 0, offset, externalAttributes, Aes: false));
    }

    /// <summary>文件条目:读完 <paramref name="content" />,压缩后加密写出。</summary>
    /// <param name="name">条目名(<c>/</c> 分隔)。</param>
    /// <param name="content">内容。</param>
    /// <param name="expectedLength">预计的大小(决定本地头要不要预留 Zip64 字段;实际写多了且没预留时报错)。</param>
    /// <param name="modified">修改时间(本地时间)。</param>
    /// <param name="externalAttributes">外部属性。</param>
    /// <param name="ct">取消。</param>
    public async Task AddFileAsync(string name, Stream content, long expectedLength, DateTime modified, uint externalAttributes, CancellationToken ct)
    {
        byte[] nameBytes = NameBytes(name, out ushort utf8);
        uint dos = ToDosDateTime(modified);
        bool zip64 = expectedLength >= Zip64Threshold;
        bool aes = _method == ArchiveEncryptionMethod.Aes256;
        ushort flags = (ushort)(FlagEncrypted | utf8 | (aes ? 0 : FlagDataDescriptor));
        ushort method = aes ? MethodAes : MethodDeflate;
        ushort versionNeeded = aes ? (ushort)51 : zip64 ? (ushort)45 : (ushort)20;

        byte[] extra = BuildLocalExtra(zip64, aes);
        long offset = _output.Position;
        // 大小一律先写占位:AES 回填,传统加密写在数据描述符里(那时本地头的 CRC 与大小按规范记 0)。
        uint sizePlaceholder = zip64 ? 0xFFFFFFFF : 0;
        byte[] header = LocalHeader(versionNeeded, flags, method, dos, 0, sizePlaceholder, sizePlaceholder, nameBytes, extra);
        await _output.WriteAsync(header, ct);

        (uint crc, long size, long compressed) = aes
            ? await WriteAesDataAsync(content, ct)
            : await WriteZipCryptoDataAsync(content, dos, ct);

        if (!zip64 && (size > uint.MaxValue - 1 || compressed > uint.MaxValue - 1))
        {
            throw new IOException($"'{name}' grew past 4 GB while it was being compressed.");
        }

        if (aes)
        {
            long end = _output.Position;
            if (zip64)
            {
                // Zip64 扩展字段紧跟在名字后面:头 4 字节(id + 长度)之后依次是原始大小、压缩后大小。
                _output.Position = offset + 30 + nameBytes.Length + 4;
                byte[] sizes = new byte[16];
                BinaryPrimitives.WriteInt64LittleEndian(sizes, size);
                BinaryPrimitives.WriteInt64LittleEndian(sizes.AsSpan(8), compressed);
                await _output.WriteAsync(sizes, ct);
            }
            else
            {
                _output.Position = offset + 18;
                byte[] sizes = new byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(sizes, (uint)compressed);
                BinaryPrimitives.WriteUInt32LittleEndian(sizes.AsSpan(4), (uint)size);
                await _output.WriteAsync(sizes, ct);
            }
            _output.Position = end;
        }
        else
        {
            byte[] descriptor = new byte[zip64 ? 24 : 16];
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor, DataDescriptorSignature);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(4), crc);
            if (zip64)
            {
                BinaryPrimitives.WriteInt64LittleEndian(descriptor.AsSpan(8), compressed);
                BinaryPrimitives.WriteInt64LittleEndian(descriptor.AsSpan(16), size);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(8), (uint)compressed);
                BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(12), (uint)size);
            }
            await _output.WriteAsync(descriptor, ct);
        }

        _entries.Add(new CentralRecord(nameBytes, versionNeeded, flags, method, dos, crc, compressed, size, offset, externalAttributes, aes));
    }

    /// <summary>写中央目录与结束记录。之后不能再加条目。</summary>
    public async Task FinishAsync(CancellationToken ct)
    {
        long centralStart = _output.Position;
        foreach (CentralRecord entry in _entries)
        {
            await _output.WriteAsync(CentralHeader(entry), ct);
        }
        long centralSize = _output.Position - centralStart;
        long count = _entries.Count;
        bool zip64 = count >= 0xFFFF || centralStart >= 0xFFFFFFFF || centralSize >= 0xFFFFFFFF;
        if (zip64)
        {
            long zip64EndOffset = _output.Position;
            byte[] end64 = new byte[56];
            BinaryPrimitives.WriteUInt32LittleEndian(end64, Zip64EndSignature);
            BinaryPrimitives.WriteInt64LittleEndian(end64.AsSpan(4), 44);
            BinaryPrimitives.WriteUInt16LittleEndian(end64.AsSpan(12), VersionMadeBy());
            BinaryPrimitives.WriteUInt16LittleEndian(end64.AsSpan(14), 45);
            BinaryPrimitives.WriteInt64LittleEndian(end64.AsSpan(24), count);
            BinaryPrimitives.WriteInt64LittleEndian(end64.AsSpan(32), count);
            BinaryPrimitives.WriteInt64LittleEndian(end64.AsSpan(40), centralSize);
            BinaryPrimitives.WriteInt64LittleEndian(end64.AsSpan(48), centralStart);
            await _output.WriteAsync(end64, ct);

            byte[] locator = new byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(locator, Zip64LocatorSignature);
            BinaryPrimitives.WriteInt64LittleEndian(locator.AsSpan(8), zip64EndOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(locator.AsSpan(16), 1);
            await _output.WriteAsync(locator, ct);
        }

        byte[] end = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(end, EndSignature);
        ushort shortCount = zip64 ? (ushort)0xFFFF : (ushort)count;
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(8), shortCount);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(10), shortCount);
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(12), zip64 ? 0xFFFFFFFF : (uint)centralSize);
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(16), zip64 ? 0xFFFFFFFF : (uint)centralStart);
        await _output.WriteAsync(end, ct);
        await _output.FlushAsync(ct);
    }

    // ── 数据 ─────────────────────────────────────────────

    private async Task<(uint Crc, long Size, long Compressed)> WriteAesDataAsync(Stream content, CancellationToken ct)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(WinZipAesCipher.SaltLength(WinZipAesCipher.Strength256));
        using var cipher = WinZipAesCipher.Create(_password, salt, WinZipAesCipher.Strength256, out byte[] verifier);
        await _output.WriteAsync(salt, ct);
        await _output.WriteAsync(verifier, ct);
        (_, long size, long written) = await DeflateAndEncryptAsync(content, cipher.Encrypt, computeCrc: false, ct);
        byte[] auth = cipher.AuthCode();
        await _output.WriteAsync(auth, ct);
        long compressed = salt.Length + verifier.Length + written + auth.Length;
        // AE-2:CRC 字段记 0。
        return (0, size, compressed);
    }

    private async Task<(uint Crc, long Size, long Compressed)> WriteZipCryptoDataAsync(Stream content, uint dosDateTime, CancellationToken ct)
    {
        var cipher = new ZipCryptoCipher(_password);
        byte[] header = RandomNumberGenerator.GetBytes(ZipCryptoCipher.HeaderLength);
        // 用数据描述符时,校验字节是 DOS 时间(低 16 位)的高字节。
        header[^1] = (byte)((dosDateTime >> 8) & 0xFF);
        cipher.Encrypt(header);
        await _output.WriteAsync(header, ct);
        (uint crc, long size, long written) = await DeflateAndEncryptAsync(content, cipher.Encrypt, computeCrc: true, ct);
        return (crc, size, header.Length + written);
    }

    /// <summary>
    /// 读完内容,用 .NET 11 的 <see cref="DeflateEncoder" />(原始 deflate,即 zip 的方法 8)按块压缩,压出来的块就地加密后写出。
    /// 一块输入、一块输出两个租来的缓冲区走到底,不再套 <c>DeflateStream</c> → 加密流 → 文件三层流,也不为加密再复制一遍。
    /// 需要时边读边算 CRC。返回 (CRC, 原始大小, 写出的密文字节数)。
    /// </summary>
    private async Task<(uint Crc, long Size, long Written)> DeflateAndEncryptAsync(Stream content, ByteTransform encrypt, bool computeCrc, CancellationToken ct)
    {
        uint crc = 0;
        long size = 0;
        long written = 0;
        byte[] input = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        byte[] output = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            using var encoder = new DeflateEncoder(new ZLibCompressionOptions { CompressionLevel = DeflateLevel });
            bool final = false;
            while (!final)
            {
                int read = await content.ReadAsync(input, ct);
                final = read == 0;
                if (computeCrc)
                {
                    crc = Crc32.Update(crc, input.AsSpan(0, read));
                }
                size += read;
                int consumed = 0;
                while (true)
                {
                    // 压缩与加密都在同步的辅助方法里做:Span 不跨 await。
                    (OperationStatus status, int used, int produced) = DeflateBlock(encoder, input, consumed, read, output, final, encrypt);
                    consumed += used;
                    if (produced > 0)
                    {
                        await _output.WriteAsync(output.AsMemory(0, produced), ct);
                        written += produced;
                    }
                    if (status == OperationStatus.DestinationTooSmall)
                    {
                        continue;
                    }
                    if (status == OperationStatus.InvalidData)
                    {
                        throw new InvalidDataException("Deflate compression failed.");
                    }
                    // Done / NeedMoreData:这一块的输入都交给编码器了(最后一块时已全部写完)。
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(input);
            ArrayPool<byte>.Shared.Return(output);
        }
        return (crc, size, written);
    }

    private static (OperationStatus Status, int Consumed, int Written) DeflateBlock(
        DeflateEncoder encoder, byte[] input, int start, int end, byte[] output, bool final, ByteTransform encrypt)
    {
        OperationStatus status = encoder.Compress(input.AsSpan(start, end - start), output, out int consumed, out int written, final);
        encrypt(output.AsSpan(0, written));
        return (status, consumed, written);
    }

    // ── 头部 ─────────────────────────────────────────────

    private static byte[] NameBytes(string name, out ushort utf8Flag)
    {
        utf8Flag = Ascii.IsValid(name) ? (ushort)0 : FlagUtf8;
        byte[] bytes = Encoding.UTF8.GetBytes(name);
        if (bytes.Length > ushort.MaxValue)
        {
            throw new PathTooLongException($"Entry name is too long for zip: {name}");
        }
        return bytes;
    }

    private static byte[] BuildLocalExtra(bool zip64, bool aes)
    {
        int length = (zip64 ? 20 : 0) + (aes ? 11 : 0);
        byte[] extra = new byte[length];
        int at = 0;
        if (zip64)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(extra, 0x0001);
            BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(2), 16);
            at = 20;
        }
        if (aes)
        {
            WriteAesExtra(extra.AsSpan(at));
        }
        return extra;
    }

    /// <summary>AES 扩展字段:id 0x9901,长度 7,版本 2(AE-2),厂商 "AE",强度 3(256 位),实际压缩方法 deflate。</summary>
    private static void WriteAesExtra(Span<byte> target)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(target, 0x9901);
        BinaryPrimitives.WriteUInt16LittleEndian(target[2..], 7);
        BinaryPrimitives.WriteUInt16LittleEndian(target[4..], 2);
        target[6] = (byte)'A';
        target[7] = (byte)'E';
        target[8] = WinZipAesCipher.Strength256;
        BinaryPrimitives.WriteUInt16LittleEndian(target[9..], MethodDeflate);
    }

    private static byte[] LocalHeader(ushort versionNeeded, ushort flags, ushort method, uint dos, uint crc, uint compressed, uint size, byte[] name, byte[] extra)
    {
        byte[] header = new byte[30 + name.Length + extra.Length];
        Span<byte> h = header;
        BinaryPrimitives.WriteUInt32LittleEndian(h, LocalHeaderSignature);
        BinaryPrimitives.WriteUInt16LittleEndian(h[4..], versionNeeded);
        BinaryPrimitives.WriteUInt16LittleEndian(h[6..], flags);
        BinaryPrimitives.WriteUInt16LittleEndian(h[8..], method);
        BinaryPrimitives.WriteUInt32LittleEndian(h[10..], dos);
        BinaryPrimitives.WriteUInt32LittleEndian(h[14..], crc);
        BinaryPrimitives.WriteUInt32LittleEndian(h[18..], compressed);
        BinaryPrimitives.WriteUInt32LittleEndian(h[22..], size);
        BinaryPrimitives.WriteUInt16LittleEndian(h[26..], (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(h[28..], (ushort)extra.Length);
        name.CopyTo(h[30..]);
        extra.CopyTo(h[(30 + name.Length)..]);
        return header;
    }

    private byte[] CentralHeader(CentralRecord entry)
    {
        bool sizeOverflow = entry.Size >= 0xFFFFFFFF;
        bool compressedOverflow = entry.CompressedSize >= 0xFFFFFFFF;
        bool offsetOverflow = entry.LocalHeaderOffset >= 0xFFFFFFFF;
        int zip64Length = (sizeOverflow ? 8 : 0) + (compressedOverflow ? 8 : 0) + (offsetOverflow ? 8 : 0);
        int extraLength = (zip64Length > 0 ? 4 + zip64Length : 0) + (entry.Aes ? 11 : 0);
        ushort versionNeeded = zip64Length > 0 ? Math.Max(entry.VersionNeeded, (ushort)45) : entry.VersionNeeded;

        byte[] header = new byte[46 + entry.Name.Length + extraLength];
        Span<byte> h = header;
        BinaryPrimitives.WriteUInt32LittleEndian(h, CentralHeaderSignature);
        BinaryPrimitives.WriteUInt16LittleEndian(h[4..], VersionMadeBy());
        BinaryPrimitives.WriteUInt16LittleEndian(h[6..], versionNeeded);
        BinaryPrimitives.WriteUInt16LittleEndian(h[8..], entry.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(h[10..], entry.Method);
        BinaryPrimitives.WriteUInt32LittleEndian(h[12..], entry.DosDateTime);
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], entry.Crc);
        BinaryPrimitives.WriteUInt32LittleEndian(h[20..], compressedOverflow ? 0xFFFFFFFF : (uint)entry.CompressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(h[24..], sizeOverflow ? 0xFFFFFFFF : (uint)entry.Size);
        BinaryPrimitives.WriteUInt16LittleEndian(h[28..], (ushort)entry.Name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(h[30..], (ushort)extraLength);
        // 32 注释长度、34 起始磁盘、36 内部属性:都是 0。
        BinaryPrimitives.WriteUInt32LittleEndian(h[38..], entry.ExternalAttributes);
        BinaryPrimitives.WriteUInt32LittleEndian(h[42..], offsetOverflow ? 0xFFFFFFFF : (uint)entry.LocalHeaderOffset);
        entry.Name.CopyTo(h[46..]);
        Span<byte> extra = h[(46 + entry.Name.Length)..];
        if (zip64Length > 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(extra, 0x0001);
            BinaryPrimitives.WriteUInt16LittleEndian(extra[2..], (ushort)zip64Length);
            int at = 4;
            // 顺序是规范定的:原始大小、压缩后大小、本地头偏移,只写溢出的那几个。
            if (sizeOverflow)
            {
                BinaryPrimitives.WriteInt64LittleEndian(extra[at..], entry.Size);
                at += 8;
            }
            if (compressedOverflow)
            {
                BinaryPrimitives.WriteInt64LittleEndian(extra[at..], entry.CompressedSize);
                at += 8;
            }
            if (offsetOverflow)
            {
                BinaryPrimitives.WriteInt64LittleEndian(extra[at..], entry.LocalHeaderOffset);
            }
            extra = extra[(4 + zip64Length)..];
        }
        if (entry.Aes)
        {
            WriteAesExtra(extra);
        }
        return header;
    }

    /// <summary>「创建者」:高字节是系统(0 = MS-DOS/Windows,3 = Unix),低字节是规范版本 6.3。</summary>
    private ushort VersionMadeBy() => (ushort)(((_unixHost ? 3 : 0) << 8) | 63);

    /// <summary>DOS 日期时间(本地时间,2 秒精度,1980–2107;越界的夹到边上)。高 16 位日期、低 16 位时间。</summary>
    internal static uint ToDosDateTime(DateTime value)
    {
        DateTime local = value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;
        if (local.Year < 1980)
        {
            local = new DateTime(1980, 1, 1, 0, 0, 0);
        }
        else if (local.Year > 2107)
        {
            local = new DateTime(2107, 12, 31, 23, 59, 58);
        }
        uint date = (uint)(((local.Year - 1980) << 9) | (local.Month << 5) | local.Day);
        uint time = (uint)((local.Hour << 11) | (local.Minute << 5) | (local.Second / 2));
        return (date << 16) | time;
    }
}
