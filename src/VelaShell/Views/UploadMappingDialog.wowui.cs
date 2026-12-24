using VelaShell.Core.Sftp;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>仅选择目录的远端、本地映射绑定窗口；关闭即丢弃未确认草稿。</summary>
public partial class UploadMappingDialog
{
    private readonly UploadMappingEditor? _editor;
    private readonly string? _initialRemotePath;
    private readonly string? _initialLocalPath;
    private readonly ArcScopedState<int> _vmRevision = new(0);
    private bool _closed;
    private bool _saving;
    private bool _choosingLocalDirectory;

    internal Func<string, Task<string?>>? PickLocalDirectory { get; set; }

    /// <summary>无参构造。</summary>
    public UploadMappingDialog() { }

    internal UploadMappingDialog(UploadMappingEditor editor, string? initialRemotePath = null, string? initialLocalPath = null)
    {
        _editor = editor;
        _initialRemotePath = initialRemotePath;
        _initialLocalPath = initialLocalPath;
    }

    internal static Task<UploadMappingBinding?> BindAsync(
        ISftpService service,
        Guid sessionId,
        string remotePath,
        string localPath,
        WowUIDesktopSession? owner = null) =>
        ShowAsync(service, sessionId, remotePath, localPath, owner);

    /// <summary>以模态窗口打开远端/本地目录映射绑定对话框。</summary>
    internal static async Task<UploadMappingBinding?> ShowAsync(
        ISftpService service,
        Guid sessionId,
        string remotePath,
        string localPath,
        WowUIDesktopSession? owner = null)
    {
        var editor = new UploadMappingEditor(service, sessionId);
        var dialog = new UploadMappingDialog(editor, remotePath, localPath);
        object? result = await VelaWindowHost.ShowModalAsync(
            dialog,
            LocalizedStrings.Instance["Sftp_UploadMappingBindTitle"],
            width: 920,
            height: 560,
            minWidth: 580f,
            minHeight: 360f,
            owner: owner);
        return result as UploadMappingBinding;
    }

    private bool CanBrowse { get { _ = _vmRevision.Value; return !_closed && !_saving && !_choosingLocalDirectory; } }
    private bool CanSaveNow { get { _ = _vmRevision.Value; return CanBrowse && _editor?.CanSave == true; } }

    private string RemoteInputPath { get { _ = _vmRevision.Value; return _editor?.Remote.InputPath ?? string.Empty; } }
    private bool RemoteIsBusy { get { _ = _vmRevision.Value; return _editor?.Remote.IsBusy == true; } }
    private string RemoteSelectedPath { get { _ = _vmRevision.Value; return _editor?.Remote.SelectedPath ?? string.Empty; } }
    private string RemoteError { get { _ = _vmRevision.Value; return _editor?.Remote.ErrorMessage ?? string.Empty; } }

    private string LocalInputPath { get { _ = _vmRevision.Value; return _editor?.Local.InputPath ?? string.Empty; } }
    private bool LocalIsBusy { get { _ = _vmRevision.Value; return _editor?.Local.IsBusy == true; } }
    private string LocalSelectedPath { get { _ = _vmRevision.Value; return _editor?.Local.SelectedPath ?? string.Empty; } }
    private string LocalError { get { _ = _vmRevision.Value; return _editor?.Local.ErrorMessage ?? string.Empty; } }

    private IReadOnlyList<DirItemView> RemoteEntries => BuildEntries(_editor?.Remote);
    private IReadOnlyList<DirItemView> LocalEntries => BuildEntries(_editor?.Local);

    private DirItemView[] BuildEntries(UploadDirectoryPane? pane)
    {
        _ = _vmRevision.Value;
        if (pane is null || pane.Entries.Count == 0)
        {
            return [];
        }
        string? selected = pane.SelectedItem?.FullPath;
        var items = new DirItemView[pane.Entries.Count];
        for (int i = 0; i < pane.Entries.Count; i++)
        {
            UploadDirectoryItem entry = pane.Entries[i];
            items[i] = new DirItemView(entry.Name, entry.FullPath, string.Equals(entry.FullPath, selected, StringComparison.Ordinal));
        }
        return items;
    }

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    private void Bump() => _vmRevision.Value = _vmRevision.Peek() + 1;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        if (_editor is { } editor)
        {
            disposables.Add(DialogReactiveHelper.Observe(editor.Remote, _vmRevision));
            disposables.Add(DialogReactiveHelper.Observe(editor.Local, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(editor.Remote.Entries, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(editor.Local.Entries, _vmRevision));
            disposables.Add(new ActionDisposable(() =>
            {
                _closed = true;
                editor.Dispose();
            }));
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        if (_editor is { } editor && _initialRemotePath is not null && _initialLocalPath is not null)
        {
            FireAndForget.Run(() => editor.InitializeAsync(_initialRemotePath, _initialLocalPath));
        }
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }

    private void HandleRemoteInputChange(string value) { if (_editor is { } ed) ed.Remote.InputPath = value; }
    private void HandleLocalInputChange(string value) { if (_editor is { } ed) ed.Local.InputPath = value; }

    private void HandleRemoteOpen()
    {
        if (CanBrowse && _editor is { } ed)
        {
            FireAndForget.Run(() => ed.Remote.NavigateAsync(ed.Remote.InputPath));
        }
    }

    private void HandleRemoteOpenSubmit(string _) => HandleRemoteOpen();

    private void HandleLocalOpenSubmit(string _)
    {
        if (CanBrowse && _editor is { } ed)
        {
            FireAndForget.Run(() => ed.Local.NavigateAsync(ed.Local.InputPath));
        }
    }

    private void HandleRemoteParent()
    {
        if (CanBrowse && _editor is { } ed)
        {
            FireAndForget.Run(ed.Remote.GoUpAsync);
        }
    }

    private void HandleLocalParent()
    {
        if (CanBrowse && _editor is { } ed)
        {
            FireAndForget.Run(ed.Local.GoUpAsync);
        }
    }

    private void HandleRemoteRefresh()
    {
        if (CanBrowse && _editor is { } ed)
        {
            FireAndForget.Run(() => ed.Remote.NavigateAsync(ed.Remote.CurrentPath));
        }
    }

    private void HandleLocalRefresh()
    {
        if (CanBrowse && _editor is { } ed)
        {
            FireAndForget.Run(() => ed.Local.NavigateAsync(ed.Local.CurrentPath));
        }
    }

    private void HandleRemoteSelect(string fullPath)
    {
        if (CanBrowse && _editor is { } ed)
        {
            ed.Remote.SelectedItem = ed.Remote.Entries.FirstOrDefault(e => string.Equals(e.FullPath, fullPath, StringComparison.Ordinal));
            Bump();
        }
    }

    private void HandleLocalSelect(string fullPath)
    {
        if (CanBrowse && _editor is { } ed)
        {
            ed.Local.SelectedItem = ed.Local.Entries.FirstOrDefault(e => string.Equals(e.FullPath, fullPath, StringComparison.Ordinal));
            Bump();
        }
    }

    private void HandleRemoteEnter(string fullPath)
    {
        if (CanBrowse && _editor is { } ed)
        {
            FireAndForget.Run(() => ed.Remote.NavigateAsync(fullPath));
        }
    }

    private void HandleLocalEnter(string fullPath)
    {
        if (CanBrowse && _editor is { } ed)
        {
            FireAndForget.Run(() => ed.Local.NavigateAsync(fullPath));
        }
    }

    private void HandleChooseLocalDirectory() => FireAndForget.Run(ChooseLocalDirectoryAsync);

    private async Task ChooseLocalDirectoryAsync()
    {
        if (!CanBrowse || _editor is not { } editor)
        {
            return;
        }
        _choosingLocalDirectory = true;
        Bump();
        try
        {
            string? path;
            if (PickLocalDirectory is { } pick)
            {
                path = await pick(editor.Local.CurrentPath);
            }
            else
            {
                path = await DialogFilePicker.PickFolderAsync(
                    Loc("Sftp_UploadChooseDirectory"),
                    initialDirectory: editor.Local.CurrentPath,
                    owner: DialogSession);
            }
            if (!_closed && !string.IsNullOrEmpty(path))
            {
                await editor.Local.NavigateAsync(path);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closed)
            {
                editor.Local.ReportError(LocalizedStrings.Instance.Format("Sftp_UploadDirectoryPickerFailed", ex.Message));
            }
        }
        finally
        {
            _choosingLocalDirectory = false;
            if (!_closed)
            {
                Bump();
            }
        }
    }

    private void HandleSave() => FireAndForget.Run(SaveAsync);

    private async Task SaveAsync()
    {
        if (!CanBrowse || _editor?.CanSave != true)
        {
            return;
        }
        _saving = true;
        Bump();
        try
        {
            UploadMappingBinding? binding = await _editor.ValidateAsync();
            if (!_closed && binding is not null)
            {
                Close(binding);
            }
        }
        finally
        {
            _saving = false;
            if (!_closed)
            {
                Bump();
            }
        }
    }

    private void HandleCancel() => Close(null);

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleCancel();
        }
    }

    private readonly record struct DirItemView(string Name, string FullPath, bool IsSelected);
}
