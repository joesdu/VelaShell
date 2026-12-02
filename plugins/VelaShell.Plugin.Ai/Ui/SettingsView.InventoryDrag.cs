using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using VelaShell.Plugin.Ai.Configuration;

namespace VelaShell.Plugin.Ai.Ui;

public partial class SettingsView
{
    private sealed record InventoryPress(IPointer Pointer, Border Grip, AiProvider Provider, AiModelConfig Model, Point Origin);
    private InventoryPress? _inventoryPress;
    private Grid? _inventoryTarget;
    private bool _inventoryDragging, _savingInventoryOrder;

    private void OnInventoryGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_savingInventoryOrder || _inventoryPress is not null || SelectedProvider is not { } provider
            || sender is not Border { DataContext: WorkspaceModelRow { CanReorder: true } row } grip
            || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
        _inventoryPress = new(e.Pointer, grip, provider, row.Model, e.GetPosition(this));
        e.Pointer.Capture(grip);
        e.Handled = true;
    }

    private void OnInventoryGripMoved(object? sender, PointerEventArgs e)
    {
        if (_inventoryPress is not { } press || e.Pointer != press.Pointer || sender != press.Grip) return;
        Point point = e.GetPosition(this);
        if (!_inventoryDragging && Math.Abs(point.X - press.Origin.X) < 5 && Math.Abs(point.Y - press.Origin.Y) < 5) return;
        _inventoryDragging = true;
        UpdateInventoryTarget(press, point);
        e.Handled = true;
    }

    private void UpdateInventoryTarget(InventoryPress press, Point point)
    {
        ClearInventoryTarget();
        if (SelectedProvider != press.Provider || !ProviderModelsWorkspace.IsEffectivelyVisible
            || !string.IsNullOrWhiteSpace(ModelSearchBox.Text) || this.InputHitTest(point) is not Visual hit) return;
        Grid? row = hit.GetSelfAndVisualAncestors().OfType<Grid>().FirstOrDefault(g => g.Classes.Contains("inventoryDropRow"));
        if (row?.DataContext is not WorkspaceModelRow target || target.Model == press.Model
            || !press.Provider.Models.Contains(target.Model) || this.TranslatePoint(point, row) is not { } local) return;
        _inventoryTarget = row;
        row.Classes.Add(local.Y < row.Bounds.Height / 2 ? "dropBefore" : "dropAfter");
    }

    private async void OnInventoryGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_inventoryPress is not { } press || e.Pointer != press.Pointer || sender != press.Grip
            || e.InitialPressMouseButton != MouseButton.Left) return;
        if (_inventoryDragging) UpdateInventoryTarget(press, e.GetPosition(this));
        // 目标行与落点方向都得在 EndInventoryDrag 之前取:它经 ClearInventoryTarget 把 _inventoryTarget 清空。
        object? targetContext = _inventoryTarget?.DataContext;
        bool after = _inventoryTarget?.Classes.Contains("dropAfter") == true;
        EndInventoryDrag();
        e.Handled = true;
        if (targetContext is not WorkspaceModelRow target) return;

        int run = _editorRun;
        _savingInventoryOrder = true;
        try
        {
            await _store.MoveInventoryModelAsync(_settings, press.Provider, press.Model, target.Model, after, _context.Shutdown);
            if (SelectedProvider == press.Provider && ProviderModelsWorkspace.IsVisible) FilterInventory();
        }
        catch (AiSettingsStore.ApiKeySlotChangedException) { await RecoverSettingsConflictAsync(press.Provider, null, run); }
        catch (OperationCanceledException) when (_context.Shutdown.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _context.Log.Error("Saving model inventory order failed.", ex);
            if (_editorRun == run) StatusText.Text = _loc.F("WorkspaceOrderSaveFailed", KeyErrorText(ex));
        }
        finally { _savingInventoryOrder = false; }
    }

    private void ClearInventoryTarget()
    {
        _inventoryTarget?.Classes.Remove("dropBefore");
        _inventoryTarget?.Classes.Remove("dropAfter");
        _inventoryTarget = null;
    }

    private void EndInventoryDrag()
    {
        InventoryPress? press = _inventoryPress;
        _inventoryPress = null;
        _inventoryDragging = false;
        ClearInventoryTarget();
        if (press is not null && press.Pointer.Captured == press.Grip) press.Pointer.Capture(null);
    }

    private void OnInventoryGripCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_inventoryPress?.Grip == sender && _inventoryPress?.Pointer == e.Pointer) EndInventoryDrag();
    }
}
