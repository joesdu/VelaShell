using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace VelaShell.Infrastructure.Pty;

/// <summary>
/// 查询当前用户注册的 Microsoft.PowerShell 包(商店版或签名的 MSIX 侧载版)的系统接口。
/// 只供 <see cref="ElevatedPtyProtocol.ResolveTrustedShellPath" /> 使用:与那份源码一样编进提权宿主,只许用 BCL。
/// </summary>
internal static partial class RegisteredPowerShellPackages
{
    private const string Family = "Microsoft.PowerShell_8wekyb3d8bbwe";
    private const int ErrorInsufficientBuffer = 122;

    /// <summary>当前用户注册的 Microsoft.PowerShell 包全名;取不到时为空。</summary>
    internal static unsafe string[] GetNames()
    {
        uint count = 0, length = 0;
        if (GetPackagesByPackageFamily(Family, ref count, null, ref length, null) != ErrorInsufficientBuffer)
        {
            return [];
        }

        // Package registration can change between sizing the buffers and filling them.
        for (int attempt = 0; attempt < 2 && count > 0 && length > 0; attempt++)
        {
            fixed (nint* names = new nint[count])
            fixed (char* buffer = new char[length])
            {
                int status = GetPackagesByPackageFamily(Family, ref count, names, ref length, buffer);
                if (status == ErrorInsufficientBuffer)
                {
                    continue;
                }
                if (status != 0)
                {
                    break;
                }
                string[] result = new string[count];
                for (int i = 0; i < result.Length; i++)
                {
                    result[i] = new string((char*)names[i]);
                }
                return result;
            }
        }
        return [];
    }

    /// <summary>已注册包的安装目录(装到其它盘时是 <c>X:\WindowsApps\包全名</c>);取不到时为 null。</summary>
    internal static unsafe string? GetInstallDirectory(string fullName)
    {
        uint length = 0;
        if (GetPackagePathByFullName(fullName, ref length, null) != ErrorInsufficientBuffer || length == 0)
        {
            return null;
        }
        char[] buffer = new char[length];
        fixed (char* path = buffer)
        {
            return GetPackagePathByFullName(fullName, ref length, path) == 0 && length > 0
                ? new string(path, 0, (int)length - 1)
                : null;
        }
    }

    /// <summary>
    /// 包是由部署服务装进 WindowsApps 的(商店、系统自带或签名的侧载),而不是开发者模式下从任意目录注册的松散布局。
    /// </summary>
    internal static bool HasDeployedOrigin(string fullName)
    {
        // PackageOrigin:Inbox = 2,Store = 3,LineOfBusiness = 6;Unknown、Unsigned、DeveloperUnsigned、DeveloperSigned 不认。
        return GetStagedPackageOrigin(fullName, out int origin) == 0 && origin is 2 or 3 or 6;
    }

    /// <summary>
    /// 文件或目录的所有者是 SYSTEM、TrustedInstaller 或 Administrators。普通用户建的对象所有者是他自己,
    /// 也没有权限把所有者设成这几个。读不到所有者一律按不可信处理。
    /// </summary>
    internal static bool IsOwnedByAdministrators(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            FileSystemSecurity security = Directory.Exists(path)
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Owner);
            return security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner
                && (owner.IsWellKnown(WellKnownSidType.LocalSystemSid)
                    || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
                    || owner.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetPackagesByPackageFamily", StringMarshalling = StringMarshalling.Utf16, SetLastError = false)]
    private static partial int GetPackagesByPackageFamily(string family, ref uint count, nint* names, ref uint length, char* buffer);

    [LibraryImport("kernel32.dll", EntryPoint = "GetPackagePathByFullName", StringMarshalling = StringMarshalling.Utf16, SetLastError = false)]
    private static partial int GetPackagePathByFullName(string packageFullName, ref uint pathLength, char* path);

    // kernel32.dll 不导出 GetStagedPackageOrigin(实测 EntryPointNotFoundException),它只在 API 集
    // api-ms-win-appmodel-runtime-l1-1-1(由 kernelbase.dll 实现)里;与 Windows SDK 的导入库同一个入口。
    [LibraryImport("api-ms-win-appmodel-runtime-l1-1-1.dll", EntryPoint = "GetStagedPackageOrigin", StringMarshalling = StringMarshalling.Utf16, SetLastError = false)]
    private static partial int GetStagedPackageOrigin(string packageFullName, out int origin);
}
