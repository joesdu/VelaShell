using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using VelaShell.Controls.Themes;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>文件面板的远端搜索窗口(非模态, 一个面板一扇)。关窗即停止正在进行的搜索。</summary>
public partial class RemoteSearchWindow
{
    internal sealed record SearchResultItem(string Key, RemoteSearchResultViewModel Result, bool IsSelected);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly ArcScopedState<RemoteSearchResultViewModel?> _selectedResult = new(null);
    private RemoteSearchViewModel? _viewModel;

    /// <summary>构造无参远端搜索窗口。</summary>
    public RemoteSearchWindow()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造远端搜索窗口。</summary>
    public RemoteSearchWindow(RemoteSearchViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的远端搜索视图模型。</summary>
    public RemoteSearchViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value))
            {
                return;
            }
            DetachViewModel();
            _viewModel = value;
            AttachViewModel();
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as RemoteSearchViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开远端搜索窗口。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        return VelaWindowHost.OpenToolWindow(
            this,
            Strings.Get("Sftp_SearchTitle"),
            width: 760,
            height: 560,
            minWidth: 560f,
            minHeight: 380f,
            owner: owner);
    }

    /// <summary><see cref="Open" /> 的兼容别名。</summary>
    public WowUIDesktopSession? Show(WowUIDesktopSession? owner = null) => Open(owner);

    /// <summary>激活并还原窗口。</summary>
    public void Activate()
    {
        if (WindowSession is not { IsClosed: false } session)
        {
            return;
        }
        if (session.Window.WindowState == WindowVisualState.Minimized)
        {
            session.Window.Restore();
        }
        session.Window.PostWakeUp();
        session.Pipeline.RequestFrame();
    }

    /// <summary>请求关闭窗口。</summary>
    public void Close() => RequestClose();

    private static VelaThemeTokens ThemeTokens => VelaUiHost.ThemeState.Tokens.Value;
    private static ColorRgba AccentColor => ThemeTokens.Accent;
    private static ColorRgba TertiaryColor => ThemeTokens.TextTertiary;
    private static ColorRgba DangerColor => ThemeTokens.Error;

    private static string TitleText => LocalizedStrings.Instance["Sftp_SearchTitle"];
    private static string RootLabel => LocalizedStrings.Instance["Sftp_SearchRoot"];
    private static string NameLabel => LocalizedStrings.Instance["Sftp_SearchName"];
    private static string NamePlaceholder => LocalizedStrings.Instance["Sftp_SearchNamePlaceholder"];
    private static string ContentLabel => LocalizedStrings.Instance["Sftp_SearchContent"];
    private static string ContentPlaceholder => LocalizedStrings.Instance["Sftp_SearchContentPlaceholder"];
    private static string IgnoreCaseLabel => LocalizedStrings.Instance["Sftp_SearchIgnoreCase"];
    private static string StartLabel => LocalizedStrings.Instance["Sftp_SearchStart"];
    private static string StopLabel => LocalizedStrings.Instance["Sftp_SearchStop"];
    private static string RevealTipText => LocalizedStrings.Instance["Sftp_SearchReveal"];

    private string ServerNameText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.ServerName ?? string.Empty;
        }
    }

    private string RootText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.Root ?? string.Empty;
        }
    }

    private string NamePatternText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.NamePattern ?? string.Empty;
        }
    }

    private string ContentPatternText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.ContentText ?? string.Empty;
        }
    }

    private bool IgnoreCase
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.IgnoreCase == true;
        }
    }

    private bool IsSearching
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.IsSearching == true;
        }
    }

    private string StatusText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.StatusText ?? string.Empty;
        }
    }

    private bool IsStatusWarning
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.IsStatusWarning == true;
        }
    }

    private IReadOnlyList<SearchResultItem> ResultItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Results: { Count: > 0 } results })
            {
                return [];
            }
            RemoteSearchResultViewModel? selected = _selectedResult.Value;
            var items = new SearchResultItem[results.Count];
            for (int i = 0; i < results.Count; i++)
            {
                RemoteSearchResultViewModel res = results[i];
                items[i] = new SearchResultItem($"{res.Path}:{i}", res, ReferenceEquals(res, selected));
            }
            return items;
        }
    }

    private void HandleRootChanged(string value)
    {
        if (_viewModel is not null)
        {
            _viewModel.Root = value ?? string.Empty;
        }
    }

    private void HandleNameChanged(string value)
    {
        if (_viewModel is not null)
        {
            _viewModel.NamePattern = value;
        }
    }

    private void HandleContentChanged(string value)
    {
        if (_viewModel is not null)
        {
            _viewModel.ContentText = value;
        }
    }

    private void HandleIgnoreCaseChanged(bool value)
    {
        if (_viewModel is not null)
        {
            _viewModel.IgnoreCase = value;
        }
    }

    private void HandleSubmitSearch(string _)
    {
        if (_viewModel is { IsSearching: false })
        {
            HandleStartSearch();
        }
    }

    private void HandleStartSearch() => ExecuteCommand(_viewModel?.SearchCommand);

    private void HandleStopSearch() => ExecuteCommand(_viewModel?.StopCommand);

    private void SelectResult(RemoteSearchResultViewModel result) => _selectedResult.Value = result;

    private void HandleRevealClick(RoutedEvent evt, RemoteSearchResultViewModel result)
    {
        evt.StopPropagation();
        HandleReveal(result);
    }

    private void HandleReveal(RemoteSearchResultViewModel result) => FireAndForget.Run(async () =>
    {
        if (_viewModel is not null)
        {
            await _viewModel.RevealAsync(result);
        }
    });

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            if (_viewModel is { IsSearching: true } vm)
            {
                vm.Stop();
            }
            else
            {
                RequestClose();
            }
            return;
        }
        if (evt.KeyCode == (ushort)VirtualKey.Enter && evt.Modifiers == KeyModifiers.None && _selectedResult.Peek() is { } selected)
        {
            evt.StopPropagation();
            HandleReveal(selected);
        }
    }

    private void HandleClosed()
    {
        RemoteSearchViewModel? vm = _viewModel;
        DetachViewModel();
        vm?.Dispose();
    }

    private void AttachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Results.CollectionChanged += OnResultsCollectionChanged;
    }

    private void DetachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Results.CollectionChanged -= OnResultsCollectionChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void OnResultsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void BumpRevision() => _vmRevision.Value = _vmRevision.Peek() + 1;

    private static void ExecuteCommand(ICommand? command, object? parameter = null)
    {
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        _selectedResult.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    /// <inheritdoc />
    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }
}
