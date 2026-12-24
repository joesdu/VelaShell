using VelaShell.Core.Resources;
using VelaShell.Docking.Model;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;

namespace VelaShell.Views;

/// <summary>标签条「+」旁边「▾」的新建菜单（基于 <see cref="ArcContextMenu" />）。</summary>
public partial class MainWindow
{
    private void HandleNewTabMenuOpenChange(bool open) => _newTabMenuOpen.Value = open;

    /// <summary>
    /// 在「▾」锚点下方弹出新建菜单：先是「新建远程连接…」（带上当前快捷键提示），
    /// 再是「打开本地终端」与「以管理员身份打开」分节，菜单里开出的标签落进按下「▾」的那一格。
    /// </summary>
    private void ShowNewTabMenu(DockGroup pane, NodeId anchorNode)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        IReadOnlyList<ArcMenuItem> items = BuildNewTabMenuItems(vm, pane);
        float anchorX = 120f;
        float anchorY = 48f;
        if (MountedArena is { } arena && !anchorNode.IsNone && arena.IsAlive(anchorNode))
        {
            LayoutRect box = arena.GetBoxModel(anchorNode).BorderBox;
            anchorX = box.X;
            anchorY = box.Y + box.Height + 2f;
        }
        _newTabMenuItems.Value = items;
        _newTabMenuX.Value = anchorX;
        _newTabMenuY.Value = anchorY;
        _newTabMenuOpen.Value = true;
    }

    internal IReadOnlyList<ArcMenuItem> BuildNewTabMenuItems(MainWindowViewModel vm, DockGroup pane)
    {
        var items = new List<ArcMenuItem>();
        ShortcutKeymap keymap = _keymapService?.Current ?? ShortcutKeymap.Default;
        string? shortcutHint = keymap.HintFor("session.new", null);

        items.Add(new ArcMenuItem(
            Key: "new-conn",
            Label: Strings.Get("Dock_NewRemoteConnection"),
            Icon: ArcIconName.Plus,
            Shortcut: shortcutHint,
            OnSelect: () => _ = vm.OpenNewConnectionInPaneAsync(pane)));

        if (vm.LocalShellMenuItems.Count > 0)
        {
            items.Add(ArcMenuItem.Separator("sep-local"));
            items.Add(new ArcMenuItem(
                Key: "hdr-local",
                Label: Strings.Get("Dock_LocalTerminalSection"),
                Disabled: true));
            int idx = 0;
            foreach (LocalShellMenuItem shell in vm.LocalShellMenuItems)
            {
                LocalShellMenuItem captured = shell;
                string label = string.IsNullOrEmpty(captured.DefaultTag)
                    ? captured.Name
                    : $"{captured.Name} ({captured.DefaultTag})";
                items.Add(new ArcMenuItem(
                    Key: $"local-{idx++}",
                    Label: label,
                    Icon: ArcIconName.Terminal,
                    OnSelect: () => _ = vm.OpenLocalTerminalInPaneAsync(pane, captured.Shell)));
            }
        }

        if (vm.VisibleElevatedLocalShellMenuItems.Count > 0)
        {
            items.Add(ArcMenuItem.Separator("sep-elevated"));
            items.Add(new ArcMenuItem(
                Key: "hdr-elevated",
                Label: Strings.Get("Dock_ElevatedTerminalSection"),
                Disabled: true));
            int idx = 0;
            foreach (LocalShellMenuItem shell in vm.VisibleElevatedLocalShellMenuItems)
            {
                LocalShellMenuItem captured = shell;
                string label = string.IsNullOrEmpty(captured.DefaultTag)
                    ? captured.Name
                    : $"{captured.Name} ({captured.DefaultTag})";
                items.Add(new ArcMenuItem(
                    Key: $"elev-{idx++}",
                    Label: label,
                    Icon: ArcIconName.Shield,
                    OnSelect: () => _ = vm.OpenLocalTerminalInPaneAsync(pane, captured.Shell)));
            }
        }

        return items;
    }
}
