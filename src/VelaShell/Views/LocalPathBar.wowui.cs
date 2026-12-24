using ReactiveUI.Primitives;
using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// 本地路径栏：面包屑与手动输入路径的输入框。上传选择框与 SFTP / FTP 文档的本地栏共用。
/// <para>
/// <c>Ctrl+L</c> 由宿主拦截并调用 <see cref="LocalFilePaneViewModel.BeginPathEdit" />。
/// </para>
/// </summary>
public partial class LocalPathBar
{
    private readonly ArcScopedState<int> _rev = new(0);
    private LocalFilePaneViewModel? _observedVm;
    private NodeId _inputWrapNode = NodeId.None;

    /// <summary>初始化路径栏。</summary>
    public LocalPathBar() { }

    /// <summary>使用指定的本地文件栏视图模型初始化路径栏。</summary>
    public LocalPathBar(LocalFilePaneViewModel viewModel) => ViewModel = viewModel;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public LocalFilePaneViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    /// <summary>
    /// 输入框收起（跳转成功或按 Esc 放弃）时触发。宿主据此把焦点放回列表。
    /// </summary>
    public event EventHandler? EditFinished;

    internal bool IsPathEditing { get { _ = _rev.Value; return ViewModel?.IsPathEditing == true; } }
    internal string RootBreadcrumbLabel { get { _ = _rev.Value; return ViewModel?.RootBreadcrumbLabel ?? string.Empty; } }
    internal static string PathSeparator => LocalFilePaneViewModel.PathSeparator;
    internal string PathEditText { get { _ = _rev.Value; return ViewModel?.PathEditText ?? string.Empty; } }
    internal static string EditPathTip => LocalizedStrings.Instance["Sftp_EditPath"];
    internal static string PathInputHint => LocalizedStrings.Instance["Sftp_PathInputHint"];
    internal static ColorRgba TertiaryColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;

    internal IReadOnlyList<LocalBreadcrumbSegment> Breadcrumbs
    {
        get
        {
            _ = _rev.Value;
            return ViewModel?.Breadcrumbs is { } list
                ? list.ToArray()
                : Array.Empty<LocalBreadcrumbSegment>();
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
        disposables.Add(new ReactiveEffect(() => BindViewModel(ViewModel), scheduler));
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

    private void BindViewModel(LocalFilePaneViewModel? next)
    {
        if (ReferenceEquals(_observedVm, next))
        {
            return;
        }
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged -= OnVmPropertyChanged;
            if (_observedVm.Breadcrumbs is INotifyCollectionChanged oldBreadcrumbs)
            {
                oldBreadcrumbs.CollectionChanged -= OnBreadcrumbsChanged;
            }
            _observedVm.PathEditActivated -= OnPathEditActivated;
        }
        _observedVm = next;
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged += OnVmPropertyChanged;
            if (_observedVm.Breadcrumbs is INotifyCollectionChanged newBreadcrumbs)
            {
                newBreadcrumbs.CollectionChanged += OnBreadcrumbsChanged;
            }
            _observedVm.PathEditActivated += OnPathEditActivated;
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();
    private void OnBreadcrumbsChanged(object? sender, NotifyCollectionChangedEventArgs e) => BumpRevision();
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void OnPathEditActivated(object? sender, EventArgs e)
    {
        BumpRevision();
        VelaUiDispatcher.Post(FocusEditInput);
    }

    private void FocusEditInput()
    {
        if (MountedArena is not { } arena || _inputWrapNode.IsNone || !arena.IsAlive(_inputWrapNode))
        {
            return;
        }
        NodeId inputNode = FindDescendantInput(arena, _inputWrapNode);
        if (!inputNode.IsNone)
        {
            VelaUiHost.MainContext?.Focus.Focus(inputNode);
        }
    }

    private static NodeId FindDescendantInput(NodeArena arena, NodeId root)
    {
        if (arena.GetTag(root) == ElementTag.Input)
        {
            return root;
        }
        NodeId child = arena.GetTopology(root).FirstChild;
        while (!child.IsNone && arena.IsAlive(child))
        {
            NodeId found = FindDescendantInput(arena, child);
            if (!found.IsNone)
            {
                return found;
            }
            child = arena.GetTopology(child).NextSibling;
        }
        return NodeId.None;
    }

    private void HandlePathAreaPointerDown(RoutedEvent e)
    {
        if (ViewModel is { } vm && e.PointerButton == 0 && !IsInsideButton(e.Target))
        {
            vm.BeginPathEdit();
            e.StopPropagation();
        }
    }

    private bool IsInsideButton(NodeId target)
    {
        if (MountedArena is not { } arena || target.IsNone || !arena.IsAlive(target))
        {
            return false;
        }
        NodeId cur = target;
        while (!cur.IsNone && arena.IsAlive(cur))
        {
            if (arena.GetTag(cur) == ElementTag.Button)
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }

    private void HandleRootCrumbClick()
    {
        if (ViewModel is { } vm)
        {
            vm.NavigateToCommand.Execute(vm.RootBreadcrumbPath).Subscribe(_ => { }, _ => { });
        }
    }

    private void HandleBreadcrumbClick(string path)
    {
        if (ViewModel is { } vm)
        {
            vm.NavigateToCommand.Execute(path).Subscribe(_ => { }, _ => { });
        }
    }

    private void HandleBeginEditClick() => ViewModel?.BeginPathEdit();

    private void HandlePathTextChange(string value)
    {
        if (ViewModel is { } vm)
        {
            vm.PathEditText = value;
        }
    }

    private void HandlePathTextSubmit(string value)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        vm.PathEditText = value;
        vm.CommitPathEditCommand.Execute().Subscribe(
            _ =>
            {
                if (!vm.IsPathEditing)
                {
                    NotifyEditFinished();
                }
            },
            _ => { });
    }

    private void HandlePathEditKeyDown(RoutedEvent e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        if (e.KeyCode == (uint)VirtualKey.Escape)
        {
            e.PreventDefault();
            e.StopPropagation();
            vm.CancelPathEdit();
            NotifyEditFinished();
        }
    }

    private void HandlePathEditBlur(RoutedEvent _)
    {
        if (ViewModel is { IsPathEditing: true } vm)
        {
            vm.CancelPathEdit();
        }
    }

    private void NotifyEditFinished()
    {
        EditFinished?.Invoke(this, EventArgs.Empty);
        OnEditFinished?.Invoke();
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
