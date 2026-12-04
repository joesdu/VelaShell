using System.ComponentModel;
using VelaShell.ViewModels;

namespace VelaShell.Views;

public partial class LocalPathPickerDialog
{
    private readonly FilePaneRename<LocalFileEntry> _rename;

    private void OnRenameRequested(LocalFileEntry entry) => _rename.Request(entry);

    private void OnRenameContextChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LocalFilePaneViewModel.CurrentPath)) _rename.Cancel();
    }

    private async Task<bool> CommitRenameAsync(LocalFileEntry entry, string name, CancellationToken token)
    {
        bool wasChecked = Picker.IsChecked(entry);
        bool success = await ViewModel.CommitRenameAsync(entry, name, token);
        if (!success && !_closed && ViewModel.ErrorMessage is { } error) Picker.ReportError(error);
        if (success && !_closed && wasChecked)
        {
            string target = Path.Combine(Path.GetDirectoryName(entry.FullPath)!, name.Trim());
            if (ViewModel.Entries.FirstOrDefault(item => item.FullPath == target) is { } renamed)
                Picker.SetChecked(renamed, true);
        }
        return success;
    }
}
