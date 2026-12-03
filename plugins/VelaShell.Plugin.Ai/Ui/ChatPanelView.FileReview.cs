using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace VelaShell.Plugin.Ai.Ui;

public partial class ChatPanelView
{
    private readonly HashSet<ChangedFileEntry> _reviewing = [];
    private readonly HashSet<ChangedFileList> _batchReviews = [];
    private ChangedFileList? _confirmDiscardList;
    private (ChangedFileEntry Entry, int Revision)[] _confirmDiscardEntries = [];
    private readonly HashSet<FileDiffDocumentView> _fallbackDiffViews = [];

    private IEnumerable<FileDiffDocumentView> ReviewViews() => _diffDocuments.Values.Where(p => p.Panel.IsOpen)
        .Select(p => p.View).Concat(_fallbackDiffViews).Distinct();

    Task<string?> IFileDiffHost.ReviewAsync(ChangedFileEntry entry, int revision, bool keep) => ReviewFileAsync(entry, revision, keep);

    private async Task<string?> ReviewFileAsync(ChangedFileEntry entry, int revision, bool keep)
    {
        ChangedFileList list = entry.Owner;
        if (!list.Entries.Contains(entry) || revision != entry.Revision || !_reviewing.Add(entry)) return "DiffReviewConflict";
        FileDiffDocumentView[] views = [.. ReviewViews().Where(view => view.Document.RawLocation == entry.Location && view.Document.Path == entry.Path)];
        bool locked = false;
        try
        {
            if (views.Any(view => view.IsDirty || view.IsBusy)) return "DiffReviewDraft";
            foreach (FileDiffDocumentView? view in views) view.SetBusy(true);
            locked = true;
            if (!keep)
            {
                if (!entry.CanRestore) return "DiffReviewUnavailable";
                string? error = await FileTexts.RestoreAsync(entry.Snapshot());
                if (error is not null) return error;
            }
            if (revision != entry.Revision || !list.Remove(entry)) return "DiffReviewConflict";
            foreach (FileDiffDocumentView? view in ReviewViews().ToArray()) view.FinishReview(entry, keep);
            return null;
        }
        finally
        {
            _reviewing.Remove(entry);
            if (locked) foreach (FileDiffDocumentView? view in views) view.SetBusy(false);
            if (list == ActiveConversation.ChangedFiles && !_batchReviews.Contains(list)) RefreshChangedFiles();
        }
    }

    private async Task ReviewAllAsync(ChangedFileList list, (ChangedFileEntry Entry, int Revision)[] entries, bool keep)
    {
        if (!_batchReviews.Add(list)) return;
        _confirmDiscardList = null;
        _confirmDiscardEntries = [];
        RefreshChangedFiles();
        try
        {
            foreach ((ChangedFileEntry? entry, int revision) in entries.Reverse())
            {
                if (!list.Entries.Contains(entry)) continue;
                string? error = await ReviewFileAsync(entry, revision, keep);
                if (error is not null)
                {
                    entry.ReviewError = _loc[error];
                    _changedFilesExpanded = true;
                }
            }
        }
        finally
        {
            _batchReviews.Remove(list);
            RefreshChangedFiles();
        }
    }

    private Button ReviewButton(string name, string label, TextActionRole role, Action click)
    {
        var button = new Button { Name = name, Content = _loc[label], Height = 24, Padding = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center };
        TextActionStyle.Apply(button, role);
        button[!TextBlock.FontSizeProperty] = new DynamicResourceExtension("VelaFontSize11");
        AutomationProperties.SetName(button, _loc[label]);
        button.Click += (_, e) => { e.Handled = true; click(); };
        return button;
    }

    private StackPanel BatchActions(ChangedFileList list)
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, IsEnabled = !_batchReviews.Contains(list) };
        if (_confirmDiscardList == list)
        {
            actions.Children.Add(ReviewButton("ChangedFilesConfirmDiscard", "DiffConfirmDiscard", TextActionRole.Danger, () => _ = ReviewAllAsync(list, _confirmDiscardEntries, keep: false)));
            actions.Children.Add(ReviewButton("ChangedFilesCancelDiscard", "Cancel", TextActionRole.Secondary, () => { _confirmDiscardList = null; _confirmDiscardEntries = []; RefreshChangedFiles(); }));
        }
        else
        {
            actions.Children.Add(ReviewButton("ChangedFilesKeepAll", "DiffKeepAll", TextActionRole.Primary, () => _ = ReviewAllAsync(list, [.. list.Entries.Select(e => (e, e.Revision))], keep: true)));
            actions.Children.Add(ReviewButton("ChangedFilesDiscardAll", "DiffDiscardAll", TextActionRole.Danger, () =>
            {
                _confirmDiscardList = list;
                _confirmDiscardEntries = [.. list.Entries.Select(e => (e, e.Revision))];
                RefreshChangedFiles();
            }));
        }
        return actions;
    }
}
