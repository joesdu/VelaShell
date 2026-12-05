namespace VelaShell.Services;

/// <summary>
/// 清掉「远端条目拖到系统文件管理器」留下的临时目录。该功能在 1.9.6 发布、随后移除(见 plan.md),
/// 用过它的机器上可能还留着 <c>%TEMP%/velashell-remote-drag</c>(Windows 拖出缓存)与
/// <c>velashell-drag-stage</c>(Linux 暂存副本,交出后保留一天)。功能代码已不在,不清就永远没人清。
/// </summary>
internal static class LegacyRemoteDragCache
{
    private static readonly string[] RootNames = ["velashell-remote-drag", "velashell-drag-stage"];

    /// <summary>只删以 GUID 命名、一天没动过的子目录;根目录或子目录是链接时不碰(Linux 的 /tmp 是多用户共享的)。</summary>
    internal static void Sweep(string? tempRoot = null)
    {
        tempRoot ??= Path.GetTempPath();
        foreach (string name in RootNames)
        {
            string root = Path.Combine(tempRoot, name);
            try
            {
                if (!Directory.Exists(root) || IsLink(root))
                {
                    continue;
                }
                foreach (string directory in Directory.EnumerateDirectories(root))
                {
                    if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _) || IsLink(directory)
                        || Directory.GetLastWriteTimeUtc(directory) > DateTime.UtcNow.AddDays(-1))
                    {
                        continue;
                    }
                    try
                    {
                        Directory.Delete(directory, recursive: true);
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
                if (!Directory.EnumerateFileSystemEntries(root).Any())
                {
                    Directory.Delete(root);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
