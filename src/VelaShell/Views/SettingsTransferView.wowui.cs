using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>设置导出 / 导入的分类勾选对话框：确认返回勾选的分类 ID 列表，取消返回 null。</summary>
public partial class SettingsTransferView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);

    /// <summary>以模态窗口展示设置导出/导入分类选择框。</summary>
    public static Task<IReadOnlyList<string>?> ShowAsync(
        SettingsTransferViewModel viewModel,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var dialog = new SettingsTransferView { ViewModel = viewModel };
        int height = Math.Clamp(220 + (viewModel.Items.Count * 42), 280, 520);
        return VelaWindowHost.ShowModalAsync(
            dialog,
            viewModel.Title,
            width: 470,
            height: height,
            minWidth: 400f,
            minHeight: 240f,
            owner: owner);
    }

    private string TitleText { get { _ = _vmRevision.Value; return ViewModel?.Title ?? string.Empty; } }
    private string SummaryText { get { _ = _vmRevision.Value; return ViewModel?.Summary ?? string.Empty; } }
    private string ConfirmText { get { _ = _vmRevision.Value; return ViewModel?.ConfirmText ?? Loc("OK"); } }
    private bool CanConfirm { get { _ = _vmRevision.Value; return ViewModel?.CanConfirm == true; } }
    private bool IsExport { get { _ = _vmRevision.Value; return ViewModel?.IsExport != false; } }
    private string ModeIconKey => IsExport ? "Icon.file-down" : "Icon.file-up";
    private ArcIconName ConfirmIconName => IsExport ? ArcIconName.Download : ArcIconName.Upload;

    private IReadOnlyList<CategoryItemRow> CategoryItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm)
            {
                return [];
            }
            var rows = new CategoryItemRow[vm.Items.Count];
            for (int i = 0; i < vm.Items.Count; i++)
            {
                SettingsTransferItem item = vm.Items[i];
                rows[i] = new CategoryItemRow(i, item.Label, item.IsChecked, item.IsSensitive, item.ShowWarning, item.Warning);
            }
            return rows;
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
            foreach (SettingsTransferItem item in vm.Items)
            {
                disposables.Add(DialogReactiveHelper.Observe(item, _vmRevision));
            }
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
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

    private void HandleItemToggle(int index, bool value)
    {
        if (ViewModel is { } vm && (uint)index < (uint)vm.Items.Count)
        {
            vm.Items[index].IsChecked = value;
        }
    }

    private void HandleCancel() => Close(null);

    private void HandleConfirm()
    {
        if (ViewModel is { CanConfirm: true } vm)
        {
            Close(vm.SelectedIds);
        }
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        var key = (VirtualKey)evt.KeyCode;
        if (key == VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleCancel();
            return;
        }
        if (key == VirtualKey.Enter && evt.Modifiers == KeyModifiers.None && CanConfirm)
        {
            evt.StopPropagation();
            HandleConfirm();
        }
    }

    private readonly record struct CategoryItemRow(
        int Index,
        string Label,
        bool IsChecked,
        bool IsSensitive,
        bool ShowWarning,
        string Warning);
}
