using System.Windows.Input;
using ReactiveUI.Primitives;
using VelaShell.Core.Import;
using VelaShell.Localization;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>会话导入对话框：扫描来源（Xshell / WinSCP / SSH Config 等）、勾选预览并一键导入到 VelaShell。</summary>
public partial class SessionImportView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly List<IDisposable> _nestedSubs = [];

    /// <summary>以模态窗口展示会话导入对话框。</summary>
    public static Task<SessionImportOutcome?> ShowAsync(
        SessionImportViewModel viewModel,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var dialog = new SessionImportView { ViewModel = viewModel };
        return VelaWindowHost.ShowModalAsync(
            dialog,
            viewModel.Title,
            width: 590,
            height: 600,
            minWidth: 480f,
            minHeight: 420f,
            owner: owner);
    }

    private string TitleText { get { _ = _vmRevision.Value; return ViewModel?.Title ?? Loc("XImport_TitleAll"); } }
    private string Headline { get { _ = _vmRevision.Value; return ViewModel?.Headline ?? string.Empty; } }
    private string Detail { get { _ = _vmRevision.Value; return ViewModel?.Detail ?? string.Empty; } }
    private bool HasMasterPasswordWarning { get { _ = _vmRevision.Value; return ViewModel?.HasMasterPasswordWarning == true; } }
    private string MasterPasswordWarning { get { _ = _vmRevision.Value; return ViewModel?.MasterPasswordWarning ?? string.Empty; } }
    private bool IsAdvanced { get { _ = _vmRevision.Value; return ViewModel?.IsAdvanced == true; } }
    private bool SkipExisting { get { _ = _vmRevision.Value; return ViewModel?.SkipExisting == true; } }
    private string ModeToggleText { get { _ = _vmRevision.Value; return ViewModel?.ModeToggleText ?? string.Empty; } }
    private string ImportButtonText { get { _ = _vmRevision.Value; return ViewModel?.ImportButtonText ?? Loc("OK"); } }
    private bool CanImport { get { _ = _vmRevision.Value; return ViewModel is { } vm && ((ICommand)vm.ImportCommand).CanExecute(null); } }

    private IReadOnlyList<SourceCardView> SourceCards
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm)
            {
                return [];
            }
            var cards = new SourceCardView[vm.Sources.Count];
            for (int s = 0; s < vm.Sources.Count; s++)
            {
                SessionImportSourceViewModel src = vm.Sources[s];
                var items = new SourceItemView[src.Items.Count];
                for (int i = 0; i < src.Items.Count; i++)
                {
                    SessionImportItemViewModel it = src.Items[i];
                    items[i] = new SourceItemView(
                        i,
                        it.IsSelected,
                        it.CanSelect,
                        it.Name,
                        it.Protocol,
                        it.ExistsHint ?? string.Empty,
                        it.Endpoint,
                        it.HasNotes,
                        it.Notes ?? string.Empty,
                        it.CredentialStatus ?? string.Empty);
                }
                cards[s] = new SourceCardView(
                    s,
                    src.SourceKey,
                    src.SourceLabel,
                    src.HasItems,
                    src.Items.Count,
                    src.StatusLine,
                    src.ShowSourceActions,
                    src.CanBrowse,
                    src.IsExpanded,
                    src.SourceText ?? string.Empty,
                    src.ShowItems,
                    items);
            }
            return cards;
        }
    }

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        if (ViewModel is { } vm)
        {
            disposables.Add(DialogReactiveHelper.Observe(vm, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.Sources, _vmRevision));
            AttachNestedListeners(vm);
            vm.Sources.CollectionChanged += (_, _) => AttachNestedListeners(vm);
            disposables.Add(new ActionDisposable(ClearNestedListeners));
            disposables.Add(vm.ImportCommand.Subscribe(outcome =>
            {
                if (outcome is not null)
                {
                    VelaUiDispatcher.Post(() => Close(outcome));
                }
            }));
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        if (ViewModel is { } vm)
        {
            FireAndForget.Run(() => vm.InitializeAsync());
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

    private void AttachNestedListeners(SessionImportViewModel vm)
    {
        ClearNestedListeners();
        foreach (SessionImportSourceViewModel src in vm.Sources)
        {
            _nestedSubs.Add(DialogReactiveHelper.Observe(src, _vmRevision));
            _nestedSubs.Add(DialogReactiveHelper.ObserveCollection(src.Items, _vmRevision));
            foreach (SessionImportItemViewModel item in src.Items)
            {
                _nestedSubs.Add(DialogReactiveHelper.Observe(item, _vmRevision));
            }
        }
    }

    private void ClearNestedListeners()
    {
        foreach (IDisposable sub in _nestedSubs)
        {
            sub.Dispose();
        }
        _nestedSubs.Clear();
    }

    private void HandleSkipExistingChange(bool value) { if (ViewModel is { } vm) vm.SkipExisting = value; }
    private void HandleSelectAll() { if (ViewModel is { } vm) vm.SelectAllCommand.Execute().Subscribe(); }
    private void HandleSelectNone() { if (ViewModel is { } vm) vm.SelectNoneCommand.Execute().Subscribe(); }
    private void HandleToggleAdvanced() { if (ViewModel is { } vm) vm.ToggleAdvancedCommand.Execute().Subscribe(); }
    private void HandleRescanAll() { if (ViewModel is { } vm) vm.RescanAllCommand.Execute().Subscribe(); }

    private void HandleRescanSource(int sourceIndex)
    {
        if (ViewModel is { } vm && (uint)sourceIndex < (uint)vm.Sources.Count)
        {
            vm.Sources[sourceIndex].ScanCommand.Execute().Subscribe();
        }
    }

    private void HandleToggleItem(int sourceIndex, int itemIndex, bool selected)
    {
        if (ViewModel is { } vm
            && (uint)sourceIndex < (uint)vm.Sources.Count
            && (uint)itemIndex < (uint)vm.Sources[sourceIndex].Items.Count)
        {
            vm.Sources[sourceIndex].Items[itemIndex].IsSelected = selected;
        }
    }

    private void HandleBrowseSource(int sourceIndex) => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } vm || (uint)sourceIndex >= (uint)vm.Sources.Count)
        {
            return;
        }
        SessionImportSourceViewModel source = vm.Sources[sourceIndex];
        string title = $"{source.SourceKey} · {source.SourceLabel}";
        string? home = DialogFilePicker.GetHomeDirectory();
        string? picked = source.BrowseKind switch
        {
            ImportBrowseKind.File => await DialogFilePicker.PickOpenFileAsync(title, home, owner: DialogSession),
            ImportBrowseKind.Folder => await DialogFilePicker.PickFolderAsync(title, home, owner: DialogSession),
            _ => null
        };
        if (!string.IsNullOrEmpty(picked))
        {
            source.SourceText = picked;
            source.ScanCommand.Execute().Subscribe();
        }
    });

    private void HandleImport()
    {
        if (ViewModel is { } vm && ((ICommand)vm.ImportCommand).CanExecute(null))
        {
            vm.ImportCommand.Execute().Subscribe();
        }
    }

    private void HandleCancel() => Close(null);

    private void HandleKeyDown(RoutedEvent evt)
    {
        var key = (VirtualKey)evt.KeyCode;
        if (key == VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleCancel();
            return;
        }
        if (key == VirtualKey.Enter && evt.Modifiers == KeyModifiers.None && CanImport)
        {
            evt.StopPropagation();
            HandleImport();
        }
    }

    private readonly record struct SourceCardView(
        int Index,
        string SourceKey,
        string SourceLabel,
        bool HasItems,
        int ItemCount,
        string StatusLine,
        bool ShowSourceActions,
        bool CanBrowse,
        bool IsExpanded,
        string SourceText,
        bool ShowItems,
        IReadOnlyList<SourceItemView> Items);

    private readonly record struct SourceItemView(
        int Index,
        bool IsSelected,
        bool CanSelect,
        string Name,
        string Protocol,
        string ExistsHint,
        string Endpoint,
        bool HasNotes,
        string Notes,
        string CredentialStatus);
}
