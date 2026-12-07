using System.Runtime.InteropServices;

namespace VelaShell.Infrastructure.Pty;

internal static partial class RegisteredPowerShellPackages
{
    private const string Family = "Microsoft.PowerShell_8wekyb3d8bbwe";

    internal static unsafe string[] GetNames()
    {
        const int insufficientBuffer = 122;
        uint count = 0, length = 0;
        if (GetPackagesByPackageFamily(Family, ref count, null, ref length, null) != insufficientBuffer)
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
                if (status == insufficientBuffer)
                {
                    continue;
                }
                if (status != 0)
                {
                    break;
                }
                var result = new string[count];
                for (int i = 0; i < result.Length; i++)
                {
                    result[i] = new string((char*)names[i]);
                }
                return result;
            }
        }
        return [];
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetPackagesByPackageFamily", StringMarshalling = StringMarshalling.Utf16, SetLastError = false)]
    private static unsafe partial int GetPackagesByPackageFamily(string family, ref uint count, nint* names, ref uint length, char* buffer);
}
