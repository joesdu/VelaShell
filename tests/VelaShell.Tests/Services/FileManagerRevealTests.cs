using System.Diagnostics;
using VelaShell.Services;

namespace VelaShell.Tests.Services;

[TestClass]
public sealed class FileManagerRevealTests
{
    [TestMethod]
    public void Windows_QuotesTheWholePathAndUsesTheAbsoluteExplorer()
    {
        ProcessStartInfo startInfo = FileManagerReveal.BuildWindowsStartInfo(@"C:\a,b\my file.txt", @"C:\Windows");

        Assert.AreEqual(@"C:\Windows\explorer.exe", startInfo.FileName);
        Assert.AreEqual("/select,\"C:\\a,b\\my file.txt\"", startInfo.Arguments);
        Assert.IsEmpty(startInfo.ArgumentList);
        Assert.IsFalse(startInfo.UseShellExecute);
    }

    [TestMethod]
    public void FileUri_EscapesSeparatorsThatDbusSendWouldSplitOn()
    {
        Assert.AreEqual("file:///home/u/a%2Cb/my%20file%E2%9C%93.txt", FileManagerReveal.ToFileUri("/home/u/a,b/my file✓.txt"));
        Assert.AreEqual("file:///", FileManagerReveal.ToFileUri("/"));
    }

    [TestMethod]
    public void Freedesktop_PassesOneUriAndAnEmptyStartupId()
    {
        string[] arguments = FileManagerReveal.BuildFreedesktopShowItemsArguments("/srv/a,b", 5000);

        Assert.AreEqual("org.freedesktop.FileManager1.ShowItems", arguments[^3]);
        Assert.AreEqual("array:string:file:///srv/a%2Cb", arguments[^2]);
        Assert.AreEqual("string:", arguments[^1]);
        Assert.Contains("--reply-timeout=5000", arguments);
    }
}
