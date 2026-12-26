using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using ReactiveUI.Primitives;
using VelaShell.Core.Logging;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views.Settings;

/// <summary>非泛型索引下拉组件包装，便于在 <c>.wowui</c> 模板中直接使用 <see cref="ArcSelect{TValue}" />。</summary>
public sealed class SettingsIndexSelect : ArcSelect<int>;

/// <summary>非泛型字符串下拉组件包装，便于在 <c>.wowui</c> 模板中直接使用 <see cref="ArcSelect{TValue}" />。</summary>
public sealed class SettingsStringSelect : ArcSelect<string>;

/// <summary>
/// 设置分页的公共基类：基于 <see cref="ArcComponentBase" /> 统一管理 <see cref="SettingsViewModel" /> 引用、
/// 宿主窗口会话、细粒度 INPC/INCC 订阅合并刷新与响应式本地化取词。
/// </summary>
public abstract class SettingsPageBase : ArcComponentBase
{
    private static readonly ILogger Log = AppLog.For("SettingsPage");

    private readonly ArcScopedState<int> _revision = new(0);
    private readonly List<INotifyPropertyChanged> _watchedNpc = [];
    private readonly List<INotifyCollectionChanged> _watchedNcc = [];
    private SettingsViewModel? _viewModel;
    private WowUIDesktopSession? _ownerSession;
    private int _refreshQueued;
    private int _rewireNeeded;
    private bool _isMounted;

    /// <summary>绑定的设置视图模型。</summary>
    public SettingsViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value))
            {
                return;
            }
            SettingsViewModel? previous = _viewModel;
            _viewModel = value;
            if (_isMounted)
            {
                RewireWatches();
            }
            OnViewModelChanged(previous, value);
            BumpRevision();
        }
    }

    /// <summary>承载当前设置窗口的桌面会话（用于模态对话框与文件选择框属主）；缺省回退主窗口会话。</summary>
    public WowUIDesktopSession? OwnerSession
    {
        get => _ownerSession ?? VelaUiHost.MainSession;
        set
        {
            if (ReferenceEquals(_ownerSession, value))
            {
                return;
            }
            _ownerSession = value;
            BumpRevision();
        }
    }

    /// <summary>视图模型变更时供子类同步局部状态。</summary>
    protected virtual void OnViewModelChanged(SettingsViewModel? previous, SettingsViewModel? current)
    {
    }

    /// <summary>登记当前分页需要监听的 <see cref="INotifyPropertyChanged" /> 与 <see cref="INotifyCollectionChanged" /> 对象。</summary>
    protected virtual void CollectWatches(
        SettingsViewModel viewModel,
        ICollection<INotifyPropertyChanged> npcTargets,
        ICollection<INotifyCollectionChanged> nccTargets)
    {
        npcTargets.Add(viewModel);
    }

    /// <summary>在 <c>OnBuilding</c> 中附着 Arena 与响应式版本号信号。</summary>
    protected void BeginPageBuild(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _revision.Attach(ref disposables);
    }

    /// <summary>在 <c>OnBuilt</c> 中挂接视图模型事件与主题级联。</summary>
    protected void CompletePageBuild(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        _isMounted = true;
        RewireWatches();
        disposables.Add(new ActionDisposable(() =>
        {
            _isMounted = false;
            DetachWatches();
        }));
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    /// <summary>在模板属性读取中建立对分页响应式版本号的依赖。</summary>
    protected void TrackRevision() => _ = _revision.Value;

    /// <summary>递增响应式版本号以触发当前分页重绘。</summary>
    protected void BumpRevision()
    {
        if (!_isMounted)
        {
            _revision.Value = _revision.Peek() + 1;
            return;
        }
        if (VelaUiDispatcher.CheckAccess())
        {
            _revision.Value = _revision.Peek() + 1;
        }
        else
        {
            ScheduleRefresh(rewire: false);
        }
    }

    /// <summary>按当前界面语言取词（自动追踪语言切换信号）。</summary>
    protected static string L(string key) => LocalizedStrings.Instance[key];

    /// <summary>按当前界面语言取格式化文案（自动追踪语言切换信号）。</summary>
    protected static string LF(string key, params object[] args) => LocalizedStrings.Instance.Format(key, args);

    /// <summary>安全执行无参 <see cref="ReactiveCommand{TParam, TResult}" />。</summary>
    protected static void ExecuteCommand(ReactiveCommand<RxVoid, RxVoid>? command)
    {
        if (command is null)
        {
            return;
        }
        command.Execute().Subscribe(
            static _ => { },
            static ex => Log.LogWarning(ex, "Settings command failed"));
    }

    /// <summary>安全执行带参 <see cref="ReactiveCommand{TParam, TResult}" />。</summary>
    protected static void ExecuteCommand<TParam>(ReactiveCommand<TParam, RxVoid>? command, TParam parameter)
    {
        if (command is null)
        {
            return;
        }
        command.Execute(parameter).Subscribe(
            static _ => { },
            static ex => Log.LogWarning(ex, "Settings command failed"));
    }

    /// <summary>安全从配置里解析 <see cref="ColorRgba" />，空值或非法值回退给定默认色。</summary>
    protected static ColorRgba ParseColorOrFallback(string? hex, ColorRgba fallback) =>
        Controls.Controls.ColorHex.TryParseHex(hex, out ColorRgba parsed) ? parsed : fallback;

    /// <summary>强制重新挂接当前分页的嵌套监听对象并刷新。</summary>
    protected void RewireWatches()
    {
        DetachWatches();
        if (!_isMounted || _viewModel is not { } vm)
        {
            return;
        }

        List<INotifyPropertyChanged> npc = [];
        List<INotifyCollectionChanged> ncc = [];
        CollectWatches(vm, npc, ncc);

        foreach (INotifyPropertyChanged target in npc)
        {
            if (!_watchedNpc.Contains(target))
            {
                target.PropertyChanged += OnWatchedPropertyChanged;
                _watchedNpc.Add(target);
            }
        }
        foreach (INotifyCollectionChanged target in ncc)
        {
            if (!_watchedNcc.Contains(target))
            {
                target.CollectionChanged += OnWatchedCollectionChanged;
                _watchedNcc.Add(target);
            }
        }
    }

    private void DetachWatches()
    {
        for (int i = 0; i < _watchedNpc.Count; i++)
        {
            _watchedNpc[i].PropertyChanged -= OnWatchedPropertyChanged;
        }
        _watchedNpc.Clear();

        for (int i = 0; i < _watchedNcc.Count; i++)
        {
            _watchedNcc[i].CollectionChanged -= OnWatchedCollectionChanged;
        }
        _watchedNcc.Clear();
    }

    private void OnWatchedPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        bool rewire = ReferenceEquals(sender, _viewModel);
        ScheduleRefresh(rewire);
    }

    private void OnWatchedCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        ScheduleRefresh(rewire: true);

    private void ScheduleRefresh(bool rewire)
    {
        if (rewire)
        {
            Volatile.Write(ref _rewireNeeded, 1);
        }
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0)
        {
            return;
        }
        VelaUiDispatcher.Post(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (!_isMounted)
            {
                return;
            }
            if (Interlocked.Exchange(ref _rewireNeeded, 0) != 0)
            {
                RewireWatches();
            }
            _revision.Value = _revision.Peek() + 1;
        });
    }
}

/// <summary>
/// 设置窗口的页面宿主：按 <see cref="SettingsSectionKey" /> 按需创建 <see cref="ArcComponentBase" /> 页面并缓存，
/// 切换分页时保留各页滚动位置、展开状态与编辑中表单。
/// </summary>
public sealed class SettingsPageHost : ArcComponentBase
{
    private readonly Dictionary<SettingsSectionKey, SettingsPageBase> _cache = [];
    private SettingsViewModel? _viewModel;
    private WowUIDesktopSession? _ownerSession;
    private SettingsPageBase? _activePage;
    private SettingsSectionKey _currentKey = SettingsSectionKey.General;

    /// <summary>初始化设置页面宿主。</summary>
    public SettingsPageHost()
    {
    }

    /// <summary>以指定视图模型初始化设置页面宿主。</summary>
    public SettingsPageHost(SettingsViewModel? viewModel)
    {
        _viewModel = viewModel;
    }

    /// <summary>当前绑定的设置视图模型；变更时同步分发至所有已缓存分页。</summary>
    public SettingsViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value))
            {
                return;
            }
            _viewModel = value;
            foreach (SettingsPageBase page in _cache.Values)
            {
                page.ViewModel = value;
            }
        }
    }

    /// <summary>当前承载设置窗口的桌面会话；变更时同步分发至所有已缓存分页。</summary>
    public WowUIDesktopSession? OwnerSession
    {
        get => _ownerSession;
        set
        {
            _ownerSession = value;
            foreach (SettingsPageBase page in _cache.Values)
            {
                page.OwnerSession = value;
            }
        }
    }

    /// <summary>当前激活的分区标识。</summary>
    public SettingsSectionKey CurrentSection => _currentKey;

    /// <summary>当前激活的分页组件。</summary>
    public ArcComponentBase? ActivePage => _activePage;

    /// <summary>已经按需创建并缓存的页面数（懒加载回归用例读它）。</summary>
    internal int CreatedPageCount => _cache.Count;

    /// <summary>将宿主内容切换至指定分区的页面（首次访问时创建并缓存）。</summary>
    public void Show(SettingsSectionKey key)
    {
        _currentKey = key;
        if (!_cache.TryGetValue(key, out SettingsPageBase? page))
        {
            page = Create(key, _viewModel, _ownerSession);
            _cache[key] = page;
        }
        else
        {
            page.ViewModel = _viewModel;
            page.OwnerSession = _ownerSession;
        }

        if (MountedArena is not { } arena || RootNode.IsNone || !arena.IsAlive(RootNode))
        {
            _activePage = page;
            return;
        }

        if (ReferenceEquals(_activePage, page)
            && !page.RootNode.IsNone
            && arena.IsAlive(page.RootNode)
            && arena.GetTopology(page.RootNode).Parent == RootNode)
        {
            return;
        }

        if (_activePage is { } previous
            && !previous.RootNode.IsNone
            && arena.IsAlive(previous.RootNode))
        {
            arena.DetachFromParent(previous.RootNode);
        }

        if (page.RootNode.IsNone || !arena.IsAlive(page.RootNode))
        {
            MountChild(page, arena, RootNode);
        }
        else if (arena.GetTopology(page.RootNode).Parent != RootNode)
        {
            arena.AppendChild(RootNode, page.RootNode);
        }

        _activePage = page;

        ResolvedTheme theme = CurrentTheme;
        ArcConfigProvider? activeConfig = Config ?? VelaUiHost.ArcConfig ?? ArcThemeContext.TryGetForNode(arena, RootNode)?.Provider;
        if (activeConfig is not null)
        {
            page.ApplyTheme(arena, activeConfig);
        }
        else
        {
            page.ApplyTheme(arena, in theme, ResolveStyleCache());
        }
        arena.MarkDirty(RootNode, DirtyFlags.Layout | DirtyFlags.Paint);
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        NodeId container = ctx.CreateElement(ElementTag.Div, "SettingsPageHost");
        StyleResolver.SetInlineStyle(ctx.Arena, container, new StyleDeclaration
        {
            IsFlexRow = false,
            FlexGrow = 1f,
        });
        LayoutStyleTable.Edit(ctx.Arena, container).Width = LayoutLength.Percent(100f);
        BindConfigThemeIfPresent(ctx.Arena, container, ref disposables);
        return container;
    }

    /// <inheritdoc />
    protected override void OnMounted()
    {
        base.OnMounted();
        Show(_currentKey);
    }

    /// <inheritdoc />
    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        // 宿主容器仅负责承载与切换分页，样式由当前活动分页自行注册。
    }

    private static SettingsPageBase Create(
        SettingsSectionKey key,
        SettingsViewModel? viewModel,
        WowUIDesktopSession? ownerSession)
    {
        SettingsPageBase page = key switch
        {
            SettingsSectionKey.General => new GeneralSettingsPage(),
            SettingsSectionKey.Appearance => new AppearanceSettingsPage(),
            SettingsSectionKey.Terminal => new TerminalSettingsPage(),
            SettingsSectionKey.OutputRules => new OutputRulesPage(),
            SettingsSectionKey.Keys => new KeyManagementPage(),
            SettingsSectionKey.Credentials => new SharedCredentialsPage(),
            SettingsSectionKey.Shortcuts => new ShortcutsPage(),
            SettingsSectionKey.Transfer => new TransferSettingsPage(),
            SettingsSectionKey.Security => new SecurityAuditPage(),
            SettingsSectionKey.Proxy => new ProxySettingsPage(),
            SettingsSectionKey.XServer => new XServerSettingsPage(),
            SettingsSectionKey.Snippets => new SnippetsPage(),
            SettingsSectionKey.Sync => new SyncPage(),
            SettingsSectionKey.About => new AboutPage(),
            SettingsSectionKey.Support => new DonatePage(),
            _ => new GeneralSettingsPage()
        };
        page.ViewModel = viewModel;
        page.OwnerSession = ownerSession;
        return page;
    }
}
