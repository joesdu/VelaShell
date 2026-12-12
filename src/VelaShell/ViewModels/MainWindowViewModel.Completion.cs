using VelaShell.Core.Sftp;
using VelaShell.Core.Ssh;
using VelaShell.Services;

namespace VelaShell.ViewModels;

public partial class MainWindowViewModel
{
    /// <summary>给一个终端标签配上 <c>cd</c> 目录候选:本地终端列本机目录,SSH 终端经本会话的 SFTP 列对端目录。</summary>
    internal DirectorySuggestionProvider CreateDirectorySuggestions(TerminalTabViewModel tab) =>
        new(() => DirectoryCompletionContextFor(tab), (directory, context, token) => ListSubdirectoriesAsync(tab, directory, context, token));

    /// <summary>此刻能不能给这个标签列目录、按什么语法;不能时为 null(补全退回命令历史)。</summary>
    private DirectoryCompletionContext? DirectoryCompletionContextFor(TerminalTabViewModel tab)
    {
        if (_latestSettings?.TerminalBehavior.DirectoryCompletion == false
            || !tab.IsConnected
            || tab.DirectoryCompletionWorkingDirectory is not { } cwd)
        {
            return null;
        }
        if (tab.LocalShell is { } shell)
        {
            bool windows = OperatingSystem.IsWindows();
            return shell.Id.ToLowerInvariant() switch
            {
                // WSL 的路径在 Linux 那边,不在本机文件系统上。
                "wsl" => null,
                "pwsh" or "powershell" => new(cwd, DirectoryCompletionStyle.PowerShell, windows, windows),
                "cmd" => new(cwd, DirectoryCompletionStyle.Cmd, WindowsPaths: true, IgnoreCase: true),
                _ => new(cwd, DirectoryCompletionStyle.Posix, WindowsPaths: false, IgnoreCase: windows)
            };
        }
        if (!tab.IsSshTerminal || tab.SessionId == Guid.Empty)
        {
            return null;
        }
        return tab.RemoteShellKind switch
        {
            RemoteShellKind.NonPosix => new(cwd, DirectoryCompletionStyle.WindowsRemote, WindowsPaths: true, IgnoreCase: true),
            RemoteShellKind.Bash or RemoteShellKind.Zsh or RemoteShellKind.Fish or RemoteShellKind.PosixSh
                => new(cwd, DirectoryCompletionStyle.Posix, WindowsPaths: false, IgnoreCase: false),
            // 探不出 shell 种类时不知道该按哪套语法写,宁可不列。
            _ => null
        };
    }

    private async Task<RemoteSubdirectoryNames> ListSubdirectoriesAsync(
        TerminalTabViewModel tab, string directory, DirectoryCompletionContext context, CancellationToken token)
    {
        if (tab.LocalShell is not null)
        {
            return await LocalDirectoryLister.ListAsync(directory, DirectorySuggestionProvider.MaxNames, token).ConfigureAwait(false);
        }
        if (_sftpService is not { } files || tab.SessionId == Guid.Empty)
        {
            throw new InvalidOperationException("The terminal has no SFTP session.");
        }
        Guid sessionId = tab.SessionId;
        if (directory.StartsWith("~/", StringComparison.Ordinal))
        {
            // SFTP 的起始目录就是登录用户的主目录。
            string home = await files.GetWorkingDirectoryAsync(sessionId, token).ConfigureAwait(false);
            directory = home.TrimEnd('/') + "/" + directory[2..];
        }
        if (context.WindowsPaths)
        {
            // Windows OpenSSH 的 SFTP 路径是 /C:/x;shell 报来的是 C:\x。
            directory = DirectoryCompletionPaths.ToWindowsSftpPath(directory)
                ?? throw new NotSupportedException("The reported directory is not a drive path.");
        }
        return await files.ListSubdirectoryNamesAsync(sessionId, directory, DirectorySuggestionProvider.MaxScannedEntries, token)
            .ConfigureAwait(false);
    }
}
