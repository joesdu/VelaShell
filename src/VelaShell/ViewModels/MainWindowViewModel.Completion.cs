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
                    string path = directory.StartsWith("~/", StringComparison.Ordinal)
                        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), directory[2..])
                        : directory;
                    // Git Bash 的 OSC 路径使用 /c/...;系统枚举仍使用 C:/...。
                    if (OperatingSystem.IsWindows() && path.Length >= 3
                        && path[0] == '/' && char.IsLetter(path[1]) && path[2] == '/')
                    {
                        path = path[1] + ":" + path[2..];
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
                var entries = await files.ListDirectoryAsync(sessionId, directory, token).ConfigureAwait(false);
                return entries.Where(entry => entry.IsDirectory).Select(entry => entry.Name).ToArray();
            },
            () => tab.LocalShell?.Id switch
            {
                "pwsh" or "powershell" => DirectoryCompletionStyle.PowerShell,
                "cmd" => DirectoryCompletionStyle.Cmd,
                _ => tab.RemoteShellKind == RemoteShellKind.NonPosix
                    ? DirectoryCompletionStyle.WindowsRemote : DirectoryCompletionStyle.Posix
            });
}
