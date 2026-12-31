using VelaShell.Core.Models;

namespace VelaShell.Core.Tests.Models;

[TestClass]
public sealed class SystemFoldersXdgTests
{
    [TestMethod]
    public void ParseXdgUserDirs_ExpandsLocalizedDirectoriesAndDisabledHomeEntries()
    {
        const string home = "/home/vela";
        string[] lines =
        [
            "# This file is written by xdg-user-dirs-update",
            "XDG_DESKTOP_DIR=\"$HOME/桌面\"",
            "XDG_DOWNLOAD_DIR=\"${HOME}/下载\"",
            "XDG_DOCUMENTS_DIR=\"/mnt/data/文档\"",
            "XDG_TEMPLATES_DIR=\"$HOME/\"",
        ];

        Assert.AreEqual(Path.Combine(home, "桌面"), SystemFolders.ParseXdgUserDirs(lines, "XDG_DESKTOP_DIR", home));
        Assert.AreEqual(Path.Combine(home, "下载"), SystemFolders.ParseXdgUserDirs(lines, "XDG_DOWNLOAD_DIR", home));
        Assert.AreEqual("/mnt/data/文档", SystemFolders.ParseXdgUserDirs(lines, "XDG_DOCUMENTS_DIR", home));
        Assert.AreEqual(home, SystemFolders.ParseXdgUserDirs(lines, "XDG_TEMPLATES_DIR", home),
            "XDG 将目录指回 $HOME/ 表示禁用该项,由上层与主目录去重。");
        Assert.IsNull(SystemFolders.ParseXdgUserDirs(lines, "XDG_PICTURES_DIR", home));
    }
}
