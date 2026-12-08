using VelaShell.Core.Models;
using VelaShell.Core.Sftp;

namespace VelaShell.ViewModels;

internal sealed record UploadMappingBinding(string RemotePath, string LocalPath);
internal sealed class UploadMappingEditor : IDisposable
{
    public DirectoryNavigationPane Remote { get; }
    public DirectoryNavigationPane Local { get; }

    public UploadMappingEditor(ISftpService service, Guid sessionId, ILocalFileSystem? localFileSystem = null)
    {
        Remote = DirectoryNavigationPane.CreateRemote(service, sessionId);
        ILocalFileSystem local = localFileSystem ?? new PhysicalLocalFileSystem();
        Local = new(async (input, current, ct) =>
        {
            string path = LocalFilePaneViewModel.ResolvePathInput(input, current)
                ?? throw new IOException(Core.Resources.Strings.Get("Sftp_UploadMappingInvalidLocal"));
            path = RemoteDirectoryBookmark.NormalizeLocalPath(path);
            IReadOnlyList<LocalFileSystemEntry> entries = await local.EnumerateAsync(path, ct);
            return new(path, [.. entries.Where(item => item.IsDirectory)
                .Select(item => new DirectoryNavigationItem(item.Name, item.FullPath))]);
        }, path => Path.GetDirectoryName(path) ?? Path.GetPathRoot(path) ?? path, isLocal: true);
    }

    public bool CanSave => Remote.HasLoaded && Local.HasLoaded && !Remote.IsBusy && !Local.IsBusy;

    public Task InitializeAsync(string remote, string local) => Task.WhenAll(Remote.NavigateAsync(remote), Local.NavigateAsync(local));

    public async Task<UploadMappingBinding?> ValidateAsync()
    {
        if (!CanSave)
        {
            return null;
        }
        // 单击选中的子目录也可直接绑定;确认时两侧都重新列举以核实仍可访问。
        string remote = Remote.InputPath != Remote.CurrentPath ? Remote.InputPath : Remote.SelectedPath;
        string local = Local.InputPath != Local.CurrentPath ? Local.InputPath : Local.SelectedPath;
        bool[] valid = await Task.WhenAll(Remote.NavigateAsync(remote), Local.NavigateAsync(local));
        return valid.All(value => value) ? new(Remote.CurrentPath, Local.CurrentPath) : null;
    }

    public void Dispose() { Remote.Dispose(); Local.Dispose(); }
}
