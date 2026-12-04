using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace VelaShell.Core.Archives;

/// <summary>密码不对(口令校验值、校验字节或解出来的 CRC 对不上)。</summary>
internal sealed class ArchiveWrongPasswordException() : Exception("The password is incorrect.");

/// <summary>
/// 读加密 zip。<see cref="ZipArchive" /> 遇到加密条目只会报「需要密码」,这里自己读中央目录、按条目解密。
/// 只在包里有加密条目时用;不加密的包仍走 <see cref="ZipArchive" />。
/// </summary>
/// <remarks>
/// 认得:传统加密(校验字节按标志位 3 取 CRC 或时间的高字节)、WinZip AES(AE-1 / AE-2,128 / 192 / 256 位)、Zip64、数据描述符;
/// 压缩方法 stored / deflate。别的方法(bzip2、LZMA、deflate64…)与强加密(标志位 6)打开时报 <see cref="NotSupportedException" />,
/// 由调用方记进跳过。条目按顺序处理:一次只开一个条目,读完再开下一个(共用一个文件流)。
/// </remarks>
internal sealed class EncryptedZipReader : IAsyncDisposable
{
    private const uint LocalHeaderSignature = 0x04034B50;
    private const uint CentralHeaderSignature = 0x02014B50;
    private const uint EndSignature = 0x06054B50;
    private const uint Zip64EndSignature = 0x06064B50;
    private const uint Zip64LocatorSignature = 0x07064B50;

    private readonly FileStream _file;

    private EncryptedZipReader(FileStream file, IReadOnlyList<Entry> entries)
    {
        _file = file;
        Entries = entries;
    }

    /// <summary>中央目录里的一个条目。</summary>
    internal sealed record Entry(
        string FullName,
        ushort Flags,
        ushort Method,
        uint DosDateTime,
        uint Crc,
        long CompressedSize,
        long Size,
        long LocalHeaderOffset,
        uint ExternalAttributes,
        int AesStrength,
        ushort AesVersion,
        ushort AesMethod)
    {
        public bool IsEncrypted => (Flags & 0x0001) != 0;

        public bool IsAes => Method == 99;

        /// <summary>修改时间(本地时间);DOS 时间不合法时取 1980-01-01。</summary>
        public DateTime LastWriteTime
        {
            get
            {
                int date = (int)(DosDateTime >> 16);
                int time = (int)(DosDateTime & 0xFFFF);
                try
                {
                    return new DateTime(1980 + (date >> 9), (date >> 5) & 0xF, date & 0x1F, time >> 11, (time >> 5) & 0x3F, (time & 0x1F) * 2, DateTimeKind.Local);
                }
                catch (ArgumentOutOfRangeException)
                {
                    return new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Local);
                }
            }
        }
    }

    /// <summary>中央目录里的全部条目(按出现顺序)。</summary>
    public IReadOnlyList<Entry> Entries { get; }

    /// <summary>打开并读中央目录。</summary>
    /// <param name="path">压缩包。</param>
    /// <param name="nameFallback">没打 UTF-8 标志、又不是合法 UTF-8 的名字按什么编码读。</param>
    /// <param name="ct">取消。</param>
    public static async Task<EncryptedZipReader> OpenAsync(string path, Encoding nameFallback, CancellationToken ct)
    {
        var file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            Options = FileOptions.Asynchronous,
            BufferSize = 81920,
        });
        try
        {
            (long centralOffset, long centralSize, long count) = await LocateCentralDirectoryAsync(file, ct);
            if (centralSize > int.MaxValue || centralOffset + centralSize > file.Length)
            {
                throw new InvalidDataException("The zip central directory is damaged.");
            }
            byte[] central = new byte[centralSize];
            file.Position = centralOffset;
            await file.ReadExactlyAsync(central, ct);
            return new EncryptedZipReader(file, ParseCentralDirectory(central, count, nameFallback));
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// 动手之前先核对密码:找第一个加密条目比口令校验值(AES,误判 1/65536);传统加密只有 1 字节校验(误判 1/256),
    /// 多比几个条目。对不上抛 <see cref="ArchiveWrongPasswordException" />。
    /// </summary>
    public async Task VerifyPasswordAsync(byte[] password, CancellationToken ct)
    {
        int checkedZipCrypto = 0;
        foreach (Entry entry in Entries)
        {
            if (!entry.IsEncrypted || (entry.Flags & 0x0040) != 0)
            {
                continue;
            }
            long data = await DataOffsetAsync(entry, ct);
            _file.Position = data;
            if (entry.IsAes)
            {
                int saltLength = WinZipAesCipher.SaltLength(entry.AesStrength);
                if (saltLength == 0)
                {
                    continue;
                }
                byte[] head = new byte[saltLength + WinZipAesCipher.VerifierLength];
                await _file.ReadExactlyAsync(head, ct);
                using var _ = WinZipAesCipher.Create(password, head.AsSpan(0, saltLength), entry.AesStrength, out byte[] verifier);
                if (!CryptographicOperations.FixedTimeEquals(verifier, head.AsSpan(saltLength)))
                {
                    throw new ArchiveWrongPasswordException();
                }
                return;
            }
            byte[] header = new byte[ZipCryptoCipher.HeaderLength];
            await _file.ReadExactlyAsync(header, ct);
            new ZipCryptoCipher(password).Decrypt(header);
            if (header[^1] != ZipCryptoCheckByte(entry))
            {
                throw new ArchiveWrongPasswordException();
            }
            if (++checkedZipCrypto >= 8)
            {
                return;
            }
        }
    }

    /// <summary>
    /// 打开一个条目的内容(解密、解压后的明文)。读到末尾时核对 CRC(传统加密、AE-1、不加密的条目)与认证码(AES),
    /// 对不上抛异常 —— 调用方据此删掉写了一半的文件。
    /// </summary>
    public async Task<Stream> OpenEntryAsync(Entry entry, byte[]? password, CancellationToken ct)
    {
        if ((entry.Flags & 0x0040) != 0)
        {
            throw new NotSupportedException("Strong encryption (PKWARE SES) is not supported.");
        }
        long data = await DataOffsetAsync(entry, ct);
        _file.Position = data;

        long cipherLength;
        ByteTransform? decrypt = null;
        WinZipAesCipher? aes = null;
        ushort method = entry.Method;
        bool checkCrc = true;
        if (!entry.IsEncrypted)
        {
            cipherLength = entry.CompressedSize;
        }
        else if (password is null)
        {
            throw new ArchivePasswordRequiredException();
        }
        else if (entry.IsAes)
        {
            int saltLength = WinZipAesCipher.SaltLength(entry.AesStrength);
            cipherLength = entry.CompressedSize - saltLength - WinZipAesCipher.VerifierLength - WinZipAesCipher.AuthCodeLength;
            if (saltLength == 0 || cipherLength < 0)
            {
                throw new InvalidDataException("The AES header of the zip entry is damaged.");
            }
            byte[] head = new byte[saltLength + WinZipAesCipher.VerifierLength];
            await _file.ReadExactlyAsync(head, ct);
            aes = WinZipAesCipher.Create(password, head.AsSpan(0, saltLength), entry.AesStrength, out byte[] verifier);
            if (!CryptographicOperations.FixedTimeEquals(verifier, head.AsSpan(saltLength)))
            {
                aes.Dispose();
                throw new ArchiveWrongPasswordException();
            }
            decrypt = aes.Decrypt;
            method = entry.AesMethod;
            // AE-2 不记 CRC(字段是 0),完整性由认证码保证。
            checkCrc = entry.AesVersion == 1;
        }
        else
        {
            if (entry.CompressedSize < ZipCryptoCipher.HeaderLength)
            {
                throw new InvalidDataException("The encryption header of the zip entry is damaged.");
            }
            var zipCrypto = new ZipCryptoCipher(password);
            byte[] header = new byte[ZipCryptoCipher.HeaderLength];
            await _file.ReadExactlyAsync(header, ct);
            zipCrypto.Decrypt(header);
            if (header[^1] != ZipCryptoCheckByte(entry))
            {
                throw new ArchiveWrongPasswordException();
            }
            cipherLength = entry.CompressedSize - ZipCryptoCipher.HeaderLength;
            decrypt = zipCrypto.Decrypt;
        }

        if (method is not (0 or 8))
        {
            aes?.Dispose();
            throw new NotSupportedException($"Zip compression method {method} is not supported.");
        }
        return new EntryReadStream(_file, cipherLength, decrypt, aes, deflate: method == 8, checkCrc ? entry.Crc : null, entry.Size, entry.IsEncrypted && !entry.IsAes);
    }

    public ValueTask DisposeAsync() => _file.DisposeAsync();

    /// <summary>传统加密头最后一字节应有的值:用数据描述符时是 DOS 时间的高字节,否则是 CRC 的高字节。</summary>
    private static byte ZipCryptoCheckByte(Entry entry) =>
        (entry.Flags & 0x0008) != 0 ? (byte)((entry.DosDateTime >> 8) & 0xFF) : (byte)(entry.Crc >> 24);

    /// <summary>条目数据的起点:本地头 30 字节 + 本地头里的名字与扩展字段(可能与中央目录里的长度不同)。</summary>
    private async Task<long> DataOffsetAsync(Entry entry, CancellationToken ct)
    {
        byte[] header = new byte[30];
        _file.Position = entry.LocalHeaderOffset;
        await _file.ReadExactlyAsync(header, ct);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != LocalHeaderSignature)
        {
            throw new InvalidDataException($"The local header of '{entry.FullName}' is damaged.");
        }
        int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26));
        int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28));
        return entry.LocalHeaderOffset + 30 + nameLength + extraLength;
    }

    private static async Task<(long Offset, long Size, long Count)> LocateCentralDirectoryAsync(FileStream file, CancellationToken ct)
    {
        // 结束记录 22 字节,后面最多跟 65535 字节注释。
        int tailLength = (int)Math.Min(file.Length, 22 + ushort.MaxValue);
        byte[] tail = new byte[tailLength];
        file.Position = file.Length - tailLength;
        await file.ReadExactlyAsync(tail, ct);
        int end = FindEndRecord(tail);
        if (end < 0)
        {
            throw new InvalidDataException("Not a zip file (no end of central directory record).");
        }
        long count = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 10));
        long size = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 12));
        long offset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 16));

        long endPosition = file.Length - tailLength + end;
        if (endPosition >= 20)
        {
            byte[] locator = new byte[20];
            file.Position = endPosition - 20;
            await file.ReadExactlyAsync(locator, ct);
            if (BinaryPrimitives.ReadUInt32LittleEndian(locator) == Zip64LocatorSignature)
            {
                long zip64End = BinaryPrimitives.ReadInt64LittleEndian(locator.AsSpan(8));
                byte[] record = new byte[56];
                if (zip64End >= 0 && zip64End + record.Length <= file.Length)
                {
                    file.Position = zip64End;
                    await file.ReadExactlyAsync(record, ct);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(record) == Zip64EndSignature)
                    {
                        count = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(32));
                        size = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(40));
                        offset = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(48));
                    }
                }
            }
        }
        if (offset < 0 || size < 0 || count < 0)
        {
            throw new InvalidDataException("The zip central directory is damaged.");
        }
        return (offset, size, count);
    }

    private static int FindEndRecord(byte[] tail)
    {
        for (int i = tail.Length - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == EndSignature)
            {
                return i;
            }
        }
        return -1;
    }

    private static List<Entry> ParseCentralDirectory(byte[] central, long declaredCount, Encoding nameFallback)
    {
        var raw = new List<(byte[] Name, Entry Entry)>((int)Math.Min(declaredCount, 1 << 16));
        int at = 0;
        ReadOnlySpan<byte> data = central;
        while (at + 46 <= data.Length && BinaryPrimitives.ReadUInt32LittleEndian(data[at..]) == CentralHeaderSignature)
        {
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(data[(at + 8)..]);
            ushort method = BinaryPrimitives.ReadUInt16LittleEndian(data[(at + 10)..]);
            uint dos = BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 12)..]);
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 16)..]);
            long compressed = BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 20)..]);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 24)..]);
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(data[(at + 28)..]);
            int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(data[(at + 30)..]);
            int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(data[(at + 32)..]);
            uint external = BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 38)..]);
            long offset = BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 42)..]);
            int next = at + 46 + nameLength + extraLength + commentLength;
            if (next > data.Length)
            {
                throw new InvalidDataException("The zip central directory is damaged.");
            }
            byte[] name = data.Slice(at + 46, nameLength).ToArray();
            ReadOnlySpan<byte> extra = data.Slice(at + 46 + nameLength, extraLength);
            int aesStrength = 0;
            ushort aesVersion = 0;
            ushort aesMethod = 0;
            while (extra.Length >= 4)
            {
                ushort id = BinaryPrimitives.ReadUInt16LittleEndian(extra);
                int length = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]), extra.Length - 4);
                ReadOnlySpan<byte> field = extra.Slice(4, length);
                if (id == 0x0001)
                {
                    // 只有在中央目录里记成全 1 的字段才出现在这里,顺序固定。
                    int f = 0;
                    if (size == 0xFFFFFFFF && f + 8 <= field.Length)
                    {
                        size = BinaryPrimitives.ReadInt64LittleEndian(field[f..]);
                        f += 8;
                    }
                    if (compressed == 0xFFFFFFFF && f + 8 <= field.Length)
                    {
                        compressed = BinaryPrimitives.ReadInt64LittleEndian(field[f..]);
                        f += 8;
                    }
                    if (offset == 0xFFFFFFFF && f + 8 <= field.Length)
                    {
                        offset = BinaryPrimitives.ReadInt64LittleEndian(field[f..]);
                    }
                }
                else if (id == 0x9901 && field.Length >= 7)
                {
                    aesVersion = BinaryPrimitives.ReadUInt16LittleEndian(field);
                    aesStrength = field[4];
                    aesMethod = BinaryPrimitives.ReadUInt16LittleEndian(field[5..]);
                }
                extra = extra[(4 + length)..];
            }
            raw.Add((name, new Entry(string.Empty, flags, method, dos, crc, compressed, size, offset, external, aesStrength, aesVersion, aesMethod)));
            at = next;
        }

        // 名字的编码:打了 UTF-8 标志的按 UTF-8;其余全是合法 UTF-8 就按 UTF-8(Linux 的 Info-ZIP),否则按系统 OEM 代码页(资源管理器)。
        Encoding unflagged = LocalArchive.ChooseZipNameEncoding(
            raw.Where(static r => (r.Entry.Flags & 0x0800) == 0).Select(static r => Encoding.Latin1.GetString(r.Name)),
            nameFallback);
        var entries = new List<Entry>(raw.Count);
        foreach ((byte[] name, Entry entry) in raw)
        {
            Encoding encoding = (entry.Flags & 0x0800) != 0 ? Encoding.UTF8 : unflagged;
            entries.Add(entry with { FullName = encoding.GetString(name) });
        }
        return entries;
    }

    /// <summary>
    /// 条目的明文流:从文件读密文、就地解密,deflate 条目再用 .NET 11 的 <see cref="DeflateDecoder" /> 解压进调用方的缓冲区 ——
    /// 只有一块租来的输入缓冲区,不再套「截取 + 解密流 → <c>DeflateStream</c>」两层。
    /// 解压结束时把剩下的密文读完(AES 的认证码覆盖全部密文),核对认证码、CRC 与长度。
    /// 传统加密的 CRC 对不上、或解出来不是合法的 deflate 数据,多半是密码错(校验字节有 1/256 的误判),报 <see cref="ArchiveWrongPasswordException" />。
    /// </summary>
    private sealed class EntryReadStream(FileStream file, long cipherLength, ByteTransform? decrypt, WinZipAesCipher? aes, bool deflate, uint? expectedCrc, long expectedLength, bool zipCrypto) : Stream
    {
        private const int InputBufferSize = 64 * 1024;
        private readonly DeflateDecoder? _decoder = deflate ? new DeflateDecoder() : null;
        private byte[]? _input = ArrayPool<byte>.Shared.Rent(InputBufferSize);
        private int _start;
        private int _end;
        private uint _crc;
        private long _length;
        private bool _finished;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_input is null, this);
            if (_finished || buffer.Length == 0)
            {
                return 0;
            }
            while (true)
            {
                if (_start == _end && cipherLength > 0)
                {
                    await FillAsync(cancellationToken);
                }
                int produced;
                if (_decoder is null)
                {
                    // 不压缩(方法 0):解密后的就是明文。
                    produced = Math.Min(buffer.Length, _end - _start);
                    _input.AsMemory(_start, produced).CopyTo(buffer);
                    _start += produced;
                    if (produced == 0)
                    {
                        await FinishAsync(cancellationToken);
                        return 0;
                    }
                }
                else
                {
                    OperationStatus status = Inflate(buffer.Span, out produced);
                    if (status == OperationStatus.InvalidData)
                    {
                        throw zipCrypto ? new ArchiveWrongPasswordException() : new InvalidDataException("The zip entry is damaged (invalid deflate data).");
                    }
                    if (produced == 0)
                    {
                        if (status == OperationStatus.Done)
                        {
                            await FinishAsync(cancellationToken);
                            return 0;
                        }
                        if (_start == _end && cipherLength == 0)
                        {
                            throw zipCrypto ? new ArchiveWrongPasswordException() : new InvalidDataException("The zip entry is truncated.");
                        }
                        // NeedMoreData:再读一块密文。
                        continue;
                    }
                }
                _crc = Crc32.Update(_crc, buffer.Span[..produced]);
                _length += produced;
                return produced;
            }
        }

        private OperationStatus Inflate(Span<byte> destination, out int written)
        {
            OperationStatus status = _decoder!.Decompress(_input.AsSpan(_start, _end - _start), destination, out int consumed, out written);
            _start += consumed;
            return status;
        }

        /// <summary>读一块密文进输入缓冲区(没用完的挪到开头)、就地解密。</summary>
        private async Task FillAsync(CancellationToken ct)
        {
            int kept = _end - _start;
            if (kept > 0 && _start > 0)
            {
                _input.AsSpan(_start, kept).CopyTo(_input);
            }
            _start = 0;
            _end = kept;
            int want = (int)Math.Min(_input!.Length - kept, cipherLength);
            int read = await file.ReadAsync(_input.AsMemory(kept, want), ct);
            if (read == 0)
            {
                throw new EndOfStreamException("The zip entry is truncated.");
            }
            decrypt?.Invoke(_input.AsSpan(kept, read));
            cipherLength -= read;
            _end = kept + read;
        }

        /// <summary>解压结束:读完剩下的密文(认证码要覆盖它们),核对认证码、CRC 与长度。</summary>
        private async Task FinishAsync(CancellationToken ct)
        {
            _finished = true;
            while (cipherLength > 0)
            {
                _start = _end;
                await FillAsync(ct);
            }
            if (aes is not null)
            {
                byte[] stored = new byte[WinZipAesCipher.AuthCodeLength];
                await file.ReadExactlyAsync(stored, ct);
                if (!CryptographicOperations.FixedTimeEquals(stored, aes.AuthCode()))
                {
                    throw new InvalidDataException("The zip entry failed its AES authentication check (damaged data).");
                }
            }
            if ((expectedCrc is { } crc && crc != _crc) || _length != expectedLength)
            {
                if (zipCrypto)
                {
                    throw new ArchiveWrongPasswordException();
                }
                throw new InvalidDataException("The zip entry is damaged (CRC or length mismatch).");
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && _input is { } input)
            {
                _input = null;
                ArrayPool<byte>.Shared.Return(input);
                _decoder?.Dispose();
                aes?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
