using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using VelaShell.Controls.Themes;
using VelaShell.Localization;
using VelaShell.Presentation.ViewModels;
using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>运行时反馈气泡：仅左侧色条随严重程度变化，卡片保持不透明。</summary>
public partial class ToastHostView
{
    internal readonly record struct ToastRow(string Key, ToastViewModel Toast, string Message, ColorRgba Stripe);

    private VelaThemeState ChromeTheme => MountedArena is { } arena && VelaThemeState.TryGet(arena) is { } state
        ? state : VelaUiHost.ThemeState;
    private static string DismissTip => LocalizedStrings.Instance["Toast_Dismiss"];

    private readonly ArcScopedState<int> _rev = new(0);
    private ToastHostViewModel? _observed;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public ToastHostViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal bool HasVisibleToasts
    {
        get
        {
            _ = _rev.Value;
            return ViewModel is { HasToasts: true };
        }
    }

    internal IReadOnlyList<ToastRow> ToastRows
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel is not { Toasts.Count: > 0 } vm)
            {
                return [];
            }
            VelaThemeTokens tokens = ChromeTheme.Tokens.Value;
            var list = new List<ToastRow>(vm.Toasts.Count);
            for (int i = 0; i < vm.Toasts.Count; i++)
            {
                ToastViewModel toast = vm.Toasts[i];
                ColorRgba stripe = toast.IsError ? tokens.Error : toast.IsWarning ? tokens.Warning : tokens.Accent;
                string key = $"toast-{RuntimeHelpers.GetHashCode(toast)}-{i}";
                list.Add(new ToastRow(key, toast, toast.Message, stripe));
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

    private void BindViewModel(ToastHostViewModel? next)
    {
        if (ReferenceEquals(_observed, next))
        {
            return;
        }
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnVmPropertyChanged;
            if (_observed.Toasts is INotifyCollectionChanged oldCol)
            {
                oldCol.CollectionChanged -= OnCollectionChanged;
            }
        }
        _observed = next;
        ObserveMessages();
        if (_observed is not null)
        {
            _observed.PropertyChanged += OnVmPropertyChanged;
            if (_observed.Toasts is INotifyCollectionChanged newCol)
            {
                newCol.CollectionChanged += OnCollectionChanged;
            }
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();

    private readonly HashSet<ToastViewModel> _visibleToasts = [];

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ObserveMessages();
        BumpRevision();
    }

    // 同一 MergeKey 的新提示直接改写原对象的 Message，不触发集合变更。
    private void ObserveMessages()
    {
        foreach (ToastViewModel toast in _visibleToasts) toast.PropertyChanged -= OnVmPropertyChanged;
        _visibleToasts.Clear();
        if (_observed is null) return;
        foreach (ToastViewModel toast in _observed.Toasts)
        {
            if (_visibleToasts.Add(toast)) toast.PropertyChanged += OnVmPropertyChanged;
        }
    }

    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void InvokeToast(ToastViewModel toast)
    {
        if (ViewModel?.InvokeCommand is ICommand cmd && cmd.CanExecute(toast))
        {
            cmd.Execute(toast);
        }
    }

    private void DismissToast(ToastViewModel toast)
    {
        if (ViewModel?.DismissCommand is ICommand cmd && cmd.CanExecute(toast))
        {
            cmd.Execute(toast);
        }
    }
}
