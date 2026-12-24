using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using VelaShell.XServer;
using WowUI.Platform.Desktop;

namespace VelaShell.Services.XServer;

/// <summary>
/// 任务栏按 X 程序归组(xs_plan F17):Windows 上给每个 X 窗口设一个按 WM_CLASS 的类名算出的 AppUserModelID。
/// </summary>
internal static partial class TaskbarGroup
{
    private const int MaxClassChars = 96;

    /// <summary>按类名算出的组名;没有类名的窗口不另外归组(返回 null)。</summary>
    public static string? IdFor(XTopLevelSnapshot snapshot)
    {
        if (snapshot.ClassName.Length == 0)
        {
            return null;
        }
        StringBuilder id = new("VelaShell.X11.");
        foreach (char c in snapshot.ClassName.AsSpan(0, Math.Min(snapshot.ClassName.Length, MaxClassChars)))
        {
            id.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        }
        return id.ToString();
    }

    /// <summary>把原生窗口归进 <paramref name="id" /> 这一组;null = 清掉。做不到时返回 false。</summary>
    public static bool Apply(INativeDesktopWindow? window, string? id) =>
        window is not null && Apply(window.NativeWindowHandle, id);

    /// <summary>把 Win32 窗口句柄归进 <paramref name="id" /> 这一组;null = 清掉。做不到时返回 false。</summary>
    public static bool Apply(nint hwnd, string? id)
    {
        if (!OperatingSystem.IsWindows() || hwnd == 0)
        {
            return false;
        }
        try
        {
            return SetProperties(hwnd, id);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or COMException)
        {
            return false;
        }
    }

    private static readonly Guid AppUserModel = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private static readonly Guid PropertyStoreIid = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private const ushort VtBool = 11, VtLpwstr = 31;

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey(Guid set, uint id)
    {
        public Guid Set = set;
        public uint Id = id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Pointer;
        [FieldOffset(8)] public short Bool;
    }

    [SupportedOSPlatform("windows")]
    private static unsafe bool SetProperties(nint hwnd, string? id)
    {
        Guid iid = PropertyStoreIid;
        if (SHGetPropertyStoreForWindow(hwnd, &iid, out nint store) < 0 || store == 0)
        {
            return false;
        }
        nint text = id is null ? 0 : Marshal.StringToCoTaskMemUni(id);
        try
        {
            void** table = *(void***)store;
            var setValue = (delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)table[6];
            var commit = (delegate* unmanaged[Stdcall]<nint, int>)table[7];
            PropertyKey idKey = new(AppUserModel, 5), pinKey = new(AppUserModel, 9);
            PropVariant pin = id is null ? default : new PropVariant { Type = VtBool, Bool = -1 };
            PropVariant value = id is null ? default : new PropVariant { Type = VtLpwstr, Pointer = text };
            bool ok = id is null
                ? setValue(store, &idKey, &value) >= 0 && setValue(store, &pinKey, &pin) >= 0
                : setValue(store, &pinKey, &pin) >= 0 && setValue(store, &idKey, &value) >= 0;
            return ok && commit(store) >= 0;
        }
        finally
        {
            if (text != 0)
            {
                Marshal.FreeCoTaskMem(text);
            }
            ((delegate* unmanaged[Stdcall]<nint, uint>)(*(void***)store)[2])(store);
        }
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("shell32.dll")]
    private static partial int SHGetPropertyStoreForWindow(nint hwnd, Guid* iid, out nint store);
}
