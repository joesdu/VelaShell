using System.ComponentModel;
using VelaShell.Controls.Themes;
using VelaShell.Localization;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using VelaShell.Terminal.Emulation;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>资源管理器顶上的会话树过滤框:Esc 清空过滤;过滤后仅剩一条连接时 Enter 直接连接。</summary>
public partial class SessionTreeFilterBox
{
    private readonly ArcScopedState<int> _rev = new(0);
    private SessionTreeViewModel? _observed;
    private ArcInput? _input;
    private VelaThemeState ChromeTheme => MountedArena is { } arena && VelaThemeState.TryGet(arena) is { } state
        ? state : VelaUiHost.ThemeState;
    private bool IsInputFocused { get { _ = _rev.Value; return _input?.IsFocused == true; } }
    private bool IsFiltering { get { _ = _rev.Value; return ViewModel?.IsFiltering == true; } }
    private static string ClearTip => LocalizedStrings.Instance["Tree_FilterClear"];

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public SessionTreeViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal string FilterText { get { _ = _rev.Value; return ViewModel?.FilterText ?? string.Empty; } }
    internal static string PlaceholderText => LocalizedStrings.Instance["Tree_FilterPlaceholder"];

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() =>
        {
            BindViewModel(ViewModel);
        }, scheduler));
        disposables.Add(new ActionDisposable(() => BindViewModel(null)));
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);

        // ArcInput 的 Small 仍给内部编辑节点套用默认字号；保留它的 IME 与编辑逻辑，只覆盖外观。
        NodeArena arena = ctx.Arena;
        if (_input is { } input)
        {
            StyleResolver.SetInlineStyle(arena, input.RootNode, new StyleDeclaration
            {
                Height = 26f,
                Padding = EdgeInsets.All(0f),
                Border = EdgeInsets.All(0f),
                BoxShadow = default(BoxShadowToken)
            });
            disposables.Add(new ReactiveEffect(() =>
            {
                VelaThemeState state = ChromeTheme;
                VelaThemeTokens tokens = state.Tokens.Value;
                StyleResolver.SetInlineStyle(arena, input.InputNode, new StyleDeclaration
                {
                    FontFamily = state.UiFontFamily.Value,
                    FontSize = state.FontSize10,
                    Color = input.IsShowingPlaceholder ? tokens.TextMuted : tokens.TextPrimary
                });
            }, scheduler));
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

    private void BindViewModel(SessionTreeViewModel? next)
    {
        if (ReferenceEquals(_observed, next))
        {
            return;
        }
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnVmPropertyChanged;
        }
        _observed = next;
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnVmPropertyChanged;
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionTreeViewModel.FilterText) or nameof(SessionTreeViewModel.IsFiltering))
        {
            BumpRevision();
        }
    }

    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void HandleChange(string text)
    {
        if (ViewModel is { } vm)
        {
            vm.FilterText = text;
        }
    }

    private void HandleClear()
    {
        ViewModel?.ClearFilter();
        if (_input is { } input) VelaUiHost.MainContext?.Focus.Focus(input.InputNode);
    }

    private void HandleSubmit(string _)
    {
        if (ViewModel is { SingleFilterMatch: { } only } vm)
        {
            vm.SelectedNode = only;
            vm.RequestConnect(only.Id);
        }
    }

    private void HandleKeyDown(RoutedEvent e)
    {
        if (ViewModel is not { } tree || e.Modifiers != KeyModifiers.None)
        {
            return;
        }
        TerminalKey key = TerminalKeyExtensions.FromKeyCode(e.KeyCode);
        if (key == TerminalKey.Escape && (tree.IsFiltering || !string.IsNullOrEmpty(tree.FilterText)))
        {
            tree.ClearFilter();
            e.PreventDefault();
            e.StopPropagation();
        }
    }
}
