using System.ComponentModel;
using VelaShell.ViewModels;

namespace VelaShell.Views;

public partial class LocalFilePaneView
{
    private readonly FilePaneRename<LocalFileEntry> _rename;
    private LocalFilePaneViewModel? _renameVm;

    private FilePaneRename<LocalFileEntry> CreateRename() => new(this, FileList,
        entry => entry is { IsParentEntry: false } && DataContext is LocalFilePaneViewModel vm
            && vm.Entries.Contains(entry) && vm.SelectedEntries.Count == 1,
        (entry, name, token) => DataContext is LocalFilePaneViewModel vm
            ? vm.CommitRenameAsync(entry, name, token) : Task.FromResult(false));

    private void BindRename()
    {
        UnbindRename();
        _renameVm = DataContext as LocalFilePaneViewModel;
        if (_renameVm is not { } vm) return;
        vm.RenameRequested += OnRenameRequested;
        vm.PropertyChanged += OnRenameContextChanged;
    }

    private void UnbindRename()
    {
        _rename.Cancel();
        if (_renameVm is not { } vm) return;
        vm.RenameRequested -= OnRenameRequested;
        vm.PropertyChanged -= OnRenameContextChanged;
        _renameVm = null;
    }

    private void OnRenameRequested(LocalFileEntry entry) => _rename.Request(entry);

    private void OnRenameContextChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LocalFilePaneViewModel.CurrentPath)) _rename.Cancel();
    }
}
