using VelaShell.Services;

namespace VelaShell.Tests.Services;

/// <summary>
/// 目录补全的路径规则。终端上报的目录可以被终端里打印的任何内容伪造(<c>cat</c> 一个文件、嵌套 ssh 的对端),
/// 本机只枚举盘符或 POSIX 绝对路径:UNC 会让 Windows 拿当前账户去那台主机做 SMB 认证,设备路径更不能碰。
/// </summary>
[TestClass]
[TestCategory("CommandSuggestions")]
public sealed class DirectoryCompletionPathsTests
{
    private const string Home = @"C:\Users\me";

    [TestMethod]
    [DataRow(@"C:\work\", @"C:\work\")]
    [DataRow("C:/work/", "C:/work/")]
    [DataRow("/c/work/", "c:/work/")]
    [DataRow("/C:/work/", "C:/work/")]
    [DataRow("~/src/", @"C:\Users\me\src/")]
    public void Windows_DrivePaths_AreEnumerated(string reported, string expected)
    {
        Assert.AreEqual(expected, DirectoryCompletionPaths.ToLocalPath(reported, Home, windows: true));
    }

    [TestMethod]
    [DataRow(@"\\attacker\share\")]
    [DataRow("//attacker/share/")]
    [DataRow(@"\/attacker/share/")]
    [DataRow(@"\\?\C:\work\")]
    [DataRow(@"\\.\pipe\")]
    [DataRow(@"\??\C:\work\")]
    [DataRow("/usr/bin/")]
    [DataRow("work/")]
    [DataRow("C:work/")]
    [DataRow("C:/work\0/")]
    public void Windows_NetworkDeviceAndRelativePaths_AreRefused(string reported)
    {
        Assert.IsNull(DirectoryCompletionPaths.ToLocalPath(reported, Home, windows: true));
    }

    [TestMethod]
    public void Posix_AbsolutePathsOnly()
    {
        Assert.AreEqual("/home/me/src/", DirectoryCompletionPaths.ToLocalPath("/home/me/src/", "/home/me", windows: false));
        Assert.AreEqual("/home/me/src/", DirectoryCompletionPaths.ToLocalPath("~/src/", "/home/me", windows: false));
        Assert.IsNull(DirectoryCompletionPaths.ToLocalPath("src/", "/home/me", windows: false));
    }

    [TestMethod]
    [DataRow(@"C:\Users\me\", "/C:/Users/me/")]
    [DataRow("C:/Users/me/", "/C:/Users/me/")]
    [DataRow("/C:/Users/me/", "/C:/Users/me/")]
    public void WindowsRemote_DrivePaths_UseTheSftpForm(string reported, string expected)
    {
        Assert.AreEqual(expected, DirectoryCompletionPaths.ToWindowsSftpPath(reported));
    }

    [TestMethod]
    [DataRow(@"\\server\share\")]
    [DataRow("/home/me/")]
    [DataRow("work/")]
    public void WindowsRemote_OtherPaths_AreRefused(string reported)
    {
        Assert.IsNull(DirectoryCompletionPaths.ToWindowsSftpPath(reported));
    }

    [TestMethod]
    [DataRow(null, true)]
    [DataRow("", true)]
    [DataRow("localhost", true)]
    [DataRow("BOX", true)]
    [DataRow("box.corp.example", true)]
    [DataRow("other-host", false)]
    [DataRow("boxer", false)]
    public void ReportedHost_MustBeThisMachine(string? host, bool local)
    {
        Assert.AreEqual(local, DirectoryCompletionPaths.IsLocalHost(host, ["box"]));
    }

    /// <summary>SSH 会话:上报主机与登录 shell 的主机比第一段(短名与完全限定名算同一台)。</summary>
    [TestMethod]
    [DataRow("web-01", "web-01", true)]
    [DataRow("WEB-01", "web-01.corp.example", true)]
    [DataRow("web-01", "web-02", false)]
    [DataRow("web", "web-01", false)]
    public void SessionHost_ComparesTheFirstLabel(string reported, string session, bool same)
    {
        Assert.AreEqual(same, DirectoryCompletionPaths.SameHost(reported, session));
    }
}
