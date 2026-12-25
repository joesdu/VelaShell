using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Ui;
using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// 进程内插件面板的独立无边框工具窗口: 外框 1px 卡片描边 + 28px <see cref="SecondaryTitleBar" />
/// （展示插件图标、标题、所属插件 id 与 <see cref="PanelTitleAction" /> 按钮）,
/// 并在主体区挂载插件提供的 <see cref="WowComponent" />。
/// </summary>
public partial class PluginPanelWindow
{
    private static readonly ILogger Log = AppLog.For("Plugins");

    internal sealed record TitleActionItem(int Index, string ToolTip, string IconPathData, PanelTitleAction Action);

    private readonly ArcScopedState<string> _title = new(string.Empty);
    private readonly ArcScopedState<string> _subtitle = new(string.Empty);
    private readonly ArcScopedState<int> _headerRevision = new(0);

    private NodeId _rootNode = NodeId.None;
    private NodeId _bodyHost = NodeId.None;
    private SecondaryTitleBar? _titleBar;
    private NodeArena? _mountedArena;
    private WowComponent? _content;
    private WowComponent? _mountedContent;
    private PluginIcon? _pluginIcon;
    private TabIcon? _tabIcon;
    private IReadOnlyList<PanelTitleAction> _titleActions = [];
    private int _preferredWidth = 760;
    private int _preferredHeight = 560;
    private IDisposable? _chromeHook;
    private IDisposable? _win32ChromeHook;

    /// <summary>无参构造插件面板窗口。</summary>
    public PluginPanelWindow()
    {
    }

    /// <summary>构造插件面板窗口并注入标题、内容组件、可选图标、标题栏动作与期望尺寸。</summary>
    public PluginPanelWindow(
        string title,
        WowComponent content,
        PluginIcon? icon = null,
        IReadOnlyList<PanelTitleAction>? titleActions = null,
        int width = 760,
        int height = 560)
    {
        ArgumentNullException.ThrowIfNull(content);
        _title.Value = title ?? string.Empty;
        _content = content;
        _pluginIcon = icon;
        _titleActions = titleActions ?? [];
        _preferredWidth = Math.Max(width, 280);
        _preferredHeight = Math.Max(height, 200);
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>当前窗口标题。</summary>
    public string Title
    {
        get => _title.Value;
        set
        {
            _title.Value = value ?? string.Empty;
            WindowSession?.Window.SetTitle(_title.Peek());
        }
    }

    /// <summary>替换面板内容组件。</summary>
    public void SetContent(WowComponent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (ReferenceEquals(_content, content))
        {
            return;
        }
        if (_mountedContent is not null && _mountedArena is not null)
        {
            UnmountChild(_mountedContent, _mountedArena);
            _mountedContent = null;
        }
        _content = content;
        if (_mountedArena is not null && !_bodyHost.IsNone && _mountedArena.IsAlive(_bodyHost))
        {
            MountHostedContent(content, _mountedArena, applyThemeIfLate: true);
        }
    }

    /// <summary>设置标题栏文本与可选副标题(如所属插件 id)。</summary>
    public void SetTitle(string title, string pluginId = "")
    {
        Title = title;
        _subtitle.Value = pluginId ?? string.Empty;
    }

    /// <summary>设置来自插件契约的标题栏图标。</summary>
    public void SetIcon(PluginIcon? icon)
    {
        _pluginIcon = icon;
        _tabIcon = null;
        BumpHeader();
    }

    /// <summary>设置已解析的标签图标。</summary>
    public void SetIcon(TabIcon? icon)
    {
        _tabIcon = icon;
        _pluginIcon = null;
        BumpHeader();
    }

    /// <summary>设置插件声明的标题栏动作按钮列表。</summary>
    public void SetTitleActions(IReadOnlyList<PanelTitleAction>? actions)
    {
        _titleActions = actions ?? [];
        BumpHeader();
    }

    /// <summary>以独立无边框工具窗口打开当前插件面板。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        WowUIDesktopSession? session = VelaWindowHost.OpenToolWindow(
            this,
            _title.Peek(),
            width: _preferredWidth,
            height: _preferredHeight,
            minWidth: 280f,
            minHeight: 200f,
            owner: owner);
        if (session is not null)
        {
            AttachSessionChrome(session);
        }
        return session;
    }

    /// <summary>将无边框窗口外框与 Win11 Snap Layouts / DWM 圆角策略绑定到已打开的会话。</summary>
    internal void AttachSessionChrome(WowUIDesktopSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        DetachSessionChrome();
        _chromeHook = WindowChrome.Apply(session, WindowChromeKind.Tool, _rootNode);
        _win32ChromeHook = Win32WindowChrome.Attach(
            session,
            maximizeButtonRectProvider: () => _titleBar?.GetMaximizeButtonRect(),
            setMaximizeHover: hovered => _titleBar?.SetMaximizeNcHover(hovered));
        BumpHeader();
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

    /// <summary>请求关闭当前插件面板窗口。</summary>
    public void Close() => RequestClose();

    private string TitleText => _title.Value;
    private string SubtitleText => _subtitle.Value;
    private string UiFontFamily => (MountedArena is { } arena && Controls.Themes.VelaThemeState.TryGet(arena) is { } state
        ? state : VelaUiHost.ThemeState).UiFontFamily.Value;
    private static ColorRgba MutedColor => VelaUiHost.ThemeState.Tokens.Value.TextSecondary;

    private string IconPathData
    {
        get
        {
            _ = _headerRevision.Value;
            if (_pluginIcon is { PathData: { Length: > 0 } p } && !string.IsNullOrWhiteSpace(p))
            {
                return p;
            }
            if (_tabIcon is { IconKey: { Length: > 0 } key } && Controls.Themes.VelaIcons.TryGetPathData(key, out string? data))
            {
                return data;
            }
            return string.Empty;
        }
    }

    private double IconViewBoxSize
    {
        get
        {
            _ = _headerRevision.Value;
            double raw = _pluginIcon?.ViewBoxSize ?? _tabIcon?.ViewBoxSize ?? 24d;
            return raw is > 0d and < double.PositiveInfinity ? raw : 24d;
        }
    }

    private IReadOnlyList<TitleActionItem> ActionItems
    {
        get
        {
            _ = _headerRevision.Value;
            if (_titleActions.Count == 0)
            {
                return [];
            }
            var items = new TitleActionItem[_titleActions.Count];
            for (int i = 0; i < _titleActions.Count; i++)
            {
                PanelTitleAction action = _titleActions[i];
                items[i] = new TitleActionItem(
                    i,
                    action.ToolTip ?? string.Empty,
                    action.IconPathData ?? string.Empty,
                    action);
            }
            return items;
        }
    }

    private static void HandleActionClick(RoutedEvent evt, PanelTitleAction action)
    {
        evt.StopPropagation();
        try
        {
            action.OnClick();
        }
        catch (Exception ex)
        {
            Log.LogWarning("Plugin panel title action '{Action}' threw: {Error}", action.ToolTip, ex.Message);
        }
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            RequestClose();
        }
    }

    private void MountHostedContent(WowComponent content, NodeArena arena, bool applyThemeIfLate)
    {
        MountChild(content, arena, _bodyHost);
        _mountedContent = content;

        if (!content.RootNode.IsNone && arena.IsAlive(content.RootNode))
        {
            StyleDeclaration inline = StyleResolver.GetInlineStyle(arena, content.RootNode) ?? new StyleDeclaration();
            if (!inline.FlexGrow.HasValue)
            {
                inline.FlexGrow = 1f;
                StyleResolver.SetInlineStyle(arena, content.RootNode, inline);
            }
            arena.MarkDirty(content.RootNode, DirtyFlags.Layout | DirtyFlags.Paint);
        }

        if (applyThemeIfLate && content is IArcThemedComponent themed)
        {
            ArcConfigProvider? cfg = (content as ArcComponentBase)?.Config ?? Config ?? VelaUiHost.ArcConfig;
            if (cfg is not null)
            {
                themed.ApplyTheme(arena, cfg);
            }
        }
    }

    private void DetachSessionChrome()
    {
        _win32ChromeHook?.Dispose();
        _win32ChromeHook = null;
        _chromeHook?.Dispose();
        _chromeHook = null;
    }

    private void BumpHeader() => _headerRevision.Value = _headerRevision.Peek() + 1;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _mountedArena = ctx.Arena;
        _title.Attach(ref disposables);
        _subtitle.Attach(ref disposables);
        _headerRevision.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (_content is { } content && !_bodyHost.IsNone)
        {
            MountHostedContent(content, ctx.Arena, applyThemeIfLate: false);
        }
        if (WindowSession is { } session)
        {
            AttachSessionChrome(session);
        }
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    /// <inheritdoc />
    protected override void OnUnmounting()
    {
        DetachSessionChrome();
        _mountedArena = null;
        _mountedContent = null;
        base.OnUnmounting();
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
