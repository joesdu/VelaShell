using System.Windows.Input;
using ReactiveUI.Primitives;
using VelaShell.Core.Import;
using VelaShell.Localization;
using VelaShell.Security;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>导入连接文件对话框（VelaShell JSON / CSV），结果返回 <see cref="SessionFileImportOutcome" />。</summary>
public partial class SessionFileImportView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly List<IDisposable> _itemSubs = [];

    /// <summary>以模态窗口展示导入连接文件对话框。</summary>
    public static Task<SessionFileImportOutcome?> ShowAsync(
        SessionFileImportViewModel viewModel,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var dialog = new SessionFileImportView { ViewModel = viewModel };
        return VelaWindowHost.ShowModalAsync(
            dialog,
            viewModel.Title,
            width: 660,
            height: 660,
            minWidth: 520f,
            minHeight: 460f,
            owner: owner);
    }

    private string TitleText { get { _ = _vmRevision.Value; return ViewModel?.Title ?? Loc("SessImport_Title"); } }
    private string Headline { get { _ = _vmRevision.Value; return ViewModel?.Headline ?? string.Empty; } }
    private string Detail { get { _ = _vmRevision.Value; return ViewModel?.Detail ?? string.Empty; } }
    private string FileName { get { _ = _vmRevision.Value; return ViewModel?.FileName ?? string.Empty; } }
    private string FormatLabel { get { _ = _vmRevision.Value; return ViewModel?.FormatLabel ?? string.Empty; } }
    private bool HasDocumentWarnings { get { _ = _vmRevision.Value; return ViewModel?.HasDocumentWarnings == true; } }
    private string DocumentWarnings { get { _ = _vmRevision.Value; return ViewModel?.DocumentWarnings ?? string.Empty; } }
    private bool HasEncryptedSecrets { get { _ = _vmRevision.Value; return ViewModel?.HasEncryptedSecrets == true; } }
    private string SecretsStatus { get { _ = _vmRevision.Value; return ViewModel?.SecretsStatus ?? string.Empty; } }
    private bool ShowUnlockFields { get { _ = _vmRevision.Value; return ViewModel?.ShowUnlockFields == true; } }
    private string PassphraseText { get { _ = _vmRevision.Value; return SecureStringConvert.ToPlaintext(ViewModel?.Passphrase) ?? string.Empty; } }
    private string UnlockError { get { _ = _vmRevision.Value; return ViewModel?.UnlockError ?? string.Empty; } }
    private string ErrorMessage { get { _ = _vmRevision.Value; return ViewModel?.ErrorMessage ?? string.Empty; } }
    private string ImportButtonText { get { _ = _vmRevision.Value; return ViewModel?.ImportButtonText ?? Loc("OK"); } }
    private bool BlockClose { get { _ = _vmRevision.Value; return ViewModel is { IsBusy: true, HasWritten: true }; } }
    private bool CanUnlock { get { _ = _vmRevision.Value; return ViewModel is { } vm && ((ICommand)vm.UnlockCommand).CanExecute(null); } }
    private bool CanImport { get { _ = _vmRevision.Value; return ViewModel is { } vm && ((ICommand)vm.ImportCommand).CanExecute(null); } }

    private IReadOnlyList<ArcSelectOption<string>> ConflictSelectOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm)
            {
                return [];
            }
            var list = new ArcSelectOption<string>[vm.ConflictOptions.Count];
            for (int i = 0; i < vm.ConflictOptions.Count; i++)
            {
                SessionImportConflictOption opt = vm.ConflictOptions[i];
                list[i] = new ArcSelectOption<string>(opt.Conflict.ToString(), opt.Name);
            }
            return list;
        }
    }

    private string? SelectedConflictValue
    {
        get
        {
            _ = _vmRevision.Value;
            return ViewModel?.SelectedConflict.Conflict.ToString();
        }
    }

    private IReadOnlyList<ArcSelectOption<string>> GroupTargetSelectOptions
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm)
            {
                return [];
            }
            var list = new ArcSelectOption<string>[vm.GroupTargets.Count];
            for (int i = 0; i < vm.GroupTargets.Count; i++)
            {
                SessionImportGroupTarget target = vm.GroupTargets[i];
                list[i] = new ArcSelectOption<string>(GroupTargetKey(target), target.Name);
            }
            return list;
        }
    }

    private string? SelectedGroupTargetValue
    {
        get
        {
            _ = _vmRevision.Value;
            return ViewModel is { SelectedGroupTarget: { } target } ? GroupTargetKey(target) : null;
        }
    }

    private IReadOnlyList<ImportPreviewItem> PreviewItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm)
            {
                return [];
            }
            var list = new ImportPreviewItem[vm.Items.Count];
            for (int i = 0; i < vm.Items.Count; i++)
            {
                SessionFileImportItemViewModel item = vm.Items[i];
                list[i] = new ImportPreviewItem(
                    i,
                    item.IsSelected,
                    item.CanSelect,
                    item.Name,
                    item.Protocol,
                    item.HasSecret,
                    item.Endpoint,
                    item.IsDuplicate,
                    item.HasError,
                    item.StatusText,
                    item.HasWarning,
                    item.WarningText ?? string.Empty,
                    item.GroupLabel);
            }
            return list;
        }
    }

    private static string GroupTargetKey(SessionImportGroupTarget t) =>
        t.FromFile ? "from-file" : t.GroupId?.ToString("D") ?? "root";

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        if (ViewModel is { } vm)
        {
            disposables.Add(DialogReactiveHelper.Observe(vm, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.GroupTargets, _vmRevision));
            disposables.Add(DialogReactiveHelper.ObserveCollection(vm.Items, _vmRevision));
            AttachItemListeners(vm);
            vm.Items.CollectionChanged += (_, _) => AttachItemListeners(vm);
            disposables.Add(new ActionDisposable(ClearItemListeners));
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

    private void AttachItemListeners(SessionFileImportViewModel vm)
    {
        ClearItemListeners();
        foreach (SessionFileImportItemViewModel item in vm.Items)
        {
            _itemSubs.Add(DialogReactiveHelper.Observe(item, _vmRevision));
        }
    }

    private void ClearItemListeners()
    {
        foreach (IDisposable sub in _itemSubs)
        {
            sub.Dispose();
        }
        _itemSubs.Clear();
    }

    private void HandlePassphraseChange(string value) { if (ViewModel is { } vm) vm.Passphrase = SecureStringConvert.FromPlaintext(value); }
    private void HandleUnlockSubmit(string _) => HandleUnlock();

    private void HandleUnlock()
    {
        if (ViewModel is { } vm && ((ICommand)vm.UnlockCommand).CanExecute(null))
        {
            vm.UnlockCommand.Execute().Subscribe();
        }
    }

    private void HandleConflictChange(string? value)
    {
        if (ViewModel is { } vm && vm.ConflictOptions.FirstOrDefault(o => string.Equals(o.Conflict.ToString(), value, StringComparison.Ordinal)) is { } match)
        {
            vm.SelectedConflict = match;
        }
    }

    private void HandleGroupTargetChange(string? value)
    {
        if (ViewModel is { } vm && vm.GroupTargets.FirstOrDefault(t => string.Equals(GroupTargetKey(t), value, StringComparison.Ordinal)) is { } match)
        {
            vm.SelectedGroupTarget = match;
        }
    }

    private void HandleSelectAll()
    {
        if (ViewModel is { } vm && ((ICommand)vm.SelectAllCommand).CanExecute(null))
        {
            vm.SelectAllCommand.Execute().Subscribe();
        }
    }

    private void HandleSelectNone()
    {
        if (ViewModel is { } vm && ((ICommand)vm.SelectNoneCommand).CanExecute(null))
        {
            vm.SelectNoneCommand.Execute().Subscribe();
        }
    }

    private void HandleItemSelectedChange(int index, bool isSelected)
    {
        if (ViewModel is { } vm && (uint)index < (uint)vm.Items.Count)
        {
            vm.Items[index].IsSelected = isSelected;
        }
    }

    private void HandleImport()
    {
        if (ViewModel is { } vm && ((ICommand)vm.ImportCommand).CanExecute(null))
        {
            vm.ImportCommand.Execute().Subscribe();
        }
    }

    private void HandleCancel()
    {
        if (BlockClose)
        {
            return;
        }
        Close(null);
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleCancel();
        }
    }

    private readonly record struct ImportPreviewItem(
        int Index,
        bool IsSelected,
        bool CanSelect,
        string Name,
        string Protocol,
        bool HasSecret,
        string Endpoint,
        bool IsDuplicate,
        bool HasError,
        string StatusText,
        bool HasWarning,
        string WarningText,
        string GroupLabel);
}
