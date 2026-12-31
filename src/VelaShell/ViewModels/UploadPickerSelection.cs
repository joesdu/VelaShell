using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using ReactiveUI;
using ReactiveUI.Primitives;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Services;

namespace VelaShell.ViewModels;

/// <summary>按 Id 复用的映射条目,更新标记不重建或移动列表中的控件。</summary>
internal sealed class UploadMappingItem(UploadDirectoryMapping mapping, bool isCurrent) : ReactiveObject
{
    public UploadDirectoryMapping Mapping { get; private set; } = mapping;
    public bool IsCurrent { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = isCurrent;
    public string RemotePath => Mapping.RemotePath;
    public string LocalPath => Mapping.LocalPath;

    public void Update(UploadDirectoryMapping value, bool current)
    {
        string remote = RemotePath;
        string local = LocalPath;
        Mapping = value;
        if (remote != RemotePath) { this.RaisePropertyChanged(nameof(RemotePath)); }
        if (local != LocalPath) { this.RaisePropertyChanged(nameof(LocalPath)); }
        IsCurrent = current;
    }
}

/// <summary>上传专用勾选与映射状态,独立于文件列表的高亮和定位。</summary>
internal sealed class UploadPickerSelection : IDisposable
{
    private static readonly ILogger Log = AppLog.For("UploadPicker");
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly LocalFilePaneViewModel _browser;
    private readonly UploadPickerStateStore _store;
    private readonly UploadPickerContext? _context;
    private readonly HashSet<string> _checked = [with(PathComparer)];
    private string _directory;
    private bool _disposed;
    private long _restoreVersion;
    private long _saveVersion;
    private Task _pendingSave = Task.CompletedTask;
    private Task _pendingOperation = Task.CompletedTask;
    private CancellationTokenSource? _mappingNavigation;
    private bool _stopping;
    private Task? _closeSave;

    public UploadPickerSelection(LocalFilePaneViewModel browser, UploadPickerStateStore store, UploadPickerContext? context)
    {
        _browser = browser;
        _store = store;
        _context = context is null ? null : context with
        {
            RemotePath = RemoteDirectoryBookmark.NormalizeRemotePath(context.RemotePath),
        };
        TargetRemotePath = _context?.RemotePath ?? string.Empty;
        _directory = browser.CurrentPath;
        browser.PropertyChanged += OnBrowserPropertyChanged;
        browser.Entries.CollectionChanged += OnEntriesChanged;
    }

    public event EventHandler? Changed;
    public ObservableCollection<UploadMappingItem> Mappings { get; } = [];
    public string? ErrorMessage { get; private set; }
    public string TargetRemotePath { get; private set; }
    public string ServerName => _context?.ServerName ?? string.Empty;
    public Guid? ActiveMappingId { get; private set; }
    public bool CanManageMappings => _context?.ProfileId is not null;
    public bool IsRestoring { get; private set; }
    private IEnumerable<LocalFileEntry> EligibleEntries => _browser.VisibleCandidates;
    private IEnumerable<LocalFileEntry> DisplayedEntries => _browser.Entries.Where(entry => !entry.IsParentEntry);

    public IReadOnlyList<LocalFileEntry> CheckedEntries =>
        [.. EligibleEntries.Where(entry => _checked.Contains(entry.FullPath))];
    public bool HasEntries => DisplayedEntries.Any();
    public bool? AllChecked
    {
        get
        {
            List<LocalFileEntry> displayed = [.. DisplayedEntries];
            if (displayed.Count == 0)
            {
                return false;
            }
            int checkedCount = displayed.Count(IsChecked);
            return checkedCount == 0 ? false : checkedCount == displayed.Count ? true : null;
        }
    }

    public bool IsChecked(LocalFileEntry entry) => !entry.IsParentEntry && _checked.Contains(entry.FullPath);

    public void SetChecked(LocalFileEntry entry, bool value)
    {
        if (_disposed || _stopping || IsRestoring || entry.IsParentEntry || !_browser.Entries.Contains(entry))
        {
            return;
        }
        bool changed = value ? _checked.Add(entry.FullPath) : _checked.Remove(entry.FullPath);
        if (changed)
        {
            ErrorMessage = null;
            Save(userChangedChecks: true);
            RaiseChanged();
        }
    }

    public void SetCheckedRange(IEnumerable<LocalFileEntry> entries, bool value)
    {
        if (_disposed || _stopping || IsRestoring)
        {
            return;
        }
        HashSet<string> allowed = [with(PathComparer), .. EligibleEntries.Select(entry => entry.FullPath)];
        bool changed = false;
        foreach (LocalFileEntry entry in entries)
        {
            if (!entry.IsParentEntry && allowed.Contains(entry.FullPath))
            {
                changed |= value ? _checked.Add(entry.FullPath) : _checked.Remove(entry.FullPath);
            }
        }
        if (changed)
        {
            ErrorMessage = null;
            Save(userChangedChecks: true);
            RaiseChanged();
        }
    }

    public void SetAll(bool value)
    {
        if (_disposed || _stopping || IsRestoring)
        {
            return;
        }
        if (_browser.FilterText.Length == 0)
        {
            _checked.Clear();
            if (value)
            {
                _checked.UnionWith(DisplayedEntries.Select(entry => entry.FullPath));
            }
        }
        else if (value)
        {
            _checked.UnionWith(DisplayedEntries.Select(entry => entry.FullPath));
        }
        else
        {
            _checked.ExceptWith(DisplayedEntries.Select(entry => entry.FullPath));
        }
        ErrorMessage = null;
        Save(userChangedChecks: true);
        RaiseChanged();
    }

    public async Task InitializeAsync()
    {
        long version = ++_restoreVersion;
        IsRestoring = true;
        RaiseChanged();
        try
        {
            if (_browser.Roots.Count == 0)
            {
                await _browser.RefreshRootsAsync();
                if (!IsCurrent(version))
                {
                    return;
                }
            }
            UploadPickerState state = await _store.LoadAsync();
            if (!IsCurrent(version))
            {
                return;
            }
            SetMappings(state);
            UploadDirectoryMapping? exact = state.Mappings.Where(item => item.ProfileId == _context?.ProfileId
                && item.RemotePath == _context?.RemotePath).OrderByDescending(item => item.SavedOrder).FirstOrDefault();
            UploadDirectoryMapping? mapping = exact;
            if (exact is not null && _context?.ProfileId is { } profile
                && state.LastUploadedMappings.TryGetValue(profile, out Guid last))
            {
                // 最近上传只在入口远端目录的几条本地绑定之间挑:指向别的远端目录的记录不能接管目标,
                // 否则主面板停在入口目录,文件却静默传进另一个目录。
                mapping = state.Mappings.FirstOrDefault(item => item.ProfileId == profile && item.Id == last
                    && item.RemotePath == _context.RemotePath) ?? exact;
            }
            if (mapping is not null)
            {
                ActiveMappingId = mapping.Id;
                TargetRemotePath = mapping.RemotePath;
                UpdateMarkers();
            }
            bool restored = mapping is not null && await NavigateAsync(mapping.LocalPath);
            if (!IsCurrent(version))
            {
                return;
            }
            if (mapping is not null && !restored)
            {
                ErrorMessage = Strings.Format("Sftp_UploadMappingUnavailable", mapping.LocalPath);
            }
            // 只恢复映射自己记住的勾选。全局的上次勾选由所有连接共用写入,临时连接若照搬,
            // 会预先勾上在别的服务器上传过的文件,焦点在列表上时一个 Enter 就传出去了。
            string[] paths = restored ? mapping!.CheckedPaths : [];
            if (!restored)
            {
                restored = await NavigateAsync(state.LocalPath);
            }
            if (!restored && IsCurrent(version))
            {
                await _browser.LoadInitialAsync();
                paths = [];
            }
            if (!IsCurrent(version))
            {
                return;
            }
            _directory = _browser.CurrentPath;
            // 入口远端目录还没有映射时不在这里建:每打开一次就多一条、永不回收。真正上传时才记(见 Submit)。
            RestoreChecks(paths);
        }
        finally
        {
            FinishRestore(version);
        }
    }

    public Task ApplyMappingAsync(UploadMappingItem item, Func<string, CancellationToken, Task<bool>>? navigateRemote = null)
    {
        Task operation = ApplyMappingCoreAsync(item, navigateRemote);
        _pendingOperation = operation;
        return operation;
    }

    private async Task ApplyMappingCoreAsync(UploadMappingItem item, Func<string, CancellationToken, Task<bool>>? navigateRemote)
    {
        if (_disposed || _stopping) { return; }
        CancelMappingNavigation();
        using var navigation = new CancellationTokenSource();
        _mappingNavigation = navigation;
        long version = ++_restoreVersion;
        ++_saveVersion;
        IsRestoring = true;
        bool applied = false;
        RaiseChanged();
        try
        {
            // 重新读取,避免点击时携带的 UI 快照比刚完成的勾选保存更旧。
            UploadPickerState state = await _store.LoadAsync();
            UploadDirectoryMapping? mapping = state.Mappings.FirstOrDefault(candidate =>
                candidate.Id == item.Mapping.Id && candidate.ProfileId == _context?.ProfileId);
            if (!IsCurrent(version) || mapping is null)
            {
                return;
            }
            LocalFilePaneViewModel.PreparedDirectory prepared;
            try
            {
                prepared = await _browser.PrepareDirectoryAsync(mapping.LocalPath, navigation.Token);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                Log.LogWarning("Open upload mapping local directory {Path} failed: {Error}", mapping.LocalPath, ex.Message);
                if (IsCurrent(version))
                {
                    ErrorMessage = Strings.Format("Sftp_UploadMappingUnavailable", mapping.LocalPath);
                }
                return;
            }
            if (!IsCurrent(version) || navigation.IsCancellationRequested) { return; }
            if (navigateRemote is not null)
            {
                bool opened;
                try { opened = await navigateRemote(mapping.RemotePath, navigation.Token); }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    Log.LogWarning("Open upload mapping remote directory {Path} failed: {Error}", mapping.RemotePath, ex.Message);
                    opened = false;
                }
                if (!IsCurrent(version) || navigation.IsCancellationRequested) { return; }
                if (!opened)
                {
                    ErrorMessage = Strings.Format("Sftp_UploadMappingRemoteUnavailable", mapping.RemotePath);
                    return;
                }
            }
            if (IsCurrent(version))
            {
                _browser.CommitPreparedDirectory(prepared, navigation.Token);
                ActiveMappingId = mapping.Id;
                TargetRemotePath = mapping.RemotePath;
                RestoreChecks(mapping.CheckedPaths);
                _directory = _browser.CurrentPath;
                ErrorMessage = null;
                SetMappings(state);
                applied = true;
            }
        }
        catch (OperationCanceledException) when (navigation.IsCancellationRequested || !IsCurrent(version))
        {
            // 取消、被新选择取代或窗口关闭,均不提交暂存结果。
        }
        finally
        {
            if (ReferenceEquals(_mappingNavigation, navigation)) { _mappingNavigation = null; }
            FinishRestore(version, applied);
        }
    }

    public Task AddMappingAsync(string remotePath, string localPath)
    {
        Task operation = AddMappingCoreAsync(remotePath, localPath);
        _pendingOperation = operation;
        return operation;
    }

    private async Task AddMappingCoreAsync(string remotePath, string localPath)
    {
        if (_disposed || _stopping || !CanManageMappings || IsRestoring)
        {
            return;
        }
        (UploadPickerState state, bool saved, Guid mappingId) = await _store.AddMappingAsync(_context! with { RemotePath = remotePath }, localPath);
        if (!_disposed && !_stopping)
        {
            AcceptState(state, saved);
            await ApplyMappingAsync(Mappings.Single(item => item.Mapping.Id == mappingId));
        }
    }

    public Task DeleteMappingAsync(UploadMappingItem item)
    {
        Task operation = DeleteMappingCoreAsync(item);
        _pendingOperation = operation;
        return operation;
    }

    private async Task DeleteMappingCoreAsync(UploadMappingItem item)
    {
        if (_disposed || _stopping || _context?.ProfileId is not { } profile)
        {
            return;
        }
        CancelMappingNavigation();
        long version = ++_restoreVersion;
        ++_saveVersion;
        IsRestoring = true;
        if (ActiveMappingId == item.Mapping.Id)
        {
            ActiveMappingId = null;
            _checked.Clear();
            UpdateMarkers();
        }
        RaiseChanged();
        try
        {
            (UploadPickerState state, bool saved) = await _store.DeleteMappingAsync(profile, item.Mapping.Id);
            if (IsCurrent(version))
            {
                ErrorMessage = null;
                AcceptState(state, saved);
            }
        }
        finally
        {
            if (IsCurrent(version))
            {
                IsRestoring = false;
                RaiseChanged();
            }
        }
    }

    public UploadSelectionResult? Submit()
    {
        if (_disposed || _stopping || IsRestoring || _browser.IsDirectoryLoading || CheckedEntries.Count == 0)
        {
            return null;
        }
        var result = new UploadSelectionResult([.. CheckedEntries.Select(entry => entry.FullPath)], TargetRemotePath, ActiveMappingId);
        Save(userChangedChecks: true);
        if (_context?.ProfileId is { } profile)
        {
            // 没有映射的远端目录在第一次真正上传时才记一条(本地目录 + 这次的勾选)。
            _pendingSave = ActiveMappingId is { } id
                ? MarkUploadedAsync(++_saveVersion, profile, id)
                : RecordUploadMappingAsync(++_saveVersion, profile, NormalizeDirectory(_browser.CurrentPath), [.. _checked]);
        }
        return result;
    }

    private async Task RecordUploadMappingAsync(long version, Guid profile, string directory, string[] paths)
    {
        (_, _, Guid id) = await _store.AddMappingAsync(_context! with { RemotePath = TargetRemotePath }, directory, paths);
        await MarkUploadedAsync(version, profile, id);
    }

    private async Task MarkUploadedAsync(long version, Guid profile, Guid id)
    {
        (UploadPickerState state, bool saved) = await _store.MarkUploadedAsync(profile, id);
        if (!_disposed && version == _saveVersion)
        {
            AcceptState(state, saved);
        }
    }

    public async Task FlushAsync()
    {
        // 导航结束时还会排入一次保存,先等操作结束再取最新写入。
        try { await _pendingOperation; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 操作入口负责显示错误;关闭时仍要排空其他已经排队的写入。
        }
        await _pendingSave;
    }

    public Task PrepareCloseAsync()
    {
        if (_closeSave is not null) { return _closeSave; }
        _stopping = true;
        CancelMappingNavigation();
        ++_restoreVersion;
        ++_saveVersion;
        return _closeSave = FlushStoreOnCloseAsync();
    }

    private async Task FlushStoreOnCloseAsync()
    {
        // 等待已经入队的写入,不等待可能忽略取消的目录列举。停止后不会再提交新写入。
        await _store.LoadAsync();
        await _pendingSave;
    }

    private void CancelMappingNavigation()
    {
        CancellationTokenSource? previous = _mappingNavigation;
        _mappingNavigation = null;
        previous?.Cancel();
    }
    public void ReportError(string message) { ErrorMessage = message; RaiseChanged(); }
    private bool IsCurrent(long version) => !_disposed && !_stopping && version == _restoreVersion;

    private void FinishRestore(long version, bool save = true)
    {
        if (IsCurrent(version))
        {
            IsRestoring = false;
            if (save) { Save(); }
            RaiseChanged();
        }
    }

    private async Task<bool> NavigateAsync(string path)
    {
        if (_disposed || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        try
        {
            string canonical = RemoteDirectoryBookmark.NormalizeLocalPath(path);
            await _browser.NavigateToAsync(canonical);
            return !_disposed && _browser.ErrorMessage is null && PathComparer.Equals(_browser.CurrentPath, canonical);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Log.LogWarning("Open upload picker directory {Path} failed: {Error}", path, ex.Message);
            return false;
        }
    }

    private void RestoreChecks(IEnumerable<string> paths)
    {
        string[] snapshot = [.. paths];
        if (!_browser.ShowHiddenFiles && _browser.HasHiddenMatch(snapshot))
        {
            _browser.ShowHiddenFiles = true;
        }
        _checked.Clear();
        _checked.UnionWith(snapshot);
        ReconcileChecks();
    }

    private void OnBrowserPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!IsRestoring && e.PropertyName == nameof(LocalFilePaneViewModel.CurrentPath)
            && !PathComparer.Equals(NormalizeDirectory(_directory), NormalizeDirectory(_browser.CurrentPath)))
        {
            _directory = _browser.CurrentPath;
            _checked.Clear();
            // 手动离开映射目录再回来(进子目录后按「上一级」/「后退」):恢复映射记住的勾选。
            // 不恢复的话,紧接着的列表刷新会把空勾选当作映射的新勾选写回磁盘。
            // CurrentPath 先变、条目随后整体替换,替换时的对账会去掉已经不存在的项。
            if (ActiveMappingId is { } id
                && Mappings.FirstOrDefault(item => item.Mapping.Id == id)?.Mapping is { } mapping
                && PathComparer.Equals(NormalizeDirectory(mapping.LocalPath), NormalizeDirectory(_directory)))
            {
                if (!_browser.ShowHiddenFiles && _browser.HasHiddenMatch(mapping.CheckedPaths))
                {
                    _browser.ShowHiddenFiles = true;
                }
                _checked.UnionWith(mapping.CheckedPaths);
            }
            ErrorMessage = null;
        }
        RaiseChanged();
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!IsRestoring)
        {
            ReconcileChecks();
            Save();
        }
        RaiseChanged();
    }

    private void ReconcileChecks() => _checked.IntersectWith(
        EligibleEntries.Select(entry => entry.FullPath));
    private static string NormalizeDirectory(string path) => path.Length == 0 ? path
        : RemoteDirectoryBookmark.NormalizeLocalPath(path);

    private void Save(bool userChangedChecks = false)
    {
        if (!_disposed && !_stopping && _browser.CurrentPath.Length > 0 && (_browser.ErrorMessage is null || userChangedChecks))
        {
            _pendingSave = SaveCoreAsync(++_saveVersion, ActiveMappingId, NormalizeDirectory(_browser.CurrentPath), [.. _checked]);
        }
    }

    private async Task SaveCoreAsync(long version, Guid? id, string directory, string[] paths)
    {
        (UploadPickerState state, bool saved) = await _store.SaveSelectionAsync(_context, id, directory, paths, updateMapping: true);
        if (!_disposed && version == _saveVersion)
        {
            AcceptState(state, saved);
        }
    }

    private void AcceptState(UploadPickerState state, bool saved)
    {
        SetMappings(state);
        if (!saved)
        {
            ErrorMessage = Strings.Get("Sftp_UploadMemorySaveFailed");
        }
        RaiseChanged();
    }

    private void SetMappings(UploadPickerState state)
    {
        UploadDirectoryMapping[] incoming = [.. state.Mappings.Where(item => item.ProfileId == _context?.ProfileId)];
        var ids = incoming.Select(item => item.Id).ToHashSet();
        for (int i = Mappings.Count - 1; i >= 0; i--)
        {
            if (!ids.Contains(Mappings[i].Mapping.Id)) { Mappings.RemoveAt(i); }
        }
        var existing = Mappings.ToDictionary(item => item.Mapping.Id);
        foreach (UploadDirectoryMapping mapping in incoming)
        {
            if (existing.TryGetValue(mapping.Id, out UploadMappingItem? row))
            {
                row.Update(mapping.Clone(), mapping.Id == ActiveMappingId);
            }
            else
            {
                Mappings.Add(new(mapping.Clone(), mapping.Id == ActiveMappingId));
            }
        }
    }

    private void UpdateMarkers()
    {
        foreach (UploadMappingItem item in Mappings) { item.Update(item.Mapping, item.Mapping.Id == ActiveMappingId); }
    }

    private void RaiseChanged()
    {
        if (!_disposed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _stopping = true;
        CancelMappingNavigation();
        ++_restoreVersion;
        _browser.PropertyChanged -= OnBrowserPropertyChanged;
        _browser.Entries.CollectionChanged -= OnEntriesChanged;
    }
}
