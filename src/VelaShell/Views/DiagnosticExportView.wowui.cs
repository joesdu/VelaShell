using VelaShell.Infrastructure.Diagnostics;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>导出诊断包之前的可选日志勾选框：确认返回勾选列表（空列表合法），取消返回 null。</summary>
public partial class DiagnosticExportView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);

    /// <summary>以模态窗口展示诊断包导出日志选择框。</summary>
    public static Task<IReadOnlyList<DiagnosticLogOption>?> ShowAsync(
        DiagnosticExportViewModel viewModel,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var dialog = new DiagnosticExportView { ViewModel = viewModel };
        int height = viewModel.HasItems ? Math.Clamp(220 + (viewModel.Items.Count * 56), 280, 520) : 230;
        return VelaWindowHost.ShowModalAsync(
            dialog,
            LocalizedStrings.Instance["DiagBundle_PickTitle"],
            width: 470,
            height: height,
            minWidth: 400f,
            minHeight: 220f,
            owner: owner);
    }

    private bool HasItems { get { _ = _vmRevision.Value; return ViewModel?.HasItems == true; } }

    private IReadOnlyList<ExportItemRow> ExportItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm)
            {
                return [];
            }
            var rows = new ExportItemRow[vm.Items.Count];
            for (int i = 0; i < vm.Items.Count; i++)
            {
                DiagnosticExportItem item = vm.Items[i];
                rows[i] = new ExportItemRow(i, item.Label, item.Size, item.Hint, item.IsChecked);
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
            foreach (DiagnosticExportItem item in vm.Items)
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
            _vmRevision.Value = _vmRevision.Peek() + 1;
        }
    }

    private void HandleCancel() => Close(null);

    private void HandleConfirm()
    {
        if (ViewModel is { } vm)
        {
            Close(vm.SelectedOptions);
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
        if (key == VirtualKey.Enter && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleConfirm();
        }
    }

    private readonly record struct ExportItemRow(int Index, string Label, string Size, string Hint, bool IsChecked);
}
