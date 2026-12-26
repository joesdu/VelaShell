using ReactiveUI.Primitives;
using System.ComponentModel;
using Microsoft.Extensions.Logging;
using VelaShell.Controls.Themes;
using VelaShell.Core.Logging;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Themes;
using VelaShell.ViewModels;
using VelaShell.Views.Settings;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>设置窗口视图：承载左侧导航与 15 个按需创建的设置分页，并处理保存、恢复默认与关闭回滚。</summary>
public partial class SettingsView
{
    private static readonly ILogger Log = AppLog.For("SettingsView");
    private static readonly string[] FieldSelectors =
    [
        ".arc-input-wrapper",
        ".arc-password-wrapper",
        ".arc-number-field",
        ".arc-select-trigger",
        ".vela-color-field"
    ];

    internal sealed record SettingsNavRow(int Index, string Name, string Icon, bool IsSelected);

    private static bool UseWindowInset => OperatingSystem.IsWindows();
    private static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    private static ColorRgba IconColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;
    private string? SettingsIcon
    {
        get
        {
            _ = _revision.Value;
            return _viewModel?.Sections[(int)SettingsSectionKey.General].Icon;
        }
    }

    private readonly ArcScopedState<int> _revision = new(0);
    private SettingsViewModel? _viewModel;
    private SettingsPageHost? _pageHost;
    private NodeId _contentScrollNode = NodeId.None;
    private SettingsSectionKey _pendingSection = SettingsSectionKey.General;
    private bool _mounted;

    /// <summary>初始化无参设置窗口视图。</summary>
    public SettingsView()
    {
        Closed += OnWindowClosed;
    }

    /// <summary>以指定的 <see cref="SettingsViewModel" /> 初始化设置窗口视图。</summary>
    public SettingsView(SettingsViewModel viewModel) : this()
    {
        ViewModel = viewModel;
    }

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
            DetachViewModel();
            _viewModel = value;
            AttachViewModel();
            SyncPageHost();
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as SettingsViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>已创建的设置页数量（懒加载回归用例读它）。</summary>
    internal int CreatedPageCountForTest => _pageHost?.CreatedPageCount ?? 0;

    private static string SettingsTitle => LocalizedStrings.Instance["Settings"];
    private static string RestoreDefaultsLabel => LocalizedStrings.Instance["Settings_RestoreDefaults"];
    private static string CancelLabel => LocalizedStrings.Instance["Cancel"];
    private static string SaveLabel => LocalizedStrings.Instance["Save"];
    private static string SaveSettingsTip => LocalizedStrings.Instance["Settings_SaveSettings"];

    internal IReadOnlyList<SettingsNavRow> NavItems
    {
        get
        {
            _ = _revision.Value;
            _ = LocalizedStrings.Instance.Version.Value;
            SettingsSection[] sections = _viewModel?.Sections ?? [];
            int selected = _viewModel?.SelectedSectionIndex ?? (int)_pendingSection;
            var items = new SettingsNavRow[sections.Length];
            for (int i = 0; i < sections.Length; i++)
            {
                items[i] = new SettingsNavRow(i, sections[i].Name, sections[i].Icon, i == selected);
            }
            return items;
        }
    }

    /// <summary>以独立工具窗口形式打开设置窗口。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        int chrome = UseWindowInset ? 0 : 2 * (int)VelaShellDesignTokens.WindowCardMargin;
        WowUIDesktopSession? session = VelaWindowHost.OpenToolWindow(
            this,
            Strings.Get("Settings"),
            width: 948 - chrome,
            height: 768 - chrome,
            minWidth: 760f,
            minHeight: 480f,
            owner: owner ?? VelaUiHost.MainSession);
        _pageHost?.OwnerSession = session ?? owner ?? VelaUiHost.MainSession;
        return session;
    }

    /// <summary><see cref="Open" /> 的兼容别名。</summary>
    public WowUIDesktopSession? Show(WowUIDesktopSession? owner = null) => Open(owner);

    /// <summary>激活并还原设置窗口。</summary>
    public void Activate()
    {
        if (WindowSession is not { IsClosed: false } session)
        {
            return;
        }
        if (session.Window.WindowState == WowUI.Platform.Abstractions.WindowVisualState.Minimized)
        {
            session.Window.Restore();
        }
        session.Window.PostWakeUp();
        session.Pipeline.RequestFrame();
    }

    /// <summary>请求关闭设置窗口。</summary>
    public void Close() => RequestClose();

    /// <summary>按强类型分区标识切换到指定设置页。</summary>
    public void SelectSection(SettingsSectionKey key)
    {
        _pendingSection = key;
        if (_viewModel is { } vm)
        {
            vm.SelectSection(key);
        }
        _pageHost?.Show(key);
        ResetContentScroll();
        BumpRevision();
    }

    /// <summary>按分区标识名（不区分大小写，兼容常见别名如 <c>donate</c> / <c>output-rules</c>）切换到指定设置页。</summary>
    public void SelectSection(string sectionId)
    {
        if (TryParseSectionKey(sectionId, out SettingsSectionKey key))
        {
            SelectSection(key);
        }
    }

    private void SelectSectionIndex(int index)
    {
        if (_viewModel is { } vm)
        {
            vm.SelectedSectionIndex = index;
            _pendingSection = vm.SelectedSectionKey;
            _pageHost?.Show(vm.SelectedSectionKey);
        }
        else if (Enum.IsDefined((SettingsSectionKey)index))
        {
            _pendingSection = (SettingsSectionKey)index;
            _pageHost?.Show(_pendingSection);
        }
        ResetContentScroll();
        BumpRevision();
    }

    private void ResetContentScroll()
    {
        if (MountedArena is { } arena && !_contentScrollNode.IsNone && arena.IsAlive(_contentScrollNode))
        {
            _ = LayoutStyleTable.SetScrollOffset(arena, _contentScrollNode, 0f, 0f);
        }
    }

    private void HandleSave()
    {
        if (_viewModel is not { } vm)
        {
            return;
        }
        vm.SaveCommand.Execute().Subscribe(
            static _ => { },
            static ex => Log.LogWarning(ex, "Save settings failed"));
    }

    private void HandleCancel()
    {
        if (_viewModel is { } vm)
        {
            vm.CancelCommand.Execute().Subscribe(
                static _ => { },
                static ex => Log.LogWarning(ex, "Cancel settings failed"));
            return;
        }
        RequestClose();
    }

    /// <summary>恢复默认是破坏性操作：先确认再执行，防止误点丢失全部设置（设置审计 C-11）。</summary>
    private void HandleResetToDefaults() => FireAndForget.Run(async () =>
    {
        if (_viewModel is not { } vm)
        {
            return;
        }
        WowUIDesktopSession? owner = WindowSession ?? VelaUiHost.MainSession;
        bool confirmed = await MessageDialog.ConfirmAsync(
            Strings.Get("Settings_ResetConfirmTitle"),
            Strings.Get("Settings_ResetConfirmMessage"),
            danger: true,
            owner: owner);
        if (confirmed)
        {
            vm.ResetCommand.Execute().Subscribe(
                static _ => { },
                static ex => Log.LogWarning(ex, "Reset settings failed"));
        }
    });

    private void HandleRootKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            RequestClose();
        }
    }

    private void OnWindowClosed()
    {
        _viewModel?.NotifyClosed();
    }

    private void AttachViewModel()
    {
        if (_viewModel is not { } vm)
        {
            return;
        }
        vm.PropertyChanged += OnViewModelPropertyChanged;
        vm.CloseRequested += OnCloseRequested;
        vm.UpdatePageOpener = static uri => Task.FromResult(VelaUiHost.TryOpenExternalUrl(uri.AbsoluteUri));
        _pendingSection = vm.SelectedSectionKey;
    }

    private void DetachViewModel()
    {
        if (_viewModel is not { } vm)
        {
            return;
        }
        vm.PropertyChanged -= OnViewModelPropertyChanged;
        vm.CloseRequested -= OnCloseRequested;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is not { } vm)
        {
            return;
        }
        if (e.PropertyName is nameof(SettingsViewModel.SelectedSectionKey)
            or nameof(SettingsViewModel.SelectedSectionIndex))
        {
            _pendingSection = vm.SelectedSectionKey;
            VelaUiDispatcher.Post(() =>
            {
                _pageHost?.Show(vm.SelectedSectionKey);
                ResetContentScroll();
                BumpRevision();
            });
        }
        else if (e.PropertyName == nameof(SettingsViewModel.Sections))
        {
            BumpRevision();
        }
    }

    private void OnCloseRequested(object? sender, EventArgs e) =>
        VelaUiDispatcher.Post(RequestClose);

    private void SyncPageHost()
    {
        if (_pageHost is null)
        {
            return;
        }
        _pageHost.ViewModel = _viewModel;
        _pageHost.OwnerSession = WindowSession ?? VelaUiHost.MainSession;
        _pageHost.Show(_viewModel?.SelectedSectionKey ?? _pendingSection);
    }

    private void BumpRevision()
    {
        if (!_mounted)
        {
            _revision.Value = _revision.Peek() + 1;
            return;
        }
        VelaUiDispatcher.Post(() =>
        {
            if (_mounted)
            {
                _revision.Value = _revision.Peek() + 1;
            }
        });
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _revision.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        _mounted = true;
        BindSettingsStyles(ctx.Arena, rootNode, ref disposables);
        SyncPageHost();
        disposables.Add(new ActionDisposable(() =>
        {
            _mounted = false;
            DetachViewModel();
        }));
        ApplyRootSemantics(
            ctx.Arena,
            rootNode,
            role: SemanticsRole.Window,
            name: Strings.Get("Settings"));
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

    // 分页和 Arc 控件各有独立的样式作用域。窗口级规则只匹配 .set-root 内的后代，
    // 在换肤、改字号和卸载时撤下旧表，不改其它窗口的 Arc 主题。
    private static void BindSettingsStyles(NodeArena arena, NodeId root, ref DisposableBag disposables)
    {
        ResolvedStyleSheet? sheet = null;
        disposables.Add(new ActionDisposable(() =>
        {
            if (sheet is not null)
            {
                StyleResolver.RemoveGlobalStyleSheet(arena, sheet);
            }
        }));
        disposables.Add(new ReactiveEffect(() =>
        {
            VelaThemeState theme = VelaUiHost.ThemeState;
            VelaThemeTokens colors = theme.Tokens.Value;
            string mono = theme.UiMonoFontFamily.Value;
            var styles = new StyleSheetBuilder(scopeId: 0);
            StyleSheetBuilder.RuleBuilder Rule(string selector) => styles.Rule(".set-root " + selector);

            Rule(".set-nav-item.set-nav-item-active").Background(colors.BgActive);
            Rule(".set-nav-label").FontSize(theme.FontSize12);
            Rule(".set-sidebar-title").FontSize(theme.FontSize13).FontWeight(600);
            Rule(".set-page-title").FontSize(theme.FontSize18).FontWeight(600).LineHeight(1.22f);
            Rule(".set-page-subtitle").FontFamily(mono).FontSize(theme.FontSize11).LineHeight(1.2f).WhiteSpaceNormal();
            Rule(".set-section-title").FontSize(theme.FontSize13).FontWeight(600).LineHeight(1.23f);
            Rule(".set-row-label").FontSize(theme.FontSize12).LineHeight(1.25f);
            Rule(".set-field-col .set-row-label").FontSize(theme.FontSize11);
            Rule(".set-row-desc").FontFamily(mono).FontSize(theme.FontSizeDesc).LineHeight(1.2f).WhiteSpaceNormal();

            foreach (string field in FieldSelectors)
            {
                Rule(".set-page " + field).Height(30f).BorderRadius(VelaShellDesignTokens.ControlRadius)
                    .Background(colors.BgInput).Padding(0f, 10f);
            }
            Rule(".arc-input-control").FontFamily(mono).FontSize(theme.FontSize11);
            Rule(".set-page .arc-number-field").Gap(0f);
            Rule(".arc-number-input").FontFamily(mono).FontSize(theme.FontSize11);
            Rule(".arc-number-steppers").Width(0f).Height(0f).Gap(0f).Opacity(0f)
                .Visibility(CssVisibility.Hidden).PointerEvents(CssPointerEvents.None);
            Rule(".arc-number-step-btn").Width(0f).Height(0f).Opacity(0f)
                .Visibility(CssVisibility.Hidden).PointerEvents(CssPointerEvents.None);
            Rule(".arc-select-value").FontSize(theme.FontSize12);
            Rule(".arc-select-option-label").FontSize(theme.FontSize12);

            Rule(".set-row .arc-switch-wrap").Width(52f).Height(32f);
            Rule(".set-row .arc-switch-track").Width(40f).Height(20f)
                .Border(1f, colors.TextSecondary).Background(VelaShellDesignTokens.Transparent);
            Rule(".set-row .arc-switch-track-checked").BorderColor(colors.Accent).Background(colors.Accent);
            Rule(".set-row .arc-switch-thumb").Width(10f).Height(10f).MarginTop(2f).MarginLeft(2f)
                .Background(colors.TextPrimary).BoxShadow(BoxShadowToken.None);
            // Compact / Small 的内置位移为 12px；40×20 轨道需要 20px。
            Rule(".set-row .arc-switch-thumb-sm.arc-switch-thumb-checked").MarginLeft(10f);
            Rule(".set-row .arc-switch-thumb-checked").Background(colors.AccentForeground);

            Rule(".set-footer .arc-btn").Height(VelaShellDesignTokens.ControlHeightDefault)
                .FontSize(theme.FontSize11).BorderRadius(VelaShellDesignTokens.ButtonRadius);
            Rule(".set-footer .arc-btn-outline").Color(colors.TextSecondary);
            Rule(".set-footer .arc-btn-primary").Background(colors.AccentDim)
                .BorderColor(VelaShellDesignTokens.Transparent).Color(colors.Accent);

            ResolvedStyleSheet next = styles.Build();
            if (sheet is not null)
            {
                StyleResolver.RemoveGlobalStyleSheet(arena, sheet);
            }
            sheet = next;
            StyleResolver.AddGlobalStyleSheet(arena, next);
            StyleResolver.ResolveTree(arena, root);
        }, ReactiveScheduler.Current));
    }

    private static bool TryParseSectionKey(string? sectionId, out SettingsSectionKey key)
    {
        if (string.IsNullOrWhiteSpace(sectionId))
        {
            key = SettingsSectionKey.General;
            return false;
        }
        string normalized = sectionId.Trim().Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal);
        if (Enum.TryParse(normalized, ignoreCase: true, out key) && Enum.IsDefined(key))
        {
            return true;
        }
        switch (normalized.ToLowerInvariant())
        {
            case "donate":
            case "sponsor":
                key = SettingsSectionKey.Support;
                return true;
            case "sshkeys":
            case "keymanagement":
                key = SettingsSectionKey.Keys;
                return true;
            case "sharedcredentials":
                key = SettingsSectionKey.Credentials;
                return true;
            case "securityaudit":
                key = SettingsSectionKey.Security;
                return true;
            case "x11":
                key = SettingsSectionKey.XServer;
                return true;
            default:
                key = SettingsSectionKey.General;
                return false;
        }
    }
}
