using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using VelaShell.Controls.Themes;
using VelaShell.Localization;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>快捷命令面板视图:支持多终端目标勾选、搜索过滤与分组触发。</summary>
public partial class QuickCommandsView
{
    internal readonly record struct TargetRow(string Key, QuickCommandTargetViewModel Target);
    internal readonly record struct CommandRow(string Key, QuickCommandViewModel Command);
    internal readonly record struct GroupRow(string Key, QuickCommandGroupViewModel Group, IReadOnlyList<CommandRow> Commands);

    private readonly ArcScopedState<int> _rev = new(0);
    private readonly ArcScopedState<bool> _targetPickerOpen = new(false);
    private QuickCommandRunnerViewModel? _observed;
    private ArcInput? _search;

    private VelaThemeState ChromeTheme => MountedArena is { } arena && VelaThemeState.TryGet(arena) is { } state
        ? state : VelaUiHost.ThemeState;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public QuickCommandRunnerViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal bool IsTargetPickerOpen => _targetPickerOpen.Value;
    internal bool HasTargets { get { _ = _rev.Value; return ViewModel?.HasTargets == true; } }
    internal bool HasSelectedTargets { get { _ = _rev.Value; return ViewModel?.HasSelectedTargets == true; } }
    internal string SelectedTargetCountText { get { _ = _rev.Value; return (ViewModel?.SelectedTargetCount ?? 0).ToString(); } }
    internal string SearchQuery { get { _ = _rev.Value; return ViewModel?.Library.SearchQuery ?? string.Empty; } }

    internal static string CurrentTerminalLabel => LocalizedStrings.Instance["QuickCmd_CurrentTerminal"];
    internal static string SelectedTerminalsLabel => LocalizedStrings.Instance["QuickCmd_SelectedTerminals"];
    internal static string SelectTargetsLabel => LocalizedStrings.Instance["QuickCmd_SelectTargets"];
    internal static string SelectAllLabel => LocalizedStrings.Instance["QuickCmd_SelectAll"];
    internal static string ClearSelectionLabel => LocalizedStrings.Instance["QuickCmd_ClearSelection"];
    internal static string NoTargetsText => LocalizedStrings.Instance["QuickCmd_NoConnectedTerminals"];
    internal static string SearchPlaceholder => LocalizedStrings.Instance["QuickCmd_Search"];

    internal ColorRgba AccentColor => ChromeTheme.Tokens.Value.Accent;
    internal ColorRgba TertiaryColor => ChromeTheme.Tokens.Value.TextTertiary;
    internal ColorRgba MutedColor => ChromeTheme.Tokens.Value.TextMuted;

    internal IReadOnlyList<TargetRow> TargetRows
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel is not { Targets.Count: > 0 } vm)
            {
                return [];
            }
            var list = new List<TargetRow>(vm.Targets.Count);
            for (int i = 0; i < vm.Targets.Count; i++)
            {
                QuickCommandTargetViewModel target = vm.Targets[i];
                list.Add(new TargetRow($"t-{RuntimeHelpers.GetHashCode(target)}-{i}", target));
            }
            return list;
        }
    }

    internal IReadOnlyList<GroupRow> GroupRows
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel?.Library.FilteredGroups is not { Count: > 0 } groups)
            {
                return [];
            }
            var result = new List<GroupRow>(groups.Count);
            for (int i = 0; i < groups.Count; i++)
            {
                QuickCommandGroupViewModel g = groups[i];
                var cmds = new List<CommandRow>(g.FilteredCommands.Count);
                for (int j = 0; j < g.FilteredCommands.Count; j++)
                {
                    QuickCommandViewModel c = g.FilteredCommands[j];
                    cmds.Add(new CommandRow($"c-{RuntimeHelpers.GetHashCode(c)}-{j}", c));
                }
                result.Add(new GroupRow($"g-{RuntimeHelpers.GetHashCode(g)}-{i}", g, cmds));
            }
            return result;
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
        _targetPickerOpen.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() =>
        {
            BindViewModel(ViewModel);
        }, scheduler));
        disposables.Add(new ActionDisposable(() => BindViewModel(null)));
        NodeArena arena = ctx.Arena;
        BindConfigThemeIfPresent(arena, rootNode, ref disposables);
        if (_search is { } search)
        {
            StyleResolver.SetInlineStyle(arena, search.RootNode, new StyleDeclaration { Height = 28f });
            SidebarView.BindSearchTextStyle(arena, search, ref disposables);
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

    private void BindViewModel(QuickCommandRunnerViewModel? next)
    {
        if (ReferenceEquals(_observed, next))
        {
            return;
        }
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnVmPropertyChanged;
            _observed.Library.PropertyChanged -= OnVmPropertyChanged;
            if (_observed.Targets is INotifyCollectionChanged oldT) oldT.CollectionChanged -= OnCollectionChanged;
            if (_observed.Library.FilteredGroups is INotifyCollectionChanged oldG) oldG.CollectionChanged -= OnCollectionChanged;
        }
        _observed = next;
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnVmPropertyChanged;
            _observed.Library.PropertyChanged += OnVmPropertyChanged;
            if (_observed.Targets is INotifyCollectionChanged newT) newT.CollectionChanged += OnCollectionChanged;
            if (_observed.Library.FilteredGroups is INotifyCollectionChanged newG) newG.CollectionChanged += OnCollectionChanged;
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => BumpRevision();
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void SetTargetPickerOpen(bool open) => _targetPickerOpen.Value = open;

    private void SetTargetSelected(QuickCommandTargetViewModel target, bool selected)
    {
        target.IsSelected = selected;
        BumpRevision();
    }

    private void SelectAllTargets() => Execute(ViewModel?.SelectAllCommand, null);
    private void ClearTargetSelection() => Execute(ViewModel?.ClearSelectionCommand, null);

    private void HandleSearchChange(string text)
    {
        if (ViewModel is { } vm)
        {
            vm.Library.SearchQuery = text;
            BumpRevision();
        }
    }

    private void HandleSearchClear() => HandleSearchChange(string.Empty);

    private void ToggleGroupExpanded(QuickCommandGroupViewModel group)
    {
        group.IsExpanded = !group.IsExpanded;
        BumpRevision();
    }

    private void SendQuickCommand(QuickCommandViewModel command) => Execute(ViewModel?.SendCommand, command);

    private static void Execute(ICommand? command, object? parameter)
    {
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }
}
