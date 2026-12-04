using System.Runtime.Versioning;
using Microsoft.Win32;

namespace VelaShell.Core.Archives;

/// <summary>找本机装的 WinRAR。</summary>
public static class WinRarLocator
{
    /// <summary>
    /// WinRAR.exe 的完整路径;没装为 null。依次看安装程序写的 <c>HKLM\SOFTWARE\WinRAR</c>(<c>exe64</c> / <c>exe32</c>)、
    /// App Paths 注册、再看 Program Files 下的默认位置;每个候选都要文件真的在。
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static string? Find()
    {
        foreach (string? candidate in Candidates())
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<string?> Candidates()
    {
        foreach (RegistryKey hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            yield return ReadValue(hive, @"SOFTWARE\WinRAR", "exe64");
            yield return ReadValue(hive, @"SOFTWARE\WinRAR", "exe32");
            yield return ReadValue(hive, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\WinRAR.exe", null);
        }
        foreach (Environment.SpecialFolder folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            string root = Environment.GetFolderPath(folder);
            if (root.Length > 0)
            {
                yield return Path.Combine(root, "WinRAR", "WinRAR.exe");
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadValue(RegistryKey hive, string path, string? name)
    {
        try
        {
            using RegistryKey? key = hive.OpenSubKey(path);
            return key?.GetValue(name) is string value ? value.Trim('"') : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
