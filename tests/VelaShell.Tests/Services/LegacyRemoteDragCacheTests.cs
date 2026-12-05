using VelaShell.Services;

namespace VelaShell.Tests.Services;

[TestClass]
public sealed class LegacyRemoteDragCacheTests
{
    /// <summary>
    /// 1.9.6 拖出功能留下的临时目录:一天没动过的 GUID 子目录删掉,新近的与名字不是 GUID 的留着;
    /// 删空的根目录一并删掉。
    /// </summary>
    [TestMethod]
    public void Sweep_RemovesOnlyStaleGuidBatches_AndEmptyRoots()
    {
        string temp = Path.Combine(Path.GetTempPath(), "vela-legacy-drag-" + Guid.NewGuid().ToString("N"));
        try
        {
            string drag = Path.Combine(temp, "velashell-remote-drag");
            string stage = Path.Combine(temp, "velashell-drag-stage");
            string stale = CreateBatch(drag, Guid.NewGuid().ToString("N"), DateTime.UtcNow.AddDays(-2));
            string fresh = CreateBatch(drag, Guid.NewGuid().ToString("N"), DateTime.UtcNow);
            string foreign = CreateBatch(drag, "not-a-guid", DateTime.UtcNow.AddDays(-2));
            CreateBatch(stage, Guid.NewGuid().ToString("N"), DateTime.UtcNow.AddDays(-3));

            LegacyRemoteDragCache.Sweep(temp);

            Assert.IsFalse(Directory.Exists(stale));
            Assert.IsTrue(Directory.Exists(fresh));
            Assert.IsTrue(Directory.Exists(foreign));
            Assert.IsFalse(Directory.Exists(stage), "暂存根目录清空后应删掉。");
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [TestMethod]
    public void Sweep_WithoutLegacyRoots_DoesNothing()
    {
        string temp = Path.Combine(Path.GetTempPath(), "vela-legacy-drag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            LegacyRemoteDragCache.Sweep(temp);
            Assert.IsEmpty(Directory.GetFileSystemEntries(temp));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static string CreateBatch(string root, string name, DateTime lastWriteUtc)
    {
        string directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "0"), "x");
        Directory.SetLastWriteTimeUtc(directory, lastWriteUtc);
        return directory;
    }
}
