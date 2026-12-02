using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Data;
using VelaShell.Core.Logging;
using VelaShell.Core.Resources;

namespace VelaShell.Infrastructure.Persistence;

/// <summary>
/// Windows Hello 快速解锁:在 Microsoft Passport 密钥存储提供程序(<c>Microsoft Passport Key Storage Provider</c>,Windows Hello 的 NGC 密钥)
/// 里为当前用户登记一把 RSA-2048 私钥,用它的公钥加密 vault 交来的 32 字节;解锁时用私钥解密 —— 这一步由系统弹 Windows Hello
/// (人脸 / 指纹 / PIN)验证。
/// </summary>
/// <remarks>
/// <para>
/// <b>只在有可用的 TPM 2.0 时提供。</b>Windows Hello 有 TPM 时把私钥放进 TPM(PIN 的试错次数由 TPM 限制),没有时退回软件密钥 ——
/// 那时 PIN 可以拿着磁盘镜像离线穷举(有公开工具),快速解锁就把「猜主密码(Argon2id)」降成「猜几位 PIN」。
/// 没办法逐把核实:Passport 提供程序自己的 <c>Impl Type</c> 是「硬件 | 软件」(0x3),对 Hello 密钥问 <c>Impl Type</c> 回 <c>NTE_NOT_SUPPORTED</c>
/// (2026-12-02 在 Windows 11 真机上实测),所以按「本机有没有 TPM 2.0」(<c>Tbsi_GetDeviceInfo</c>)判断。
/// </para>
/// <para>
/// 加密用的是公钥,不弹框;创建密钥(<c>NCryptFinalizeKey</c>)与解密(<c>NCryptDecrypt</c>)各弹一次。
/// 密文(256 字节)存进 KDF 头的 <c>quick-unlock-blob</c>:不是机密,没有这把 Hello 私钥解不开。
/// </para>
/// <para>
/// 密钥名按 NGC 的约定写成 <c>&lt;用户 SID&gt;//VelaShell/QuickUnlock/&lt;编号&gt;</c>。重置 Windows Hello 的 PIN、清 TPM、换账户之后
/// 这把私钥就没了(<c>NTE_BAD_KEYSET</c> 等),如实报「不在了」,上层提示改用主密码 —— 主密码那一条始终都在。
/// </para>
/// <para>
/// 填充用 PKCS#1 v1.5:NGC 提供程序的加解密支持它;这里加密的是一次性的随机数,不经网络、没有可供利用的填充预言机。
/// 解密的输出缓冲区直接给模长(256 字节),不先问长度 —— 先问长度的那一次调用也可能弹一次验证框。
/// 这些路径只能在开了 Windows Hello 的真机上验证(CI 只编译到)。
/// </para>
/// <para>
/// <b>每次解密都要验证。</b>Passport 提供程序默认会复用最近一次验证(PIN 缓存):2026-12-02 真机上开启快速解锁时输过一次 PIN,
/// 之后每次锁定、锁屏自动发起解密都在 0.2 秒内静默成功,一次都没再问 —— 锁定形同虚设。所以建密钥时在 <c>NCryptFinalizeKey</c> 之前设
/// <c>PinCacheIsGestureRequired = 1</c>(随密钥持久保存);在已经建好的密钥上设它不会持久(实测重新打开又是 0),
/// 所以每次解密前还在句柄上再设一次、并 <c>PinCacheClear</c> 清掉本进程的验证缓存,照顾这个修复之前建的密钥。
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsHelloQuickUnlock : IQuickUnlockPlatform
{
    private static readonly ILogger Log = AppLog.For("Secrets");

    private const string NCrypt = "ncrypt.dll";
    private const string ProviderName = "Microsoft Passport Key Storage Provider";
    private const string Algorithm = "RSA";
    private const string KeyDomain = "VelaShell";
    private const string KeySubDomain = "QuickUnlock";
    private const int KeyBits = 2048;
    private const int ModulusBytes = KeyBits / 8;

    private const string LengthProperty = "Length";
    private const string KeyUsageProperty = "Key Usage";
    private const string WindowHandleProperty = "HWND Handle";
    private const string UseContextProperty = "Use Context";
    private const string PinCacheIsGestureRequiredProperty = "PinCacheIsGestureRequired";
    private const string PinCacheClearProperty = "PinCacheClear";
    private const uint PinCacheRequireGestureFlag = 0x00000001;
    private const uint PinCacheClearForCallingProcessOption = 0x00000001;

    private const uint OverwriteKeyFlag = 0x00000080;
    private const uint PadPkcs1Flag = 0x00000002;
    private const uint AllowAllUsages = 0x00ffffff;

    private const int ErrorSuccess = 0;
    private const int NteBadKeyset = unchecked((int)0x80090016);
    private const int NteNoKey = unchecked((int)0x8009000D);
    private const int NteNotFound = unchecked((int)0x80090011);
    private const int NteUserCancelled = unchecked((int)0x80090036);
    private const int HResultCancelled = unchecked((int)0x800704C7);

    /// <inheritdoc />
    public QuickUnlockKind Kind => QuickUnlockKind.WindowsHello;

    /// <inheritdoc />
    public QuickUnlockAvailability CheckAvailability()
    {
        try
        {
            if (!HasTpm20())
            {
                return new(Kind, false, Strings.Get("MasterPassword_QuickUnlockNoTpm"));
            }
            int status = NCryptOpenStorageProvider(out nint provider, ProviderName, 0);
            if (status != ErrorSuccess)
            {
                return new(Kind, false, Describe(status));
            }
            NCryptFreeObject(provider);
            return new(Kind, true);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return new(Kind, false, ex.Message);
        }
    }

    /// <summary>本机有没有可用的 TPM 2.0(TBS 报得出设备、版本是 2.0)。不弹框、不需要权限。</summary>
    internal static bool HasTpm20()
    {
        TpmDeviceInfo info = new() { StructVersion = TpmDeviceInfoStructVersion1 };
        uint result = Tbsi_GetDeviceInfo((uint)sizeof(TpmDeviceInfo), &info);
        if (result == TbsSuccess && info.TpmVersion == TpmVersion20)
        {
            return true;
        }
        if (Log.IsEnabled(LogLevel.Information))
        {
            Log.LogInformation("Windows Hello quick unlock needs a TPM 2.0 (TBS result 0x{Result:X8}, TPM version {Version})", result, info.TpmVersion);
        }
        return false;
    }

    /// <inheritdoc />
    public QuickUnlockSecretResult Enroll(string credentialId, ReadOnlySpan<byte> secret, nint ownerWindow, string prompt)
    {
        nint provider = 0;
        nint key = 0;
        try
        {
            int status = NCryptOpenStorageProvider(out provider, ProviderName, 0);
            if (status != ErrorSuccess)
            {
                return QuickUnlockSecretResult.Unavailable(Describe(status));
            }
            status = NCryptCreatePersistedKey(provider, out key, Algorithm, KeyName(credentialId), 0, OverwriteKeyFlag);
            if (status == ErrorSuccess)
            {
                status = SetUInt32(key, LengthProperty, KeyBits);
            }
            if (status == ErrorSuccess)
            {
                status = SetUInt32(key, KeyUsageProperty, AllowAllUsages);
            }
            if (status == ErrorSuccess)
            {
                // 每次用这把私钥都要验证(不复用 PIN 缓存);随密钥持久保存,只能在 finalize 之前设。
                status = SetUInt32(key, PinCacheIsGestureRequiredProperty, PinCacheRequireGestureFlag);
            }
            if (status == ErrorSuccess)
            {
                status = SetPromptContext(key, ownerWindow, prompt);
            }
            if (status == ErrorSuccess)
            {
                status = NCryptFinalizeKey(key, 0); // 这一步弹 Windows Hello
            }
            if (status != ErrorSuccess)
            {
                return Failure(status);
            }
            byte[] cipher = new byte[ModulusBytes];
            uint written;
            fixed (byte* input = secret)
            fixed (byte* output = cipher)
            {
                status = NCryptEncrypt(key, input, (uint)secret.Length, null, output, (uint)cipher.Length, out written, PadPkcs1Flag);
            }
            if (status != ErrorSuccess)
            {
                DeleteKey(key);
                key = 0;
                return QuickUnlockSecretResult.Unavailable(Describe(status));
            }
            return QuickUnlockSecretResult.Ok(cipher.AsSpan(0, (int)written).ToArray());
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return QuickUnlockSecretResult.Unavailable(ex.Message);
        }
        finally
        {
            Free(key);
            Free(provider);
        }
    }

    /// <inheritdoc />
    public QuickUnlockSecretResult Retrieve(string credentialId, ReadOnlySpan<byte> blob, nint ownerWindow, string prompt)
    {
        if (blob.IsEmpty || blob.Length > ModulusBytes)
        {
            return QuickUnlockSecretResult.Missing("no Windows Hello ciphertext on file");
        }
        nint provider = 0;
        nint key = 0;
        byte[] plain = new byte[ModulusBytes];
        try
        {
            int status = NCryptOpenStorageProvider(out provider, ProviderName, 0);
            if (status != ErrorSuccess)
            {
                return QuickUnlockSecretResult.Unavailable(Describe(status));
            }
            status = NCryptOpenKey(provider, out key, KeyName(credentialId), 0, 0);
            if (status != ErrorSuccess)
            {
                return Failure(status);
            }
            RequireFreshGesture(key);
            status = SetPromptContext(key, ownerWindow, prompt);
            if (status != ErrorSuccess)
            {
                return Failure(status);
            }
            uint written;
            fixed (byte* input = blob)
            fixed (byte* output = plain)
            {
                status = NCryptDecrypt(key, input, (uint)blob.Length, null, output, (uint)plain.Length, out written, PadPkcs1Flag); // 弹 Windows Hello
            }
            if (status != ErrorSuccess)
            {
                return Failure(status);
            }
            return written == MasterKeyResolver.KeySize
                ? QuickUnlockSecretResult.Ok(plain.AsSpan(0, MasterKeyResolver.KeySize).ToArray())
                : QuickUnlockSecretResult.Missing($"Windows Hello returned {written} bytes");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return QuickUnlockSecretResult.Unavailable(ex.Message);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            Free(key);
            Free(provider);
        }
    }

    /// <inheritdoc />
    public bool Remove(string credentialId)
    {
        nint provider = 0;
        try
        {
            if (NCryptOpenStorageProvider(out provider, ProviderName, 0) != ErrorSuccess)
            {
                return false;
            }
            int status = NCryptOpenKey(provider, out nint key, KeyName(credentialId), 0, 0);
            if (status is NteBadKeyset or NteNoKey or NteNotFound)
            {
                return true;
            }
            if (status != ErrorSuccess)
            {
                Log.LogWarning("Could not open the Windows Hello key to remove it ({Status})", Describe(status));
                return false;
            }
            return DeleteKey(key);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            Free(provider);
        }
    }

    /// <summary>NGC 密钥名:<c>&lt;SID&gt;//域/子域/名字</c>。</summary>
    private static string KeyName(string credentialId)
    {
        string sid = WindowsIdentity.GetCurrent().User?.Value
                     ?? throw new InvalidOperationException("The current Windows account has no SID.");
        return $"{sid}//{KeyDomain}/{KeySubDomain}/{credentialId}";
    }

    /// <summary>
    /// 解密之前:这一次必须由用户验证,不复用之前的验证。修复之前建的密钥没有持久的「要求验证」,在句柄上补设并清掉本进程的 PIN 缓存。
    /// 都是尽力而为 —— 设不上只记日志(密钥照样能用,只是可能不问 PIN;关掉再开快速解锁就换成持久要求验证的新密钥)。
    /// </summary>
    private static void RequireFreshGesture(nint key)
    {
        uint persisted = 0;
        if (NCryptGetProperty(key, PinCacheIsGestureRequiredProperty, (byte*)&persisted, sizeof(uint), out _, 0) == ErrorSuccess
            && persisted == 0)
        {
            Log.LogInformation("This Windows Hello key was created without requiring a verification on every use; " +
                               "turn quick unlock off and on again in Settings to replace it");
        }
        int gesture = SetUInt32(key, PinCacheIsGestureRequiredProperty, PinCacheRequireGestureFlag);
        int clear = SetUInt32(key, PinCacheClearProperty, PinCacheClearForCallingProcessOption);
        if ((gesture != ErrorSuccess || clear != ErrorSuccess) && Log.IsEnabled(LogLevel.Warning))
        {
            Log.LogWarning("Could not require a fresh Windows Hello verification (gesture {Gesture}, cache clear {Clear})",
                Describe(gesture), Describe(clear));
        }
    }

    /// <summary>给验证框定父窗口与说明(两项都是尽力而为:父窗口给不上只是框可能不在最前)。</summary>
    private static int SetPromptContext(nint key, nint ownerWindow, string prompt)
    {
        if (ownerWindow != 0)
        {
            nint handle = ownerWindow;
            int windowStatus = NCryptSetProperty(key, WindowHandleProperty, (byte*)&handle, (uint)sizeof(nint), 0);
            if (windowStatus != ErrorSuccess && Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation("Could not attach the Windows Hello prompt to the window ({Status})", Describe(windowStatus));
            }
        }
        // 以 null 结尾的 UTF-16。
        string context = prompt + "\0";
        fixed (char* chars = context)
        {
            return NCryptSetProperty(key, UseContextProperty, (byte*)chars, (uint)(context.Length * sizeof(char)), 0);
        }
    }

    private static int SetUInt32(nint key, string property, uint value) =>
        NCryptSetProperty(key, property, (byte*)&value, sizeof(uint), 0);

    /// <summary>删除密钥:成功时 <c>NCryptDeleteKey</c> 自己释放句柄,失败时由这里释放。</summary>
    private static bool DeleteKey(nint key)
    {
        int status = NCryptDeleteKey(key, 0);
        if (status == ErrorSuccess)
        {
            return true;
        }
        Free(key);
        Log.LogWarning("Could not remove the Windows Hello key ({Status})", Describe(status));
        return false;
    }

    private static QuickUnlockSecretResult Failure(int status) => status switch
    {
        NteUserCancelled or HResultCancelled => QuickUnlockSecretResult.Canceled,
        NteBadKeyset or NteNoKey or NteNotFound => QuickUnlockSecretResult.Missing(Describe(status)),
        _ => QuickUnlockSecretResult.Unavailable(Describe(status))
    };

    private static void Free(nint handle)
    {
        if (handle != 0)
        {
            NCryptFreeObject(handle);
        }
    }

    /// <summary>SECURITY_STATUS 转成给日志看的一句话(常见的几种带名字)。</summary>
    internal static string Describe(int status) => status switch
    {
        NteUserCancelled => "NTE_USER_CANCELLED (the Windows Hello prompt was canceled)",
        HResultCancelled => "ERROR_CANCELLED (the Windows Hello prompt was canceled)",
        NteBadKeyset => "NTE_BAD_KEYSET (the Windows Hello key is gone)",
        NteNoKey => "NTE_NO_KEY (the Windows Hello key is gone)",
        NteNotFound => "NTE_NOT_FOUND (the Windows Hello key is gone)",
        unchecked((int)0x80090029) => "NTE_NOT_SUPPORTED (Windows Hello may not be set up on this account)",
        unchecked((int)0x80090030) => "NTE_DEVICE_NOT_READY (Windows Hello is not ready)",
        _ => $"SECURITY_STATUS 0x{status:X8}"
    };

    [LibraryImport(NCrypt, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NCryptOpenStorageProvider(out nint phProvider, string pszProviderName, uint dwFlags);

    [LibraryImport(NCrypt, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NCryptCreatePersistedKey(nint hProvider, out nint phKey, string pszAlgId, string pszKeyName,
        uint dwLegacyKeySpec, uint dwFlags);

    [LibraryImport(NCrypt, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NCryptOpenKey(nint hProvider, out nint phKey, string pszKeyName, uint dwLegacyKeySpec, uint dwFlags);

    [LibraryImport(NCrypt, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NCryptSetProperty(nint hObject, string pszProperty, byte* pbInput, uint cbInput, uint dwFlags);

    [LibraryImport(NCrypt, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NCryptGetProperty(nint hObject, string pszProperty, byte* pbOutput, uint cbOutput, out uint pcbResult, uint dwFlags);

    [LibraryImport(NCrypt)]
    private static partial int NCryptFinalizeKey(nint hKey, uint dwFlags);

    [LibraryImport(NCrypt)]
    private static partial int NCryptEncrypt(nint hKey, byte* pbInput, uint cbInput, void* pPaddingInfo, byte* pbOutput, uint cbOutput,
        out uint pcbResult, uint dwFlags);

    [LibraryImport(NCrypt)]
    private static partial int NCryptDecrypt(nint hKey, byte* pbInput, uint cbInput, void* pPaddingInfo, byte* pbOutput, uint cbOutput,
        out uint pcbResult, uint dwFlags);

    [LibraryImport(NCrypt)]
    private static partial int NCryptDeleteKey(nint hKey, uint dwFlags);

    [LibraryImport(NCrypt)]
    private static partial int NCryptFreeObject(nint hObject);

    private const uint TbsSuccess = 0;
    private const uint TpmDeviceInfoStructVersion1 = 1;
    private const uint TpmVersion20 = 2;

    /// <summary><c>TPM_DEVICE_INFO</c>(tbs.h):四个 UINT32。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct TpmDeviceInfo
    {
        public uint StructVersion;
        public uint TpmVersion;
        public uint TpmInterfaceType;
        public uint TpmImpRevision;
    }

    /// <summary><c>TBS_RESULT Tbsi_GetDeviceInfo(UINT32 Size, PVOID Info)</c>,Windows 8 起;没有字符串参数,没有 A / W 之分。</summary>
    [LibraryImport("tbs.dll")]
    private static partial uint Tbsi_GetDeviceInfo(uint size, void* info);
}
