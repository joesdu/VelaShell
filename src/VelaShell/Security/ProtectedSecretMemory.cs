using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using VelaShell.Core.Ssh;

namespace VelaShell.Security;

/// <summary>
/// 页对齐的非托管敏感内存页：脱离 .NET GC 堆（无压缩残影），尽可能锁入物理内存防止落入交换分区（<c>VirtualLock</c> / <c>mlock</c>），
/// 并在 Linux 上标记 <c>MADV_DONTDUMP</c> 以从核心转储（coredump / gcore）中剔除。
/// </summary>
internal sealed unsafe partial class NativeSecretPage : IDisposable
{
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;
    private const int MadvDontDump = 16;

    private nint _ptr;
    private readonly int _capacity;
    private readonly int _logicalLength;
    private readonly bool _usedVirtualAlloc;
    private readonly bool _isPageLocked;
    private readonly bool _isDumpExcluded;

    public NativeSecretPage(int requiredBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requiredBytes);
        int pageSize = Math.Max(4096, Environment.SystemPageSize);
        _logicalLength = requiredBytes;
        _capacity = ((requiredBytes + pageSize - 1) / pageSize) * pageSize;

        if (OperatingSystem.IsWindows())
        {
            nint allocated = VirtualAlloc(0, (nuint)_capacity, MemCommit | MemReserve, PageReadWrite);
            if (allocated != 0)
            {
                _ptr = allocated;
                _usedVirtualAlloc = true;
                _isPageLocked = VirtualLock(_ptr, (nuint)_capacity);
                return;
            }
        }

        void* aligned = NativeMemory.AlignedAlloc((nuint)_capacity, (nuint)pageSize);
        CryptographicOperations.ZeroMemory(new Span<byte>(aligned, _capacity));
        _ptr = (nint)aligned;

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                _isPageLocked = MLock(_ptr, (nuint)_capacity) == 0;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _isPageLocked = false;
            }

            if (OperatingSystem.IsLinux())
            {
                try
                {
                    _isDumpExcluded = MAdvise(_ptr, (nuint)_capacity, MadvDontDump) == 0;
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    _isDumpExcluded = false;
                }
            }
        }
    }

    ~NativeSecretPage() => ReleaseCore();

    public int LogicalLength => _logicalLength;

    public int Capacity => _capacity;

    public bool IsPageLocked => _isPageLocked;

    public bool IsDumpExcluded => _isDumpExcluded;

    public bool IsDisposed => Volatile.Read(ref _ptr) == 0;

    public Span<byte> AsSpan()
    {
        nint ptr = Volatile.Read(ref _ptr);
        ObjectDisposedException.ThrowIf(ptr == 0, this);
        return new Span<byte>((void*)ptr, _logicalLength);
    }

    public Span<byte> AsFullPageSpan()
    {
        nint ptr = Volatile.Read(ref _ptr);
        ObjectDisposedException.ThrowIf(ptr == 0, this);
        return new Span<byte>((void*)ptr, _capacity);
    }

    public void Dispose()
    {
        ReleaseCore();
        GC.SuppressFinalize(this);
    }

    private void ReleaseCore()
    {
        nint ptr = Interlocked.Exchange(ref _ptr, 0);
        if (ptr == 0)
        {
            return;
        }

        CryptographicOperations.ZeroMemory(new Span<byte>((void*)ptr, _capacity));

        if (_usedVirtualAlloc && OperatingSystem.IsWindows())
        {
            if (_isPageLocked)
            {
                _ = VirtualUnlock(ptr, (nuint)_capacity);
            }
            _ = VirtualFree(ptr, 0, MemRelease);
            return;
        }

        if (_isPageLocked && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            try { _ = MUnlock(ptr, (nuint)_capacity); } catch { /* 进程退出收尾忽略。 */ }
        }
        NativeMemory.AlignedFree((void*)ptr);
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", EntryPoint = "VirtualAlloc", SetLastError = true)]
    private static partial nint VirtualAlloc(nint lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", EntryPoint = "VirtualFree", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualFree(nint lpAddress, nuint dwSize, uint dwFreeType);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", EntryPoint = "VirtualLock", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualLock(nint lpAddress, nuint dwSize);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", EntryPoint = "VirtualUnlock", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualUnlock(nint lpAddress, nuint dwSize);

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    [LibraryImport("libc", EntryPoint = "mlock", SetLastError = true)]
    private static partial int MLock(nint addr, nuint len);

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    [LibraryImport("libc", EntryPoint = "munlock", SetLastError = true)]
    private static partial int MUnlock(nint addr, nuint len);

    [SupportedOSPlatform("linux")]
    [LibraryImport("libc", EntryPoint = "madvise", SetLastError = true)]
    private static partial int MAdvise(nint addr, nuint len, int advice);
}

/// <summary>
/// 封装在独立非托管锁定内存页中的单条加密票据密文块。
/// </summary>
internal sealed class SealedSecretBlob : IDisposable
{
    private readonly NativeSecretPage _page;

    internal SealedSecretBlob(NativeSecretPage page, bool isOsKernelSealed)
    {
        _page = page;
        IsOsKernelSealed = isOsKernelSealed;
    }

    public int SealedLength => _page.LogicalLength;

    public bool IsPageLocked => _page.IsPageLocked;

    public bool IsDumpExcluded => _page.IsDumpExcluded;

    public bool IsOsKernelSealed { get; }

    internal ReadOnlySpan<byte> AsReadOnlySpan() => _page.AsSpan();

    public void Dispose() => _page.Dispose();
}

/// <summary>
/// 双层内存机密保险库：
/// <list type="number">
///   <item>所有密钥分片与密文均驻留在非托管页锁定内存（脱离 GC 堆，防 <c>pagefile.sys</c> / <c>swap</c> 落盘，Linux 排除 coredump）。</item>
///   <item>主密钥拆分为两页物理隔离的 256-bit 随机异或分片（<c>K = ShareA ⊕ ShareB</c>），仅在加解密微秒窗口内在栈上瞬时合成并立即清零。</item>
///   <item>在 Windows 上同时调用内核态 <c>CryptProtectMemory(SAME_PROCESS)</c> 对密钥分片与密文块做二次封装，使解密根密钥驻留在操作系统内核（<c>ksecdd.sys</c>）而非本进程虚拟地址空间——离线转储整个进程内存（MiniDump / 任务管理器转储）亦无法解出明文。</item>
///   <item>明文内部按 64 字节粒度随机填充后再做绑定连接上下文 AAD 的 AES-256-GCM 认证加密，隐藏短口令真实长度并阻止跨连接替换。</item>
/// </list>
/// </summary>
internal sealed unsafe partial class ProtectedSecretVault : IDisposable
{
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int LengthPrefixBytes = sizeof(ushort);
    private const int InnerBlockMultiple = 64;
    private const int CryptProtectBlockSize = 16;
    private const uint CryptProtectSameProcess = 0x00;
    private const int MaxPlaintextBytes = 4096 * 4;

    private readonly NativeSecretPage _shareA;
    private readonly NativeSecretPage _shareB;
    private readonly bool _shareAKernelSealed;
    private readonly bool _shareBKernelSealed;
    private bool _disposed;

    public ProtectedSecretVault()
    {
        _shareA = new NativeSecretPage(KeyLength);
        _shareB = new NativeSecretPage(KeyLength);
        RandomNumberGenerator.Fill(_shareA.AsSpan());
        RandomNumberGenerator.Fill(_shareB.AsSpan());
        _shareAKernelSealed = TryKernelProtectInPlace(_shareA.AsSpan());
        _shareBKernelSealed = TryKernelProtectInPlace(_shareB.AsSpan());
    }

    public bool IsKernelProtectionActive => _shareAKernelSealed && _shareBKernelSealed;

    public SealedSecretBlob Seal(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (plaintext.Length > MaxPlaintextBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(plaintext), "Secret exceeds maximum supported byte length.");
        }

        int paddedInnerLen = ((LengthPrefixBytes + plaintext.Length + InnerBlockMultiple - 1) / InnerBlockMultiple) * InnerBlockMultiple;
        int rawEnvelopeLen = NonceLength + TagLength + paddedInnerLen;
        int sealedLen = ((rawEnvelopeLen + CryptProtectBlockSize - 1) / CryptProtectBlockSize) * CryptProtectBlockSize;

        var page = new NativeSecretPage(sealedLen);
        bool succeeded = false;

        byte[]? rentedInner = paddedInnerLen > 256 ? GC.AllocateArray<byte>(paddedInnerLen, pinned: true) : null;
        Span<byte> innerPlain = rentedInner is not null ? rentedInner : stackalloc byte[paddedInnerLen];
        Span<byte> key = stackalloc byte[KeyLength];

        try
        {
            RandomNumberGenerator.Fill(innerPlain);
            BinaryPrimitives.WriteUInt16LittleEndian(innerPlain[..LengthPrefixBytes], (ushort)plaintext.Length);
            plaintext.CopyTo(innerPlain.Slice(LengthPrefixBytes, plaintext.Length));

            Span<byte> envelope = page.AsSpan();
            RandomNumberGenerator.Fill(envelope); // 顺带随机填充尾部对齐块与 12 字节 Nonce

            Span<byte> nonce = envelope[..NonceLength];
            Span<byte> tag = envelope.Slice(NonceLength, TagLength);
            Span<byte> ciphertext = envelope.Slice(NonceLength + TagLength, paddedInnerLen);

            ReconstructKey(key);
            using (var aes = new AesGcm(key, TagLength))
            {
                aes.Encrypt(nonce, innerPlain, ciphertext, tag, associatedData);
            }

            bool kernelSealed = TryKernelProtectInPlace(envelope);
            succeeded = true;
            return new SealedSecretBlob(page, kernelSealed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(innerPlain);
            if (!succeeded)
            {
                page.Dispose();
            }
        }
    }

    public SudoPassword OpenToSudoPassword(SealedSecretBlob blob, ReadOnlySpan<byte> associatedData)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(blob);

        ReadOnlySpan<byte> stored = blob.AsReadOnlySpan();
        int sealedLen = stored.Length;
        if (sealedLen < NonceLength + TagLength + InnerBlockMultiple || sealedLen % CryptProtectBlockSize != 0)
        {
            throw new CryptographicException("Invalid sealed secret envelope size.");
        }

        byte[]? rentedSealed = sealedLen > 512 ? GC.AllocateArray<byte>(sealedLen, pinned: true) : null;
        Span<byte> workingEnvelope = rentedSealed is not null ? rentedSealed : stackalloc byte[sealedLen];

        // 减去尾部最多 15 字节的 CryptProtectMemory 块对齐补齐，内部密文长度必为 InnerBlockMultiple(64) 的整数倍。
        int maxInner = sealedLen - NonceLength - TagLength;
        int paddedInnerLen = (maxInner / InnerBlockMultiple) * InnerBlockMultiple;
        if (paddedInnerLen < InnerBlockMultiple)
        {
            throw new CryptographicException("Invalid inner ciphertext size.");
        }

        byte[]? rentedPlain = paddedInnerLen > 256 ? GC.AllocateArray<byte>(paddedInnerLen, pinned: true) : null;
        Span<byte> innerPlain = rentedPlain is not null ? rentedPlain : stackalloc byte[paddedInnerLen];
        Span<byte> key = stackalloc byte[KeyLength];

        try
        {
            // 复制到栈/固定临时缓冲上解封，不原地改动驻留内存页，使其在静态内存中始终保持密态。
            stored.CopyTo(workingEnvelope);
            if (blob.IsOsKernelSealed)
            {
                KernelUnprotectInPlace(workingEnvelope);
            }

            ReadOnlySpan<byte> nonce = workingEnvelope[..NonceLength];
            ReadOnlySpan<byte> tag = workingEnvelope.Slice(NonceLength, TagLength);
            ReadOnlySpan<byte> ciphertext = workingEnvelope.Slice(NonceLength + TagLength, paddedInnerLen);

            ReconstructKey(key);
            using (var aes = new AesGcm(key, TagLength))
            {
                aes.Decrypt(nonce, ciphertext, tag, innerPlain, associatedData);
            }

            ushort realLen = BinaryPrimitives.ReadUInt16LittleEndian(innerPlain[..LengthPrefixBytes]);
            if (realLen > paddedInnerLen - LengthPrefixBytes || realLen > MaxPlaintextBytes)
            {
                throw new CryptographicException("Corrupted secret length header.");
            }

            return SudoPassword.FromUtf8(innerPlain.Slice(LengthPrefixBytes, realLen));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(workingEnvelope);
            CryptographicOperations.ZeroMemory(innerPlain);
        }
    }

    internal ReadOnlySpan<byte> PeekRawKeyShareAForTest() => _shareA.AsSpan();

    internal ReadOnlySpan<byte> PeekRawKeyShareBForTest() => _shareB.AsSpan();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _shareA.Dispose();
        _shareB.Dispose();
    }

    private void ReconstructKey(Span<byte> destination)
    {
        Span<byte> tempA = stackalloc byte[KeyLength];
        Span<byte> tempB = stackalloc byte[KeyLength];
        try
        {
            _shareA.AsSpan().CopyTo(tempA);
            _shareB.AsSpan().CopyTo(tempB);
            if (_shareAKernelSealed)
            {
                KernelUnprotectInPlace(tempA);
            }
            if (_shareBKernelSealed)
            {
                KernelUnprotectInPlace(tempB);
            }
            for (int i = 0; i < KeyLength; i++)
            {
                destination[i] = (byte)(tempA[i] ^ tempB[i]);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tempA);
            CryptographicOperations.ZeroMemory(tempB);
        }
    }

    private static bool TryKernelProtectInPlace(Span<byte> blockAlignedBuffer)
    {
        if (!OperatingSystem.IsWindows() || blockAlignedBuffer.IsEmpty || blockAlignedBuffer.Length % CryptProtectBlockSize != 0)
        {
            return false;
        }
        fixed (byte* ptr = blockAlignedBuffer)
        {
            try
            {
                return CryptProtectMemory((nint)ptr, (uint)blockAlignedBuffer.Length, CryptProtectSameProcess);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }
    }

    private static void KernelUnprotectInPlace(Span<byte> blockAlignedBuffer)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new CryptographicException("OS kernel memory protection is unavailable on this platform.");
        }
        fixed (byte* ptr = blockAlignedBuffer)
        {
            if (!CryptUnprotectMemory((nint)ptr, (uint)blockAlignedBuffer.Length, CryptProtectSameProcess))
            {
                throw new CryptographicException("CryptUnprotectMemory failed.");
            }
        }
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("crypt32.dll", EntryPoint = "CryptProtectMemory", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectMemory(nint pDataIn, uint cbDataIn, uint dwFlags);

    [SupportedOSPlatform("windows")]
    [LibraryImport("crypt32.dll", EntryPoint = "CryptUnprotectMemory", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectMemory(nint pDataIn, uint cbDataIn, uint dwFlags);
}
