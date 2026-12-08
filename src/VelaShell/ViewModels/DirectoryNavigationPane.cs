using System.Collections.ObjectModel;
using ReactiveUI;
using ReactiveUI.Primitives;
using VelaShell.Core.Models;
using VelaShell.Core.Sftp;

namespace VelaShell.ViewModels;

internal sealed record DirectoryNavigationItem(string Name, string FullPath);
internal sealed record DirectoryNavigationListing(string Path, IReadOnlyList<DirectoryNavigationItem> Entries);

/// <summary>选择窗口共用的目录导航,只提交成功的列举,不持有主资源管理器状态。</summary>
internal sealed class DirectoryNavigationPane(
    Func<string, string, CancellationToken, Task<DirectoryNavigationListing>> list,
    Func<string, string> parent, bool isLocal = false, CancellationToken lifetime = default) : ReactiveObject, IDisposable
{
    private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    private CancellationTokenSource? _navigation;
    private long _version;
    private bool _disposed;

    internal static DirectoryNavigationPane CreateRemote(ISftpService service, Guid sessionId, CancellationToken lifetime = default) =>
        new(async (input, current, ct) =>
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                throw new IOException(Core.Resources.Strings.Get("Sftp_UploadMappingInvalidRemote"));
            }
            string path = input;
            if (path.StartsWith('~'))
            {
                path = await service.ExpandPathAsync(sessionId, path, ct)
                    ?? throw new IOException(Core.Resources.Strings.Get("Sftp_UploadMappingInvalidRemote"));
            }
            if (!path.StartsWith('/'))
            {
                path = current.TrimEnd('/') + "/" + path;
            }
            path = RemoteDirectoryBookmark.NormalizeRemotePath(path);
            List<RemoteFileInfo> entries = await service.ListDirectoryAsync(sessionId, path, ct);
            return new(path, [.. entries.Where(item => item.IsDirectory && item.Name is not "." and not "..")
                .Select(item => new DirectoryNavigationItem(item.Name, item.FullPath))]);
        }, path => RemoteDirectoryBookmark.NormalizeRemotePath(path + "/.."), lifetime: lifetime);
    public bool IsLocal { get; } = isLocal;
    public ObservableCollection<DirectoryNavigationItem> Entries { get; } = [];
    public string CurrentPath { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = string.Empty;
    public string InputPath { get; set => this.RaiseAndSetIfChanged(ref field, value); } = string.Empty;
    public bool IsBusy { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool HasLoaded { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? ErrorMessage { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public DirectoryNavigationItem? SelectedItem
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(SelectedPath));
        }
    }
    public string SelectedPath => SelectedItem?.FullPath ?? CurrentPath;
    public Task<bool> GoUpAsync() => NavigateAsync(parent(CurrentPath));
    internal void ReportError(string message)
    {
        if (!_disposed) { ErrorMessage = message; }
    }

    public async Task<bool> NavigateAsync(string path)
    {
        if (_disposed)
        {
            return false;
        }
        long version = ++_version;
        _navigation?.Cancel();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _navigation = cancellation;
        IsBusy = true;
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            DirectoryNavigationListing listing = await list(path, CurrentPath, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (_disposed || version != _version)
            {
                return false;
            }
            CurrentPath = InputPath = listing.Path;
            SelectedItem = null;
            Entries.Clear();
            foreach (DirectoryNavigationItem item in listing.Entries.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                Entries.Add(item);
            }
            HasLoaded = true;
            ErrorMessage = null;
            this.RaisePropertyChanged(nameof(SelectedPath));
            return true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_disposed && version == _version)
            {
                ErrorMessage = ex.Message;
            }
            return false;
        }
        finally
        {
            if (!_disposed && version == _version)
            {
                IsBusy = false;
                _navigation = null;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        ++_version;
        _lifetime.Cancel();
        _navigation = null;
        _lifetime.Dispose();
    }
}
