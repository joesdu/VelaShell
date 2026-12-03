using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using VelaShell.Controls.Controls;
using VelaShell.Core.Resources;
using VelaShell.Docking.Model;
using VelaShell.Services;
using VelaShell.ViewModels;

namespace VelaShell.Views;

/// <summary>标签条「+」旁边「▾」的新建菜单(方案 A)。</summary>
public partial class MainWindow
{
    /// <summary>
    /// 在「▾」下面弹出新建菜单:先是「新建远程连接…」(带上用户此刻的新建连接快捷键),
    /// 再是「打开本地终端」一节,列出本机探测到的 shell,行尾标出设置里的默认 shell。
    /// 菜单里开出的标签落进按下「▾」的那一格。
    /// </summary>
    /// <param name="pane">按下「▾」的那一格。</param>
    /// <param name="anchor">「▾」本身,菜单锚在它下面。</param>
    private void ShowNewTabMenu(DockGroup pane, Control anchor)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        flyout.Items.Add(BuildNewConnectionItem(vm, pane));
        if (vm.LocalShellMenuItems.Count > 0)
        {
            flyout.Items.Add(new Separator());
            flyout.Items.Add(new MenuItem
            {
                Header = Strings.Get("Dock_LocalTerminalSection"),
                IsEnabled = false,
                FontSize = FontSizeResource("VelaFontSize10"),
            });
            foreach (LocalShellMenuItem item in vm.LocalShellMenuItems)
            {
                flyout.Items.Add(BuildLocalShellItem(vm, pane, item));
            }
        }
        // 以管理员身份打开(#854):单独一节,盾牌图标用警示色 —— 和上面的普通 shell 一眼分得开。
        if (vm.VisibleElevatedLocalShellMenuItems.Count > 0)
        {
            flyout.Items.Add(new Separator());
            flyout.Items.Add(new MenuItem
            {
                Header = Strings.Get("Dock_ElevatedTerminalSection"),
                IsEnabled = false,
                FontSize = FontSizeResource("VelaFontSize10"),
            });
            foreach (LocalShellMenuItem item in vm.VisibleElevatedLocalShellMenuItems)
            {
                flyout.Items.Add(BuildLocalShellItem(vm, pane, item, "Icon.shield", "VelaWarning"));
            }
        }
        flyout.ShowAt(anchor);
    }

    private MenuItem BuildNewConnectionItem(MainWindowViewModel vm, DockGroup pane)
    {
        var item = new MenuItem
        {
            Header = Strings.Get("Dock_NewRemoteConnection"),
            // 只是提示,真正的键位由窗口的 KeyBindings 处理;用户解绑了就不显示。
            InputGesture = (_keymapService?.Current ?? ShortcutKeymap.Default).GestureFor("session.new"),
            Icon = MenuIcon("Icon.plus", "VelaAccent"),
            FontWeight = FontWeight.Medium,
        };
        item.Click += (_, _) => _ = vm.OpenNewConnectionInPaneAsync(pane);
        return item;
    }

    private MenuItem BuildLocalShellItem(
        MainWindowViewModel vm,
        DockGroup pane,
        LocalShellMenuItem shell,
        string iconKey = "Icon.terminal",
        string iconBrushKey = "VelaTextTertiary")
    {
        var tag = new TextBlock { Margin = new(16, 0, 0, 0), Text = shell.DefaultTag };
        tag.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("VelaTextMuted"));
        Grid.SetColumn(tag, 1);
        var header = new Grid
        {
            ColumnDefinitions = [with("*,Auto")],
            MinWidth = 170,
            Children = { new TextBlock { Text = shell.Name, VerticalAlignment = VerticalAlignment.Center }, tag },
        };
        var item = new MenuItem { Header = header, Icon = MenuIcon(iconKey, iconBrushKey) };
        item.Click += (_, _) => _ = vm.OpenLocalTerminalInPaneAsync(pane, shell.Shell);
        return item;
    }

    private LucideIcon MenuIcon(string geometryKey, string brushKey)
    {
        var icon = new LucideIcon { Width = 13, Height = 13 };
        if (this.TryFindResource(geometryKey, ActualThemeVariant, out object? geometry) && geometry is Geometry data)
        {
            icon.Data = data;
        }
        icon.Bind(LucideIcon.ForegroundProperty, this.GetResourceObservable(brushKey));
        return icon;
    }

    private double FontSizeResource(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out object? value) && value is double size ? size : 10;
}
