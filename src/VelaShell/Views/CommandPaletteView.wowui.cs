using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Terminal.Emulation;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// 命令面板视图:承载搜索输入与结果列表,拦截方向键/回车/Esc 完成导航、执行与关闭。
/// 快捷键提示动态取自 <see cref="ShortcutKeymapService" />(不硬编码)。
/// </summary>
public partial class CommandPaletteView
{
    internal readonly record struct PaletteRowEntry(
        string Key,
        CommandPaletteHeader? Header,
        CommandPaletteItem? Item);

    private readonly ArcScopedState<int> _rev = new(0);
    private CommandPaletteViewModel? _observed;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public CommandPaletteViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal string Query { get { _ = _rev.Value; return ViewModel?.Query ?? string.Empty; } }
    internal static string SearchPlaceholder => LocalizedStrings.Instance["Palette_SearchPlaceholder"];
    internal static string NavigateLabel => LocalizedStrings.Instance["Palette_Navigate"];
    internal static string ConfirmLabel => LocalizedStrings.Instance["Palette_Confirm"];
    internal static string CloseLabel => LocalizedStrings.Instance["Palette_Close"];
    internal string ResultCountText
    {
        get
        {
            _ = _rev.Value;
            int count = ViewModel?.ResultCount ?? 0;
            return $"{count} {LocalizedStrings.Instance["Palette_ResultsSuffix"]}";
        }
    }

    internal string ShortcutHint
    {
        get
        {
            _ = _rev.Value;
            ShortcutKeymap keymap = ShortcutKeymapService.Resolve()?.Current ?? ShortcutKeymap.Default;
            return keymap.HintFor("app.palette", null) ?? string.Empty;
        }
    }

    internal static ColorRgba TertiaryColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;

    internal IReadOnlyList<PaletteRowEntry> DisplayRows
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel is not { Rows.Count: > 0 } vm)
            {
                return [];
            }
            var list = new List<PaletteRowEntry>(vm.Rows.Count);
            for (int i = 0; i < vm.Rows.Count; i++)
            {
                object row = vm.Rows[i];
                if (row is CommandPaletteHeader header)
                {
                    list.Add(new PaletteRowEntry($"hdr-{i}-{header.Category}", header, null));
                }
                else if (row is CommandPaletteItem item)
                {
                    list.Add(new PaletteRowEntry($"itm-{i}-{item.Title}", null, item));
                }
            }
            return list;
        }
    }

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

    private void BindViewModel(CommandPaletteViewModel? next)
    {
        if (ReferenceEquals(_observed, next))
        {
            return;
        }
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnVmPropertyChanged;
            if (_observed.Rows is INotifyCollectionChanged oldRows)
            {
                oldRows.CollectionChanged -= OnCollectionChanged;
            }
        }
        _observed = next;
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnVmPropertyChanged;
            if (_observed.Rows is INotifyCollectionChanged newRows)
            {
                newRows.CollectionChanged += OnCollectionChanged;
            }
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        BumpRevision();
        if (e.PropertyName == nameof(CommandPaletteViewModel.IsOpen) && _observed?.IsOpen == true)
        {
            FocusSearchInput();
        }
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => BumpRevision();
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void FocusSearchInput() =>
        VelaUiDispatcher.Post(() =>
        {
            if (MountedArena is not { } arena || RootNode.IsNone || !arena.IsAlive(RootNode))
            {
                return;
            }
            NodeId input = FindFirstInputNode(arena, RootNode);
            if (!input.IsNone && VelaUiHost.MainContext is { } ctx)
            {
                ctx.Focus.Focus(input, FocusOrigin.Programmatic);
            }
        });

    private static NodeId FindFirstInputNode(NodeArena arena, NodeId node)
    {
        if (node.IsNone || !arena.IsAlive(node))
        {
            return NodeId.None;
        }
        if (arena.GetTag(node) == ElementTag.Input && arena.IsFocusable(node))
        {
            return node;
        }
        NodeId child = arena.GetTopology(node).FirstChild;
        while (!child.IsNone && arena.IsAlive(child))
        {
            NodeId found = FindFirstInputNode(arena, child);
            if (!found.IsNone)
            {
                return found;
            }
            child = arena.GetTopology(child).NextSibling;
        }
        return NodeId.None;
    }

    private void HandleQueryChange(string value)
    {
        if (ViewModel is { } vm)
        {
            vm.Query = value;
        }
    }

    private void HandleSubmit(string _) => ViewModel?.ExecuteSelected();

    private void HandleKeyDown(RoutedEvent e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        TerminalKey key = TerminalKeyExtensions.FromKeyCode(e.KeyCode);
        switch (key)
        {
            case TerminalKey.Down:
                vm.MoveDown();
                BumpRevision();
                e.PreventDefault();
                e.StopPropagation();
                break;
            case TerminalKey.Up:
                vm.MoveUp();
                BumpRevision();
                e.PreventDefault();
                e.StopPropagation();
                break;
            case TerminalKey.Enter:
                vm.ExecuteSelected();
                e.PreventDefault();
                e.StopPropagation();
                break;
            case TerminalKey.Escape:
                vm.Close();
                e.PreventDefault();
                e.StopPropagation();
                break;
        }
    }

    private void ActivateItem(CommandPaletteItem? item)
    {
        if (item is not null)
        {
            ViewModel?.Activate(item);
        }
    }
}
