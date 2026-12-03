using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

public sealed partial class SettingsViewUiTests
{
    private static Border InventoryGrip(ItemsControl list, AiModelConfig model) => list.GetVisualDescendants()
        .OfType<Border>().Single(b => b.Classes.Contains("inventoryGrip") && b.DataContext is WorkspaceModelRow r && r.Model == model);

    private static Point InventoryPoint(Control control, Window window, double fractionY = .5) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height * fractionY), window)!.Value;

    [TestMethod]
    public void InventoryGripDrag_PersistsDisplayOrder_RowClickStillEdits()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            AiSettings seed = TwoProviders();
            AiProvider owner = seed.Providers[0];
            AiModelConfig first = owner.Models[0], second = owner.Models[1];
            seed.FailoverChain = [new() { ModelId = first.Id }, new() { ModelId = second.Id }];
            (Window window, SettingsView view, _, AiSettingsStore store) = await ShowAsync(context, seed);
            try
            {
                Click(view.GetControl<Button>("ModelsTabButton"));
                await PumpAsync();
                ItemsControl list = view.GetControl<ItemsControl>("ProviderModelsList");
                Point start = InventoryPoint(InventoryGrip(list, first), window);
                Point end = InventoryPoint(InventoryGrip(list, second), window, .75);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(start + new Point(1, 1));
                window.MouseUp(start + new Point(1, 1), MouseButton.Left);
                Assert.IsTrue(list.IsEffectivelyVisible);
                Assert.IsNull(owner.InventoryModelOrder);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end);
                window.MouseUp(end, MouseButton.Left);
                await PumpAsync();
                Assert.IsTrue(list.IsEffectivelyVisible);
                Assert.AreSame(second, ((WorkspaceModelRow)list.Items[0]!).Model);
                Assert.AreSame(first, ((WorkspaceModelRow)list.Items[1]!).Model);
                AiSettings saved = await store.LoadAsync();
                Assert.AreSequenceEqual([second.Id, first.Id], [.. saved.Providers[0].InventoryModels().Select(m => m.Id)]);
                Assert.AreSequenceEqual([first.Id, second.Id], [.. saved.FailoverChain.Select(e => e.ModelId)]);
                Assert.AreEqual(second.Id, saved.ActiveModelId);
                Assert.IsNull(saved.Providers[1].InventoryModelOrder);

                Button button = InventoryButton(view, "gpt-5");
                // Even the space beside the inline delete action belongs to the detail link.
                Grid row = button.GetVisualAncestors().OfType<Grid>().First(g => g.Classes.Contains("inventoryDropRow"));
                Point edit = row.TranslatePoint(new Point(row.Bounds.Width - 2, row.Bounds.Height / 2), window)!.Value;
                window.MouseMove(edit);
                window.MouseDown(edit, MouseButton.Left);
                window.MouseUp(edit, MouseButton.Left);
                await PumpAsync();
                Assert.IsTrue(view.GetControl<StackPanel>("ModelEditor").IsEffectivelyVisible);
                Assert.AreEqual(first.Model, view.GetControl<TextBox>("ModelBox").Text);
            }
            finally { window.Close(); }
        });
    }

    [TestMethod]
    public void InventoryDelete_ConfirmsFilteredRowAndStaysInList()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            AiSettings seed = TwoProviders();
            AiProvider owner = seed.Providers[0];
            AiModelConfig target = owner.Models[1];
            AiModelConfig sibling = owner.Models[0];
            target.Name = sibling.Name = "shared label";
            (Window window, SettingsView view, _, AiSettingsStore store) = await ShowAsync(context, seed);
            try
            {
                Click(view.GetControl<Button>("ModelsTabButton"));
                TextBox search = view.GetControl<TextBox>("ModelSearchBox");
                search.Text = target.Model;
                await PumpAsync();
                ItemsControl list = view.GetControl<ItemsControl>("ProviderModelsList");
                Button button = list.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("inventoryDelete") && b.IsEffectivelyVisible);
                Point point = InventoryPoint(button, window);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Assert.Contains(target.Model, await WaitForConfirmAsync(view) ?? "");
                Assert.IsTrue(list.IsEffectivelyVisible);
                AnswerConfirm(view, accept: false);
                await PumpAsync();
                Assert.HasCount(2, (await store.LoadAsync()).Providers[0].Models);
                Click(button);
                await WaitForConfirmAsync(view);
                AnswerConfirm(view, accept: true);
                await PumpAsync(2);
                Assert.IsTrue(ConfirmBox(view).IsOpen, "模型删除还需要第二次确认");
                Click(ConfirmBox(view).GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ConfirmAcceptButton"));
                await WaitUntilAsync(() => list.ItemCount == 0);
                Assert.IsTrue(list.IsEffectivelyVisible);
                Assert.AreEqual(target.Model, search.Text);
                Assert.AreEqual(sibling.Id, (await store.LoadAsync()).Providers[0].Models.Single().Id);
            }
            finally { window.Close(); }
        });
    }

    [TestMethod]
    public void InventoryDrag_FilterAndOutsideDropCannotReorder()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            AiSettings seed = TwoProviders();
            AiModelConfig first = seed.Providers[0].Models[0];
            (Window window, SettingsView view, _, AiSettingsStore store) = await ShowAsync(context, seed);
            try
            {
                Click(view.GetControl<Button>("ModelsTabButton"));
                await PumpAsync();
                ItemsControl list = view.GetControl<ItemsControl>("ProviderModelsList");
                TextBox search = view.GetControl<TextBox>("ModelSearchBox");
                Point start = InventoryPoint(InventoryGrip(list, first), window);
                Point sidebar = InventoryPoint(view.GetControl<ListBox>("ProvidersList"), window);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(sidebar);
                window.MouseUp(sidebar, MouseButton.Left);
                await PumpAsync();
                Assert.IsTrue(list.IsEffectivelyVisible);
                Assert.IsNull(seed.Providers[0].InventoryModelOrder);

                window.MouseDown(start, MouseButton.Left);
                Point end = InventoryPoint(InventoryGrip(list, seed.Providers[0].Models[1]), window, .75);
                window.MouseMove(end);
                search.Text = "5"; // Both rows still match; cancelling the active drag is essential.
                await PumpAsync();
                window.MouseUp(end, MouseButton.Left);
                Assert.HasCount(2, list.Items);
                Assert.IsFalse(InventoryGrip(list, first).IsEffectivelyVisible);
                Assert.IsNull((await store.LoadAsync()).Providers[0].InventoryModelOrder);
            }
            finally { window.Close(); }
        });
    }

    [TestMethod]
    public async Task InventoryOrder_OnlyWritesPresentation_RejectsForeignAndStaleRows()
    {
        using var context = new TestPluginContext();
        var store = new AiSettingsStore(context);
        AiSettings live = TwoProviders();
        AiProvider owner = live.Providers[0];
        AiModelConfig first = owner.Models[0], second = owner.Models[1], third = new() { Model = "third" };
        second.HasOwnApiKey = false;
        owner.Models.Add(third);
        live.ActiveModelId = null;
        await store.SaveAsync(live);
        AiSettings stale = await store.LoadAsync();
        string name = owner.Name;
        owner.Name = "unsaved";
        await store.MoveInventoryModelAsync(live, owner, third, second, after: false);
        AiSettings saved = await store.LoadAsync();
        Assert.AreEqual(name, saved.Providers[0].Name);
        Assert.AreEqual("unsaved", owner.Name);
        Assert.AreSame(second, owner.Models[1]);
        Assert.AreSequenceEqual([first.Id, third.Id, second.Id], [.. saved.Providers[0].InventoryModels().Select(m => m.Id)]);
        Assert.IsNull(saved.ActiveModelId);
        Assert.AreEqual(first.Id, saved.ResolveModels()[0].Id);
        Assert.AreSequenceEqual([second.Id, third.Id], [.. saved.FailoverCandidates(saved.FindModel(first.Id)!, includeSiblingModels: true).Select(m => m.Id)]);

        await Assert.ThrowsExactlyAsync<AiSettingsStore.ApiKeySlotChangedException>(() => store.MoveInventoryModelAsync(live, owner, first, live.Providers[1].Models[0], false));
        AiProvider old = stale.Providers[0];
        await Assert.ThrowsExactlyAsync<AiSettingsStore.ApiKeySlotChangedException>(() => store.MoveInventoryModelAsync(stale, old, old.Models[0], old.Models[1], true));
        await store.ReloadIntoAsync(stale);
        Assert.AreSequenceEqual([first.Id, third.Id, second.Id], [.. old.InventoryModels().Select(m => m.Id)]);
    }
}
