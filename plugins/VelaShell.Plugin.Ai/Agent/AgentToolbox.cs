using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using VelaShell.Plugin.Ai.Agent.Policy;
using VelaShell.Plugin.Ai.Agent.Web;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk;
using VelaShell.PluginSdk.RemoteExec;
using VelaShell.PluginSdk.RemoteFs;
using VelaShell.PluginSdk.Sessions;
using VelaShell.PluginSdk.Terminal;

namespace VelaShell.Plugin.Ai.Agent;

/// <summary>
/// Agent 模式的工具箱:把插件能力包装成 <see cref="AIFunction" />,
/// 由 FunctionInvokingChatClient 自动循环调用。
/// </summary>
/// <remarks>
/// <para>
/// <b>每个工具都接受可选的 <c>session_id</c></b>,不传就作用于用户当前选中的会话。
/// 这一条是"多主机"的前提:<c>list_sessions</c> 把 id 交给模型,却没有工具肯收,
/// 那模型就只能对着用户此刻选中的那一台干活 —— 而同时管着好几台服务器,
/// 恰恰是 SSH 客户端区别于普通聊天框的地方。
/// </para>
/// <para>
/// <b>只读工具不走审批,写操作一律走。</b>把高频只读动作做成<b>专用工具</b>(而不是让模型
/// 拼一条自由文本命令交给 <see cref="ReadOnlyCommand" /> 去猜)有两个好处:结构上不可能有副作用,
/// 所以不必打断用户;返回的东西也更小更准,不用把整份文件回传给模型。
/// </para>
/// <para>
/// 网络检索(web_search / web_fetch)由 <c>VelaShell.Plugin.Ai.Agent.Web</c> 下的实现接管。
/// </para>
/// <para>
/// 工具返回值一律是给模型看的文本;失败以文本描述而非异常 —— 异常会中断整轮对话,
/// 而"这条路走不通"本身就是模型需要知道、并据此换个方法的信息。
/// </para>
/// </remarks>
public sealed partial class AgentToolbox(IPluginContext context) : IAsyncDisposable
{
    private readonly CommandJobRegistry _jobs = new(context.RemoteExec, context, context.Shutdown);
    private readonly AsyncLocal<CommandJobRunScope?> _invocationScope = new();
    internal static readonly AsyncLocal<string?> InvocationIdentity = new();
    private readonly Lock _defaultRunGate = new();
    private SemaphoreSlim _fileMutationGate = new(1, 1);
    private AgentToolbox? _parentToolbox;

    private static bool IsFileMutation(string name) => name is
        "write_local_file" or "patch_local_file" or "make_local_directory"
        or "rename_local_path" or "delete_local_path"
        or "write_remote_file" or "patch_remote_file" or "make_remote_directory" or "rename_remote_path";

    /// <summary>复制父轮范围和禁用项；审批策略与文件修改串行锁仍由父工具箱共享。</summary>
    public AgentToolbox CreateSubagentToolbox()
    {
        string? sessionId = SessionIdProvider?.Invoke();
        return new AgentToolbox(context)
        {
            SessionIdProvider = () => sessionId,
            UseOpenedSessionAsDefault = UseOpenedSessionAsDefault,
            Scope = Scope,
            LocalWorkspaces = [.. LocalWorkspaces.Select(workspace => new LocalWorkspace
            {
                Id = workspace.Id,
                Name = workspace.Name,
                RootPath = workspace.RootPath,
                AllowRead = workspace.AllowRead,
                AllowWrite = workspace.AllowWrite
            })],
            LocalDefaultWorkspaceId = LocalDefaultWorkspaceId,
            LocalMaxFileBytes = LocalMaxFileBytes,
            LocalMaxDirectoryEntries = LocalMaxDirectoryEntries,
            DisabledTools = new HashSet<string>(DisabledTools, StringComparer.OrdinalIgnoreCase),
            WebSearch = WebSearch,
            _fileMutationGate = _fileMutationGate,
            PolicyGate = PolicyGate,
            _parentToolbox = _parentToolbox ?? this
        };
    }

    /// <summary>
    /// 只开放只读工具及显式选择的文件修改工具;沿用父轮取消及拒绝边界。
    /// <paramref name="allowCommands" /> 再开放 <c>run_command</c> 与查看 / 等待 / 取消它起的任务:
    /// 每条命令照旧走父轮审批(审批卡标明来源子任务),结果未知同样让整轮停下。
    /// 多机并行、终端输入、会话与传输仍不给。
    /// </summary>
    public IList<AITool> CreateSubagentTools(bool allowWrites, CommandJobRunScope parentRun, bool allowCommands = false)
        => [.. CreateTools(ChatMode.Agent, runScope: parentRun)
            .Where(tool => (Catalog.Any(item => item.Name == tool.Name && item.ReadOnly)
                            && tool.Name is not ("task_status" or "task_wait" or "transfer_status" or "transfer_wait"
                                or "subagent_status" or "subagent_wait" or "team_status"))
                           || (allowWrites && IsFileMutation(tool.Name))
                           || (allowCommands && tool.Name is "run_command" or "task_status" or "task_wait" or "task_cancel"))];

    /// <summary>
    /// 入口提供稳定所有者及唯一轮次;工具列表显式捕获,不同对话不共享 taskId。
    /// <c>denialEndsRun</c> 见 <see cref="CommandJobRegistry.BeginRun" />。
    /// </summary>
    public CommandJobRunScope BeginRun(string ownerId, string runId, bool denialEndsRun = true,
        CancellationToken cancellationToken = default)
    {
        // 上传生命周期长于工具箱；只捕获固定授权范围与宿主上下文，不保留工具箱/UI。
        IPluginContext runContext = context;
        ISessionScope? runAuthorization = Scope;
        async Task<bool> Authorize(string id, CancellationToken token)
            => await runContext.Sessions.GetAsync(id, token).ConfigureAwait(false) is { } session
                && (runAuthorization is null || await runAuthorization.AllowsLiveAsync(session, token).ConfigureAwait(false));
        CommandJobRunScope run = _jobs.BeginRun(ownerId, runId, Authorize, denialEndsRun, cancellationToken);
        run.Transfers = FileTransferJobRegistry.For(context).BeginRun(ownerId, runId, Authorize, denialEndsRun,
            TransferApprovalContext);
        return run;
    }

    private CommandJobRunScope CurrentRun
    {
        get
        {
            if (_invocationScope.Value is { } scope)
            {
                return scope;
            }
            lock (_defaultRunGate)
            {
                return field ??= BeginRun(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
            }
        }
    }

    /// <summary>取消并异步等待工具箱的所有执行轮次收尾。</summary>
    public ValueTask DisposeAsync() => _jobs.DisposeAsync();
    private const int MaxFileBytes = 256 * 1024;
    private const int MaxDirectoryEntries = 200;
    private const int MaxCommandOutput = 32 * 1024;

    /// <summary>一次并行执行最多铺多少台。再多就该写脚本了,而且输出也读不过来。</summary>
    private const int MaxParallelSessions = 16;

    /// <summary><c>send_file</c> 唯一允许发出去的目录(<c>download_remote_file</c> 的落点)。</summary>
    private const string DownloadFolder = "downloads";

    /// <summary>当前选中的目标会话 id(由聊天面板提供;null = 未选)。</summary>
    public Func<string?>? SessionIdProvider { get; set; }

    internal bool UseOpenedSessionAsDefault { get; init; } = true;

    /// <summary>本地 Agent 的工作区配置。</summary>
    public IReadOnlyList<LocalWorkspace> LocalWorkspaces { get; set; } = [];

    /// <summary>本地 Agent 的默认工作区 id。</summary>
    public string? LocalDefaultWorkspaceId { get; set; }

    /// <summary>本地文件工具单次操作的最大字节数。</summary>
    public int LocalMaxFileBytes { get; set; } = MaxFileBytes;

    /// <summary>本地目录工具返回的最大条目数。</summary>
    public int LocalMaxDirectoryEntries { get; set; } = MaxDirectoryEntries;

    /// <summary>最近一次 <c>open_session</c> 开出来的会话;界面上没有选中项时的兜底目标。</summary>
    /// <remarks>
    /// <b>只在 <see cref="SessionIdProvider" /> 给不出东西时才用。</b>这正是"没绑机器"的那条路:
    /// IM 桥接里聊天没绑会话、MCP 里外部 agent 还没 <c>use_session</c> —— 它们的 provider 返回 null,
    /// 自己开出来的那条于是自动成为默认目标,不必逼模型在后续每一次调用里都记得带 session_id。
    /// <para>
    /// 反过来,用户在面板上明明选着 A,模型开了 B,后续不带 session_id 的调用仍然落在 A 上:
    /// 用户选的那一台是他此刻正看着的,不该被一次工具调用悄悄改掉。
    /// <c>open_session</c> 的回执里因此把新会话 id 说得很清楚。
    /// </para>
    /// </remarks>
    private string? _openedSessionId;

    /// <summary>最近一次 <see cref="CreateTools" /> 的模式(决定"没会话"提示里提不提 open_session)。</summary>
    private ChatMode _mode = ChatMode.Agent;

    /// <summary>危险操作审批(返回是否放行)。未设置视为拒绝。</summary>
    public Func<ApprovalRequest, Task<bool>>? ApprovalHandler { get; set; }

    /// <summary>审批方式(见 <see cref="ApprovalMode" />)。</summary>
    public ApprovalMode Approval { get; set; } = ApprovalMode.Ask;

    /// <summary>宿主无关的策略闸门；审批 UI 仍由本工具箱保持兼容处理。</summary>
    internal IAgentPolicyGate? PolicyGate { get; set; }

    internal RemoteTransferApprovalContext TransferApprovalContext { get; init; }
    internal bool AutoApproveUploads { get; init; }
    internal bool AutoApproveDownloads { get; init; }

    private bool AutoApprovesTransfer(RemoteTransferDirection direction)
        => TransferApprovalContext == RemoteTransferApprovalContext.ExternalMcp
           && direction switch
           {
               RemoteTransferDirection.Upload => AutoApproveUploads,
               RemoteTransferDirection.Download => AutoApproveDownloads,
               _ => false
           };

    /// <summary>当前轮次的子 Agent 编排器;为空时不暴露委托工具。</summary>
    public SubagentOrchestrator? Subagents { get; set; }

    /// <summary>
    /// 提权命令(<c>run_command</c> 带 <c>elevated=true</c>)不过插件这一层审批,直接交给宿主的 root 确认框。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>只有对外 MCP 那条路打开它。</b>那里没有审批卡(<see cref="ApprovalHandler" /> 为 null),
    /// <see cref="ApprovalMode.Ask" /> 与只读放行于是把提权一律拒掉,外部 agent 的 sudo 命令永远走不到
    /// 宿主的确认框与密码框 —— 用户看到的是「命令没权限、也没人问我」。
    /// </para>
    /// <para>
    /// 放给宿主不等于放行:宿主对<b>每一条</b>提权命令都弹自己的确认框(NOPASSWD 也弹),框里的来源插件、
    /// 真实目标与完整命令都由宿主自己填,插件伪造不了、也跳不过;批准键还先灰着一会儿,默认焦点在取消上。
    /// 它本来就是比审批卡更严的一道人工确认,只是这条路上剩下的唯一一道。
    /// 聊天面板与 IM 照旧两关都过 —— 它们的审批卡就在用户眼前,没必要拆掉一关。
    /// </para>
    /// </remarks>
    public bool ElevationConfirmedByHost { get; init; }

    /// <summary>用户在"配置工具"里取消勾选的内置工具名(不暴露给模型)。</summary>
    public IReadOnlySet<string> DisabledTools { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 这次调用能碰哪些机器。<b><see langword="null" /> = 不限制</b>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// null 是聊天面板那条路的取值,而且必须一直是:人就坐在屏幕前,每个危险操作还要点一次
    /// 审批卡,再叠一层范围只会把用户自己拦住 —— 一套把作者也拦住的权限设计,
    /// 结局是被整个关掉。收紧只发生在<b>被委托的那些身份</b>上:IM 里的群,以及外部 agent。
    /// </para>
    /// <para>
    /// <b>它挡的是九个收 <c>session_id</c> 的工具,不只是"默认目标"。</b>
    /// 把范围做成"绑定哪台机器"是拦不住的:每个工具都能显式传 id,传了就绕开默认值。
    /// 所以闸设在 <see cref="ResolveAsync" />(单目标)、<see cref="RunOnSessionsAsync" />(多目标)
    /// 与两个列表工具上,而不是设在提示词里。
    /// </para>
    /// </remarks>
    public ISessionScope? Scope { get; set; }

    /// <summary>网络检索设置(SearXNG 地址、私网闸、截断上限)。由聊天面板每轮推过来。</summary>
    public WebSearchOptions WebSearch { get; set; } = new();

    /// <summary>
    /// 把一个本机文件送进这条对话所在的 IM 聊天。
    /// <see langword="null" />(聊天面板与 MCP 那两条路)= <c>send_file</c> 根本不注册。
    /// </summary>
    /// <remarks>
    /// 成功返回 <see langword="null" />,失败返回一句给模型看的话。
    /// <para>
    /// <b>为什么需要它。</b>机器人在服务器上看得见日志,人在手机上 ——
    /// 复制一屏文字回去既丢格式又丢内容,而"打个包发给我"才是这件事的完整形态。
    /// </para>
    /// </remarks>
    public Func<string, CancellationToken, Task<string?>>? FileSender { get; set; }

    /// <summary>全部内置工具的名称与一句说明,供"配置工具"窗口列出勾选项。</summary>
    public static IReadOnlyList<(string Name, string Description, bool ReadOnly)> Catalog { get; } =
    [
        ("list_sessions", "列出用户的 SSH 会话(主机、端口、用户名、状态)", true),
        ("list_saved_sessions", "列出会话树里已保存的连接配置(含此刻没连着的)", true),
        ("read_terminal", "读取会话终端的尾部输出", true),
        ("search_terminal", "在终端滚回里搜索(子串或正则),只带回命中行", true),
        ("read_remote_file", "经 SFTP 读取远端文本文件,带行号,可按行区间分段读", true),
        ("search_remote_files", "用 grep 在远端目录里搜索文件内容(工具自己拼命令,只读免审批)", true),
        ("list_remote_directory", "经 SFTP 列出远端目录", true),
        ("stat_remote_path", "查远端路径存不存在、多大、什么时候改的", true),
        ("get_working_directory", "取会话的当前工作目录(相对路径的基准)", true),
        ("list_local_workspaces", "列出当前 Agent 获得授权的本地工作区", true),
        ("list_local_directory", "列出授权本地工作区中的目录", true),
        ("stat_local_path", "查看授权本地路径的类型和元数据", true),
        ("read_local_file", "读取授权本地工作区中的 UTF-8 文本文件,带行号,可按行区间分段读", true),
        ("search_local_files", "在授权本地工作区里按子串或正则搜索文件内容", true),
        ("find_local_files", "在授权本地工作区里按 glob 模式查找文件", true),
        ("system_overview", "一次取回系统概览(内核、发行版、负载、内存、磁盘)", true),
        ("web_search", "检索网络,返回标题/链接/摘要清单(不含正文)", true),
        ("web_fetch", "取一个网页并转成文本", true),
        ("open_session", "按已保存的配置连一台机器(宿主会再向用户确认一次)", false),
        ("close_session", "关掉本插件自己开的那条会话", false),
        ("run_command", "在独立通道托管前台命令,长任务返回 taskId", false),
        ("run_local_command", "按当前审批设置在本机工作区运行前台命令", false),
        ("task_status", "查看本轮托管任务状态与增量输出", true),
        ("task_wait", "等待本轮任务,等待到期不取消远端执行", true),
        ("task_cancel", "请求取消本轮托管任务", false),
        ("run_on_sessions", "在多台会话上并行执行同一条命令", false),
        ("write_remote_file", "经 SFTP 覆盖写入远端文本文件", false),
        ("patch_remote_file", "替换远端文件里的一处或多处文本(不必回传整份,一次审批)", false),
        ("make_remote_directory", "创建远端目录(幂等)", false),
        ("rename_remote_path", "重命名 / 移动远端文件或目录(改配置前备份用)", false),
        ("write_local_file", "创建或覆盖授权本地工作区中的文本文件", false),
        ("patch_local_file", "替换授权本地文件中的一处或多处文本片段(一次审批)", false),
        ("make_local_directory", "创建授权本地工作区中的目录", false),
        ("rename_local_path", "重命名或移动授权本地路径", false),
        ("delete_local_path", "删除授权本地文件或空目录", false),
        ("upload_local_file", "启动独立上传，大文件立即返回 transfer_id", false),
        ("transfer_status", "查看本轮传输状态、字节、速率和预计剩余时间", true),
        ("transfer_wait", "本地短等传输完成，等待到期不会取消传输", true),
        ("transfer_cancel", "显式取消本轮传输的指定执行代次", false),
        ("transfer_resume", "重新审批后显式恢复本轮可恢复传输", false),
        ("download_remote_file", "把远端文件后台拉到本机(交给本地 MCP 工具处理)", false),
        ("write_terminal", "把文本敲进用户可见的终端", false),
        ("send_file", "把已下载的文件当附件发进当前这个 IM 聊天(只有 IM 那条路有)", false),
        ("delegate_subagent", "委托子 Agent，默认只读，可显式允许文件修改", false),
        ("subagent_status", "查看子 Agent 的状态", true),
        ("subagent_wait", "等待子 Agent 完成并取得结果", true),
        ("subagent_cancel", "取消一个仍在运行的子 Agent", false),
        ("team_run", "组建多 Agent 团队:分角色、按依赖调度、审查返工,汇成一份报告", false),
        ("team_status", "查看团队看板与成员发给主控的消息", true),
        ("team_message", "给团队成员发消息", false),
        ("team_cancel", "停下正在运行的团队", false),
        ("team_retry", "重跑团队里失败 / 受阻的任务,可改派给另一名成员", false),
        // 只在桌面面板加(提示条在那儿,见 ChatPanelView 与 Chat.ConversationNotes);登记在这里是为了能在「配置工具」里停用
        ("note_for_user", "把要用户留意的风险 / 待办 / 要紧发现钉到输入框上方的「你应该知道」条(只在桌面面板有)", true),
        // 技能的两件工具由 Chat.Skills.SkillToolSource 另加(装有可用技能时);登记在这里同样是为了能停用
        ("load_skill", "按名字取一个技能的完整指令与附带文件清单(技能目录在系统提示词里)", true),
        ("read_skill_file", "读技能附带的文本文件(只读,不执行脚本,限技能目录内)", true),
        // 记忆的三件工具由桌面面板的 Chat.Memory.MemoryToolSource 另加(仅 Agent 模式、记忆开启时);登记在这里是为了能停用
        ("save_memory", "把值得跨对话保留的事(偏好、环境事实、被纠正的做法)记进记忆(只在桌面面板有)", false),
        ("update_memory", "按 id 修改一条记忆(只在桌面面板有)", false),
        ("delete_memory", "按 id 删除一条记忆(只在桌面面板有)", false)
    ];

    /// <summary>
    /// 构建暴露给模型的工具列表。<see cref="ChatMode.Plan" /> 下<b>只给只读工具</b> ——
    /// 计划模式的约定就是"先说怎么做",不该在这一步动任何东西。
    /// </summary>
    /// <param name="mode">当前对话模式。</param>
    /// <param name="nativeWebSearch">
    /// 这一轮的检索由供应商的服务端工具接管。此时<b>不再注册插件自带的 web_search</b> ——
    /// 两个名字不同、用途一样的检索工具摆在一起,模型会来回换着试,既慢又乱。
    /// web_fetch 照给:原生检索给的是它自己挑好的结果,用户点名要读某个 URL 时还得靠它。
    /// </param>
    /// <param name="runScope">显式绑定入口所有者的运行作用域;不作为模型可见参数。</param>
    /// <param name="interactiveLocal">Only set by a user-initiated desktop turn; the selected local workspace remains the command target even when the conversation also has a remote session.</param>
    /// <param name="workspaceGate">Runs a synchronous check/action against the current desktop workspace selection.</param>
    public IList<AITool> CreateTools(ChatMode mode, bool nativeWebSearch = false, CommandJobRunScope? runScope = null,
        bool interactiveLocal = false, LocalWorkspaceGate? workspaceGate = null)
    {
        // 记下这一轮的模式:"没有会话可用"那句提示要据此决定该不该提 open_session ——
        // 计划模式里它压根没注册,提了只会让模型去调一个不存在的工具。
        _mode = mode;
        var all = new List<(string Name, AITool Tool, bool ReadOnly)>
        {
            ("list_sessions", AIFunctionFactory.Create(ListSessionsAsync, "list_sessions",
                "List the user's SSH sessions (id, host, port, username, state). "
                + "Every other tool accepts one of these ids, so use this first when the task spans more than one server."), true),

            ("list_saved_sessions", AIFunctionFactory.Create(ListSavedSessionsAsync, "list_saved_sessions",
                "List the SAVED connection configurations in the user's VelaShell session tree, including machines that are "
                + "NOT connected right now. Use it when the machine the user is asking about does not appear in list_sessions. "
                + "The ids it returns are saved_session_id values for open_session — they are NOT session ids and the other tools do not accept them."), true),

            ("read_terminal", AIFunctionFactory.Create(ReadTerminalAsync, "read_terminal",
                "Read the tail of the terminal output (scrollback + screen) of an SSH session. Use it to see what the user sees. "
                + "If you are looking for something specific in a long buffer, prefer search_terminal — it costs far fewer tokens."), true),

            ("search_terminal", AIFunctionFactory.Create(SearchTerminalAsync, "search_terminal",
                "Search the terminal scrollback of an SSH session and return only the matching lines with their line numbers. "
                + "Much cheaper than reading the whole buffer when hunting for an error message."), true),

            ("read_remote_file", AIFunctionFactory.Create(ReadRemoteFileAsync, "read_remote_file",
                "Read a text file from an SSH session via SFTP. Output is numbered like `cat -n`: each line is prefixed with its line number and a TAB. "
                + "Those prefixes are NOT part of the file — never copy them into patch_remote_file old_text or write_remote_file content. "
                + $"Returns at most {MaxReadLines} lines per call; use offset (1-based start line) and limit to read a specific range "
                + "(for example after search_remote_files told you the line numbers) instead of the whole file. "
                + "When the output is cut off, a final note gives the total line count and the offset to continue from."), true),

            ("search_remote_files", AIFunctionFactory.Create(SearchRemoteFilesAsync, "search_remote_files",
                "Search file contents under a remote directory (recursive grep built and escaped by this tool; read-only, no approval needed). "
                + "Returns `path:line:content` for matches (context lines use `path-line-content`). Skips binary files and .git/node_modules/bin/obj-style directories. "
                + "Use it to locate code or config before reading a narrow range with read_remote_file offset/limit, instead of reading whole files or running grep via run_command. "
                + "isRegex uses POSIX extended regex (grep -E), not .NET syntax."), true),

            ("list_remote_directory", AIFunctionFactory.Create(ListRemoteDirectoryAsync, "list_remote_directory",
                "List a directory on an SSH session via SFTP (name, type, size, modified time). Use it to find files before reading or editing them."), true),

            ("stat_remote_path", AIFunctionFactory.Create(StatRemotePathAsync, "stat_remote_path",
                "Check whether a remote path exists and report its type, size, permissions and modified time. "
                + "Use this instead of listing a whole directory when you only care about one path."), true),

            ("get_working_directory", AIFunctionFactory.Create(GetWorkingDirectoryAsync, "get_working_directory",
                "Get the current working directory of an SSH session. Resolve relative paths against it instead of guessing."), true),

            ("system_overview", AIFunctionFactory.Create(SystemOverviewAsync, "system_overview",
                "Collect a read-only snapshot of the server in one call: kernel, distribution, uptime and load, CPU count, "
                + "memory and disk usage. Start troubleshooting here instead of issuing five separate commands."), true),

            ("open_session", AIFunctionFactory.Create(OpenSessionAsync, "open_session",
                "Connect to one of the SAVED configurations from list_saved_sessions and return the new session id. "
                + "Requires user approval, and the VelaShell host then asks the user to confirm as well, showing your `reason` verbatim — "
                + "so write a reason that says who wants what, not \"the plugin needs a connection\". "
                + "Use it when the machine in question is saved but not connected. You cannot connect to an arbitrary host:port — "
                + "only to configurations the user has already saved."), false),

            ("close_session", AIFunctionFactory.Create(CloseSessionAsync, "close_session",
                "Close a session that YOU opened with open_session. The host refuses to close sessions the user opened themselves. "
                + "Do this once you are done with a session you opened, so the user is not left with tabs they did not ask for."), false),

            ("run_command", AIFunctionFactory.Create(RunCommandAsync, "run_command",
                "Run a non-interactive FOREGROUND shell command on a separate managed exec channel, not the user's terminal. "
                + "Requires approval. Returns a final result or a running taskId after a short wait. No default execution deadline. "
                + "Keep the command in the foreground: detached processes (nohup, &, daemonize) are NOT monitored and parent exit does not prove their completion. "
                + "Set elevated=true only when root is needed, passing the actual command without sudo; the ENTIRE command including pipes/redirections runs as root "
                + "after trusted host approval/authentication. A plain `sudo` inside command has no terminal on this channel and fails whenever sudo wants a password. "
                + "Never automatically retry a failed/unknown operation or reinterpret ordinary sudo commands."), false),

            ("task_status", AIFunctionFactory.Create(TaskStatusAsync, "task_status",
                "Read a task created by this run. Returns state, exit code and bounded stdout/stderr since cursor; advance using nextCursor. "
                + "Tasks from other conversations/runs cannot be accessed. Do not poll repeatedly; finite tasks notify the local agent on completion."), true),
            ("task_wait", AIFunctionFactory.Create(TaskWaitAsync, "task_wait",
                "Wait briefly for a managed task and read incremental output. Expiry of this WAIT does not kill the command. "
                + "Use execution timeout only when an actual command deadline is intended."), true),
            ("task_cancel", AIFunctionFactory.Create(TaskCancelAsync, "task_cancel",
                "Request cancellation of a task belonging to this run. Closing the exec channel is NOT proof that detached processes have stopped."), false),

            ("run_on_sessions", AIFunctionFactory.Create(RunOnSessionsAsync, "run_on_sessions",
                "Run the SAME foreground command on up to 16 SSH sessions with at most 4 streams active for this plugin; extra targets queue. "
                + "Requires batch approval. After a short wait returns final results or taskIds per host; no default execution deadline. "
                + "Detached processes are not monitored. Use it for fleet-wide checks instead of repeating run_command."), false),

            ("write_remote_file", AIFunctionFactory.Create(WriteRemoteFileAsync, "write_remote_file",
                "Overwrite (or create) a text file on an SSH session via SFTP. Requires user approval. "
                + "This replaces the WHOLE file — to change a few lines in an existing file use patch_remote_file instead."), false),

            ("patch_remote_file", AIFunctionFactory.Create(PatchRemoteFileAsync, "patch_remote_file",
                "Replace exact snippets inside a remote text file, leaving the rest untouched. Requires ONE user approval per call. "
                + "Either pass oldText/newText for a single change, or an edits array of {oldText, newText, replaceAll} to change several places at once "
                + "(applied in order; if any edit does not match, nothing is written). "
                + "Each old text must appear EXACTLY ONCE unless replaceAll=true — include enough surrounding lines to make it unique. "
                + "Copy snippets WITHOUT the line-number prefixes that read_remote_file adds. "
                + "Prefer this over write_remote_file for config files: you do not have to send the whole file back."), false),

            ("make_remote_directory", AIFunctionFactory.Create(MakeRemoteDirectoryAsync, "make_remote_directory",
                "Create a directory (and missing parents) on an SSH session. Idempotent. Requires user approval."), false),

            ("rename_remote_path", AIFunctionFactory.Create(RenameRemotePathAsync, "rename_remote_path",
                "Rename or move a remote file or directory. Requires user approval. "
                + "Use it to back a config file up (foo.conf → foo.conf.bak) before editing it."), false),

            ("upload_local_file", AIFunctionFactory.Create(UploadLocalFileAsync, "upload_local_file",
                "Upload a file from the USER'S OWN MACHINE to the SSH server via SFTP. Requires user approval. "
                + "No fixed upload size limit. Returns transfer_id and a JSON snapshot promptly; host-owned uploads survive request timeout and model Stop. "
                + "Use this after a local MCP tool produced a file (MCP servers run locally, so their output is NOT on the SSH server). "
                + "Never automatically retry Unknown or uncertain uploads."), false),
            ("transfer_status", AIFunctionFactory.Create(TransferStatusAsync, "transfer_status",
                "Read a transfer belonging to this run: state, direction, phase, generation, bytes, speed, ETA and still-running status. Never access another conversation's transfer."), true),
            ("transfer_wait", AIFunctionFactory.Create(TransferWaitAsync, "transfer_wait",
                "Wait locally for this run's transfer (upload or download) to finish, at most 30 seconds. Expiry or request cancellation does not cancel the transfer. Desktop agents receive one local completion notification."), true),
            ("transfer_cancel", AIFunctionFactory.Create(TransferCancelAsync, "transfer_cancel",
                "Explicitly cancel this run's transfer (upload or download) with its expectedGeneration. A stale generation must not stop a resumed transfer."), false),
            ("transfer_resume", AIFunctionFactory.Create(TransferResumeAsync, "transfer_resume",
                "Explicitly resume a host-confirmed resumable upload, after fresh user approval. Choose the current target session explicitly; never start over for Unknown outcomes."), false),

            ("download_remote_file", AIFunctionFactory.Create(DownloadRemoteFileAsync, "download_remote_file",
                "Download a file from the SSH server to the USER'S OWN MACHINE via SFTP. Requires user approval. "
                + "Use it when a local MCP tool needs to work on a remote file. Returns a transfer receipt promptly; query transfer_status or transfer_wait before consuming the local target."), false),

            ("write_terminal", AIFunctionFactory.Create(WriteTerminalAsync, "write_terminal",
                "Type text into the user's visible terminal of an SSH session, as if the user typed it. A trailing newline executes the command. "
                + "The host will additionally ask the user for permission. Use only when the user explicitly wants something typed into their terminal."), false)
        };
        // 本地文件工具只在输入框选定了有效工作区时才注册:没有授权范围时摆出来,模型只会反复去试。
        if (new LocalPathScope(LocalWorkspaces).HasUsableWorkspace)
        {
            all.Add(("list_local_workspaces", AIFunctionFactory.Create(ListLocalWorkspacesAsync, "list_local_workspaces",
                "List the local workspaces explicitly authorized for this Agent. "
                + "These are the only local roots that local file tools may access."), true));
            all.Add(("list_local_directory", AIFunctionFactory.Create(ListLocalDirectoryAsync, "list_local_directory",
                "List entries in an authorized local workspace directory."), true));
            all.Add(("stat_local_path", AIFunctionFactory.Create(StatLocalPathAsync, "stat_local_path",
                "Inspect an authorized local file or directory without changing it."), true));
            all.Add(("read_local_file", AIFunctionFactory.Create(ReadLocalFileAsync, "read_local_file",
                "Read a UTF-8 text file from an authorized local workspace. Output is numbered like `cat -n`: each line is prefixed with its line number and a TAB. "
                + "Those prefixes are NOT part of the file — never copy them into patch_local_file old_text or write_local_file content. "
                + $"Returns at most {MaxReadLines} lines per call; use offset (1-based start line) and limit to read only the range you need "
                + "(for example around a hit from search_local_files). Large files can be read range by range. "
                + "When the output is cut off, a final note gives the total line count and the offset to continue from."), true));
            all.Add(("search_local_files", AIFunctionFactory.Create(SearchLocalFilesAsync, "search_local_files",
                "Search file contents in an authorized local workspace by substring or .NET regular expression. "
                + "Returns `relative/path:line: content` for matches (context lines use `path-line- content`). "
                + "Skips binary files, symbolic links and .git/bin/obj/node_modules-style directories. "
                + "Use it to find where something is defined or used, then read just that range with read_local_file offset/limit."), true));
            all.Add(("find_local_files", AIFunctionFactory.Create(FindLocalFilesAsync, "find_local_files",
                "Find files by glob pattern (for example \"*.csproj\" or \"src/**/*.ts\") in an authorized local workspace. "
                + "Returns workspace-relative paths. Skips symbolic links and .git/bin/obj/node_modules-style directories."), true));
            all.Add(("write_local_file", AIFunctionFactory.Create(WriteLocalFileAsync, "write_local_file",
                "Create or overwrite a UTF-8 text file in an authorized local workspace. Requires approval. "
                + "Use patch_local_file for a small change to an existing file."), false));
            all.Add(("patch_local_file", AIFunctionFactory.Create(PatchLocalFileAsync, "patch_local_file",
                "Replace exact text snippets in an authorized local UTF-8 file. Requires ONE approval per call. "
                + "Either pass oldText/newText for a single change, or an edits array of {oldText, newText, replaceAll} to change several places at once "
                + "(applied in order; if any edit does not match, nothing is written). "
                + "Each old text must occur exactly once unless replaceAll=true. "
                + "Copy snippets WITHOUT the line-number prefixes that read_local_file adds."), false));
            all.Add(("make_local_directory", AIFunctionFactory.Create(MakeLocalDirectoryAsync, "make_local_directory",
                "Create a directory and its missing parents in an authorized local workspace. Requires approval."), false));
            all.Add(("rename_local_path", AIFunctionFactory.Create(RenameLocalPathAsync, "rename_local_path",
                "Rename or move a file or directory inside authorized local workspaces. Requires approval."), false));
            all.Add(("delete_local_path", AIFunctionFactory.Create(DeleteLocalPathAsync, "delete_local_path",
                "Delete an authorized local file or empty directory. Recursive deletion is not supported. Requires approval."), false));
        }
        // 两个网络工具受"网络检索"总闸控制;开着才注册。都是只读的,所以计划模式也给 ——
        // "先查清楚再说怎么做"本来就是计划该干的事。
        if (WebSearch.Enabled && !nativeWebSearch)
        {
            all.Add(("web_search", AIFunctionFactory.Create(WebSearchAsync, "web_search",
                "Search the web. Returns a numbered list of results (title, URL, snippet) — it does NOT return page contents. "
                + "Pick the results that look relevant and read them with web_fetch. "
                + "Use it whenever the answer may have moved since training: package versions, CVE details, changelogs, "
                + "vendor documentation, or an error message you do not recognise."), true));
        }
        // 只有 IM 那条路给得出落点,所以别的路上连这个工具都不该出现 ——
        // 模型看得见一个永远失败的工具,只会反复去试。
        if (FileSender is not null)
        {
            all.Add(("send_file", AIFunctionFactory.Create(SendFileAsync, "send_file",
                "Send a file into the chat you are talking in, as an attachment the user can download. "
                + "The path must be one that download_remote_file returned — this tool can ONLY send files that were "
                + "downloaded from a server, never arbitrary files on the user's machine. "
                + "To deliver logs: archive them on the server (tar/gzip) if there are several, download the file, then send it."), false));
        }
        if (WebSearch.Enabled)
        {
            all.Add(("web_fetch", AIFunctionFactory.Create(WebFetchAsync, "web_fetch",
                "Fetch one web page (or a raw text/JSON URL) and return it as text. "
                + "Same-host redirects are followed; a cross-host redirect is reported back instead of followed, "
                + "so call web_fetch again with the new URL if that is where you want to go."), true));
        }
        if (mode == ChatMode.Agent && Subagents is { } orchestrator)
        {
            // 编排器绑在这一轮的工具上,而不是在调用时读可变属性:同一个工具箱被多个对话并发使用时,
            // 另一个对话会改写/清空 Subagents,读属性会把子任务派进别人的编排器。
            var bound = new SubagentToolBinding(orchestrator, this);
            all.Add(("delegate_subagent", AIFunctionFactory.Create(bound.DelegateSubagentAsync, "delegate_subagent",
                "Delegate a focused task to a parallel subagent. Defaults to read-only. "
                + "The subagent starts with NO conversation context: put everything it needs (goal, paths, session, constraints, expected report) in prompt. "
                + "Set allowWrites=true explicitly for local/remote file edits under inherited scope and parent approvals. "
                + "Set allowCommands=true explicitly to let it run shell commands with run_command (each command still goes through the user's approval; commands it starts count as this turn's tasks). "
                + "No session creation, transfers, terminal input, approval management or recursive delegation. "
                + "MCP tools remain read-only. File mutations are serialized with the parent; cancellation does not roll back changes. "
                + (orchestrator.DeliversResults
                    ? "Returns an id immediately; the final result is delivered to you automatically when the subagent finishes, so do not poll. "
                    : "Returns an id immediately; results are not pushed, so collect each one with subagent_wait. ")
                + $"timeoutSeconds sets the execution limit ({SubagentOrchestrator.MinTimeoutSeconds}-{SubagentOrchestrator.MaxTimeoutSeconds}, default 120; "
                + "time spent waiting for user approval is not counted). "
                + "Set modelId to the allowed model that fits this subtask. The list may span several providers (each entry gives provider and real model id): "
                + "judge first by the listed facts (context window, output limit, configured prices per million tokens, reasoning), then by what you reliably know "
                + "about a well-known vendor model's strengths when its model id clearly identifies it; unrecognised names are unknown and listed facts win. "
                + "Omit modelId to inherit the parent model. "
                + "Use delegation for substantial independent tasks, not trivial steps; do not invent prices or limits beyond what is listed. Allowed models: "
                + orchestrator.DescribeModels()), false));
            all.Add(("subagent_status", AIFunctionFactory.Create(bound.SubagentStatusAsync, "subagent_status",
                "Get the current status of a delegated subagent by id without waiting."
                + (orchestrator.DeliversResults ? " Not needed in the normal flow: finished results are delivered automatically." : "")), true));
            all.Add(("subagent_wait", AIFunctionFactory.Create(bound.SubagentWaitAsync, "subagent_wait",
                "Block for up to timeoutSeconds (default 30, max 120) until a delegated subagent finishes and return its result. "
                + (orchestrator.DeliversResults
                    ? "Use it only when you need that result before your next action; otherwise just end your step and the result will be delivered."
                    : "If it is still running, call again.")), true));
            all.Add(("subagent_cancel", AIFunctionFactory.Create(bound.SubagentCancelAsync, "subagent_cancel",
                "Cancel a delegated subagent by id. Changes it already made are not rolled back."), false));
        }
        if (interactiveLocal && workspaceGate is not null && mode == ChatMode.Agent && _parentToolbox is null && ApprovalHandler is not null
            // 运行时要求工作区可读可写(见 LocalCommandBinding.Allowed),注册条件与之一致:只读工作区不暴露一个永远跑不了的工具
            && TryResolveLocal(null, ".", write: true, out LocalPath cwd, out _) && cwd.Workspace.AllowRead && cwd.Workspace.AllowWrite)
        {
            var binding = new LocalCommandBinding(this, cwd, workspaceGate, context.Shutdown);
            all.Add(("run_local_command", AIFunctionFactory.Create(binding.RunAsync, "run_local_command",
                $"Run a command on the local computer with the selected workspace as the working directory. {(OperatingSystem.IsWindows() ? "Uses pwsh when available, with Windows PowerShell as a fallback." : "Uses an executable bash or zsh from $SHELL when available, otherwise prefers zsh over bash.")} "
                + "Use for local CLI commands such as dotnet test or docker. Interpreter launches follow the desktop approval mode. "
                + "Returns the same task snapshot as run_command (state, exitCode, stdout/stderr output, timestamps). If it is still running after waitSeconds, "
                + "it continues in the background with a taskId: use task_status/task_wait/task_cancel, and you are notified when it finishes. "
                + "Background processes the command leaves behind (e.g. `&`, start /b) are not monitored. Do not use SSH tools as a fallback."), false));
        }
        // 团队模式:成员分角色、任务带依赖与审查,由引擎调度并汇成一份报告(见 TeamEngine)。
        // 汇总报告只能经协调器推回去;对外 MCP 唤不醒外部模型(DeliversResults=false),那条路不给团队工具
        if (mode == ChatMode.Agent && Subagents is { DeliversResults: true } teamOrchestrator)
        {
            var teamTools = new SubagentToolBinding(teamOrchestrator, this);
            all.Add(("team_run", AIFunctionFactory.Create(teamTools.TeamRun, "team_run",
                "Run a team of AI members on a larger task that benefits from specialists building on each other's work. "
                + "Size the team to the work: one member per distinct responsibility, as few as the task needs; "
                + $"large projects may use more specialists (hard limit {TeamEngine.MaxMembers}). "
                + "Define the members (name, role such as researcher/engineer/reviewer/tester/writer, optional modelId, allowWrites) "
                + $"and up to {TeamEngine.MaxTasks} tasks (id, title, self-contained detail, assignee, dependsOn, optional verifies). "
                + "The engine starts each task when its dependencies are done, hands upstream reports to dependents, lets members message each other, "
                + $"sends a task back once (max {TeamEngine.MaxReworks} rework) when its reviewer ends with VERDICT: FAIL, "
                + "and delivers ONE consolidated team report to you when everything has finished — do not poll. "
                + "Members have the same limits as subagents: read-only unless allowWrites=true, and they run shell commands only with allowCommands=true "
                + "(each command still needs the user's approval) — give that only to members whose task really requires commands. "
                + $"timeoutSeconds is per task ({SubagentOrchestrator.MinTimeoutSeconds}-{TeamEngine.MaxTaskTimeoutSeconds}, default {TeamEngine.DefaultTaskTimeoutSeconds}). "
                + "Set each member's modelId to the allowed model that fits its task. The list may span several providers (each entry gives provider and real model id): "
                + "judge first by the listed facts (context window, output limit, configured prices per million tokens, reasoning) — cheaper for routine collection, "
                + "large context for heavy reading, reasoning-capable / higher-priced for design, hard debugging and important changes — then by what you reliably know "
                + "about a well-known vendor model's strengths (coding, long documents, multilingual writing…) when its model id clearly identifies it; "
                + "unrecognised names are unknown and listed facts win. Give a reviewer a different model than the author it reviews, "
                + "preferably from another provider. Omit modelId to inherit your own model (marked parent). "
                + "Allowed models: " + teamOrchestrator.DescribeModels()), false));
            all.Add(("team_status", AIFunctionFactory.Create(teamTools.TeamStatus, "team_status",
                "Show the team board (task status, owners, finished reports) and unread messages members sent to you. "
                + "Not needed in the normal flow: the final team report is delivered automatically."), true));
            all.Add(("team_message", AIFunctionFactory.Create(teamTools.TeamMessage, "team_message",
                "Send a message to a team member by name, or to \"all\". Running members get it before their next step; "
                + "idle members get it when their next task starts."), false));
            all.Add(("team_cancel", AIFunctionFactory.Create(teamTools.TeamCancel, "team_cancel",
                "Stop the running team: running tasks are cancelled and pending ones never start. Changes already made are not rolled back."), false));
            all.Add(("team_retry", AIFunctionFactory.Create(teamTools.TeamRetry, "team_retry",
                "Re-run a team task that failed, timed out, was cancelled or is blocked, optionally handing it to another member. "
                + "Use it when a task stopped because of the model endpoint (interrupted stream, upstream error, overload) rather than the task itself: "
                + $"the engine already retried transient failures {TeamEngine.MaxAutoRetries} times automatically before reporting the failure. "
                + "The member starts the task again in a fresh context and is told what stopped the previous attempt; tasks blocked by it become pending again, "
                + "and a new consolidated team report is delivered when everything has settled — do not poll. "
                + "Works while the team is running and after its report arrived, within the same turn. Retrying a blocked task retries the upstream tasks that blocked it."), false));
        }
        return
        [
            .. all.Where(t => (mode != ChatMode.Plan || t.ReadOnly) && !DisabledTools.Contains(t.Name))
                  .Select(t => t.Tool is AIFunction function
                      ? new RunScopedFunction(function, this, runScope ?? CurrentRun) : t.Tool)
        ];
    }

    /// <summary>把子 Agent 工具绑定到创建它们那一轮的编排器。</summary>
    private sealed class SubagentToolBinding(SubagentOrchestrator orchestrator, AgentToolbox toolbox)
    {
        public string DelegateSubagentAsync(string prompt, string? role = null, string? modelId = null,
            bool allowWrites = false, int timeoutSeconds = 0, bool allowCommands = false)
            => orchestrator.Start(prompt, role, modelId, allowWrites, timeoutSeconds, allowCommands);

        public string SubagentStatusAsync(string id)
            => orchestrator.Status(id);

        // 参数名与同组工具一致用 camelCase:写成 timeout_seconds 时模型按 timeoutSeconds 传会被静默忽略
        public Task<string> SubagentWaitAsync(string id, int timeoutSeconds = 30,
            CancellationToken cancellationToken = default)
            => orchestrator.WaitAsync(id, timeoutSeconds, cancellationToken);

        public string SubagentCancelAsync(string id)
            => orchestrator.Cancel(id);

        public Task<string> TeamRun(
            [Description("What the whole team must achieve.")] string goal,
            [Description("Team members.")] TeamMemberSpec[] members,
            [Description("Tasks with assignee, dependencies and optional review relations.")] TeamTaskSpec[] tasks,
            int timeoutSeconds = 0, CancellationToken cancellationToken = default)
            => TeamRunCoreAsync(goal, members, tasks, timeoutSeconds, cancellationToken);

        /// <summary>先校验,再请用户确认计划(按审批挡位),同意了才开跑;拒绝只退回给主模型,不停整轮。</summary>
        private async Task<string> TeamRunCoreAsync(string goal, TeamMemberSpec[] members, TeamTaskSpec[] tasks,
            int timeoutSeconds, CancellationToken cancellationToken)
        {
            TeamEngine team = orchestrator.EnsureTeam();
            if (team.Validate(goal, members, tasks) is { } invalid) return invalid;
            bool approved = await toolbox.ConfirmPlanAsync(
                new ApprovalRequest("team_run", TeamEngine.DescribePlan(goal, members, tasks, orchestrator.ModelChoices), "team_run:team"),
                cancellationToken).ConfigureAwait(false);
            if (!approved)
            {
                return "The user declined this team plan, so no team was started. Do not call team_run again with the same plan: "
                       + "either do the work yourself, propose a smaller plan, or ask the user how they want to proceed.";
            }
            return team.Run(goal, members, tasks, timeoutSeconds);
        }

        public string TeamStatus()
            => orchestrator.Team?.Status() ?? "No team has been started in this turn. Use team_run first.";

        public string TeamMessage(
            [Description("A member name, or \"all\".")] string to,
            string message)
            => orchestrator.Team?.Message("lead", to, message) ?? "No team is running.";

        public string TeamCancel()
            => orchestrator.Team?.Cancel() ?? "No team is running.";

        public string TeamRetry(
            [Description("Id of the task to re-run (failed, timed out, cancelled or blocked).")] string taskId,
            [Description("Optional: name of another member who should take the task over. Omit to let the same member try again.")] string? assignee = null)
            => orchestrator.Team?.Retry(taskId, assignee) ?? "No team has been started in this turn. Use team_run first.";
    }

    /// <summary>scope 由工具列表捕获,不是模型参数;AsyncLocal 仅在一次工具调用内部传递。</summary>
    private sealed class RunScopedFunction(AIFunction inner, AgentToolbox toolbox, CommandJobRunScope scope)
        : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            CommandJobRunScope? previous = toolbox._invocationScope.Value;
            toolbox._invocationScope.Value = scope;
            bool acquired = false;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, scope.Token);
                if (IsFileMutation(Name))
                {
                    // 排队等别人改完(对方多半正停在审批上)不是子任务自己在跑,不计入它的执行期限
                    using (SubagentOrchestrator.SuspendCurrentTimeout(SubagentOrchestrator.WaitingForFileLock))
                    {
                        await toolbox._fileMutationGate.WaitAsync(linked.Token).ConfigureAwait(false);
                    }
                    acquired = true;
                }
                linked.Token.ThrowIfCancellationRequested();
                if (scope.HasDeniedExecution && Name is not ("task_cancel" or "transfer_cancel"))
                    throw new UnauthorizedAccessException("Execution was denied in this run. A new user request is required.");
                return await base.InvokeCoreAsync(arguments, linked.Token).ConfigureAwait(false);
            }
            finally
            {
                if (acquired) toolbox._fileMutationGate.Release();
                toolbox._invocationScope.Value = previous;
            }
        }
    }

    // ---- 只读 ----

    private async Task<string> ListSessionsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<SessionInfo> sessions =
            await InScopeAsync(await context.Sessions.ListAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        if (sessions.Count == 0)
        {
            return Scope is null ? "No sessions. " + NoSession : OutOfScopeEmpty;
        }
        // 与 ResolveAsync 同一套优先级:界面选中的 > 自己开出来的。标错默认目标比不标更糟。
        string? selected = SessionIdProvider?.Invoke() ?? (UseOpenedSessionAsDefault ? _openedSessionId : null);
        var sb = new StringBuilder();
        foreach (SessionInfo s in sessions)
        {
            sb.AppendLine(AgentJson.Serialize(new
            {
                id = s.SessionId,
                host = s.Host,
                port = s.Port,
                username = s.Username,
                state = s.State.ToString(),
                // 标出默认的那一台:不传 session_id 时所有工具落在它身上
                selected = s.SessionId == selected
            }));
        }
        return sb.ToString();
    }

    /// <summary>
    /// 已保存的连接配置(会话树里的那些,含此刻没连着的)。
    /// </summary>
    /// <remarks>
    /// 顺带标出"这条配置已经有连着的会话"并给出那条会话的 id:不标的话,模型对着一台其实
    /// 已经开着的机器还要再走一遍 <c>open_session</c>(那可是一次要惊动用户的确认框)。
    /// 配对只按主机 + 端口 + 用户名,是个提示而不是判决 —— 真正认不认这条复用由宿主定。
    /// </remarks>
    private async Task<string> ListSavedSessionsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<SavedSessionInfo> all = await context.Sessions.ListSavedAsync(cancellationToken).ConfigureAwait(false);
        if (all.Count == 0)
        {
            return "The user has no saved connection configurations in VelaShell.";
        }
        // 范围外的配置连名字都不该出现:分组名本身就在泄露"这台机器归谁管"
        IReadOnlyList<SavedSessionInfo> saved = await InScopeAsync(all, cancellationToken).ConfigureAwait(false);
        if (saved.Count == 0)
        {
            return OutOfScopeEmpty;
        }
        IReadOnlyList<SessionInfo> live = await context.Sessions.ListAsync(cancellationToken).ConfigureAwait(false);
        var sb = new StringBuilder();
        foreach (SavedSessionInfo s in saved)
        {
            SessionInfo? connected = live.FirstOrDefault(c =>
                c.State == SessionState.Connected
                && string.Equals(c.Host, s.Host, StringComparison.OrdinalIgnoreCase)
                && c.Port == s.Port
                && (s.Username.Length == 0 || string.Equals(c.Username, s.Username, StringComparison.Ordinal)));
            sb.AppendLine(AgentJson.Serialize(new
            {
                saved_session_id = s.SavedSessionId,
                name = s.Name,
                host = s.Host,
                port = s.Port,
                username = s.Username,
                group = s.Group,
                // 已经连着的话直接给会话 id:不必再 open_session 惊动用户
                connected_session_id = connected?.SessionId
            }));
        }
        return sb.ToString();
    }

    private async Task<string> ReadTerminalAsync(
        [Description("Maximum number of lines to read from the end of the buffer (default 200, max 2000).")] int lines = 200,
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        lines = Math.Clamp(lines, 1, 2000);
        try
        {
            string output = await context.Terminal.GetOutputAsync(id, lines, cancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(output) ? "(terminal buffer is empty)" : output;
        }
        catch (Exception ex)
        {
            // 异常一律转文本,别中断整轮对话(与其它工具同一口径)——
            // 抛出去会让挂着的 tool_use 收不到结果,下次请求就被服务端以 "cannot be absent" 挡回来。
            return $"Failed to read the terminal: {ex.Message}";
        }
    }

    private async Task<string> SearchTerminalAsync(
        [Description("Text to look for. Case-insensitive substring by default.")] string pattern,
        [Description("Treat the pattern as a .NET regular expression instead of a plain substring.")] bool isRegex = false,
        [Description("Maximum number of matching lines to return (default 100, max 500).")] int maxMatches = 100,
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        if (string.IsNullOrEmpty(pattern))
        {
            return "pattern must not be empty.";
        }
        try
        {
            IReadOnlyList<TerminalMatch> matches = await context.Terminal
                .SearchOutputAsync(id, pattern, isRegex, Math.Clamp(maxMatches, 1, 500), cancellationToken)
                .ConfigureAwait(false);
            if (matches.Count == 0)
            {
                return $"No line in the terminal buffer matches '{pattern}'.";
            }
            var sb = new StringBuilder();
            foreach (TerminalMatch match in matches)
            {
                sb.AppendLine($"{match.Line}: {match.Text}");
            }
            return sb.ToString();
        }
        catch (ArgumentException ex)
        {
            return $"Invalid regular expression: {ex.Message}";
        }
        catch (Exception ex)
        {
            return $"Failed to search the terminal: {ex.Message}";
        }
    }

    private async Task<string> ReadRemoteFileAsync(
        [Description("Absolute path of the remote file to read.")] string path,
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        [Description("1-based line number to start reading from (default 1).")] int offset = 1,
        [Description("Maximum number of lines to return (default and max 2000).")] int limit = 0,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        (offset, limit) = NormalizeWindow(offset, limit);
        try
        {
            LineWindow window;
            Stream? stream = null;
            try
            {
                // 顺序流:只拉到窗口末尾(外加有限的计数预算),大文件也能读一段
                stream = await context.RemoteFs.OpenReadAsync(id, path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // 宿主不支持流式读取(或开流失败)时退回整份读取;真正的错误(不存在、没权限)会在那里再报一次
                stream = null;
            }
            if (stream is not null)
            {
                await using (stream.ConfigureAwait(false))
                {
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    window = await ReadLineWindowAsync(reader, offset, limit, MaxFileBytes, RemoteLineCountBudgetChars,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                byte[] bytes;
                try
                {
                    bytes = await context.RemoteFs.ReadAllBytesAsync(id, path, MaxFileBytes, cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    return $"File is larger than {MaxFileBytes / 1024} KB and this host cannot stream it; use search_remote_files or run_command with sed -n/head/tail instead.";
                }
                using var reader = new StringReader(Encoding.UTF8.GetString(bytes));
                window = await ReadLineWindowAsync(reader, offset, limit, MaxFileBytes, long.MaxValue, cancellationToken)
                    .ConfigureAwait(false);
            }
            return FormatLineWindow(window, "read_remote_file", offset);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"Failed to read file: {ex.Message}";
        }
    }

    private async Task<string> ListRemoteDirectoryAsync(
        [Description("Absolute path of the remote directory to list.")] string path,
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        try
        {
            IReadOnlyList<RemoteFileEntry> entries = await context.RemoteFs
                .ListDirectoryAsync(id, path, cancellationToken).ConfigureAwait(false);
            if (entries.Count == 0)
            {
                return "(directory is empty)";
            }
            var sb = new StringBuilder();
            foreach (RemoteFileEntry entry in entries.Take(MaxDirectoryEntries))
            {
                sb.AppendLine(Describe(entry));
            }
            if (entries.Count > MaxDirectoryEntries)
            {
                sb.AppendLine($"…({entries.Count - MaxDirectoryEntries} more entries omitted; narrow the path or use run_command with ls/find)");
            }
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"Failed to list directory: {ex.Message}";
        }
    }

    private async Task<string> StatRemotePathAsync(
        [Description("Absolute remote path to inspect.")] string path,
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        try
        {
            RemoteFileEntry? entry = await context.RemoteFs.StatAsync(id, path, cancellationToken).ConfigureAwait(false);
            return entry is null ? $"No such path: {path}" : Describe(entry);
        }
        catch (Exception ex)
        {
            return $"Failed to stat path: {ex.Message}";
        }
    }

    private async Task<string> GetWorkingDirectoryAsync(
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        try
        {
            return await context.RemoteFs.GetWorkingDirectoryAsync(id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return $"Failed to get the working directory: {ex.Message}";
        }
    }

    // ---- 本地工作区 ----

    private LocalPathScope CreateLocalScope() => new(LocalWorkspaces);

    private bool TryResolveLocal(
        string? workspaceId,
        string? path,
        bool write,
        out LocalPath localPath,
        out string error)
    {
        string? selectedWorkspace = string.IsNullOrWhiteSpace(workspaceId)
            ? LocalDefaultWorkspaceId
            : workspaceId.Trim();
        return CreateLocalScope().TryResolve(selectedWorkspace, path, write, out localPath, out error);
    }

    /// <summary>
    /// 审批等待可能持续很久，期间路径中的目录可能被替换为链接；动手前重新校验一次。
    /// </summary>
    private bool RevalidateLocal(LocalPath localPath, out string error)
    {
        if (!CreateLocalScope().TryResolve(localPath.Workspace.Id, localPath.FullPath, write: true,
                out LocalPath again, out error))
        {
            return false;
        }
        if (!string.Equals(again.FullPath, localPath.FullPath, StringComparison.Ordinal))
        {
            error = "The local path changed while waiting for approval.";
            return false;
        }
        return true;
    }

    private static bool IsLocalWorkspaceRoot(LocalPath localPath)
        => string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath.Workspace.RootPath)),
            Path.TrimEndingDirectorySeparator(localPath.FullPath),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static readonly UTF8Encoding LocalUtf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>严格按 UTF-8 读取本地文件；非 UTF-8 内容抛出 <see cref="DecoderFallbackException" />，避免改写时损坏字节。</summary>
    private static async Task<(string Text, bool HasBom)> ReadLocalUtf8StrictAsync(string fullPath, CancellationToken cancellationToken)
    {
        byte[] bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        int offset = bom ? 3 : 0;
        return (LocalUtf8Strict.GetString(bytes, offset, bytes.Length - offset), bom);
    }

    // 与差异文档的「保存」共用同一份写法(见 FileTextStore),两边写出来的字节一致
    private static bool LocalFileHasUtf8Bom(string fullPath) => FileTextStore.LocalFileHasUtf8Bom(fullPath);

    private static Task WriteLocalTextAsync(string fullPath, string content, bool withBom, CancellationToken cancellationToken)
        => FileTextStore.WriteLocalTextAsync(fullPath, content, withBom, cancellationToken);

    private int EffectiveLocalMaxFileBytes
        => LocalMaxFileBytes > 0 ? LocalMaxFileBytes : MaxFileBytes;

    private int EffectiveLocalMaxDirectoryEntries
        => LocalMaxDirectoryEntries > 0 ? LocalMaxDirectoryEntries : MaxDirectoryEntries;

    private async Task<string> ListLocalWorkspacesAsync(CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        LocalPathScope scope = CreateLocalScope();
        if (!scope.HasUsableWorkspace)
        {
            return "No usable local workspace is configured.";
        }

        var sb = new StringBuilder();
        foreach (LocalWorkspace workspace in scope.Workspaces.Where(LocalPathScope.IsConfigured))
        {
            sb.AppendLine(AgentJson.Serialize(new
            {
                workspace_id = workspace.Id,
                name = workspace.Name,
                root = Path.GetFullPath(workspace.RootPath),
                read = true,
                write = true,
                @default = string.Equals(workspace.Id, LocalDefaultWorkspaceId, StringComparison.OrdinalIgnoreCase)
            }));
        }
        return sb.Length == 0 ? "No usable local workspace is configured." : sb.ToString();
    }

    private Task<string> ListLocalDirectoryAsync(
        [Description("Relative path inside the workspace, or an absolute path inside it.")] string path = ".",
        [Description("Workspace id from list_local_workspaces. Omit to use the configured default workspace.")] string? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveLocal(workspaceId, path, write: false, out LocalPath localPath, out string error))
        {
            return Task.FromResult(error);
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(localPath.FullPath))
            {
                return Task.FromResult($"No such directory: {path}");
            }

            FileSystemInfo[] entries = [.. new DirectoryInfo(localPath.FullPath)
                .EnumerateFileSystemInfos()
                .Take(EffectiveLocalMaxDirectoryEntries + 1)];
            if (entries.Length == 0)
            {
                return Task.FromResult("(directory is empty)");
            }

            var sb = new StringBuilder();
            foreach (FileSystemInfo entry in entries.Take(EffectiveLocalMaxDirectoryEntries))
            {
                sb.AppendLine(DescribeLocal(entry));
            }
            if (entries.Length > EffectiveLocalMaxDirectoryEntries)
            {
                sb.AppendLine($"…(more entries omitted; limit is {EffectiveLocalMaxDirectoryEntries})");
            }
            return Task.FromResult(sb.ToString());
        }
        catch (Exception ex)
        {
            return Task.FromResult($"Failed to list local directory: {ex.Message}");
        }
    }

    private Task<string> StatLocalPathAsync(
        [Description("Relative path inside the workspace, or an absolute path inside it.")] string path,
        [Description("Workspace id from list_local_workspaces. Omit to use the configured default workspace.")] string? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveLocal(workspaceId, path, write: false, out LocalPath localPath, out string error))
        {
            return Task.FromResult(error);
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(localPath.FullPath) && !Directory.Exists(localPath.FullPath))
            {
                return Task.FromResult($"No such path: {path}");
            }
            FileSystemInfo info = Directory.Exists(localPath.FullPath)
                ? new DirectoryInfo(localPath.FullPath)
                : new FileInfo(localPath.FullPath);
            return Task.FromResult(DescribeLocal(info));
        }
        catch (Exception ex)
        {
            return Task.FromResult($"Failed to stat local path: {ex.Message}");
        }
    }

    private async Task<string> ReadLocalFileAsync(
        [Description("Relative path inside the workspace, or an absolute path inside it.")] string path,
        [Description("Workspace id from list_local_workspaces. Omit to use the configured default workspace.")] string? workspaceId = null,
        [Description("1-based line number to start reading from (default 1).")] int offset = 1,
        [Description("Maximum number of lines to return (default and max 2000).")] int limit = 0,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveLocal(workspaceId, path, write: false, out LocalPath localPath, out string error))
        {
            return error;
        }
        (offset, limit) = NormalizeWindow(offset, limit);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(localPath.FullPath))
            {
                return $"No such file: {path}";
            }
            // 按行流式读取:文件超过单次上限也能读其中一段;返回文本的总量仍受上限约束
            var stream = new FileStream(localPath.FullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                LineWindow window = await ReadLineWindowAsync(reader, offset, limit, EffectiveLocalMaxFileBytes,
                    LocalLineCountBudgetChars, cancellationToken).ConfigureAwait(false);
                return FormatLineWindow(window, "read_local_file", offset);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"Failed to read local file: {ex.Message}";
        }
    }

    private async Task<string> WriteLocalFileAsync(
        [Description("Relative path inside the workspace, or an absolute path inside it. Parent directory must exist.")] string path,
        [Description("Complete new UTF-8 content of the file.")] string content,
        [Description("Workspace id from list_local_workspaces. Omit to use the configured default workspace.")] string? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveLocal(workspaceId, path, write: true, out LocalPath localPath, out string error))
        {
            return error;
        }
        content ??= "";
        int byteCount = Encoding.UTF8.GetByteCount(content);
        if (byteCount > EffectiveLocalMaxFileBytes)
        {
            return $"Refusing to write more than {EffectiveLocalMaxFileBytes / 1024} KB in one call.";
        }
        string preview = content.Length <= 400 ? content : content[..400] + "…";
        if (!await ApproveAsync(new ApprovalRequest("write_local_file",
                $"{localPath.RelativePath}\n{preview}"), cancellationToken).ConfigureAwait(false))
        {
            return "The user DENIED writing this local file. Do not retry; ask the user how to proceed.";
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!RevalidateLocal(localPath, out error))
            {
                return error;
            }
            string? parent = Path.GetDirectoryName(localPath.FullPath);
            if (parent is null || !Directory.Exists(parent))
            {
                return $"Parent directory does not exist: {path}";
            }
            bool existed = File.Exists(localPath.FullPath);
            bool keepBom = existed && LocalFileHasUtf8Bom(localPath.FullPath);
            string? before = existed && FileChangedHandler is not null ? TryReadLocalTextForEvent(localPath.FullPath, out _) : null;
            await WriteLocalTextAsync(localPath.FullPath, content, keepBom, cancellationToken)
                .ConfigureAwait(false);
            RaiseFileChanged(new FileChange("write_local_file", LocalLocation(localPath), localPath.RelativePath,
                existed ? FileChangeKind.Modified : FileChangeKind.Created, before, content)
            { BeforeHasBom = existed ? keepBom : null });
            return $"Wrote {byteCount} bytes to {localPath.RelativePath}.";
        }
        catch (Exception ex)
        {
            return $"Failed to write local file: {ex.Message}";
        }
    }

    private async Task<string> PatchLocalFileAsync(
        [Description("Relative path inside the workspace, or an absolute path inside it.")] string path,
        [Description("Exact text to replace (without read_local_file's line-number prefixes); it must occur exactly once unless replaceAll is true. Omit when using edits.")] string? oldText = null,
        [Description("Replacement text for oldText.")] string? newText = null,
        [Description("Workspace id from list_local_workspaces. Omit to use the configured default workspace.")] string? workspaceId = null,
        [Description("Replace every occurrence of oldText instead of requiring exactly one (default false).")] bool replaceAll = false,
        [Description("Several edits to apply in order in ONE call and ONE approval; each is {oldText, newText, replaceAll}. If any edit fails to match, nothing is written.")] FileEdit[]? edits = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveLocal(workspaceId, path, write: true, out LocalPath localPath, out string error))
        {
            return error;
        }
        if (CollectEdits(oldText, newText, replaceAll, edits, "write_local_file", out error) is not { } editList)
        {
            return error;
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(localPath.FullPath))
            {
                return $"No such file: {path}";
            }
            if (new FileInfo(localPath.FullPath).Length > EffectiveLocalMaxFileBytes)
            {
                return $"File is larger than {EffectiveLocalMaxFileBytes / 1024} KB; patch a smaller file.";
            }
            string original;
            bool hasBom;
            try
            {
                (original, hasBom) = await ReadLocalUtf8StrictAsync(localPath.FullPath, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (DecoderFallbackException)
            {
                return $"{localPath.RelativePath} is not valid UTF-8; refusing to patch it to avoid corrupting the file.";
            }
            if (ApplyEdits(original, editList, localPath.RelativePath, out int replacements, out error) is not { } patched)
            {
                return error;
            }
            if (Encoding.UTF8.GetByteCount(patched) > EffectiveLocalMaxFileBytes)
            {
                return $"The patched file would exceed {EffectiveLocalMaxFileBytes / 1024} KB.";
            }
            if (!await ApproveAsync(new ApprovalRequest("patch_local_file",
                    DescribeEdits(localPath.RelativePath, editList)), cancellationToken)
                    .ConfigureAwait(false))
            {
                return "The user DENIED this local edit. Do not retry; ask the user how to proceed.";
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!RevalidateLocal(localPath, out error))
            {
                return error;
            }
            (string current, bool currentBom) = await ReadLocalUtf8StrictAsync(localPath.FullPath, cancellationToken)
                .ConfigureAwait(false);
            if (!string.Equals(current, original, StringComparison.Ordinal) || currentBom != hasBom)
            {
                return $"{localPath.RelativePath} changed while waiting for approval; the patch was not applied. Read the file again before retrying.";
            }
            await WriteLocalTextAsync(localPath.FullPath, patched, hasBom, cancellationToken)
                .ConfigureAwait(false);
            RaiseFileChanged(new FileChange("patch_local_file", LocalLocation(localPath), localPath.RelativePath,
                FileChangeKind.Modified, original, patched)
            { BeforeHasBom = hasBom });
            return DescribePatchResult(localPath.RelativePath, original, patched, editList, replacements);
        }
        catch (Exception ex)
        {
            return $"Failed to patch local file: {ex.Message}";
        }
    }

    private async Task<string> MakeLocalDirectoryAsync(
        [Description("Relative path inside the workspace, or an absolute path inside it.")] string path,
        [Description("Workspace id from list_local_workspaces. Omit to use the configured default workspace.")] string? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveLocal(workspaceId, path, write: true, out LocalPath localPath, out string error))
        {
            return error;
        }
        if (!await ApproveAsync(new ApprovalRequest("make_local_directory", localPath.RelativePath), cancellationToken)
                .ConfigureAwait(false))
        {
            return "The user DENIED creating this local directory. Do not retry; ask the user how to proceed.";
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!RevalidateLocal(localPath, out error))
            {
                return error;
            }
            Directory.CreateDirectory(localPath.FullPath);
            return $"Directory ready: {localPath.RelativePath}";
        }
        catch (Exception ex)
        {
            return $"Failed to create local directory: {ex.Message}";
        }
    }

    private async Task<string> RenameLocalPathAsync(
        [Description("Current relative or absolute path inside the workspace.")] string oldPath,
        [Description("New relative or absolute path inside the same workspace.")] string newPath,
        [Description("Workspace id from list_local_workspaces. Omit to use the configured default workspace.")] string? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveLocal(workspaceId, oldPath, write: true, out LocalPath source, out string error))
        {
            return error;
        }
        if (!TryResolveLocal(workspaceId, newPath, write: true, out LocalPath destination, out error))
        {
            return error;
        }
        if (IsLocalWorkspaceRoot(source) || IsLocalWorkspaceRoot(destination))
        {
            return "Refusing to rename the workspace root itself.";
        }
        if (!File.Exists(source.FullPath) && !Directory.Exists(source.FullPath))
        {
            return $"No such path: {oldPath}";
        }
        if (File.Exists(destination.FullPath) || Directory.Exists(destination.FullPath))
        {
            return $"Destination already exists: {newPath}";
        }
        if (!await ApproveAsync(new ApprovalRequest("rename_local_path",
                $"{source.RelativePath}\n→ {destination.RelativePath}"), cancellationToken).ConfigureAwait(false))
        {
            return "The user DENIED this local rename. Do not retry; ask the user how to proceed.";
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!RevalidateLocal(source, out error) || !RevalidateLocal(destination, out error))
            {
                return error;
            }
            string? parent = Path.GetDirectoryName(destination.FullPath);
            if (parent is null || !Directory.Exists(parent))
            {
                return $"Destination parent directory does not exist: {newPath}";
            }
            if (Directory.Exists(source.FullPath))
            {
                Directory.Move(source.FullPath, destination.FullPath);
            }
            else
            {
                File.Move(source.FullPath, destination.FullPath);
                // 只为文件发事件:目录改名牵动的是一整棵子树,逐个文件报既贵又不准
                if (FileChangedHandler is not null)
                {
                    string? text = TryReadLocalTextForEvent(destination.FullPath, out bool? hasBom);
                    RaiseFileChanged(new FileChange("rename_local_path", LocalLocation(destination), destination.RelativePath,
                        FileChangeKind.Renamed, text, text, source.RelativePath)
                    { BeforeHasBom = hasBom });
                }
            }
            return $"Renamed {source.RelativePath} → {destination.RelativePath}.";
        }
        catch (Exception ex)
        {
            return $"Failed to rename local path: {ex.Message}";
        }
    }

    private async Task<string> DeleteLocalPathAsync(
        [Description("Relative or absolute file path, or an empty directory, inside the workspace.")] string path,
        [Description("Workspace id from list_local_workspaces. Omit to use the configured default workspace.")] string? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveLocal(workspaceId, path, write: true, out LocalPath localPath, out string error))
        {
            return error;
        }
        if (IsLocalWorkspaceRoot(localPath))
        {
            return "Refusing to delete the workspace root itself.";
        }
        if (!File.Exists(localPath.FullPath) && !Directory.Exists(localPath.FullPath))
        {
            return $"No such path: {path}";
        }
        if (!await ApproveAsync(new ApprovalRequest("delete_local_path", localPath.RelativePath), cancellationToken)
                .ConfigureAwait(false))
        {
            return "The user DENIED deleting this local path. Do not retry; ask the user how to proceed.";
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!RevalidateLocal(localPath, out error))
            {
                return error;
            }
            if (Directory.Exists(localPath.FullPath))
            {
                if (Directory.EnumerateFileSystemEntries(localPath.FullPath).Any())
                {
                    return "Refusing to delete a non-empty directory; recursive deletion is not supported.";
                }
                Directory.Delete(localPath.FullPath);
            }
            else
            {
                bool? hasBom = null;
                string? before = FileChangedHandler is not null ? TryReadLocalTextForEvent(localPath.FullPath, out hasBom) : null;
                File.Delete(localPath.FullPath);
                RaiseFileChanged(new FileChange("delete_local_path", LocalLocation(localPath), localPath.RelativePath,
                    FileChangeKind.Deleted, before, null)
                { BeforeHasBom = hasBom });
            }
            return $"Deleted {localPath.RelativePath}.";
        }
        catch (Exception ex)
        {
            return $"Failed to delete local path: {ex.Message}";
        }
    }

    private static string DescribeLocal(FileSystemInfo info)
    {
        bool directory = info is DirectoryInfo;
        long size = directory ? 0 : (info as FileInfo)?.Length ?? 0;
        return AgentJson.Serialize(new
        {
            name = info.Name,
            path = info.FullName,
            type = directory ? "directory" : "file",
            size,
            modified = info.LastWriteTimeUtc,
            reparse_point = info.Attributes.HasFlag(FileAttributes.ReparsePoint)
        });
    }

    /// <summary>
    /// 系统概览。命令写死在这儿,所以这条工具<b>结构上不可能有副作用</b> —— 不用审批。
    /// </summary>
    /// <remarks>
    /// 每段都带 <c>2>/dev/null</c> 并以标题分隔:各家发行版缺哪个命令都不影响其余几段,
    /// 模型拿到的仍是一份能读的概览,而不是一句 "command not found"。
    /// </remarks>
    private const string OverviewScript =
        "echo '## kernel'; uname -a 2>/dev/null; " +
        "echo '## os'; (cat /etc/os-release 2>/dev/null || sw_vers 2>/dev/null) | head -6; " +
        "echo '## uptime'; uptime 2>/dev/null; " +
        "echo '## cpu'; (nproc 2>/dev/null || sysctl -n hw.ncpu 2>/dev/null); " +
        "echo '## memory'; (free -h 2>/dev/null || vm_stat 2>/dev/null | head -6); " +
        "echo '## disk'; df -h 2>/dev/null | head -20";

    private async Task<string> SystemOverviewAsync(
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        return await ExecuteAsync(id, OverviewScript, 30, cancellationToken).ConfigureAwait(false);
    }

    // ---- 执行 ----

    private async Task<string> RunCommandAsync(
        [Description("The shell command to execute (non-interactive, one-shot).")] string command,
        [Description("Execution deadline in seconds. 0 (default) means no deadline; max 86400. Leave at 0 for long or unpredictable work; use waitSeconds to return early without cancelling. An expired deadline leaves the remote outcome unknown and pauses the parent turn; it does not prove the process stopped.")] int timeoutSeconds = 0,
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        [Description("Seconds to wait before returning taskId (default 2, max 10). Expiry does NOT cancel execution.")] int waitSeconds = 2,
        [Description("True only for deliberately unbounded streams such as tail -f. These do not auto-wake the model.")] bool monitoring = false,
        [Description("Run the ENTIRE command as root via trusted host sudo approval/authentication. Supply the actual command WITHOUT a sudo wrapper. Includes all pipelines and redirections.")] bool elevated = false,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        if (string.IsNullOrWhiteSpace(command))
        {
            return "command must not be empty.";
        }
        // 记忆键取命令名(第一个词):同一次排查里 ls/cat/systemctl 会被反复调用,
        // 一条条点太折磨人;但键只到命令名为止,换个命令仍要重新点头。
        SessionInfo? elevatedTarget = elevated
            ? await context.Sessions.GetAsync(id, cancellationToken).ConfigureAwait(false) : null;
        string targetLabel = elevatedTarget is { } target
            ? $"{target.Username}@{target.Host}:{target.Port} ({id})" : id;
        ApprovalRequest request = elevated
            ? new ApprovalRequest("run_command_elevated",
                $"Target session: {targetLabel}\nThe ENTIRE command runs as root, including every pipeline and redirection.\n{command}\n"
                + "The host will separately require trusted confirmation and, if necessary, sudo authentication.")
            : new ApprovalRequest("run_command", command, $"run_command:{FirstWord(command)}");
        if (!await ApproveAsync(request, cancellationToken).ConfigureAwait(false))
        {
            return "The user DENIED execution of this command. Do not retry it; ask the user how to proceed.";
        }
        return await StartManagedAsync(id, command, timeoutSeconds, waitSeconds, monitoring, cancellationToken, elevated).ConfigureAwait(false);
    }

    private async Task<string> StartManagedAsync(string sessionId, string command, int timeoutSeconds,
        int waitSeconds, bool monitoring, CancellationToken cancellationToken, bool elevated = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CommandJobRunScope scope = CurrentRun;
        string? taskId = null;
        try
        {
            TimeSpan? deadline = timeoutSeconds > 0 ? TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 86400)) : null;
            taskId = elevated
                ? _jobs.StartSudo(scope, sessionId, command, deadline, monitoring)
                : _jobs.Start(scope, sessionId, command, deadline, monitoring);
            CommandJobSnapshot snapshot = await _jobs.WaitAsync(scope, taskId,
                TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0, 10)), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!snapshot.IsTerminal)
            {
                _jobs.MarkBackground(scope, taskId);
            }
            return FormatJob(snapshot);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (taskId is not null)
            {
                await _jobs.CancelAsync(scope, taskId).ConfigureAwait(false);
            }
            throw;
        }
        catch (Exception ex)
        {
            return $"Command task failed: {ex.Message}. Do not automatically replay this operation.";
        }
    }

    private async Task<string> TaskStatusAsync(
        [Description("The taskId returned by run_command/run_on_sessions in this run.")] string taskId,
        [Description("Next output cursor from the previous response, or 0 for retained output.")] long cursor = 0,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return FormatJob(await _jobs.ReadAsync(CurrentRun, taskId, cursor, cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { return $"Cannot read task: {ex.Message}"; }
    }

    private async Task<string> TaskWaitAsync(
        [Description("The taskId returned in this run.")] string taskId,
        [Description("Local wait seconds (default 2, max 30); does not kill the command.")] int waitSeconds = 2,
        [Description("Next output cursor from the previous response, or 0.")] long cursor = 0,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return FormatJob(await _jobs.WaitAsync(CurrentRun, taskId,
                TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0, 30)), cursor, cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { return $"Cannot wait for task: {ex.Message}"; }
    }

    private async Task<string> TaskCancelAsync(
        [Description("The taskId returned in this run.")] string taskId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await _jobs.CancelAsync(CurrentRun, taskId).ConfigureAwait(false);
            return AgentJson.Serialize(new { taskId, cancellationRequested = true, remoteStopConfirmed = false });
        }
        catch (Exception ex) { return $"Cannot cancel task: {ex.Message}"; }
    }

    /// <summary>为工具回执和独立完成通知生成相同的无秘密任务表示。</summary>
    /// <remarks>
    /// 普通命令里的 <c>sudo</c> 要密码失败时多带一个 <c>hint</c>,指给模型 <c>elevated=true</c> 那条路
    /// (见 <see cref="IsSudoPasswordFailure" />);其余回执与从前逐字相同。
    /// </remarks>
    public static string FormatJob(CommandJobSnapshot snapshot)
    {
        string json = FormatJobCore(snapshot);
        // 只认普通通道的 stderr:提权任务的输出是 combined,认证阶段的内容宿主根本不交出来
        if (!snapshot.Output.Any(o => o.Stream == "stderr" && IsSudoPasswordFailure(o.Text)))
        {
            return json;
        }
        JsonObject node = JsonNode.Parse(json)!.AsObject();
        node["hint"] = SudoPasswordHint;
        return node.ToJsonString();
    }

    /// <summary>普通 exec 通道上 sudo 要密码失败时给模型的提示。</summary>
    internal const string SudoPasswordHint =
        "sudo could not ask for a password: this exec channel has no terminal, so the sudo part did not run. "
        + "If root is really needed, call run_command again with elevated=true and the command WITHOUT the sudo prefix; "
        + "VelaShell then asks the user on their desktop to confirm and enter the sudo password. "
        + "elevated runs the ENTIRE command as root, so if only part of it needs root, run that part separately.";

    private static readonly string[] SudoPasswordWords = ["password", "terminal", "tty", "askpass", "密码", "密碼", "终端", "終端"];

    /// <summary>
    /// 普通 exec 通道上 <c>sudo</c> 要密码时说的那几句:没有终端可问,报一句就退出。
    /// </summary>
    /// <remarks>
    /// 只认以 <c>sudo:</c> 开头、又提到密码 / 终端 / tty / askpass 的行(中文 locale 下 sudo 用全角冒号)。
    /// <c>sudo: unable to resolve host</c>、<c>Sorry, user x may not run sudo</c> 这类改走 elevated 也救不了,不给提示。
    /// </remarks>
    internal static bool IsSudoPasswordFailure(string line)
    {
        ReadOnlySpan<char> text = line.AsSpan().TrimStart();
        if (!text.StartsWith("sudo:", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("sudo：", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        foreach (string word in SudoPasswordWords)
        {
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string FormatJobCore(CommandJobSnapshot snapshot) => AgentJson.Serialize(new
    {
        taskId = snapshot.TaskId,
        sessionId = snapshot.SessionId,
        state = snapshot.State.ToString(),
        exitCode = snapshot.ExitCode,
        snapshot.CreatedAt,
        snapshot.StartedAt,
        snapshot.CompletedAt,
        cancellationRequested = snapshot.CancellationRequested,
        remoteStopConfirmed = snapshot.RemoteStopConfirmed,
        monitoring = snapshot.Monitoring,
        output = snapshot.Output,
        nextCursor = snapshot.NextCursor,
        earliestCursor = snapshot.EarliestCursor,
        outputTruncated = snapshot.OutputTruncated,
        hasMoreOutput = snapshot.HasMoreOutput,
        error = snapshot.Error,
        supervision = "Only the foreground exec channel is monitored; detached processes are not tracked."
    });

    /// <summary>
    /// 同一条命令铺到多台上并行跑。
    /// </summary>
    /// <remarks>
    /// "这几台的磁盘都满了没" 是运维里最常见的一类问题,而逐台 <c>run_command</c> 意味着
    /// 逐台审批、逐轮等待。这里一次审批覆盖整批(摘要里列清了会打到哪几台),然后并行发出去。
    /// </remarks>
    private async Task<string> RunOnSessionsAsync(
        [Description("Session ids from list_sessions to run the command on.")] string[] sessionIds,
        [Description("The shell command to execute on every listed session (non-interactive, one-shot).")] string command,
        [Description("Execution deadline per session; 0 (default) means no deadline, max 86400.")] int timeoutSeconds = 0,
        [Description("Short wait window before returning task ids (default 2, max 10 seconds).")] int waitSeconds = 2,
        CancellationToken cancellationToken = default)
    {
        if (sessionIds is not { Length: > 0 })
        {
            return "session_ids must list at least one session id; call list_sessions first.";
        }
        if (sessionIds.Length > MaxParallelSessions)
        {
            return $"Refusing to fan out to more than {MaxParallelSessions} sessions in one call; split the batch.";
        }
        var targets = new List<SessionInfo>();
        foreach (string raw in sessionIds.Distinct(StringComparer.Ordinal))
        {
            SessionInfo? info = await context.Sessions.GetAsync(raw.Trim(), cancellationToken).ConfigureAwait(false);
            if (info is null)
            {
                return $"No such session: {raw}. Call list_sessions to see the available ids.";
            }
            // 单目标的闸在 ResolveAsync 上,而这个工具收的是一个 id 数组、根本不经过那里 ——
            // 批量执行是范围最容易漏掉的一处:漏了就等于给了整批的后门。
            if (!await AllowedAsync(info, cancellationToken).ConfigureAwait(false))
            {
                return OutOfScope;
            }
            targets.Add(info);
        }
        // 审批摘要里把目标主机全列出来:批量执行最该让用户看清的就是"打到哪几台"
        string hosts = string.Join(", ", targets.Select(t => $"{t.Username}@{t.Host}"));
        if (!await ApproveAsync(new ApprovalRequest("run_on_sessions", $"{command}\n→ {hosts}"), cancellationToken)
                .ConfigureAwait(false))
        {
            return "The user DENIED this batch execution. Do not retry; ask the user how to proceed.";
        }
        // 并行发出去,但结果按传入顺序拼 —— 让模型(和用户)看到的次序是稳定的
        string[] outputs = await Task.WhenAll(targets.Select(t =>
            StartManagedAsync(t.SessionId, command, timeoutSeconds, waitSeconds, false, cancellationToken))).ConfigureAwait(false);
        var sb = new StringBuilder();
        for (int i = 0; i < targets.Count; i++)
        {
            sb.AppendLine($"===== {targets[i].Username}@{targets[i].Host} ({targets[i].SessionId}) =====");
            sb.AppendLine(outputs[i]);
        }
        return sb.ToString();
    }

    /// <summary>跑一条命令并把输出整理成给模型看的文本(异常一律转文本,别中断整轮对话)。</summary>
    private async Task<string> ExecuteAsync(string sessionId, string command, int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            ExecResult result = await context.RemoteExec.RunAsync(sessionId, command,
                new ExecOptions { Timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 600)) },
                cancellationToken).ConfigureAwait(false);
            return AgentJson.Serialize(new
            {
                stdout = result.Output[..Math.Min(result.Output.Length, MaxCommandOutput)],
                stderr = result.Error[..Math.Min(result.Error.Length, MaxCommandOutput)],
                exitCode = result.ExitCode,
                timedOut = false,
                outputTruncated = result.Output.Length > MaxCommandOutput || result.Error.Length > MaxCommandOutput
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            return AgentJson.Serialize(new
            {
                timedOut = true,
                exitCode = (int?)null,
                error = $"Command timed out after {timeoutSeconds}s; remote outcome may be unknown."
            });
        }
        catch (Exception ex)
        {
            return $"Command failed: {ex.Message}";
        }
    }

    // ---- 写 ----

    /// <summary>
    /// 按已保存的配置连一台机器。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 这是工具箱里唯一一个<b>要过两道人</b>的工具:这里的审批闸(面板的审批卡 / 群里的
    /// <c>y</c>/<c>n</c>),以及宿主自己的确认框。看着重复,其实问的不是同一件事 ——
    /// 前者是"这轮对话里要不要让 agent 这么干",后者是"要不要让这个<b>插件</b>替我连机器",
    /// 后者的答案由用户在宿主里一次性给定(可以选"始终允许"),此后无人值守的路才真正走得通。
    /// </para>
    /// <para>
    /// <c>reason</c> 会被宿主<b>原样</b>显示在确认框上,所以这里空理由直接退回给模型重写,
    /// 而不是拿一句占位符去糊弄用户 —— 一个没有理由的确认框只是一个让人盲点的按钮。
    /// </para>
    /// </remarks>
    private async Task<string> OpenSessionAsync(
        [Description("A saved_session_id from list_saved_sessions (NOT a session id).")] string savedSessionId,
        [Description("Why the connection is needed. Shown to the user VERBATIM in the host's confirmation dialog — "
                     + "say who is asking and what for, e.g. 'Feishu group Ops: Zhang San asked whether /var is full'.")] string reason,
        [Description("Reuse an already-connected session for the same configuration instead of opening a second one (default true).")] bool reuseConnected = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(savedSessionId))
        {
            return "saved_session_id must not be empty; call list_saved_sessions first.";
        }
        if (string.IsNullOrWhiteSpace(reason))
        {
            return "reason must not be empty: the user sees it verbatim in the confirmation dialog. "
                   + "State who is asking and what for, then call open_session again.";
        }
        string wanted = savedSessionId.Trim();
        IReadOnlyList<SavedSessionInfo> saved = await context.Sessions.ListSavedAsync(cancellationToken).ConfigureAwait(false);
        if (saved.FirstOrDefault(s => string.Equals(s.SavedSessionId, wanted, StringComparison.Ordinal)) is not { } target)
        {
            return $"No such saved session: {wanted}. Call list_saved_sessions to see the available ids.";
        }
        // 范围要在审批之前挡:越界的请求根本不该走到"惊动用户点头"那一步
        if (Scope is { } scope && !await scope.AllowsSavedAsync(target, cancellationToken).ConfigureAwait(false))
        {
            return OutOfScope;
        }
        // 审批卡上要看得见连的是哪一台,以及模型给宿主的那句理由 ——
        // 用户在这里点头之后,同一句话还会出现在宿主的确认框上,两处对得上才不显得可疑。
        string label = $"{target.Name} ({target.Username}@{target.Host}:{target.Port})";
        if (!await ApproveAsync(new ApprovalRequest("open_session", $"{label}\n→ {reason.Trim()}"), cancellationToken)
                .ConfigureAwait(false))
        {
            return "The user DENIED opening this connection. Do not retry; ask the user how to proceed.";
        }
        try
        {
            SessionInfo opened = await context.Sessions
                .OpenAsync(wanted, new SessionOpenOptions(reason.Trim(), reuseConnected), cancellationToken)
                .ConfigureAwait(false);
            bool isDefault = UseOpenedSessionAsDefault && SessionIdProvider?.Invoke() is null;
            _openedSessionId = opened.SessionId;
            return $"Connected to {opened.Username}@{opened.Host}:{opened.Port}. session_id = {opened.SessionId}. "
                   + (isDefault
                       ? "The other tools now act on it by default; close_session it when you are done."
                       : "Pass that session_id explicitly to target this connection. The conversation target has not changed. "
                         + "Close it with close_session when you are done.");
        }
        catch (PluginPermissionDeniedException ex)
        {
            // "不让你连"与"没连上"分开处置:用户说了不,重试没有意义。
            return $"The host DENIED this connection ({ex.Message}). Do not retry; tell the user what you wanted to do and why.";
        }
        catch (PluginSessionOpenException ex)
        {
            return $"Could not connect to {label}: {ex.Message}. The user allowed it, so a later retry may work — "
                   + "but report the failure instead of hammering it.";
        }
        catch (PluginSessionNotFoundException)
        {
            return $"No such saved session: {wanted}. Call list_saved_sessions to see the available ids.";
        }
        catch (Exception ex)
        {
            return $"Failed to open the session: {ex.Message}";
        }
    }

    /// <summary>
    /// 把一个文件当附件发进当前这个 IM 聊天。
    /// </summary>
    /// <remarks>
    /// <b>这是一个出口,所以路径必须锁死。</b>一个"能读本机任意文件并推进群里"的工具,
    /// 就是一条完整的外泄通道 —— 群里任何一个人只要说一句"帮我看看 id_rsa",
    /// 而模型没有理由怀疑这句话。
    /// <para>
    /// 锁的办法不是黑名单(数不完),是<b>白名单一个目录</b>:只能发
    /// <c>download_remote_file</c> 自己下下来的那些。于是能发出去的东西必然满足
    /// "来自一台这次授权允许操作的服务器"——那一关在下载的时候已经过了。
    /// 用户自己的桌面、密钥、浏览器数据,一律够不着。
    /// </para>
    /// <para>
    /// 另外照样走审批:文件出了这台机器就收不回来,而"发哪个文件到哪个群"正是
    /// 用户该看一眼的那种决定。
    /// </para>
    /// </remarks>
    private async Task<string> SendFileAsync(
        [Description("Local path returned by download_remote_file. Files outside the plugin's downloads folder are refused.")] string path,
        CancellationToken cancellationToken = default)
    {
        if (FileSender is not { } send)
        {
            return "This conversation has no chat to send files into.";
        }
        if (string.IsNullOrWhiteSpace(path))
        {
            return "path must not be empty; pass the local path download_remote_file returned.";
        }
        string full;
        try
        {
            full = Path.GetFullPath(path.Trim());
        }
        catch (Exception ex)
        {
            return $"Not a usable path: {ex.Message}";
        }
        if (!IsSendable(full))
        {
            return "Refused: send_file can only send files that download_remote_file saved into the plugin's "
                   + "downloads folder. Download the file from the server first, then send that path.";
        }
        if (Unsendable(full) is { } refused)
        {
            return refused;
        }
        var info = new FileInfo(full);
        (long length, DateTime written) = (info.Length, info.LastWriteTimeUtc);
        if (!await ApproveAsync(new ApprovalRequest("send_file", $"{info.Name}  ({info.Length} bytes)\n→ this chat"),
                cancellationToken).ConfigureAwait(false))
        {
            return "The user DENIED sending this file. Do not retry; ask the user how to proceed.";
        }
        // IM 里的审批要等人看到、再回一句,几分钟很常见。这期间同一路径上可能又起了一次下载,
        // 或者文件被换掉了 —— 发出去之前按此刻再核一遍,而且发的必须还是审批卡上写的那一份。
        if (Unsendable(full) is { } late)
        {
            return late;
        }
        info = new FileInfo(full);
        if (info.Length != length || info.LastWriteTimeUtc != written)
        {
            return "Refused: the file changed while the send was waiting for approval, so it is no longer the one the user "
                   + "approved. Check transfer_status, then call send_file again to ask for a fresh approval.";
        }
        if (await send(full, cancellationToken).ConfigureAwait(false) is { } failure)
        {
            return $"Could not send the file: {failure}";
        }
        return $"Sent {info.Name} ({info.Length} bytes) into the chat.";
    }

    /// <summary>此刻发不得的理由(发得了返回 <see langword="null" />)。审批前后各查一次。</summary>
    private string? Unsendable(string full)
    {
        // 下载还没成功提交时,这个路径上要么什么都没有、要么是同名旧文件 —— 两种都不是模型以为的那份
        if (FileTransferJobRegistry.For(context).HasUncommittedDownload(full))
        {
            return "Refused: the download to this path has not been committed successfully (it is still running, did not "
                   + "succeed, or its outcome is unknown), so the file there is missing or an older one. "
                   + "Check transfer_status and send it only after the download reports Succeeded.";
        }
        return File.Exists(full) ? null : $"No such local file: {full}. Download it from the server first.";
    }

    /// <summary>这个路径在允许发出去的那个目录里吗。</summary>
    /// <remarks>
    /// 比的是<b>规范化之后</b>的全路径,并且要求以目录分隔符结尾的前缀 ——
    /// 少了那个分隔符,<c>…/downloads-secret/x</c> 也会被当成在 <c>…/downloads</c> 里面。
    /// <c>..</c> 由 <see cref="Path.GetFullPath(string)" /> 先折平,所以穿不出去。
    /// </remarks>
    private bool IsSendable(string fullPath)
    {
        string folder = Path.GetFullPath(Path.Combine(context.DataDirectory, DownloadFolder));
        if (!folder.EndsWith(Path.DirectorySeparatorChar))
        {
            folder += Path.DirectorySeparatorChar;
        }
        return Path.GetFullPath(fullPath).StartsWith(folder, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>关掉本插件自己开的那条会话(宿主拒绝关别人的)。</summary>
    /// <remarks>
    /// 不走审批闸。关的对象已经被宿主限死在"本插件开的那些"里,用户自己的标签页一根汗毛都动不了;
    /// 而收拾自己开的东西再要一次点头,只会让 agent 干脆不收拾 —— 尤其在没有审批界面的
    /// MCP 那条路上(<c>Ask</c> 等于一律拒绝),那样必然攒下一堆没人认领的标签页。
    /// </remarks>
    private async Task<string> CloseSessionAsync(
        [Description("The session id returned by open_session.")] string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return "session_id must not be empty; pass the id open_session returned.";
        }
        string wanted = sessionId.Trim();
        try
        {
            await context.Sessions.CloseAsync(wanted, cancellationToken).ConfigureAwait(false);
            if (string.Equals(_openedSessionId, wanted, StringComparison.Ordinal))
            {
                _openedSessionId = null;
            }
            return $"Session {wanted} is closed.";
        }
        catch (PluginPermissionDeniedException)
        {
            return $"Session {wanted} was not opened by this assistant, so it cannot be closed here. "
                   + "Only the user can close their own sessions.";
        }
        catch (Exception ex)
        {
            return $"Failed to close the session: {ex.Message}";
        }
    }

    private async Task<string> WriteRemoteFileAsync(
        [Description("Absolute path of the remote file to overwrite (parent directory must exist).")] string path,
        [Description("The complete new content of the file (UTF-8). This replaces the whole file.")] string content,
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        content ??= "";
        if (Encoding.UTF8.GetByteCount(content) > MaxFileBytes)
        {
            return $"Refusing to write more than {MaxFileBytes / 1024} KB in one call; split the change or use run_command.";
        }
        // 审批摘要带上前几行内容:用户要看清到底写了什么,而不只是路径。
        string preview = content.Length <= 400 ? content : content[..400] + "…";
        // 不给记忆键:每次写的路径与内容都不同,"总是允许"在这里等于放弃把关
        if (!await ApproveAsync(new ApprovalRequest("write_remote_file", $"{path}\n{preview}"), cancellationToken)
                .ConfigureAwait(false))
        {
            return "The user DENIED writing this file. Do not retry; ask the user how to proceed.";
        }
        try
        {
            (bool existed, _, string? before, bool? keepBom) = FileChangedHandler is not null
                ? await TryReadRemoteTextForEventAsync(id, path, cancellationToken).ConfigureAwait(false)
                : (false, false, null, null);
            await context.RemoteFs.WriteAllBytesAsync(id, path, Encoding.UTF8.GetBytes(content), cancellationToken)
                         .ConfigureAwait(false);
            RaiseFileChanged(new FileChange("write_remote_file", RemoteLocation(id), path,
                existed ? FileChangeKind.Modified : FileChangeKind.Created, before, content)
            { BeforeHasBom = existed ? keepBom : null });
            return $"Wrote {Encoding.UTF8.GetByteCount(content)} bytes to {path}.";
        }
        catch (Exception ex)
        {
            return $"Failed to write file: {ex.Message}";
        }
    }

    /// <summary>
    /// 只换文件里的一段,其余原样不动。
    /// </summary>
    /// <remarks>
    /// <b>要求 <c>old_text</c> 在文件里恰好出现一次</b>,出现零次或多次都拒绝并说明。
    /// 这不是洁癖:改配置时"多处匹配"意味着模型并不确定自己在改哪一处,
    /// 挑第一处替换是运维场景里最容易造成事故的那种"聪明"。
    /// <para>
    /// 与 <c>write_remote_file</c> 的差别是实打实的:改一行 nginx.conf 不必把几百行原样回传一遍,
    /// 既省 token,也避开了模型复述长文本时丢内容的风险。
    /// </para>
    /// </remarks>
    private async Task<string> PatchRemoteFileAsync(
        [Description("Absolute path of the remote text file to patch.")] string path,
        [Description("The exact text to replace (without read_remote_file's line-number prefixes). It must occur EXACTLY ONCE in the file unless replaceAll is true — include surrounding lines to make it unique. Omit when using edits.")] string? oldText = null,
        [Description("The replacement text for oldText.")] string? newText = null,
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        [Description("Replace every occurrence of oldText instead of requiring exactly one (default false).")] bool replaceAll = false,
        [Description("Several edits to apply in order in ONE call and ONE approval; each is {oldText, newText, replaceAll}. If any edit fails to match, nothing is written.")] FileEdit[]? edits = null,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        if (CollectEdits(oldText, newText, replaceAll, edits, "write_remote_file", out string editError) is not { } editList)
        {
            return editError;
        }
        string original;
        string? beforeSnapshot;
        bool hadBom;
        try
        {
            byte[] bytes = await context.RemoteFs.ReadAllBytesAsync(id, path, MaxFileBytes, cancellationToken).ConfigureAwait(false);
            original = Encoding.UTF8.GetString(bytes);
            beforeSnapshot = FileChangedHandler is not null ? DecodeStrictUtf8(bytes) : null;
            hadBom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        }
        catch (InvalidOperationException)
        {
            return $"File is larger than {MaxFileBytes / 1024} KB; patch it with run_command (sed/awk) instead.";
        }
        catch (Exception ex)
        {
            return $"Failed to read file: {ex.Message}";
        }

        if (ApplyEdits(original, editList, path, out int replacements, out editError) is not { } patched)
        {
            return editError;
        }
        if (Encoding.UTF8.GetByteCount(patched) > MaxFileBytes)
        {
            return $"The patched file would exceed {MaxFileBytes / 1024} KB.";
        }
        // 审批摘要给的是"改哪几处",不是整份文件 —— 用户要判断的正是这几处
        string summary = DescribeEdits(path, editList);
        if (!await ApproveAsync(new ApprovalRequest("patch_remote_file", summary), cancellationToken).ConfigureAwait(false))
        {
            return "The user DENIED this edit. Do not retry; ask the user how to proceed.";
        }
        try
        {
            await context.RemoteFs.WriteAllBytesAsync(id, path, Encoding.UTF8.GetBytes(patched), cancellationToken)
                         .ConfigureAwait(false);
            RaiseFileChanged(new FileChange("patch_remote_file", RemoteLocation(id), path,
                FileChangeKind.Modified, beforeSnapshot, patched.StartsWith('\uFEFF') ? patched[1..] : patched)
            { BeforeHasBom = hadBom });
            return DescribePatchResult(path, original, patched, editList, replacements);
        }
        catch (Exception ex)
        {
            return $"Failed to write the patched file: {ex.Message}";
        }
    }

    private async Task<string> MakeRemoteDirectoryAsync(
        [Description("Absolute path of the remote directory to create (missing parents are created too).")] string path,
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        if (!await ApproveAsync(new ApprovalRequest("make_remote_directory", path), cancellationToken).ConfigureAwait(false))
        {
            return "The user DENIED creating this directory. Do not retry; ask the user how to proceed.";
        }
        try
        {
            // 幂等版:已存在不报错,省得模型先 stat 再建
            await context.RemoteFs.EnsureDirectoryAsync(id, path, cancellationToken).ConfigureAwait(false);
            return $"Directory ready: {path}";
        }
        catch (Exception ex)
        {
            return $"Failed to create directory: {ex.Message}";
        }
    }

    private async Task<string> RenameRemotePathAsync(
        [Description("Current absolute remote path.")] string oldPath,
        [Description("New absolute remote path (this is also how you move something).")] string newPath,
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        // 不给记忆键:每次的来源与去向都不同,"总是允许"在这里等于放弃把关
        if (!await ApproveAsync(new ApprovalRequest("rename_remote_path", $"{oldPath}\n→ {newPath}"), cancellationToken)
                .ConfigureAwait(false))
        {
            return "The user DENIED this rename. Do not retry; ask the user how to proceed.";
        }
        try
        {
            await context.RemoteFs.RenameAsync(id, oldPath, newPath, cancellationToken).ConfigureAwait(false);
            if (FileChangedHandler is not null)
            {
                // 只为文件发事件(目录改名牵动整棵子树);内容不变,改动前后给同一份
                (bool exists, bool isDirectory, string? text, bool? hasBom) =
                    await TryReadRemoteTextForEventAsync(id, newPath, CancellationToken.None).ConfigureAwait(false);
                if (exists && !isDirectory)
                {
                    RaiseFileChanged(new FileChange("rename_remote_path", RemoteLocation(id), newPath,
                        FileChangeKind.Renamed, text, text, oldPath)
                    { BeforeHasBom = hasBom });
                }
            }
            return $"Renamed {oldPath} → {newPath}.";
        }
        catch (Exception ex)
        {
            return $"Failed to rename: {ex.Message}";
        }
    }

    // ---- 传输 ----

    /// <summary>
    /// 把<b>本机</b>的一个文件传到服务器。
    /// </summary>
    /// <remarks>
    /// 这条是为 MCP 工具准备的。MCP 服务器跑在用户自己的机器上,它产出的文件落在本机,
    /// 既不在 SSH 服务器上,也不在终端的当前目录里 —— 用户找不到、模型还常常当成远端路径去汇报。
    /// </remarks>
    private async Task<string> UploadLocalFileAsync(
        [Description("Absolute path of a file on the user's own machine.")] string localPath,
        [Description("Absolute destination path on the SSH server (parent directory must exist).")] string remotePath,
        [Description("Optional session id from list_sessions.")] string? sessionId = null,
        [Description("Allow atomic replacement of an existing destination; default false.")] bool overwrite = false,
        [Description("Optional short wait for a small file, max 2 seconds; large files return immediately.")] int waitSeconds = 0,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null) return error!;
        localPath = (localPath ?? "").Trim();
        remotePath = (remotePath ?? "").Trim();
        if (!Path.IsPathFullyQualified(localPath)) return "local_path must be an absolute path on the user's machine.";
        localPath = Path.GetFullPath(localPath);
        if (!remotePath.StartsWith('/') || remotePath.Contains('\0')) return "remote_path must be an absolute remote path.";
        if (!File.Exists(localPath)) return "No such local file.";
        if (!context.RemoteFs.SupportsTransferOperations)
            return "This host does not support independent upload tasks. No synchronous fallback was attempted.";
        var info = new FileInfo(localPath);
        if (!await ApproveAsync(new ApprovalRequest("upload_local_file",
                $"{localPath}\n→ {remotePath} ({info.Length} bytes, overwrite={overwrite})"), cancellationToken).ConfigureAwait(false))
        {
            return "The user DENIED this upload. Do not retry; ask the user how to proceed.";
        }

        CommandJobRunScope run = CurrentRun;
        string identity = InvocationIdentity.Value ?? Guid.NewGuid().ToString("N");
        string operationId = FileTransferJobRegistry.StableOperationId(run.OwnerId, run.RunId, "upload:" + identity);
        try
        {
            RemoteTransferSnapshot snapshot = await run.Transfers!.StartAsync(id, localPath, remotePath,
                operationId, overwrite, cancellationToken).ConfigureAwait(false);
            if (!snapshot.IsTerminal && info.Length <= 1024 * 1024 && waitSeconds > 0)
            {
                snapshot = await run.Transfers.WaitAsync(snapshot.TransferId,
                    TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0, 2)), cancellationToken).ConfigureAwait(false);
            }

            return FormatTransfer(snapshot);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PluginPermissionDeniedException)
        {
            run.MarkExecutionDenied();
            return "Upload authorization was denied or revoked. No metadata is provided.";
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
        {
            return "Upload was rejected before execution: unsupported operation or invalid input. No fallback was attempted.";
        }
        catch (FileTransferRejectedException ex)
        {
            // 插件自己的拒绝,宿主什么都没收到:结论确定,不标不确定、不停整轮
            return $"Upload was rejected before execution: {ex.Message} Nothing was started; no fallback was attempted.";
        }
        catch (PluginTransferRejectedException ex)
        {
            // 宿主登记之前就明确拒了:同样什么都没开始,不标不确定;条件不变就别紧接着重试
            return $"Upload was rejected by the host before it started: {FileTransferJobRegistry.DescribeHostRejection(ex.Reason)} "
                   + "Nothing was started or written; do not start it again automatically.";
        }
        catch (Exception)
        {
            run.Transfers!._uncertainStart = true;
            return AgentJson.Serialize(new
            {
                operationId,
                state = "Unknown",
                error = "Upload receipt unavailable. Do not automatically start another upload; the remote outcome may be unknown."
            });
        }
    }

    private async Task<string> TransferStatusAsync(
        [Description("The transfer_id returned in this run.")] string transferId,
        CancellationToken cancellationToken = default)
    {
        try { return FormatTransfer(await CurrentRun.Transfers!.ReadAsync(transferId, cancellationToken).ConfigureAwait(false)); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return "Transfer unavailable in this run or current authorization. No metadata is provided."; }
    }

    private async Task<string> TransferWaitAsync(
        [Description("The transfer_id returned in this run.")] string transferId,
        [Description("Local wait in seconds, default 2, max 30; expiry never stops the transfer.")] int waitSeconds = 2,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return FormatTransfer(await CurrentRun.Transfers!.WaitAsync(transferId,
            TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0, 30)), cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return "Transfer unavailable in this run or current authorization. No metadata is provided."; }
    }

    private async Task<string> TransferCancelAsync(
        [Description("The transfer_id returned in this run.")] string transferId,
        [Description("Expected execution generation from the snapshot; must be positive.")] long expectedGeneration,
        CancellationToken cancellationToken = default)
    {
        try
        {
            bool autoApprove = TransferApprovalContext == RemoteTransferApprovalContext.ExternalMcp
                && (AutoApproveUploads || AutoApproveDownloads)
                && AutoApprovesTransfer(CurrentRun.Transfers!.GetDirection(transferId));
            if (!autoApprove && !await ApproveAsync(new ApprovalRequest("transfer_cancel",
                $"Cancel transfer {transferId}, generation={expectedGeneration}"), cancellationToken).ConfigureAwait(false))
            {
                return "The user DENIED cancelling this transfer. Do not retry.";
            }

            await CurrentRun.Transfers!.CancelAsync(transferId, expectedGeneration, cancellationToken).ConfigureAwait(false);
            return AgentJson.Serialize(new
            {
                transfer_id = transferId,
                cancellationRequested = true,
                remoteStopConfirmed = false
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return "Cancellation unavailable: invalid ownership, authorization or execution generation."; }
    }

    private async Task<string> TransferResumeAsync(
        [Description("The transfer_id returned in this run.")] string transferId,
        [Description("Expected stopped generation from the snapshot.")] long expectedGeneration,
        [Description("Explicit current target session id; host must verify server, account and namespace identity.")] string sessionId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // 只看一眼,不消费终态:没续上(不可恢复、审批被拒、会话不对)时模型只拿到一句文字,
            // 那份终态还得照常由完成通知交给它;续上了则由 ResumeAsync 换代重新计。
            RemoteTransferSnapshot prior = await CurrentRun.Transfers!.PeekAsync(transferId, cancellationToken).ConfigureAwait(false);
            if (!prior.CanResume) return "The host has not confirmed this transfer is safely resumable. Do not restart it automatically.";
            (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (id is null) return error!;
            if (!await ApproveAsync(new ApprovalRequest("transfer_resume",
                $"{prior.LocalPath}\n→ {prior.RemotePath} (generation={expectedGeneration}, target={id})"), cancellationToken).ConfigureAwait(false))
            {
                return "The user DENIED this resume. Do not retry.";
            }

            string identity = InvocationIdentity.Value ?? Guid.NewGuid().ToString("N");
            string operationId = FileTransferJobRegistry.StableOperationId(CurrentRun.OwnerId, CurrentRun.RunId, "resume:" + identity);
            return FormatTransfer(await CurrentRun.Transfers.ResumeAsync(transferId, new RemoteTransferResumeOptions
            { OperationId = operationId, ExpectedGeneration = expectedGeneration, TargetSessionId = id }, cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return "Transfer resume unavailable. No new upload or fallback was attempted."; }
    }

    /// <summary>用于工具卡关联与模型读取的结构化回执；字节满格不代表成功。</summary>
    public static string FormatTransfer(RemoteTransferSnapshot snapshot) => AgentJson.Serialize(new
    {
        transfer_id = snapshot.TransferId,
        transferId = snapshot.TransferId,
        direction = snapshot.Direction.ToString(),
        phase = snapshot.Phase.ToString(),
        state = snapshot.State.ToString(),
        stillRunning = !snapshot.IsTerminal,
        generation = snapshot.Generation,
        sequence = snapshot.Sequence,
        transferredBytes = snapshot.TransferredBytes,
        totalBytes = snapshot.TotalBytes,
        speedBytesPerSecond = snapshot.SpeedBytesPerSecond,
        etaSeconds = snapshot.EstimatedTimeRemaining?.TotalSeconds,
        canResume = snapshot.CanResume,
        remoteStopConfirmed = snapshot.RemoteStopConfirmed,
        cancellationRequested = snapshot.CancellationRequested,
        snapshot
    });

    /// <summary>
    /// 把服务器上的文件拉到<b>本机</b> —— <c>upload_local_file</c> 的反向。
    /// </summary>
    /// <remarks>
    /// 没有它,本地 MCP 工具就够不着远端的任何东西(日志、配置、导出的数据),
    /// 整条"远端取数 → 本地加工"的链路是断的。
    /// <para>
    /// 不指定本机路径时落到插件私有数据目录下的 <c>downloads/</c>:随插件卸载一并清除,
    /// 也不必让模型去猜用户机器上哪个目录可写。
    /// </para>
    /// </remarks>
    private async Task<string> DownloadRemoteFileAsync(
        [Description("Absolute path of the file on the SSH server.")] string remotePath,
        [Description("Optional absolute destination on the user's machine. Omit it to save into the plugin's downloads folder.")] string? localPath = null,
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        [Description("Explicitly replace an existing local target; defaults to false.")] bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        remotePath = (remotePath ?? "").Trim();
        if (remotePath.Length == 0)
        {
            return "remote_path must not be empty.";
        }
        // 做不了就别去惊动用户:审批卡点了"允许"之后才说宿主不支持,等于白问一次。
        if (!context.RemoteFs.SupportsTransferOperations || !context.RemoteFs.SupportsDownloadOperations)
        {
            return "This host does not support independent download tasks. No synchronous fallback was attempted.";
        }
        string target;
        if (string.IsNullOrWhiteSpace(localPath))
        {
            string folder = Path.Combine(context.DataDirectory, DownloadFolder);
            string name = Path.GetFileName(remotePath.TrimEnd('/'));
            target = Path.Combine(folder, name);
            // 文件名来自服务器,不可信;拼出来的落点也必须仍在下载目录里(与 send_file 同一把尺)
            if (!IsPlainFileName(name) || !IsSendable(target))
            {
                return "Refused: the remote file name cannot be used as a file name in the downloads folder (it is "
                       + "drive-qualified, contains ':' or invalid characters, is a reserved device name, or ends with a dot or space). "
                       + "Copy the file to a plain name on the server first, or pass an explicit local_path.";
            }
            // 宿主只钉住已存在的父目录链,不替插件建目录;这是插件私有目录,建它碰不到用户的任何东西
            Directory.CreateDirectory(folder);
        }
        else if (!Path.IsPathFullyQualified(localPath.Trim()))
        {
            // 与 upload_local_file 同一把尺。Windows 上 C:foo(C 盘的当前目录)与 \tmp\x(当前盘的根)
            // 都算 rooted,宿主会按自己进程的当前目录补全 —— 落点就不是审批卡上写的那个。
            return "local_path must be an absolute path on the user's machine (or omit it).";
        }
        else
        {
            // 审批之前先规范化(折平 ..):审批卡、宿主确认框与真正落盘的是同一个全路径
            target = Path.GetFullPath(localPath.Trim());
        }
        RemoteFileEntry? entry;
        try
        {
            entry = await context.RemoteFs.StatAsync(id, remotePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return $"Failed to download: {ex.Message}";
        }
        if (entry is null)
        {
            return $"No such remote file: {remotePath}";
        }
        if (entry.IsDirectory)
        {
            return $"{remotePath} is a directory; archive it first (tar) and download the archive.";
        }
        // 覆盖意图必须显式传入;MCP 可由用户单独开启下载自动批准。
        if (!await ApproveAsync(new ApprovalRequest("download_remote_file", $"{remotePath}\n→ {target}  ({entry.Size} bytes, overwrite={overwrite})"),
                cancellationToken).ConfigureAwait(false))
        {
            return "The user DENIED this download. Do not retry; ask the user how to proceed.";
        }
        CommandJobRunScope run = CurrentRun;
        string identity = InvocationIdentity.Value ?? Guid.NewGuid().ToString("N");
        string operationId = FileTransferJobRegistry.StableOperationId(run.OwnerId, run.RunId, "download:" + identity);
        // 与 upload_local_file 同一套收尾:已受理的启动在后台继续,等回执时出的错不等于"下载失败"。
        try
        {
            RemoteTransferSnapshot snapshot = await run.Transfers!.StartDownloadAsync(id, remotePath, target,
                operationId, overwrite, cancellationToken).ConfigureAwait(false);
            return FormatTransfer(snapshot);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PluginPermissionDeniedException)
        {
            run.MarkExecutionDenied();
            return "Download authorization was denied or revoked. No metadata is provided.";
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
        {
            return "Download was rejected before execution: unsupported operation or invalid input. No fallback was attempted.";
        }
        catch (FileTransferRejectedException ex)
        {
            return $"Download was rejected before execution: {ex.Message} Nothing was started; no fallback was attempted.";
        }
        catch (PluginTransferRejectedException ex)
        {
            return $"Download was rejected by the host before it started: {FileTransferJobRegistry.DescribeHostRejection(ex.Reason)} "
                   + "Nothing was started or written; do not start it again automatically.";
        }
        catch (Exception)
        {
            run.Transfers!._uncertainStart = true;
            return AgentJson.Serialize(new
            {
                operationId,
                state = "Unknown",
                error = "Download receipt unavailable. Do not automatically start another download; the remote outcome may be unknown."
            });
        }
    }

    /// <summary>Windows 保留的设备名:带不带扩展名都指向设备,而不是文件(<c>NUL.txt</c> 就是 <c>NUL</c>)。</summary>
    private static readonly HashSet<string> ReservedDeviceNames =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³"
    ];

    /// <summary>服务器给的文件名能不能原样当本机文件名,落进下载目录。</summary>
    /// <remarks>
    /// 名字来自服务器,不可信。<c>C:x</c> 在 Windows 上是"C 盘当前目录下的 x",
    /// <see cref="Path.Combine(string, string)" /> 遇到它会整个丢掉下载目录;带冒号的还可能是备用数据流;
    /// <c>NUL</c>、<c>COM1.txt</c> 指的是设备;结尾的点和空格会被 Windows 悄悄削掉,落盘的就不是审批卡上那个名字。
    /// 这些在任何平台上一律拒绝:下载目录只收普通文件名,别的请模型换个落点。
    /// </remarks>
    private static bool IsPlainFileName(string name)
    {
        if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') || name.Contains(':')
            || Path.IsPathRooted(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }
        // 设备名看第一个点之前的那一段,去掉尾随空格(nul.tar.gz、"COM1 .txt" 一样是设备)
        return !ReservedDeviceNames.Contains(name.Split('.')[0].TrimEnd(' '));
    }

    private async Task<string> WriteTerminalAsync(
        [Description("Text to type into the terminal. Include a trailing \\n to execute it as a command.")] string text,
        [Description("Optional session id from list_sessions; omit to use the session selected in the panel.")] string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        (string? id, string? error) = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (id is null)
        {
            return error!;
        }
        // 同样不给记忆键:往用户眼前的终端里敲字,每次都该问
        if (!await ApproveAsync(new ApprovalRequest("write_terminal", text), cancellationToken).ConfigureAwait(false))
        {
            return "The user DENIED typing into the terminal. Do not retry; ask the user how to proceed.";
        }
        try
        {
            await context.Terminal.WriteAsync(id, text, cancellationToken).ConfigureAwait(false);
            return "Text was typed into the terminal.";
        }
        catch (PluginPermissionDeniedException)
        {
            return "The host denied terminal write permission. Do not retry.";
        }
        catch (Exception ex)
        {
            return $"Failed to write terminal: {ex.Message}";
        }
    }

    // ---- 网络检索 ----

    /// <summary>按当前设置现造一套检索件。</summary>
    /// <remarks>
    /// 每次调用都新建:<see cref="WebAccess" /> 本身没有状态(HttpClient 与页面缓存都是静态的),
    /// 而设置随时可能在设置窗口里被改掉 —— 缓存一个实例只会让改完的设置这一轮不生效。
    /// </remarks>
    private (WebAccess Access, WebSearchOptions Options) Web()
    {
        WebSearchOptions options = WebSearch;
        options.Clamp();
        return (new WebAccess(options), options);
    }

    private async Task<string> WebSearchAsync(
        [Description("The search query. Plain keywords work best — write it the way you would type it into a search engine.")] string query,
        [Description("How many results to return. 0 (the default) uses the user's configured count; maximum 20.")] int count = 0,
        CancellationToken cancellationToken = default)
    {
        (WebAccess access, WebSearchOptions options) = Web();
        var engine = new WebSearchEngine(access, options);
        (bool ok, IReadOnlyList<SearchHit> hits, string note) = await engine
            .SearchAsync(query ?? "", count > 0 ? count : options.MaxResults, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            return $"Search failed: {note}";
        }
        if (hits.Count == 0)
        {
            return note.Length > 0
                ? $"No results for '{query}'. {note}"
                : $"No results for '{query}'. Try different keywords.";
        }
        var sb = new StringBuilder();
        sb.Append("Results for '").Append(query).Append("':").Append('\n');
        int n = 0;
        foreach (SearchHit hit in hits)
        {
            sb.Append('\n').Append(++n).Append(". ").Append(hit.Title).Append('\n');
            sb.Append("   ").Append(hit.Url).Append('\n');
            if (hit.Snippet.Length > 0)
            {
                sb.Append("   ").Append(Clip(hit.Snippet, 400)).Append('\n');
            }
        }
        sb.Append('\n').Append("Snippets are not the page. Read the promising ones with web_fetch(url) before answering.");
        return sb.ToString();
    }

    private async Task<string> WebFetchAsync(
        [Description("Absolute http(s) URL of the page to read.")] string url,
        CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out Uri? target))
        {
            return $"'{url}' is not an absolute URL — pass a full http(s) address (web_search results already are).";
        }
        (WebAccess access, _) = Web();
        FetchResult result = await access.FetchAsync(target, cancellationToken).ConfigureAwait(false);
        // 失败时 Body 里装的就是给模型看的说明(跳转去了哪、为什么被拦),照原样回
        if (!result.Ok || result.FinalUrl == target)
        {
            return result.Body;
        }
        return $"[followed a same-host redirect to {result.FinalUrl}]\n\n{result.Body}";
    }

    /// <summary>长文本截断,尾部补省略号。</summary>
    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    // ---- 公共零件 ----

    private const string NoSessionMessage =
        "No SSH session is selected/connected. Ask the user to connect and select a session in the AI panel first, "
        + "or pass an explicit session_id from list_sessions.";

    /// <summary>
    /// "一台都没有"时给模型的话。
    /// </summary>
    /// <remarks>
    /// 能开会话的时候要把那条路指出来 —— 这正是从前"值班的人昨晚关了那个标签页,
    /// 机器人只能回一句你先去连一台"的出口。但计划模式下 <c>open_session</c> 压根没注册,
    /// 那时提它只会让模型去调一个不存在的工具,然后把这次失败当成自己的问题。
    /// </remarks>
    private string NoSession =>
        _mode != ChatMode.Plan && !DisabledTools.Contains("open_session")
            ? NoSessionMessage
              + " If the machine is saved in VelaShell but not connected, call list_saved_sessions and then open_session "
              + "(the user will be asked to confirm) instead of telling the user to go and connect it themselves."
            : NoSessionMessage;

    /// <summary>
    /// 目标在 <see cref="Scope" /> 之外时给模型的话。
    /// </summary>
    /// <remarks>
    /// <b>刻意不说范围外有什么。</b>一句"这台不在范围内,范围内的是 A、B、C"会把拒绝消息本身
    /// 变成一个枚举接口 —— 试一个 id 就能问出一份清单。说清"越界了、别换个 id 再试、
    /// 去告诉用户",够模型正确收场,也够用户知道该去哪儿改。
    /// </remarks>
    private const string OutOfScope =
        "That machine is outside the scope this conversation is authorized for. "
        + "Do NOT retry with a different session id. Tell the user which machine you needed and that "
        + "the authorization for this conversation would have to be widened in VelaShell's collaboration settings.";

    /// <summary>范围内一台都没有时的说法(与"用户一台都没连"要分开,否则用户会去连一台然后发现还是不行)。</summary>
    private const string OutOfScopeEmpty =
        "No machines are within the scope this conversation is authorized for. "
        + "Tell the user: the authorization for this conversation would have to be widened in "
        + "VelaShell's collaboration settings.";

    /// <summary>
    /// 解出这次调用该落在哪个会话上:显式传了就用那个(先核实存在),否则用界面上选中的那个,
    /// 再没有就用本轮 <c>open_session</c> 自己开出来的那条。
    /// </summary>
    /// <remarks>
    /// 认不出来的 id <b>当场给出可操作的回答</b>而不是让 SDK 抛一个
    /// <c>PluginSessionNotFoundException</c> —— 模型看到"去 list_sessions 拿 id"会自己纠正,
    /// 看到一个异常堆栈则往往就地放弃。
    /// <para>
    /// 兜底那一档的位置是刻意的:排在选中项<b>之后</b>。理由见 <see cref="_openedSessionId" />。
    /// </para>
    /// <para>
    /// <b>三条路都要过 <see cref="Scope" /> 那一关</b>,包括默认目标 —— 不只是显式传进来的 id。
    /// 默认目标来自 IM 里的 <c>/use</c> 或 MCP 的 <c>use_session</c>,它们各自也在挡范围;
    /// 但用户可能在授权之后把那台机器移出了分组,而绑定还留着。闸口只有一个才守得住。
    /// </para>
    /// </remarks>
    private async Task<(string? Id, string? Error)> ResolveAsync(string? sessionId, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            string wanted = sessionId.Trim();
            SessionInfo? info = await context.Sessions.GetAsync(wanted, cancellationToken).ConfigureAwait(false);
            if (info is null)
            {
                return (null, $"No such session: {wanted}. Call list_sessions to see the available ids.");
            }
            return await AllowedAsync(info, cancellationToken).ConfigureAwait(false)
                ? (info.SessionId, null)
                : (null, OutOfScope);
        }
        if (SessionIdProvider?.Invoke() is { } current)
        {
            SessionInfo? bound = await context.Sessions.GetAsync(current, cancellationToken).ConfigureAwait(false);
            if (bound is not null && !await AllowedAsync(bound, cancellationToken).ConfigureAwait(false))
            {
                return (null, OutOfScope);
            }
            return (current, null);
        }
        // 自己开的那条:用户手动关掉之后就不该再往它上面发东西,所以每次都核实一下还在不在。
        if (UseOpenedSessionAsDefault && _openedSessionId is { } opened)
        {
            if (await context.Sessions.GetAsync(opened, cancellationToken).ConfigureAwait(false) is { } live)
            {
                return await AllowedAsync(live, cancellationToken).ConfigureAwait(false)
                    ? (live.SessionId, null)
                    : (null, OutOfScope);
            }
            _openedSessionId = null;
        }
        return (null, NoSession);
    }

    /// <summary>过 <see cref="Scope" /> 那一关;没有范围时一律放行。</summary>
    private Task<bool> AllowedAsync(SessionInfo session, CancellationToken cancellationToken)
        => Scope is { } scope ? scope.AllowsLiveAsync(session, cancellationToken) : Task.FromResult(true);

    /// <summary>按范围筛活会话(没有范围时原样返回,不多跑一趟)。</summary>
    private async Task<IReadOnlyList<SessionInfo>> InScopeAsync(
        IReadOnlyList<SessionInfo> sessions, CancellationToken cancellationToken)
    {
        if (Scope is not { } scope)
        {
            return sessions;
        }
        var kept = new List<SessionInfo>();
        foreach (SessionInfo session in sessions)
        {
            if (await scope.AllowsLiveAsync(session, cancellationToken).ConfigureAwait(false))
            {
                kept.Add(session);
            }
        }
        return kept;
    }

    /// <summary>按范围筛已保存配置。</summary>
    private async Task<IReadOnlyList<SavedSessionInfo>> InScopeAsync(
        IReadOnlyList<SavedSessionInfo> saved, CancellationToken cancellationToken)
    {
        if (Scope is not { } scope)
        {
            return saved;
        }
        var kept = new List<SavedSessionInfo>();
        foreach (SavedSessionInfo candidate in saved)
        {
            if (await scope.AllowsSavedAsync(candidate, cancellationToken).ConfigureAwait(false))
            {
                kept.Add(candidate);
            }
        }
        return kept;
    }

    private static string Describe(RemoteFileEntry entry) => AgentJson.Serialize(new
    {
        name = entry.Name,
        path = entry.FullPath,
        type = entry.IsDirectory ? "dir" : "file",
        size = entry.Size,
        modified = entry.LastModified.ToString("u"),
        permissions = entry.Permissions
    });

    /// <summary>数一段文本在另一段里出现几次(不重叠)。</summary>
    internal static int CountOccurrences(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle))
        {
            return 0;
        }
        int count = 0;
        int index = haystack.IndexOf(needle, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = haystack.IndexOf(needle, index + needle.Length, StringComparison.Ordinal);
        }
        return count;
    }

    /// <summary>审批摘要里的片段截断:够看清改了什么,又不至于把弹窗撑爆。</summary>
    private static string Clip(string text) => text.Length <= 300 ? text : text[..300] + "…";

    private async Task<bool> ApproveAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        if (_parentToolbox is { } parent)
        {
            CommandJobRunScope? previous = parent._invocationScope.Value;
            parent._invocationScope.Value = CurrentRun;
            // 等用户点头的时间不计入子任务的执行期限;审批卡标明是哪个子任务要的
            using IDisposable? suspended = SubagentOrchestrator.SuspendCurrentTimeout(SubagentOrchestrator.WaitingForApproval);
            try
            {
                return await parent.ApproveAsync(
                    request with { Origin = request.Origin ?? SubagentOrchestrator.CurrentLabel },
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                parent._invocationScope.Value = previous;
            }
        }
        if (PolicyGate is { } policy)
        {
            AgentPolicyDecision preflight = policy.Preflight(new AgentPolicyRequest(
                request.Kind, request.Detail, AgentSideEffect.Possible, isKnownSafe: false,
                request.RepeatKey, request.Origin));
            if (preflight.Kind is AgentPolicyDecisionKind.ExecutionDenied or AgentPolicyDecisionKind.UnknownOutcome)
            {
                return false;
            }
        }
        if ((request.Kind is "upload_local_file" or "transfer_resume" && AutoApprovesTransfer(RemoteTransferDirection.Upload))
            || (request.Kind == "download_remote_file" && AutoApprovesTransfer(RemoteTransferDirection.Download)))
        {
            return true;
        }
        if (Approval == ApprovalMode.Bypass)
        {
            return true;
        }
        // 提权的人工确认整个交给宿主(见 ElevationConfirmedByHost):宿主的 root 确认框照弹,一关不少
        if (ElevationConfirmedByHost && request.Kind == "run_command_elevated")
        {
            return true;
        }
        // 只读放行:仅对"确定无副作用"的命令生效,写文件/敲终端一律照问(见 ReadOnlyCommand)
        if (Approval == ApprovalMode.ReadOnlyAuto
            && request.Kind == "run_command"
            && ReadOnlyCommand.IsSafe(request.Detail))
        {
            return true;
        }
        if (ApprovalHandler is not { } handler)
        {
            CurrentRun.MarkExecutionDenied();
            return false;
        }
        // 用户点了停止时,不再傻等审批;明确拒绝也成为本轮后续工具的停止边界。
        bool approved = await handler(request).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!approved) CurrentRun.MarkExecutionDenied();
        return approved;
    }

    /// <summary>
    /// 计划级确认(团队开跑前):与 <see cref="ApproveAsync" /> 同一个审批处理器、同一张审批卡,但<b>拒绝不是本轮的停止边界</b> ——
    /// 用户拒绝的是这个团队计划,不是整件事,主模型得能改成自己做或先问用户。
    /// 「全部自动」直接放行;没有审批通道(无界面入口)时也放行:计划本身不动任何东西,成员每个有副作用的动作照旧逐个审批。
    /// </summary>
    internal async Task<bool> ConfirmPlanAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        if (_parentToolbox is { } parent)
        {
            return await parent.ConfirmPlanAsync(request, cancellationToken).ConfigureAwait(false);
        }
        if (Approval == ApprovalMode.Bypass || ApprovalHandler is not { } handler)
        {
            return true;
        }
        return await handler(request).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>命令的第一个词(去掉前导的 sudo,否则所有命令的记忆键都是 sudo)。</summary>
    private static string FirstWord(string command)
    {
        string[] parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return "";
        }
        return parts[0] == "sudo" && parts.Length > 1 ? $"sudo {parts[1]}" : parts[0];
    }
}
