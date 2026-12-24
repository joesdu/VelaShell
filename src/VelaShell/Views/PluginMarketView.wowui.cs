using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Infrastructure.Plugins.Market;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>商店浏览视图，安装确认交由拥有窗口统一处理。</summary>
public partial class PluginMarketView
{
    private readonly ArcScopedState<int> _rev = new(0);
    private PluginMarketViewModel? _observedVm;

    /// <summary>请求拥有窗口按统一信任流程安装当前选择。</summary>
    public event EventHandler? InstallRequested;

    /// <summary>初始化商店浏览视图。</summary>
    public PluginMarketView() { }

    /// <summary>使用指定的商店视图模型初始化视图。</summary>
    public PluginMarketView(PluginMarketViewModel viewModel) => ViewModel = viewModel;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public PluginMarketViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal string Query { get { _ = _rev.Value; return ViewModel?.Query ?? string.Empty; } }
    internal int SortIndex { get { _ = _rev.Value; return ViewModel?.SortIndex ?? 0; } }
    internal bool CanBrowse { get { _ = _rev.Value; return ViewModel?.CanBrowse == true; } }
    internal bool IsLoading { get { _ = _rev.Value; return ViewModel?.IsLoading == true; } }
    internal bool IsEmpty { get { _ = _rev.Value; return ViewModel?.IsEmpty == true; } }
    internal string? SearchError { get { _ = _rev.Value; return ViewModel?.SearchError; } }
    internal bool HasSearchError => !string.IsNullOrEmpty(SearchError);
    internal bool CanPrevious { get { _ = _rev.Value; return ViewModel?.CanPrevious == true; } }
    internal bool CanNext { get { _ = _rev.Value; return ViewModel?.CanNext == true; } }
    internal string PageText { get { _ = _rev.Value; return ViewModel?.PageText ?? string.Empty; } }
    internal bool IsLoadingDetail { get { _ = _rev.Value; return ViewModel?.IsLoadingDetail == true; } }
    internal bool ShowDetailPlaceholder { get { _ = _rev.Value; return ViewModel?.ShowDetailPlaceholder == true; } }
    internal string? DetailError { get { _ = _rev.Value; return ViewModel?.DetailError; } }
    internal bool HasDetailError => !string.IsNullOrEmpty(DetailError);
    internal bool HasDetail { get { _ = _rev.Value; return ViewModel?.HasDetail == true; } }
    internal string DetailDisplayName { get { _ = _rev.Value; return ViewModel?.DetailDisplayName ?? string.Empty; } }
    internal string DetailId { get { _ = _rev.Value; return ViewModel?.DetailId ?? string.Empty; } }
    internal string DetailSummary { get { _ = _rev.Value; return ViewModel?.DetailSummary ?? string.Empty; } }
    internal string VersionText { get { _ = _rev.Value; return ViewModel?.VersionText ?? string.Empty; } }
    internal string SizeText { get { _ = _rev.Value; return ViewModel?.SizeText ?? string.Empty; } }
    internal string AuthorText { get { _ = _rev.Value; return ViewModel?.AuthorText ?? string.Empty; } }
    internal string LicenseText { get { _ = _rev.Value; return ViewModel?.LicenseText ?? string.Empty; } }
    internal string Description { get { _ = _rev.Value; return ViewModel?.Description ?? string.Empty; } }
    internal string StateText { get { _ = _rev.Value; return ViewModel?.StateText ?? string.Empty; } }
    internal string InstallText { get { _ = _rev.Value; return ViewModel?.InstallText ?? string.Empty; } }
    internal bool CanInstall { get { _ = _rev.Value; return ViewModel?.CanInstall == true; } }

    internal static string SearchHint => LocalizedStrings.Instance["PluginMarket_SearchHint"];
    internal static string SearchText => LocalizedStrings.Instance["PluginMarket_Search"];
    internal static string EmptyText => LocalizedStrings.Instance["PluginMarket_Empty"];
    internal static string RetryText => LocalizedStrings.Instance["PluginMarket_Retry"];
    internal static string PreviousText => LocalizedStrings.Instance["PluginMarket_Previous"];
    internal static string NextText => LocalizedStrings.Instance["PluginMarket_Next"];
    internal static string SelectPromptText => LocalizedStrings.Instance["PluginMarket_Select"];
    internal static string OpenWebText => LocalizedStrings.Instance["PluginMarket_OpenWeb"];

    internal IReadOnlyList<PluginMarketEntry> Entries
    {
        get
        {
            _ = _rev.Value;
            return ViewModel?.Entries is { } list
                ? list.ToArray()
                : Array.Empty<PluginMarketEntry>();
        }
    }

    internal IReadOnlyList<ArcSelectOption<int>> SortOptions
    {
        get
        {
            _ = _rev.Value;
            if (ViewModel?.SortLabels is not { } labels || labels.Length == 0)
            {
                return Array.Empty<ArcSelectOption<int>>();
            }
            var options = new ArcSelectOption<int>[labels.Length];
            for (int i = 0; i < labels.Length; i++)
            {
                options[i] = new ArcSelectOption<int>(i, labels[i]);
            }
            return options;
        }
    }

    internal bool IsEntrySelected(PluginMarketEntry entry)
    {
        _ = _rev.Value;
        return ViewModel?.SelectedEntry is { } selected
            && string.Equals(selected.Id, entry.Id, StringComparison.Ordinal);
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

    private void BindViewModel(PluginMarketViewModel? next)
    {
        if (ReferenceEquals(_observedVm, next))
        {
            return;
        }
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged -= OnVmPropertyChanged;
            if (_observedVm.Entries is INotifyCollectionChanged oldEntries)
            {
                oldEntries.CollectionChanged -= OnCollectionChanged;
            }
        }
        _observedVm = next;
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged += OnVmPropertyChanged;
            if (_observedVm.Entries is INotifyCollectionChanged newEntries)
            {
                newEntries.CollectionChanged += OnCollectionChanged;
            }
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => BumpRevision();
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void HandleQueryChange(string value)
    {
        if (ViewModel is { } vm)
        {
            vm.Query = value;
        }
    }

    private void HandleSearchSubmit(string value)
    {
        if (ViewModel is { } vm)
        {
            vm.Query = value;
            Run(model => model.SearchAsync());
        }
    }

    private void HandleSortChange(int index)
    {
        if (ViewModel is { } vm && index >= 0 && vm.SortIndex != index)
        {
            vm.SortIndex = index;
            Run(model => model.SearchAsync());
        }
    }

    private void SelectEntry(PluginMarketEntry entry)
    {
        if (ViewModel is { } vm)
        {
            vm.SelectedEntry = entry;
            BumpRevision();
        }
    }

    private void HandleSearchClick() => Run(vm => vm.SearchAsync());
    private void HandleRetrySearchClick() => Run(vm => vm.RetrySearchAsync());
    private void HandleRetryDetailClick() => Run(vm => vm.LoadDetailAsync());
    private void HandlePreviousClick() => Run(vm => vm.PreviousAsync());
    private void HandleNextClick() => Run(vm => vm.NextAsync());

    private void HandleInstallClick()
    {
        InstallRequested?.Invoke(this, EventArgs.Empty);
        OnInstallRequested?.Invoke();
    }

    private void HandleOpenWebClick() => OpenLink(ViewModel?.DetailUrl);

    private static void OpenLink(string? url)
    {
        if (RemoteMarkdown.IsAllowedLink(url) && !string.IsNullOrWhiteSpace(url))
        {
            VelaUiHost.TryOpenExternalUrl(url);
        }
    }

    private void Run(Func<PluginMarketViewModel, Task> operation)
    {
        if (ViewModel is { } vm)
        {
            FireAndForget.Run(() => operation(vm));
        }
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
