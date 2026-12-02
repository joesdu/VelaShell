using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using VelaShell.Core.Data;
using VelaShell.Core.Resources;

namespace VelaShell.Infrastructure.Persistence;

/// <summary>
/// Touch ID 快速解锁:vault 交来的 32 字节存成一条受生物识别访问控制保护的钥匙串条目
/// (<c>kSecAccessControlBiometryCurrentSet</c>,放在数据保护钥匙串里、只限本机、设备解锁时可用)。
/// 读它时由系统弹 Touch ID;访问控制由 Secure Enclave 执行,不是应用里的一个判断。
/// </summary>
/// <remarks>
/// <para>
/// 选 <c>BiometryCurrentSet</c> 而不是 <c>UserPresence</c>:后者允许改用 Mac 登录密码,等于让知道登录密码的人绕过主密码
/// (主密码要挡住的正是「钥匙串连同登录密码一起泄露」,见设计稿 §2)。新增或删除指纹之后这一条随之失效,如实报「不在了」,改用主密码即可。
/// </para>
/// <para>
/// 没有改成「Secure Enclave 里生成一把 P-256 私钥、用 ECIES 包住这 32 字节」(Windows 那边的形状):带 Touch ID 的 Mac 都有 Secure Enclave,
/// 数据保护钥匙串的条目本身就由 Secure Enclave 保管的类密钥加密、离线读不出,生物识别访问控制也在 Secure Enclave 里判定;
/// 两种做法验证通过之后都把明文交回进程,差别只在「绕过钥匙串的访问控制」这种已经越过系统边界的情形。多一套 ECIES 与密钥生命周期,换不来实际的保护,所以不做。
/// </para>
/// <para>
/// <b>数据保护钥匙串要求应用带钥匙串访问组的授权(entitlement)</b>,也就是要有 Developer ID 签名;
/// 发行包是 ad-hoc 签名(<c>release.yml</c> 的 <c>codesign --sign -</c>)时系统一律回 <c>errSecMissingEntitlement</c>(-34018)。
/// <see cref="CheckAvailability" /> 用一条不带访问控制的探针条目试一次(不弹框),试不过就如实报不可用,设置页不给开。
/// 这些路径只能在带 Touch ID 的真机上验证(CI 只编译到)。
/// </para>
/// </remarks>
[SupportedOSPlatform("macos")]
internal sealed unsafe partial class TouchIdQuickUnlock : IQuickUnlockPlatform
{
    /// <summary>钥匙串条目的服务名。</summary>
    internal const string Service = "com.velashell.quick-unlock";

    private const string Label = "VelaShell quick unlock";
    private const string ProbeAccount = "availability-probe";
    private const string SecurityFramework = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string LocalAuthentication = "/System/Library/Frameworks/LocalAuthentication.framework/LocalAuthentication";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    private const int ErrSecSuccess = 0;
    private const int ErrSecItemNotFound = -25300;
    private const int ErrSecDuplicateItem = -25299;
    private const int ErrSecUserCanceled = -128;
    private const int ErrSecMissingEntitlement = -34018;

    /// <summary><c>kSecAccessControlBiometryCurrentSet</c>。</summary>
    private const nuint BiometryCurrentSet = 1u << 3;

    /// <summary><c>LAPolicyDeviceOwnerAuthenticationWithBiometrics</c>。</summary>
    private const nint PolicyBiometrics = 1;

    private static readonly Lazy<Symbols> Sym = new(static () => new Symbols(), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>数据保护钥匙串用不用得了(授权在进程活着时不会变,探一次就够);null = 用得了。</summary>
    private static readonly Lazy<string?> EntitlementProblem = new(ProbeDataProtectionKeychain, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <inheritdoc />
    public QuickUnlockKind Kind => QuickUnlockKind.TouchId;

    /// <inheritdoc />
    public QuickUnlockAvailability CheckAvailability()
    {
        try
        {
            if (!CanEvaluateBiometrics())
            {
                return new(Kind, false, Strings.Get("MasterPassword_QuickUnlockNoBiometrics"));
            }
            return EntitlementProblem.Value is { } problem ? new(Kind, false, problem) : new(Kind, true);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return new(Kind, false, ex.Message);
        }
    }

    /// <inheritdoc />
    public QuickUnlockSecretResult Enroll(string credentialId, ReadOnlySpan<byte> secret, nint ownerWindow, string prompt)
    {
        try
        {
            Symbols s = Sym.Value;
            Delete(credentialId); // 同名的旧条目(访问控制改不了,只能删了重建)
            nint access = SecAccessControlCreateWithFlags(0, s.AccessibleWhenUnlockedThisDeviceOnly, BiometryCurrentSet, out nint error);
            if (access == 0)
            {
                Release(error);
                return QuickUnlockSecretResult.Unavailable("SecAccessControlCreateWithFlags failed");
            }
            nint service = CfString(Service);
            nint account = CfString(credentialId);
            nint label = CfString(Label);
            nint data = CfData(secret);
            nint attributes = 0;
            try
            {
                attributes = CfDictionary(
                    [s.Class, s.AttrService, s.AttrAccount, s.AttrLabel, s.ValueData, s.AttrAccessControl, s.UseDataProtectionKeychain],
                    [s.ClassGenericPassword, service, account, label, data, access, s.BooleanTrue]);
                int status = SecItemAdd(attributes, 0);
                return status switch
                {
                    ErrSecSuccess => QuickUnlockSecretResult.Ok([]),
                    ErrSecUserCanceled => QuickUnlockSecretResult.Canceled,
                    _ => QuickUnlockSecretResult.Unavailable(MacKeychainMasterKeyStore.Describe(status))
                };
            }
            finally
            {
                Release(attributes);
                Release(data);
                Release(label);
                Release(account);
                Release(service);
                Release(access);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return QuickUnlockSecretResult.Unavailable(ex.Message);
        }
    }

    /// <inheritdoc />
    public QuickUnlockSecretResult Retrieve(string credentialId, ReadOnlySpan<byte> blob, nint ownerWindow, string prompt)
    {
        try
        {
            Symbols s = Sym.Value;
            nint service = CfString(Service);
            nint account = CfString(credentialId);
            nint reason = CfString(prompt);
            nint query = 0;
            try
            {
                query = CfDictionary(
                    [s.Class, s.AttrService, s.AttrAccount, s.ReturnData, s.MatchLimit, s.UseDataProtectionKeychain, s.UseOperationPrompt],
                    [s.ClassGenericPassword, service, account, s.BooleanTrue, s.MatchLimitOne, s.BooleanTrue, reason]);
                int status = SecItemCopyMatching(query, out nint result); // 弹 Touch ID
                switch (status)
                {
                    case ErrSecSuccess:
                        break;
                    case ErrSecUserCanceled:
                        return QuickUnlockSecretResult.Canceled;
                    case ErrSecItemNotFound:
                        return QuickUnlockSecretResult.Missing("the Touch ID keychain item is gone (fingerprints changed?)");
                    default:
                        return QuickUnlockSecretResult.Unavailable(MacKeychainMasterKeyStore.Describe(status));
                }
                try
                {
                    if (result == 0 || CFGetTypeID(result) != CFDataGetTypeID() || CFDataGetLength(result) != MasterKeyResolver.KeySize)
                    {
                        return QuickUnlockSecretResult.Missing("the Touch ID keychain item does not hold 32 bytes");
                    }
                    return QuickUnlockSecretResult.Ok(new ReadOnlySpan<byte>(CFDataGetBytePtr(result), MasterKeyResolver.KeySize).ToArray());
                }
                finally
                {
                    Release(result);
                }
            }
            finally
            {
                Release(query);
                Release(reason);
                Release(account);
                Release(service);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return QuickUnlockSecretResult.Unavailable(ex.Message);
        }
    }

    /// <inheritdoc />
    public bool Remove(string credentialId)
    {
        try
        {
            return Delete(credentialId) is ErrSecSuccess or ErrSecItemNotFound;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    private static int Delete(string account)
    {
        Symbols s = Sym.Value;
        nint service = CfString(Service);
        nint accountRef = CfString(account);
        nint query = 0;
        try
        {
            query = CfDictionary([s.Class, s.AttrService, s.AttrAccount, s.UseDataProtectionKeychain],
                [s.ClassGenericPassword, service, accountRef, s.BooleanTrue]);
            return SecItemDelete(query);
        }
        finally
        {
            Release(query);
            Release(accountRef);
            Release(service);
        }
    }

    /// <summary>
    /// 往数据保护钥匙串里写一条不带访问控制的探针再删掉(不弹框):写不进就是缺授权(ad-hoc 签名)或别的原因,如实交回。
    /// </summary>
    private static string? ProbeDataProtectionKeychain()
    {
        Symbols s = Sym.Value;
        nint service = CfString(Service);
        nint account = CfString(ProbeAccount);
        byte[] probe = RandomNumberGenerator.GetBytes(1);
        nint data = CfData(probe);
        nint attributes = 0;
        try
        {
            attributes = CfDictionary(
                [s.Class, s.AttrService, s.AttrAccount, s.ValueData, s.AttrAccessible, s.UseDataProtectionKeychain],
                [s.ClassGenericPassword, service, account, data, s.AccessibleWhenUnlockedThisDeviceOnly, s.BooleanTrue]);
            int status = SecItemAdd(attributes, 0);
            if (status is ErrSecSuccess or ErrSecDuplicateItem)
            {
                Delete(ProbeAccount);
                return null;
            }
            return status == ErrSecMissingEntitlement
                ? Strings.Get("MasterPassword_QuickUnlockUnsignedBuild")
                : MacKeychainMasterKeyStore.Describe(status);
        }
        finally
        {
            Release(attributes);
            Release(data);
            Release(account);
            Release(service);
        }
    }

    /// <summary><c>[[LAContext new] canEvaluatePolicy:LAPolicyDeviceOwnerAuthenticationWithBiometrics error:&amp;e]</c>(不弹框)。</summary>
    private static bool CanEvaluateBiometrics()
    {
        _ = Sym.Value; // 先把 LocalAuthentication 载进来,objc_getClass 才找得到 LAContext
        nint pool = objc_autoreleasePoolPush();
        try
        {
            nint contextClass = objc_getClass("LAContext");
            if (contextClass == 0)
            {
                return false;
            }
            nint context = ObjcMsgSend(contextClass, sel_registerName("new"));
            if (context == 0)
            {
                return false;
            }
            try
            {
                return ObjcMsgSendCanEvaluate(context, sel_registerName("canEvaluatePolicy:error:"), PolicyBiometrics, out _);
            }
            finally
            {
                ObjcMsgSend(context, sel_registerName("release"));
            }
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
        }
    }

    private static nint CfString(string value)
    {
        fixed (char* chars = value)
        {
            return CFStringCreateWithCharacters(0, chars, value.Length);
        }
    }

    private static nint CfData(ReadOnlySpan<byte> value)
    {
        fixed (byte* bytes = value)
        {
            return CFDataCreate(0, bytes, value.Length);
        }
    }

    private static nint CfDictionary(ReadOnlySpan<nint> keys, ReadOnlySpan<nint> values)
    {
        Symbols s = Sym.Value;
        fixed (nint* k = keys)
        fixed (nint* v = values)
        {
            // kCFType 回调会 retain 键与值:造完字典后调用方照样释放自己手里那份。
            return CFDictionaryCreate(0, k, v, keys.Length, s.KeyCallBacks, s.ValueCallBacks);
        }
    }

    private static void Release(nint handle)
    {
        if (handle != 0)
        {
            CFRelease(handle);
        }
    }

    /// <summary>Security / CoreFoundation 导出的常量(全局 CFStringRef 变量:取变量地址再读出值)。</summary>
    private sealed class Symbols
    {
        public readonly nint Class, ClassGenericPassword, AttrService, AttrAccount, AttrLabel, AttrAccessControl, AttrAccessible;
        public readonly nint ValueData, ReturnData, MatchLimit, MatchLimitOne, UseDataProtectionKeychain, UseOperationPrompt;
        public readonly nint AccessibleWhenUnlockedThisDeviceOnly, BooleanTrue, KeyCallBacks, ValueCallBacks;

        public Symbols()
        {
            nint security = NativeLibrary.Load(SecurityFramework);
            nint cf = NativeLibrary.Load(CoreFoundation);
            NativeLibrary.Load(LocalAuthentication);
            Class = Read(security, "kSecClass");
            ClassGenericPassword = Read(security, "kSecClassGenericPassword");
            AttrService = Read(security, "kSecAttrService");
            AttrAccount = Read(security, "kSecAttrAccount");
            AttrLabel = Read(security, "kSecAttrLabel");
            AttrAccessControl = Read(security, "kSecAttrAccessControl");
            AttrAccessible = Read(security, "kSecAttrAccessible");
            ValueData = Read(security, "kSecValueData");
            ReturnData = Read(security, "kSecReturnData");
            MatchLimit = Read(security, "kSecMatchLimit");
            MatchLimitOne = Read(security, "kSecMatchLimitOne");
            UseDataProtectionKeychain = Read(security, "kSecUseDataProtectionKeychain");
            // 自 macOS 11 起标为弃用(推荐改用带 localizedReason 的 LAContext),仍然导出、仍然生效。
            UseOperationPrompt = Read(security, "kSecUseOperationPrompt");
            AccessibleWhenUnlockedThisDeviceOnly = Read(security, "kSecAttrAccessibleWhenUnlockedThisDeviceOnly");
            BooleanTrue = Read(cf, "kCFBooleanTrue");
            // 这两个是结构体本身(不是指针变量),要的就是它们的地址。
            KeyCallBacks = NativeLibrary.GetExport(cf, "kCFTypeDictionaryKeyCallBacks");
            ValueCallBacks = NativeLibrary.GetExport(cf, "kCFTypeDictionaryValueCallBacks");
        }

        private static nint Read(nint library, string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(library, name));
    }

    [LibraryImport(SecurityFramework)]
    private static partial int SecItemCopyMatching(nint query, out nint result);

    [LibraryImport(SecurityFramework)]
    private static partial int SecItemAdd(nint attributes, nint result);

    [LibraryImport(SecurityFramework)]
    private static partial int SecItemDelete(nint query);

    [LibraryImport(SecurityFramework)]
    private static partial nint SecAccessControlCreateWithFlags(nint allocator, nint protection, nuint flags, out nint error);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFStringCreateWithCharacters(nint allocator, char* chars, nint length);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDataCreate(nint allocator, byte* bytes, nint length);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDataGetLength(nint data);

    [LibraryImport(CoreFoundation)]
    private static partial byte* CFDataGetBytePtr(nint data);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDictionaryCreate(nint allocator, nint* keys, nint* values, nint count, nint keyCallBacks, nint valueCallBacks);

    [LibraryImport(CoreFoundation)]
    private static partial nuint CFGetTypeID(nint value);

    [LibraryImport(CoreFoundation)]
    private static partial nuint CFDataGetTypeID();

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(nint value);

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint objc_getClass(string name);

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint sel_registerName(string name);

    [LibraryImport(ObjC)]
    private static partial nint objc_autoreleasePoolPush();

    [LibraryImport(ObjC)]
    private static partial void objc_autoreleasePoolPop(nint pool);

    /// <summary><c>objc_msgSend</c>,按「无参、返回对象」的原型调(new / release)。</summary>
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint ObjcMsgSend(nint receiver, nint selector);

    /// <summary><c>objc_msgSend</c>,按 <c>-(BOOL)canEvaluatePolicy:(LAPolicy)policy error:(NSError **)error</c> 的原型调(BOOL 是 1 字节)。</summary>
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static partial bool ObjcMsgSendCanEvaluate(nint receiver, nint selector, nint policy, out nint error);
}
