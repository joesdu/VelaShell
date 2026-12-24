using VelaShell.Localization;
using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>SSH 隧道帮助对话框，静态本地化内容，无 ViewModel。</summary>
public partial class TunnelHelpDialog
{
    /// <summary>以模态窗口展示 SSH 隧道帮助对话框。</summary>
    public static Task ShowAsync(WowUIDesktopSession? owner = null) =>
        VelaWindowHost.ShowModalAsync(
            new TunnelHelpDialog(),
            LocalizedStrings.Instance["TunnelHelp_Title"],
            width: 680,
            height: 620,
            minWidth: 460f,
            minHeight: 360f,
            owner: owner);

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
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

    private void HandleClose() => Close(true);

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleClose();
        }
    }
}
