using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using VelaShell.Core.Resources;
using VelaShell.Presentation.ViewModels;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.Settings;

/// <summary>代码片段设置页：管理分组、内置与自定义快捷命令片段的增删改、排序与恢复内置。</summary>
public partial class SnippetsPage
{
    internal sealed record SnippetCommandRow(
        string Key,
        QuickCommandViewModel Command,
        string Name,
        string CommandText,
        bool IsBuiltInOverride,
        bool CanMoveUp,
        bool CanMoveDown);

    internal sealed record SnippetGroupRow(
        string Key,
        QuickCommandGroupViewModel Group,
        string Name,
        bool IsDefault,
        bool IsExpanded,
        string CountText,
        bool CanMoveUp,
        bool CanMoveDown,
        IReadOnlyList<SnippetCommandRow> Commands);

    /// <summary>初始化代码片段设置页。</summary>
    public SnippetsPage()
    {
    }

    /// <summary>以指定视图模型初始化代码片段设置页。</summary>
    public SnippetsPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
    }

    private QuickCommandsViewModel? Snippets => ViewModel?.Snippets;

    /// <inheritdoc />
    protected override void CollectWatches(
        SettingsViewModel viewModel,
        ICollection<INotifyPropertyChanged> npcTargets,
        ICollection<INotifyCollectionChanged> nccTargets)
    {
        npcTargets.Add(viewModel);
        npcTargets.Add(viewModel.Appearance);
        if (viewModel.Snippets is { } snippets)
        {
            npcTargets.Add(snippets);
            nccTargets.Add(snippets.FilteredGroups);
            nccTargets.Add(snippets.Categories);
            foreach (QuickCommandGroupViewModel group in snippets.FilteredGroups)
            {
                npcTargets.Add(group);
                nccTargets.Add(group.FilteredCommands);
            }
        }
    }

    private static string PageTitle => L("SetSnippets_Title");
    private static string PageSubtitle => L("SetSnippets_Subtitle");
    private static string IntroText => L("SetSnippets_Intro");
    private static string ShowInSidebarLabel => L("SetSnippets_ShowInSidebar");
    private static string ShowInSidebarDesc => L("SetSnippets_ShowInSidebarDesc");
    private static string ReorderHint => L("SetSnippets_ReorderHint");
    private static string RestoreBuiltInsLabel => L("SetSnippets_RestoreBuiltIns");
    private static string DragToReorderTip => L("SetSnippets_DragToReorder");
    private static string RestoreDefaultsTip => L("Settings_RestoreDefaults");
    private static string EditTip => L("Edit");
    private static string DeleteTip => L("Delete");
    private static string EditSnippetTitle => L("QuickCmd_EditSnippet");
    private static string NewSnippetTitle => L("SetSnippets_NewSnippet");
    private static string NamePlaceholder => L("SetSnippets_NamePlaceholder");
    private static string GroupPlaceholder => L("QuickCmd_GroupPlaceholder");
    private static string CommandPlaceholder => L("SetSnippets_CommandPlaceholder");
    private static string MultilineHint => L("SetSnippets_MultilineHint");
    private static string VariablesHint => L("SetSnippets_VariablesHint");
    private static string ExecuteAfterSendLabel => L("SetSnippets_ExecuteAfterSend");
    private static string ExecuteAfterSendHint => L("SetSnippets_ExecuteAfterSendHint");
    private static string DescriptionPlaceholder => L("Description");
    private static string CancelLabel => L("Cancel");
    private static string SaveLabel => L("Save");
    private static string AddSnippetLabel => L("SetSnippets_Add");

    private bool ShowQuickCommandsPanel { get { TrackRevision(); return ViewModel?.Appearance.ShowQuickCommandsPanel ?? false; } }
    private string ErrorMessage { get { TrackRevision(); return Snippets?.ErrorMessage ?? string.Empty; } }
    private bool HasBuiltInChanges { get { TrackRevision(); return Snippets?.HasBuiltInChanges ?? false; } }
    private bool IsEditingSnippet { get { TrackRevision(); return Snippets?.EditingCommand is not null; } }
    private string NewName { get { TrackRevision(); return Snippets?.NewName ?? string.Empty; } }
    private string NewCategory { get { TrackRevision(); return Snippets?.NewCategory ?? string.Empty; } }
    private string NewCommandText { get { TrackRevision(); return Snippets?.NewCommandText ?? string.Empty; } }
    private bool NewExecuteAfterSend { get { TrackRevision(); return Snippets?.NewExecuteAfterSend ?? false; } }
    private string NewDescription { get { TrackRevision(); return Snippets?.NewDescription ?? string.Empty; } }

    private IReadOnlyList<ArcComboboxOption> CategoryOptions
    {
        get
        {
            TrackRevision();
            if (Snippets is not { } snippets)
            {
                return [];
            }
            var options = new ArcComboboxOption[snippets.Categories.Count];
            for (int i = 0; i < snippets.Categories.Count; i++)
            {
                string cat = snippets.Categories[i];
                options[i] = new ArcComboboxOption(cat, cat);
            }
            return options;
        }
    }

    internal IReadOnlyList<SnippetGroupRow> VisibleGroups
    {
        get
        {
            TrackRevision();
            if (Snippets is not { } snippets)
            {
                return [];
            }
            int nonDefaultCount = 0;
            for (int i = 0; i < snippets.FilteredGroups.Count; i++)
            {
                if (!snippets.FilteredGroups[i].IsDefault)
                {
                    nonDefaultCount++;
                }
            }

            var groups = new SnippetGroupRow[snippets.FilteredGroups.Count];
            int movableIndex = 0;
            for (int g = 0; g < snippets.FilteredGroups.Count; g++)
            {
                QuickCommandGroupViewModel group = snippets.FilteredGroups[g];
                bool canUp = !group.IsDefault && movableIndex > 0;
                bool canDown = !group.IsDefault && movableIndex < nonDefaultCount - 1;
                if (!group.IsDefault)
                {
                    movableIndex++;
                }

                var cmds = new SnippetCommandRow[group.FilteredCommands.Count];
                for (int c = 0; c < group.FilteredCommands.Count; c++)
                {
                    QuickCommandViewModel cmd = group.FilteredCommands[c];
                    cmds[c] = new SnippetCommandRow(
                        cmd.Id.ToString("N"),
                        cmd,
                        cmd.Name,
                        cmd.CommandText,
                        cmd.IsBuiltInOverride,
                        c > 0,
                        c < group.FilteredCommands.Count - 1);
                }

                groups[g] = new SnippetGroupRow(
                    group.Id.ToString("N"),
                    group,
                    group.Name,
                    group.IsDefault,
                    group.IsExpanded,
                    group.FilteredCommands.Count.ToString(CultureInfo.InvariantCulture),
                    canUp,
                    canDown,
                    cmds);
            }
            return groups;
        }
    }

    private void OnShowQuickCommandsPanelChanged(bool value) { if (ViewModel is { } vm) vm.Appearance.ShowQuickCommandsPanel = value; }
    private void OnNewNameChanged(string value) { if (Snippets is { } s) s.NewName = value; }
    private void OnNewCategoryChanged(string? value) { if (Snippets is { } s) s.NewCategory = value ?? string.Empty; }
    private void OnNewCommandTextChanged(string value) { if (Snippets is { } s) s.NewCommandText = value; }
    private void OnNewExecuteAfterSendChanged(bool value) { if (Snippets is { } s) s.NewExecuteAfterSend = value; }
    private void OnNewDescriptionChanged(string value) { if (Snippets is { } s) s.NewDescription = value; }

    private void ToggleGroup(QuickCommandGroupViewModel group)
    {
        group.IsExpanded = !group.IsExpanded;
        BumpRevision();
    }

    private void HandleEditSnippet(QuickCommandViewModel command) => ExecuteCommand(Snippets?.BeginEditCommand, command);
    private void HandleDeleteSnippet(QuickCommandViewModel command) => ExecuteCommand(Snippets?.DeleteCommandCommand, command);
    private void HandleRestoreSnippet(QuickCommandViewModel command) => ExecuteCommand(Snippets?.RestoreBuiltInCommand, command);
    private void HandleCancelEdit() => ExecuteCommand(Snippets?.CancelEditCommand);
    private void HandleSaveEdit() => ExecuteCommand(Snippets?.SaveEditCommand);
    private void HandleSaveNew() => ExecuteCommand(Snippets?.SaveNewCommandCommand);

    private void HandleMoveGroup(QuickCommandGroupViewModel group, int delta) => FireAndForget.Run(async () =>
    {
        if (Snippets is not { } snippets || group.IsDefault)
        {
            return;
        }
        int index = snippets.Groups.IndexOf(group);
        if (index < 0)
        {
            return;
        }
        QuickCommandGroupViewModel? insertBefore = delta < 0
            ? (index > 0 ? snippets.Groups[index - 1] : null)
            : (index + 2 < snippets.Groups.Count ? snippets.Groups[index + 2] : null);
        _ = await snippets.MoveGroupAsync(group, insertBefore);
    });

    private void HandleMoveCommand(QuickCommandGroupViewModel group, QuickCommandViewModel command, int delta) => FireAndForget.Run(async () =>
    {
        if (Snippets is not { } snippets)
        {
            return;
        }
        int index = group.Commands.IndexOf(command);
        if (index < 0)
        {
            return;
        }
        QuickCommandViewModel? insertBefore = delta < 0
            ? (index > 0 ? group.Commands[index - 1] : null)
            : (index + 2 < group.Commands.Count ? group.Commands[index + 2] : null);
        _ = await snippets.MoveCommandAsync(command, group, insertBefore);
    });

    private void HandleRestoreAllBuiltIns() => FireAndForget.Run(async () =>
    {
        if (Snippets is not { } snippets)
        {
            return;
        }
        bool confirmed = await MessageDialog.ConfirmAsync(
            Strings.Get("SetSnippets_RestoreBuiltIns"),
            Strings.Get("SetSnippets_RestoreBuiltInsBody"),
            confirmText: Strings.Get("SetSnippets_RestoreBuiltIns"),
            owner: OwnerSession);
        if (confirmed)
        {
            ExecuteCommand(snippets.RestoreAllBuiltInsCommand);
        }
    });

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
