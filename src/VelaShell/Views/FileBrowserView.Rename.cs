using VelaShell.ViewModels;

namespace VelaShell.Views;

public partial class FileBrowserView
{
    private readonly FilePaneRename<RemoteFileInfoViewModel> _rename;

    private FilePaneRename<RemoteFileInfoViewModel> CreateRename() => new(this, FileList,
        file => file is { IsParentEntry: false } && DataContext is FileBrowserViewModel { IsLoading: false } vm
            && vm.Files.Contains(file) && vm.SelectedFiles.Count == 1,
        (file, name, token) => DataContext is FileBrowserViewModel vm
            ? vm.CommitRenameAsync(file, name, token) : Task.FromResult(false));

    private void OnRenameRequested(RemoteFileInfoViewModel file) => _rename.Request(file);
}
