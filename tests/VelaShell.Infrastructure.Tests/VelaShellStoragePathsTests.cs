using VelaShell.Infrastructure.Persistence;

namespace VelaShell.Infrastructure.Tests;

[TestClass]
public sealed class VelaShellStoragePathsTests
{
    [TestMethod]
    public void ResolvePortableRoot_RequiresMarker()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "portable-marker-test");
        string data = Path.Combine(directory, "data");
        Directory.CreateDirectory(data);
        try
        {
            Assert.IsNull(VelaShellStoragePaths.ResolvePortableRoot(Path.Combine(directory, "VelaShell.exe")));
            File.WriteAllText(Path.Combine(data, ".portable"), string.Empty);
            Assert.AreEqual(Path.GetFullPath(data), VelaShellStoragePaths.ResolvePortableRoot(Path.Combine(directory, "VelaShell.exe")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void ExplicitRoot_TakesPrecedenceOverPortableMarker()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "portable-precedence-test");
        string data = Path.Combine(directory, "data");
        string explicitRoot = Path.Combine(directory, "explicit");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, ".portable"), string.Empty);
        try
        {
            var paths = new VelaShellStoragePaths(explicitRoot);
            Assert.AreEqual(Path.GetFullPath(explicitRoot), paths.RootDirectory);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void Paths_AreGenerated_Under_UserProfile_DotVelaShell_Root()
    {
        var paths = new VelaShellStoragePaths();

        Assert.AreEqual(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".velashell"),
            paths.RootDirectory);
        Assert.EndsWith("settings.json", paths.SettingsFile, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("sonnetdb", paths.SonnetDbDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("secret.key", paths.SecretKeyFile, StringComparison.OrdinalIgnoreCase);
        Assert.AreEqual(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".velashell", "plugins"),
            paths.UserPluginDirectory);
        // 插件更新包在用户自己的数据根里核对、安装,不放所有用户共用的系统临时目录。
        Assert.AreEqual(Path.Combine(paths.RootDirectory, "plugin-updates"), paths.PluginUpdateDirectory);
        Assert.AreEqual(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VelaShell"),
            paths.LegacyLocalAppDataDirectory);
    }
}
