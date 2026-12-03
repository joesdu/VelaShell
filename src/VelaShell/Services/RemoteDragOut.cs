namespace VelaShell.Services;

/// <summary>
/// 远端条目拖到系统文件管理器:哪个平台用哪种办法。
/// </summary>
/// <remarks>
/// 共同原则是「放下之后才下载」,误拖不产生下载:
/// <list type="bullet">
/// <item>Windows:虚拟文件(<see cref="WindowsRemoteFileDrag" />)。资源管理器没有告诉来源落点的接口,只能放下后按需读流;流由 MTA 提供,读取不占 UI 线程。</item>
/// <item>Linux(X11):XdndDirectSave,目标给出落点后交传输队列下载;不认它的目标对小选择退回暂存后交本地路径(<see cref="LinuxRemoteFileDrag" />)。</item>
/// <item>macOS:文件承诺,Finder 给出落点后交传输队列下载(<see cref="MacRemoteFileDrag" />)。实验功能,默认关闭。</item>
/// </list>
/// 不支持时退回应用内拖放(只在本窗口的面板之间)。
/// </remarks>
internal static class RemoteDragOut
{
    /// <summary>启用 macOS 拖出的环境变量(值为 <c>1</c>)。</summary>
    internal const string MacExperimentVariable = "VELASHELL_EXPERIMENTAL_MAC_DRAG_OUT";

    /// <summary>当前平台能不能把远端条目拖到系统文件管理器。</summary>
    internal static bool IsSupported =>
        OperatingSystem.IsWindows()
        || OperatingSystem.IsLinux()
        || (OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable(MacExperimentVariable) == "1");
}
