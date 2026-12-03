using VelaShell.Core.Ssh;
using VelaShell.Services;

namespace VelaShell.ViewModels;

public partial class MainWindowViewModel
{
    internal DirectorySuggestionProvider CreateDirectorySuggestions(TerminalTabViewModel tab) =>
        new(
            () => tab.IsConnected ? tab.TerminalWorkingDirectory : null,
            async (directory, token) =>
            {
                if (tab.LocalShell is { } shell)
                {
                    if (shell.Id == "wsl")
                    {
                        throw new NotSupportedException("The WSL filesystem is not the host filesystem.");
                    }
                    // 目录是终端里打印出来的:主机不是本机说明是嵌套的远端 shell 在报(那个路径不在本机),
                    // 网络 / 设备路径更不能碰(UNC 会让系统拿当前账户去那台主机认证)。
                    if (!DirectoryCompletionPaths.IsLocalHost(tab.TerminalWorkingDirectoryHost)
                        || DirectoryCompletionPaths.ToLocalPath(
                            directory,
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                            OperatingSystem.IsWindows()) is not { } path)
                    {
                        throw new NotSupportedException("The reported directory is not a local path.");
                    }
                    var names = new List<string>();
                    foreach (string entry in Directory.EnumerateDirectories(path))
                    {
                        token.ThrowIfCancellationRequested();
                        names.Add(Path.GetFileName(entry));
                    }
                    return names;
                }
                if (_sftpService is not { } files || !tab.IsSshTerminal || tab.SessionId == Guid.Empty)
                {
                    throw new NotSupportedException("The terminal has no directory source.");
                }
                Guid sessionId = tab.SessionId;
                if (directory.StartsWith("~/", StringComparison.Ordinal))
                {
                    string home = await files.GetWorkingDirectoryAsync(sessionId, token).ConfigureAwait(false);
                    directory = home.TrimEnd('/') + "/" + directory[2..];
                }
                if (tab.RemoteShellKind == RemoteShellKind.NonPosix)
                {
                    // Windows OpenSSH 的 SFTP 路径是 /C:/x;shell 报来的是 C:\x。
                    directory = DirectoryCompletionPaths.ToWindowsSftpPath(directory)
                        ?? throw new NotSupportedException("The reported directory is not a drive path.");
                }
                // 只取子目录名:不查属主 / 属组,不为补全在对端执行命令。
                return await files.ListSubdirectoryNamesAsync(sessionId, directory, token).ConfigureAwait(false);
            },
            () => tab.LocalShell?.Id switch
            {
                "pwsh" or "powershell" => DirectoryCompletionStyle.PowerShell,
                "cmd" => DirectoryCompletionStyle.Cmd,
                _ => tab.RemoteShellKind == RemoteShellKind.NonPosix
                    ? DirectoryCompletionStyle.WindowsRemote : DirectoryCompletionStyle.Posix
            });
}
