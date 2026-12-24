using Microsoft.Extensions.Logging;
using VelaShell.Controls.Themes;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Core.Net;
using VelaShell.Core.Resources;
using VelaShell.Docking.Controls;
using VelaShell.Docking.Model;
using VelaShell.PluginSdk.Protocols;
using VelaShell.PluginSdk.Workspaces;
using VelaShell.Services;
using VelaShell.Themes;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Style;

namespace VelaShell.Docking;

/// <summary>
/// 由插件全权渲染的会话文档（Redis、MySQL…）的停靠标签页。
/// </summary>
public sealed class PluginWorkspaceDocument : DockDocument, IDockViewProvider
{
    private static readonly ILogger Log = AppLog.For("PluginWorkspace");

    private int _closed;

    /// <summary>从插件交出的文档初始化停靠标签页。</summary>
    public PluginWorkspaceDocument(
        SessionProfile profile,
        Guid sessionId,
        string typeName,
        IWorkspaceDocument workspace,
        PluginSdk.PluginIcon? icon = null)
    {
        Profile = profile ?? throw new ArgumentNullException(nameof(profile));
        Workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        TypeName = typeName;
        SessionId = sessionId;
        Id = sessionId.ToString("N");
        Title = string.IsNullOrWhiteSpace(profile.Name) ? profile.Host : profile.Name;
        TabIcon = ConnectionIcon.ForSession(profile, icon);
        IsSessionDocument = true;
        Status = Map(SafeState());
        Workspace.StatusChanged += OnWorkspaceStatus;
    }

    /// <summary>连接类型的展示名（如 <c>Redis</c>），标签与提示文本用。</summary>
    public string TypeName { get; }

    /// <summary>映射为宿主统一的 <see cref="SessionStatus" />。</summary>
    public SessionStatus Status
    {
        get;
        private set => SetField(ref field, value);
    }

    private void OnWorkspaceStatus(object? sender, WorkspaceStatus status) =>
        VelaUiDispatcher.Post(() => Status = Map(status.State));

    private static SessionStatus Map(ProtocolSessionState state) => state switch
    {
        ProtocolSessionState.Connected => SessionStatus.Connected,
        ProtocolSessionState.Faulted => SessionStatus.Error,
        _ => SessionStatus.Disconnected
    };

    private ProtocolSessionState SafeState()
    {
        try
        {
            return Workspace.Status.State;
        }
        catch
        {
            return ProtocolSessionState.Faulted;
        }
    }

    /// <summary>该文档背后的连接配置。</summary>
    public SessionProfile Profile { get; }

    /// <summary>宿主分配的会话 id。</summary>
    public Guid SessionId { get; }

    /// <summary>插件交出的文档。</summary>
    public IWorkspaceDocument Workspace { get; }

    /// <summary>从连接配置派生的强调色。</summary>
    public ColorRgba ConnectionAccentBrush => ConnectionAccent.ColorForProfile(Profile);

    /// <summary><see cref="ConnectionAccentBrush" /> 的强类型别名。</summary>
    public ColorRgba ConnectionAccentColor => ConnectionAccentBrush;

    /// <summary>标签页上的图标。</summary>
    public TabIcon? TabIcon { get; }

    /// <summary>显示连接详情的提示文本。</summary>
    public string ConnectionTooltip => $"{Title} · {TypeName} · {HostAddress.FormatEndPoint(Profile.Host, Profile.Port)}";

    /// <inheritdoc />
    public override bool CanRename => true;

    /// <inheritdoc />
    protected override void OnTitleChanged() => OnPropertyChanged(nameof(ConnectionTooltip));

    /// <summary>
    /// 创建停靠内容：向插件索取 <see cref="WowComponent" />；
    /// 异常或返回非 <see cref="WowComponent" /> 时安全退化为提示视图。
    /// </summary>
    public WowComponent CreateView()
    {
        try
        {
            object? view = Workspace.CreateView();
            if (view is WowComponent component)
            {
                return component;
            }
            if (Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation(
                    "'{TypeName}' returned {FullName}, which is not a WowComponent.",
                    TypeName,
                    view?.GetType().FullName ?? "null");
            }
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "'{TypeName}' threw while creating its view", TypeName);
        }
        return new BrokenWorkspaceView(Strings.Get("Plugin_ProtocolUnavailable"));
    }

    /// <summary>关闭文档：释放插件那边的连接与资源（幂等）。</summary>
    public async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }
        Workspace.StatusChanged -= OnWorkspaceStatus;
        try
        {
            await Workspace.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.LogWarning("Disposing '{TypeName}' session failed: {Error}", TypeName, ex.Message);
        }
    }

    /// <summary>当前状态（供标签页与会话树取用）。</summary>
    public ProtocolSessionState State
    {
        get
        {
            try
            {
                return Workspace.Status.State;
            }
            catch
            {
                return ProtocolSessionState.Faulted;
            }
        }
    }

    private sealed class BrokenWorkspaceView(string message) : WowComponent
    {
        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            NodeArena arena = ctx.Arena;
            NodeId root = ctx.CreateElement(ElementTag.Div, "BrokenWorkspaceView");
            NodeId text = ctx.CreateText(root, message, "BrokenWorkspaceView.Text");
            VelaThemeTokens tokens = VelaShellDesignTokens.ResolveTokens(arena);

            StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration
            {
                FlexGrow = 1f,
                WidthLength = CssLength.Percent(100f),
                HeightLength = CssLength.Percent(100f),
                JustifyContent = (byte)JustifyContent.Center,
                AlignItems = (byte)AlignItems.Center,
                Padding = EdgeInsets.All(24f),
                Background = tokens.BgDockDocument,
            });
            StyleResolver.SetInlineStyle(arena, text, new StyleDeclaration
            {
                Color = tokens.TextSecondary,
                FontSize = 13f,
            });

            return root;
        }
    }
}
