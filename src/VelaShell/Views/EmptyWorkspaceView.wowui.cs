using System.ComponentModel;
using ReactiveUI.Primitives;
using VelaShell.Controls.Themes;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>空工作区的连接与 Shell 入口。默认 Shell 随设置变动，不需要重建停靠树。</summary>
public partial class EmptyWorkspaceView(EmptyWorkspaceViewModel model)
{
    private readonly ArcScopedState<int> _revision = new(0);
    private static VelaThemeState Theme => VelaUiHost.ThemeState;
    private static VelaThemeTokens Colors => Theme.Tokens.Value;
    private static string NewConnectionLabel => LocalizedStrings.Instance["Dock_NewRemoteConnection"];
    private bool HasLocalShells => model.HasLocalShells;
    private string Hint => LocalizedStrings.Instance[HasLocalShells ? "Dock_NoSessionOpenHintLocal" : "Dock_NoSessionOpenHint"];
    private string DefaultLabel { get { _ = _revision.Value; return model.OpenDefaultShellLabel; } }
    private IReadOnlyList<LocalShellButton> Alternatives { get { _ = _revision.Value; return model.OtherShells; } }

    private void NewConnection() => model.NewConnectionCommand.Execute().Subscribe(_ => { });
    private void OpenDefault() => model.OpenDefaultShellCommand.Execute().Subscribe(_ => { });
    private static void OpenShell(LocalShellButton shell) => shell.OpenCommand.Execute().Subscribe(_ => { });

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _revision.Attach(ref disposables);
        void Changed(object? sender, PropertyChangedEventArgs e) => _revision.Value++;
        model.PropertyChanged += Changed;
        disposables.Add(new ActionDisposable(() => model.PropertyChanged -= Changed));
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables) =>
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);

    protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }
}
