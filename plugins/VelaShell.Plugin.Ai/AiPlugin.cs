using System.Reflection;
using System.Runtime.Loader;
using VelaShell.Plugin.Ai.Bridge;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Interop;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.Commands;
using VelaShell.PluginSdk.Hosting;
using VelaShell.PluginSdk.Sessions;
using VelaShell.PluginSdk.Terminal;
using VelaShell.PluginSdk.Ui;

namespace VelaShell.Plugin.Ai;

/// <summary>
/// AI 助手插件入口。<b>启动即激活</b>(见 <c>plugin.json</c> 的 <c>onStartup</c>)——
/// IM 桥接要常驻,不能等用户点开面板才建连;聊天面板本身仍是首次触发命令才构造。
/// 命令:打开聊天(标签页/窗口)、解释当前终端输出;终端侧栏的命令块动作「交给 AI 分析」。
/// </summary>
[VelaPlugin]
public sealed class AiPlugin : IVelaPlugin
{
    private IPluginContext? _context;
    private AiSettingsStore? _store;
    private IPluginPanel? _panel;
    private IPluginPanel? _collaborationPanel;
    private ChatPanelView? _view;
    private IPluginPanel? _windowPanel;
    private ChatPanelView? _windowView;
    private readonly SemaphoreSlim _panelGate = new(1, 1);
    private readonly List<IDisposable> _commands = [];

    /// <summary>IM 桥接(设置页保存后调它的 <c>ReloadAsync</c>)。</summary>
    public BridgeService? Bridge { get; private set; }

    /// <summary>对外的 MCP 服务端(设置页保存后调它的 <c>ReloadAsync</c>)。</summary>
    public McpEndpoint? McpServer { get; private set; }

    /// <inheritdoc />
    public Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        _context = context;
        _store = new AiSettingsStore(context);
        RegisterCommands();
        // 命令与命令块动作的标题本地化:语言切换时按同 id 重注册替换
        context.Events.LocaleChanged += _ => RegisterCommands();
        StartServices(context, cancellationToken);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 拉起两条常驻服务:IM 桥接(往外接飞书/钉钉/Telegram)与 MCP 服务端
    /// (往内让 Claude Code / Codex 这类外部 agent 调 VelaShell)。
    /// </summary>
    /// <remarks>
    /// <b>不 await。</b>建连与监听都要碰系统资源,而插件激活是在启动路径上 ——
    /// 一台连不上的飞书、一个被占用的端口,都不该把 VelaShell 的启动拖住。
    /// 两者关着时各自读一次配置就返回。
    /// </remarks>
    private void StartServices(IPluginContext context, CancellationToken cancellationToken)
    {
        Bridge = new BridgeService(context, _store!);
        McpServer = new McpEndpoint(context, new McpServerSettingsStore(context), _store);
        _ = Task.Run(async () =>
        {
            try
            {
                await Bridge.ReloadAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                context.Log.Error($"Starting the IM bridge failed: {ex}");
            }
            try
            {
                await McpServer.ReloadAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                context.Log.Error($"Starting the MCP server failed: {ex}");
            }
            // 两条服务先起来,再去预热面板的依赖:预热是纯磁盘活,让它排在后面,
            // 免得和建连抢这一会儿的 IO。
            PrewarmPanelAssemblies(context, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>
    /// 把聊天面板要用的那几十兆依赖<b>提前</b>装进来(后台线程,尽力而为)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 面板是在 <b>UI 线程</b>上构造的(宿主把内容工厂排进 <c>Dispatcher.UIThread.InvokeAsync</c>,
    /// 见 <c>PluginUiApi.ShowPanelAsync</c>),而第一次构造会连带把 LiveMarkdown / Mermaid /
    /// RaTeX / Svg / Anthropic / OpenAI 这一串程序集从盘上读进来 —— 本插件目录下是
    /// 三十来个 dll、三十多兆。文件缓存冷的时候这就是几秒钟的磁盘 IO,而且<b>整段压在 UI 线程上</b>:
    /// 表现就是"点开 AI 面板,主窗口直接变成未响应"。
    /// (实测同一台机器上,光是激活期要碰的那 5 个程序集,冷缓存 2925 ms、热缓存 28 ms ——
    /// 差的全是 IO,不是代码。)
    /// </para>
    /// <para>
    /// 本插件本来就是 <c>onStartup</c> 常驻的,这份代价早晚要付;挪到启动之后的后台线程上付,
    /// 用户点开时就只剩控件构造那点事。
    /// </para>
    /// <para>
    /// <b>只装载程序集,不碰里面的类型。</b>装载本身线程安全,而类型的静态构造不是 ——
    /// Avalonia 控件的样式属性注册就跑在静态构造里,这会儿 UI 线程正忙着建主窗口,
    /// 在后台线程上把它们引爆等于两头同时往同一张注册表里写。静态构造留给 UI 线程
    /// 第一次真正用到时再跑,那时该付的 IO 已经付过了。
    /// </para>
    /// </remarks>
    /// <param name="context">日志用。</param>
    /// <param name="cancellationToken">
    /// 宿主在关时立刻收手 —— 冷缓存下这一趟能跑十几秒,退出不该陪它读完盘。
    /// </param>
    private static void PrewarmPanelAssemblies(IPluginContext context, CancellationToken cancellationToken)
    {
        Assembly self = typeof(AiPlugin).Assembly;
        // 两个条件缺一不可。
        // 其一,装载上下文必须是 PluginAssemblyLoadContext —— 这既是"我确实是作为插件被装载的"
        // 的判据,也意味着可以从入口程序集的引用图预热插件自己的依赖。
        // 换个环境(headless 测试、宿主直接引用)这里是默认 ALC,不能碰测试输出目录。
        // 其二,要走这个上下文去装而不是 Assembly.Load:Avalonia* 与 SDK 得回落到宿主那一份,
        // 规矩写在 PluginAssemblyLoadContext 里,绕过它就会装出第二套类型。
        if (AssemblyLoadContext.GetLoadContext(self) is not PluginAssemblyLoadContext loadContext
            || Path.GetDirectoryName(self.Location) is not { Length: > 0 })
        {
            return; // 不是插件装载路径(或单文件装载,没有目录):跳过,面板照常能开。
        }
        // 不要扫描目录中的所有 DLL。开发构建会把宿主和测试项目的产物镜像到同一个
        // 插件目录；这些文件虽然物理存在，却不在插件的 deps.json 中，交给插件 ALC
        // 解析时必然得到 FileNotFoundException（例如 Avalonia.Headless、testhost）。
        // 从入口程序集的元数据沿引用图预热，既覆盖真正的传递依赖，也不会触碰目录
        // 中与插件无关的程序集。
        var pending = new Queue<AssemblyName>(self.GetReferencedAssemblies());
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 元数据里的引用不等于运行时真会装:CSharpMath.Rendering 引着 CSharpMath.Editor(只给公式编辑键盘
        // FrontEnd.MathKeyboard 用),而 Sylinko.CSharpMath.Avalonia 包只带了渲染那三个 dll —— 只渲染时运行期
        // 从不碰它,照着引用硬装却每次启动都白抛一个 FileNotFoundException。先按插件 ALC 的解析规则判断装不装得到。
        var resolver = new AssemblyDependencyResolver(self.Location);
        HashSet<string>? platform = TrustedPlatformAssemblyNames();
        int warmed = 0;
        while (pending.Count > 0)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            AssemblyName name = pending.Dequeue();
            string identity = name.FullName ?? name.Name ?? string.Empty;
            if (!visited.Add(identity))
            {
                continue;
            }
            if (!CanResolve(name, resolver.ResolveAssemblyToPath, platform))
            {
                context.Log.Debug($"Preloading skipped '{name.Name}': referenced in metadata, but shipped by neither the plugin nor the host.");
                continue;
            }
            try
            {
                Assembly assembly = loadContext.LoadFromAssemblyName(name);
                warmed++;
                // 共享程序集（Avalonia、SDK 以及框架程序集）实际来自默认 ALC。
                // 不沿它们的引用继续遍历，否则会把整个 .NET 框架的引用图也排进预热队列。
                if (AssemblyLoadContext.GetLoadContext(assembly) == loadContext)
                {
                    foreach (AssemblyName referenced in assembly.GetReferencedAssemblies())
                    {
                        pending.Enqueue(referenced);
                    }
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or FileLoadException
                                          or FileNotFoundException or IOException or UnauthorizedAccessException)
            {
                // 某个可选依赖或平台程序集装不动时只跳过它；真正需要它的代码
                // 仍会在首次使用时得到正常的加载异常。
                context.Log.Warn($"Preloading '{name.Name}' failed: {ex.Message}");
            }
        }
        context.Log.Info($"Preloaded {warmed} plugin assemblies; the first chat panel no longer pays for them on the UI thread.");
    }

    /// <summary>
    /// 插件 ALC 装不装得到这个名字。规则与 <see cref="PluginAssemblyLoadContext" /> 的 <c>Load</c> 一致:
    /// 插件 deps.json 里有;或者回落默认 ALC 后,在它的可信平台程序集里(框架、宿主带的 Avalonia / SDK)。
    /// </summary>
    /// <param name="name">要装的程序集。</param>
    /// <param name="resolvePrivate">按插件 deps.json 解析出路径,解析不到返回 null。</param>
    /// <param name="platform">默认 ALC 的可信平台程序集简单名;null = 拿不到这份清单,不过滤(照旧去装)。</param>
    internal static bool CanResolve(AssemblyName name, Func<AssemblyName, string?> resolvePrivate,
        IReadOnlySet<string>? platform)
        => name.Name is { Length: > 0 } simple
           && (platform is null || platform.Contains(simple) || resolvePrivate(name) is not null);

    /// <summary>默认 ALC 的可信平台程序集(TPA)简单名;运行时没给这份清单时返回 null。</summary>
    private static HashSet<string>? TrustedPlatformAssemblyNames()
        => AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string { Length: > 0 } list
            ? list.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(Path.GetFileNameWithoutExtension)
                .OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

    /// <inheritdoc />
    public async Task DeactivateAsync(CancellationToken cancellationToken)
    {
        // 命令、事件订阅与面板由宿主自动清理;这里只拆自己的引用。
        if (_view is { } view) await view.DetachAsync();
        if (_windowView is { } windowView) await windowView.DetachAsync();
        _view = null;
        _panel = null;
        _windowView = null;
        _windowPanel = null;
        _commands.Clear();
        if (Bridge is { } bridge)
        {
            await bridge.DisposeAsync();
            Bridge = null;
        }
        if (McpServer is { } mcp)
        {
            await mcp.DisposeAsync();
            McpServer = null;
        }
        _context = null;
    }

    private void RegisterCommands()
    {
        IPluginContext context = _context!;
        var loc = new Loc(context.Host.Locale);
        foreach (IDisposable command in _commands)
        {
            command.Dispose();
        }
        _commands.Clear();
        _commands.Add(context.Commands.Register(new PluginCommandDescriptor(
            $"{context.PluginId}.chat", loc["CmdChat"], Loc.ProductName,
            _ => OpenPanelAsync(PanelDisplayMode.Document))));
        _commands.Add(context.Commands.Register(new PluginCommandDescriptor(
            $"{context.PluginId}.chat-window", loc["CmdChatWindow"], Loc.ProductName,
            _ => OpenPanelAsync(PanelDisplayMode.Window))));
        _commands.Add(context.Commands.Register(new PluginCommandDescriptor(
            $"{context.PluginId}.explain-terminal", loc["CmdExplain"], Loc.ProductName,
            ExplainTerminalAsync)));

        _commands.Add(context.Commands.Register(new PluginCommandDescriptor(
            $"{context.PluginId}.collaboration", loc["CmdCollaboration"], Loc.ProductName,
            _ => OpenCollaborationAsync())));
        // 终端侧栏右键命令块的「交给 AI 分析」。宿主不支持(旧宿主、headless)时不登记,侧栏里就没有这一项。
        if (context.Terminal.SupportsCommandBlockActions)
        {
            _commands.Add(context.Terminal.RegisterCommandBlockAction(new CommandBlockActionDescriptor(
                $"{context.PluginId}.ask-command-block", loc["BlockActionAsk"], AskCommandBlockAsync)
            {
                FailedTitle = loc["BlockActionAskFailed"]
            }));
        }
    }

    /// <summary>
    /// 打开「协作接入」设置窗口(IM 桥接 + 对外 MCP 服务端)。
    /// </summary>
    /// <remarks>
    /// 两条常驻服务与当前对话无关。命令面板与聊天顶栏共用这个独立窗口。
    /// </remarks>
    private async Task OpenCollaborationAsync()
    {
        IPluginContext context = _context!;
        if (_collaborationPanel is { IsOpen: true } opened)
        {
            await opened.ActivateAsync();
            return;
        }
        var loc = new Loc(context.Host.Locale);
        (double width, double height) = WindowFit.Fit(1000, 880);
        _collaborationPanel = await context.Ui.ShowPanelAsync(
            new PanelOptions
            {
                Title = $"{Loc.ProductName} · {loc["Collaboration"]}",
                Icon = AiIcon.Panel,
                DisplayMode = PanelDisplayMode.Window,
                WindowWidth = width,
                WindowHeight = height
            },
            () =>
            {
                var view = new CollaborationView(context, loc, RestartServicesAsync, Bridge);
                // 这扇窗不经 ChatPanelView.OpenAsync 那个工厂,Esc 得自己挂 —— 否则它是 AI 的二级窗口里唯一按 Esc 关不掉的
                ChatPanelView.HookEscape(view, () => _collaborationPanel);
                return view;
            });
        _collaborationPanel.Closed += () => _collaborationPanel = null;
    }

    /// <summary>设置页保存后按新配置重起两条服务。</summary>
    private async Task RestartServicesAsync()
    {
        if (Bridge is { } bridge)
        {
            await bridge.ReloadAsync();
        }
        if (McpServer is { } mcp)
        {
            await mcp.ReloadAsync();
        }
    }

    private async Task<ChatPanelView?> OpenPanelAsync(PanelDisplayMode mode)
    {
        await _panelGate.WaitAsync();
        try { return await OpenPanelCoreAsync(mode); }
        finally { _panelGate.Release(); }
    }

    private async Task<ChatPanelView?> OpenPanelCoreAsync(PanelDisplayMode mode)
    {
        IPluginContext context = _context!;
        bool document = mode == PanelDisplayMode.Document;
        IPluginPanel? existingPanel = document ? _panel : _windowPanel;
        ChatPanelView? existingView = document ? _view : _windowView;
        if (existingPanel is { IsOpen: true } && existingView is not null)
        {
            await existingPanel.ActivateAsync();
            return existingView;
        }
        ChatPanelView? view = null;
        (double width, double height) = WindowFit.Fit(820, 660);
        IPluginPanel panel = await context.Ui.ShowPanelAsync(
            new PanelOptions
            {
                Title = new Loc(context.Host.Locale)["Title"],
                // 标签页/标题栏上认得出是 AI 的那个标。不给的话宿主画一个通用插头 ——
                // 它对每个插件都一样,等于没有。
                Icon = AiIcon.Panel,
                DisplayMode = mode,
                // 主窗口的 AI 专属区域及其宽度、固定状态由宿主管理。
                Placement = PanelPlacement.Right,
                WindowWidth = width,
                WindowHeight = height
            },
            () => view = new ChatPanelView(context, _store!));
        if (document) { _panel = panel; _view = view; }
        else { _windowPanel = panel; _windowView = view; }
        panel.Closed += () =>
        {
            view?.Detach();
            if (document && ReferenceEquals(_panel, panel)) { _view = null; _panel = null; }
            if (!document && ReferenceEquals(_windowPanel, panel)) { _windowView = null; _windowPanel = null; }
        };
        return view;
    }

    private async Task ExplainTerminalAsync(CancellationToken cancellationToken)
    {
        IPluginContext context = _context!;
        var loc = new Loc(context.Host.Locale);
        IReadOnlyList<SessionInfo> sessions = await context.Sessions.ListAsync(cancellationToken);
        if (sessions.FirstOrDefault(s => s.State == SessionState.Connected) is not { } session)
        {
            context.Log.Warn(loc["NoConnectedSession"]);
            return;
        }
        string output = await context.Terminal.GetOutputAsync(session.SessionId, 200, cancellationToken);
        if (string.IsNullOrWhiteSpace(output))
        {
            context.Log.Warn("Terminal buffer is empty; nothing to explain.");
            return;
        }
        ChatPanelView? view = await OpenPanelAsync(PanelDisplayMode.Document);
        view?.SendExternal($"{loc["ExplainPrompt"]}```\n{output}\n```");
    }

    /// <summary>
    /// 终端侧栏「交给 AI 分析」(命令块动作):打开面板,把宿主交过来的那一块挂成附件、预填一句问题,由用户点发送。
    /// </summary>
    internal async Task AskCommandBlockAsync(TerminalCommandBlock block, CancellationToken cancellationToken)
    {
        if (_context is not { } context)
        {
            return; // 插件刚停用:宿主那边的菜单项已撤,迟到的点击不处理
        }
        var loc = new Loc(context.Host.Locale);
        ChatPanelView? view = await OpenPanelAsync(PanelDisplayMode.Document);
        view?.AttachCommandBlock(
            CommandBlockAttachment.Name(block, loc["CommandBlockAttachment"]),
            CommandBlockAttachment.Format(block),
            loc[block.Failed ? "CommandBlockAskFailed" : "CommandBlockAsk"]);
    }
}
