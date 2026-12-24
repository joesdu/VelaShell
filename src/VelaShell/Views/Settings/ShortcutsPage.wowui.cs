using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Views.Settings;

/// <summary>快捷键设置页：由 <see cref="ShortcutCatalog" /> 与 <see cref="ShortcutKeymap" /> 驱动，支持搜索、折叠分组、录键改键、冲突替换、解绑与恢复默认。</summary>
public partial class ShortcutsPage
{
    internal sealed record KeyCapView(string Key, string Label);

    internal sealed record ShortcutItemRow(
        string Key,
        ShortcutItem Item,
        string Label,
        string? Note,
        bool HasNote,
        string? Warning,
        bool HasWarning,
        string? Message,
        bool HasMessage,
        bool HasPendingReplace,
        bool IsEditable,
        bool IsRecording,
        bool HasKeys,
        bool IsUnbound,
        bool ShowsUnbound,
        bool IsCustomized,
        string CurrentShortcutText,
        IReadOnlyList<KeyCapView> KeyCaps);

    internal sealed record ShortcutGroupRow(
        string Id,
        ShortcutGroup Group,
        string Title,
        bool IsExpanded,
        string CountText,
        IReadOnlyList<ShortcutItemRow> Rows);

    /// <summary>初始化快捷键设置页。</summary>
    public ShortcutsPage()
    {
    }

    /// <summary>以指定视图模型初始化快捷键设置页。</summary>
    public ShortcutsPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
    }

    /// <inheritdoc />
    protected override void CollectWatches(
        SettingsViewModel viewModel,
        ICollection<INotifyPropertyChanged> npcTargets,
        ICollection<INotifyCollectionChanged> nccTargets)
    {
        npcTargets.Add(viewModel);
        foreach (ShortcutGroup group in viewModel.ShortcutGroups)
        {
            npcTargets.Add(group);
            nccTargets.Add(group.FilteredItems);
            foreach (ShortcutItem item in group.Items)
            {
                if (item.IsEditable)
                {
                    npcTargets.Add(item);
                }
            }
        }
    }

    private static string PageTitle => L("SetShortcuts_Title");
    private static string PageSubtitle => L("SetShortcuts_Subtitle");
    private static string EditHint => L("Sc_EditHint");
    private static string FilterPlaceholder => L("Sc_FilterPlaceholder");
    private static string ResetAllLabel => L("Sc_ResetAll");
    private static string NoMatchLabel => L("Sc_NoMatch");
    private static string ReplaceLabel => L("Sc_Replace");
    private static string CancelLabel => L("Cancel");
    private static string UnboundLabel => L("Sc_Unbound");
    private static string RecordPromptLabel => L("Sc_RecordPrompt");
    private static string EditShortcutTip => L("Sc_EditShortcut");
    private static string UnbindShortcutTip => L("Sc_UnbindShortcut");
    private static string ResetShortcutTip => L("Sc_ResetShortcut");

    private string ShortcutFilter { get { TrackRevision(); return ViewModel?.ShortcutFilter ?? string.Empty; } }
    private string ShortcutCountText { get { TrackRevision(); return ViewModel?.ShortcutCountText ?? string.Empty; } }
    private bool HasCustomShortcuts { get { TrackRevision(); return ViewModel?.HasCustomShortcuts ?? false; } }
    private bool HasShortcutMatches { get { TrackRevision(); return ViewModel?.HasShortcutMatches ?? true; } }
    private string ShortcutMacNote { get { TrackRevision(); return ViewModel?.ShortcutMacNote ?? string.Empty; } }

    internal IReadOnlyList<ShortcutGroupRow> VisibleGroups
    {
        get
        {
            TrackRevision();
            ShortcutGroup[] groups = ViewModel?.FilteredShortcutGroups ?? [];
            var result = new ShortcutGroupRow[groups.Length];
            for (int g = 0; g < groups.Length; g++)
            {
                ShortcutGroup group = groups[g];
                var rows = new ShortcutItemRow[group.FilteredItems.Count];
                for (int i = 0; i < group.FilteredItems.Count; i++)
                {
                    ShortcutItem item = group.FilteredItems[i];
                    string rowKey = item.BindingId ?? string.Create(CultureInfo.InvariantCulture, $"{group.Id}:{i}:{item.Label}");
                    var caps = new KeyCapView[item.Keys.Length];
                    for (int k = 0; k < item.Keys.Length; k++)
                    {
                        caps[k] = new KeyCapView(string.Create(CultureInfo.InvariantCulture, $"{rowKey}:{k}"), item.Keys[k]);
                    }
                    rows[i] = new ShortcutItemRow(
                        rowKey,
                        item,
                        item.Label,
                        item.Note,
                        item.HasNote,
                        item.Warning,
                        item.HasWarning,
                        item.Message,
                        item.HasMessage,
                        item.HasPendingReplace,
                        item.IsEditable,
                        item.IsRecording,
                        item.HasKeys,
                        item.IsUnbound,
                        item.ShowsUnbound,
                        item.IsCustomized,
                        string.Join('+', item.Keys),
                        caps);
                }
                result[g] = new ShortcutGroupRow(
                    group.Id,
                    group,
                    group.Title,
                    group.IsExpanded,
                    group.FilteredItems.Count.ToString(CultureInfo.InvariantCulture),
                    rows);
            }
            return result;
        }
    }

    private void OnShortcutFilterChanged(string value)
    {
        if (ViewModel is { } vm)
        {
            vm.ShortcutFilter = value;
        }
    }

    private void ToggleGroup(ShortcutGroup group)
    {
        group.IsExpanded = !group.IsExpanded;
        BumpRevision();
    }

    private void HandleResetAllShortcuts() => ViewModel?.ResetAllShortcuts();

    private void HandleBeginRecording(ShortcutItem item)
    {
        ViewModel?.BeginShortcutRecording(item);
        BumpRevision();
    }

    private void HandleUnbindShortcut(ShortcutItem item) => ViewModel?.UnbindShortcut(item);

    private void HandleResetShortcut(ShortcutItem item) => ViewModel?.ResetShortcut(item);

    private void HandleConfirmReplace(ShortcutItem item) => ViewModel?.ConfirmShortcutReplace(item);

    private void HandleCancelRecording(ShortcutItem item) => ViewModel?.CancelShortcutRecording(item);

    private void HandleShortcutCaptured(ShortcutItem item, string shortcut)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(shortcut))
        {
            vm.CancelShortcutRecording(item);
            return;
        }
        if (ShortcutGestures.TryParse(shortcut, out VelaKeyGesture? gesture))
        {
            vm.ApplyRecordedShortcut(item, gesture);
        }
        else
        {
            vm.CancelShortcutRecording(item);
        }
    }

    private void HandleRecordingChanged(ShortcutItem item, bool recording)
    {
        if (!recording && item.IsRecording)
        {
            ViewModel?.CancelShortcutRecording(item);
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) =>
        BeginPageBuild(ref ctx, ref disposables);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables) =>
        CompletePageBuild(ref ctx, rootNode, ref disposables);

    /// <inheritdoc />
    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }
}
