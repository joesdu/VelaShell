namespace VelaShell.Core.Sftp;

/// <summary>
/// 一个远端目录下子目录的名称(终端 <c>cd</c> 补全用),最多看一定数量的条目就停。
/// </summary>
/// <param name="Names">子目录名(含指向目录的符号链接),顺序同服务端返回,不含 <c>.</c> 与 <c>..</c>。</param>
/// <param name="Truncated">看到上限就停了,目录里还有没看的条目。</param>
public sealed record RemoteSubdirectoryNames(IReadOnlyList<string> Names, bool Truncated)
{
    /// <summary>从已经列出的条目里取子目录名,最多看 <paramref name="maxEntries" /> 个条目。</summary>
    /// <param name="entries">条目名与「(跟随链接后)是不是目录」。</param>
    /// <param name="maxEntries">最多看几个条目(文件也算);不大于 0 时一个都不看。</param>
    public static RemoteSubdirectoryNames Collect(IEnumerable<(string Name, bool IsDirectory)> entries, int maxEntries)
    {
        var names = new List<string>();
        int seen = 0;
        foreach ((string name, bool isDirectory) in entries)
        {
            if (name is "." or "..")
            {
                continue;
            }
            if (seen++ >= maxEntries)
            {
                return new(names, Truncated: true);
            }
            if (isDirectory)
            {
                names.Add(name);
            }
        }
        return new(names, Truncated: false);
    }
}
