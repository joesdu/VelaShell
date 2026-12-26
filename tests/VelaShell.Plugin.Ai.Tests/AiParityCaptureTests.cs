using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Desktop;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Rendering.Impeller;
using WowUI.Rendering.Web;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>
/// 仅在设置环境变量 <c>VELASHELL_PARITY_AI_DIR</c> 时执行的 AI 插件全量视图实机 Vulkan GPU 截帧巡检。
/// 只复绘提交给 GPU 的应用绘图指令，不截屏，避免录入其他窗口内容。
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Plugins")]
public sealed class AiParityCaptureTests
{
    [STATestMethod]
    public void CaptureAiPluginNativeFrames()
    {
        string? directory = Environment.GetEnvironmentVariable("VELASHELL_PARITY_AI_DIR");
        if (string.IsNullOrWhiteSpace(directory) || !OperatingSystem.IsWindows() || !Environment.UserInteractive)
        {
            Assert.Inconclusive("Set VELASHELL_PARITY_AI_DIR on an interactive Windows desktop with Vulkan.");
            return;
        }
        Directory.CreateDirectory(directory);
        CultureInfo prevCulture = CultureInfo.CurrentCulture;
        CultureInfo prevUi = CultureInfo.CurrentUICulture;
        SynchronizationContext? prevSync = SynchronizationContext.Current;
        IUiDispatcher? prevDispatcher = UiThreadDispatcher.Current;
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();

        var arcTheme = new ArcThemeConfig
        {
            Appearance = ArcAppearance.Dark,
            Density = ArcDensity.Compact,
            CornerStyle = ArcCornerStyle.AntD,
            FontSize = 13f,
            CustomAccentSeed = ColorRgba.FromHex("#9D7CD8")
        };
        var globalPatch = new ArcGlobalTokenPatch
        {
            TypeXS = 11f,
            TypeSM = 12f,
            TypeBase = 13f,
            TypeLG = 15f,
            TypeXL = 18f,
            Type2XL = 20f
        };

        var builder = WowUIDesktopApplication.CreateSlimBuilder([]);
        builder.Window.Title = "VelaShell AI Parity";
        builder.Window.Width = 960;
        builder.Window.Height = 680;
        builder.Window.ChromeMode = WindowChromeMode.Borderless;
        builder.Window.EnableInputRouting = false;
        builder.Services.AddSingleton(scheduler);
        builder.UseArcDesign(o => o.Theme = arcTheme);

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            using var app = builder.Build();
            using var session = app.CreateSession();
            var window = (Win32NativeWindow)session.Window;
            var arc = app.Services.GetRequiredService<ArcConfigProvider>();
            arc.UpdateTheme(arcTheme, globalPatch);
            UiThreadDispatcher.Current = session.Dispatcher;

            // 与宿主 VelaThemeState.Attach 保持一致的兼容兜底表（对应 joesdu/wow-ui#20/#21/#22/#23）。
            var compat = new StyleSheetBuilder(scopeId: 0);
            compat.Rule(".arc-segmented .arc-segmented-label").WhiteSpaceNoWrap();
            compat.Rule(".arc-segmented-block .arc-segmented-label").FlexGrow(1f).TextAlign(CssTextAlign.Center).TextOverflowEllipsis();
            compat.Rule(".arc-metric-top .arc-metric-label").FlexGrow(1f).WhiteSpaceNoWrap().TextOverflowEllipsis();
            compat.Rule(".arc-diff .arc-diff-span").WhiteSpaceNoWrap();
            compat.Rule("div.arc-slider").Padding(4f, 8f);
            StyleResolver.AddGlobalStyleSheet(session.Arena, compat.Build());

            window.Show();
            if (window.ScaleFactor != 1f) Assert.IsTrue(window.SimulateDpiChange(96));

            using var raster = new SkiaWasmRenderBackend(builder.Window.Fonts);
            int curW = 960;
            int curH = 680;
            void Resize(int w, int h)
            {
                if (curW == w && curH == h) return;
                curW = w;
                curH = h;
                Assert.IsTrue(window.SetClientSize(w, h));
                raster.OnSurfaceChanged(w, h, 1f);
            }
            Assert.IsTrue(window.SetClientSize(curW, curH));
            raster.OnSurfaceChanged(curW, curH, 1f);
            session.ApplyTheme();

            void Pump()
            {
                session.Window.PollEvents();
                ((UiDispatcher)session.Dispatcher).DrainPending();
                session.Scheduler.FlushFrame();
                session.Arena.MarkDirty(session.Context.Root, DirtyFlags.Layout | DirtyFlags.Paint);
                session.Pipeline.RequestFrame();
                session.RenderFrame(16.0);
            }

            void Save(string name)
            {
                var gpu = (ImpellerRenderBackend)session.Backend;
                for (int i = 0; i < 12; i++) Pump();
                gpu.Flush();
                var commands = new DisplayList();
                gpu.RasterFrameExecuting += commands.CopyFrom;
                try { Pump(); gpu.Flush(); }
                finally { gpu.RasterFrameExecuting -= commands.CopyFrom; }
                raster.SubmitFrame(commands, curW, curH, 1f);
                Assert.IsTrue(raster.SaveSnapshotPng(Path.Combine(directory, $"{name}.png")));
            }

            void CaptureView(string name, int w, int h, ArcComponentBase view, Action? afterMount = null)
            {
                Resize(w, h);
                view.Mount(session.Arena, session.Context.Root);
                try
                {
                    ((IArcThemedComponent)view).ApplyTheme(session.Arena, arc);
                    afterMount?.Invoke();
                    Save(name);
                }
                finally
                {
                    view.Unmount(session.Arena);
                    ((UiDispatcher)session.Dispatcher).DrainPending();
                }
            }

            using var context = new TestPluginContext();
            var loc = new Loc("zh-Hans");
            var store = new AiSettingsStore(context);
            AiProvider openai = ProviderCatalog.Find("openai")!.CreateProvider();
            AiProvider custom = ProviderCatalog.Find("custom-openai")!.CreateProvider();
            custom.Name = "magpie-sub2api";
            custom.BaseUrl = "https://relay.example.com/v1";
            custom.DefaultProtocol = ChatProtocol.OpenAiResponses;
            custom.Models =
            [
                new AiModelConfig { Name = "gpt-6.3-astra", Model = "gpt-6.3-astra" },
                new AiModelConfig { Name = "claude-sonnet-4", Model = "claude-sonnet-4" }
            ];
            var settings = new AiSettings
            {
                Providers = [custom, openai],
                ActiveModelId = custom.Models[0].Id,
                McpServers =
                [
                    new McpServerConfig
                    {
                        Name = "github-mcp",
                        Transport = McpTransportType.Stdio,
                        Command = "npx",
                        Arguments = "-y @modelcontextprotocol/server-github",
                        Enabled = true
                    }
                ]
            };
            store.SaveAsync(settings).GetAwaiter().GetResult();

            // 1. ChatPanelView: 空态欢迎页（460x840 侧栏实机宽度）
            var emptyChat = new ChatPanelView(context, store);
            CaptureView("01-ai-chat-empty", 460, 840, emptyChat);
            emptyChat.DetachAsync().GetAwaiter().GetResult();

            // 2. ChatPanelView: 丰富对话态（用户 Markdown + 助手折叠/展开工具组 + 行内代码 + 列表 + 代码块 + 建议芯片）
            var richChat = new ChatPanelView(context, store);
            var userMsg = new ChatPanelView.MessageItem
            {
                Id = "user-1",
                IsUser = true,
                Author = "你",
                Content = "帮我检查 `/etc/systemd/system/polardbx.service` 为什么启动返回 `203/EXEC`，配置如下：\n\n```ini\n[Service]\nExecStart=/opt/polardbx_engine/bin/mysqld_safe --defaults-file=/etc/my.cnf\n```\n\n检查完直接修复并验证端口 `4886`。"
            };
            var tool1 = new ChatPanelView.ToolCallItem
            {
                Id = "tc-1",
                Name = "run_command",
                Arguments = "{\"command\":\"file /opt/polardbx_engine/bin/mysqld_safe\"}",
                Result = "/opt/polardbx_engine/bin/mysqld_safe: POSIX shell script, ASCII text executable",
                Status = ArcAgentStepStatus.Done,
                DurationMs = 320
            };
            var tool2 = new ChatPanelView.ToolCallItem
            {
                Id = "tc-2",
                Name = "patch_remote_file",
                Arguments = "{\"path\":\"/etc/systemd/system/polardbx.service\",\"old\":\"ExecStart=/opt/...\",\"new\":\"ExecStart=/bin/sh -c ...\"}",
                Result = "Patched 2 lines successfully.",
                Status = ArcAgentStepStatus.Done,
                DurationMs = 640,
                Expanded = true
            };
            var tool3 = new ChatPanelView.ToolCallItem
            {
                Id = "tc-3",
                Name = "run_command",
                Arguments = "{\"command\":\"systemctl daemon-reload && systemctl restart polardbx.service\"}",
                Result = "Active: active (running)\nmysqld is alive",
                Status = ArcAgentStepStatus.Done,
                DurationMs = 1120
            };
            var assistantMsg = new ChatPanelView.MessageItem
            {
                Id = "asst-1",
                IsUser = false,
                Author = "VelaShell Copilot",
                ProviderHint = "magpie-sub2api · gpt-6.3-astra",
                ModeHint = loc["ModeAgent"],
                StatusHint = loc["AgentCompleted"],
                Content = "已定位根因并完成修复：\n\n- `mysqld_safe` 是 Shell 脚本，直接 `execve` 返回 `203/EXEC`\n- 已改为通过 `/bin/sh -c` 启动并重载 `systemd`\n- 端口 `4886` 当前处于 `active/running` 状态\n\n```bash\nsystemctl status polardbx.service --no-pager\nss -tlnp | grep 4886\n```"
            };
            assistantMsg.Steps.Add(new ChatPanelView.ResponseStep(tool1.Id, tool1));
            assistantMsg.Steps.Add(new ChatPanelView.ResponseStep(tool2.Id, tool2));
            assistantMsg.Steps.Add(new ChatPanelView.ResponseStep(tool3.Id, tool3));

            richChat.ActiveConversation.Messages.Add(userMsg);
            richChat.ActiveConversation.Messages.Add(assistantMsg);
            richChat.ActiveConversation.RuntimeStatus = loc["AgentCompleted"];
            richChat.ActiveConversation.RuntimeToolCalls = 3;
            richChat.ActiveConversation.RuntimeSuccessfulToolCalls = 3;
            richChat.ActiveConversation.RuntimeElapsed = TimeSpan.FromSeconds(12.4);
            richChat.ActiveConversation.FollowUpSuggestions.Add("如何确认重启后服务自动拉起？");
            richChat.ActiveConversation.FollowUpSuggestions.Add("检查慢查询日志配置");

            CaptureView("02-ai-chat-conversation", 460, 840, richChat);

            // 3. ChatPanelView: 历史会话抽屉打开态
            CaptureView("03-ai-chat-history", 460, 840, richChat, () =>
            {
                richChat.ToggleHistory();
                Pump();
            });
            richChat.DetachAsync().GetAwaiter().GetResult();

            // 4. ConfirmOverlay: 危险操作确认浮层
            var confirm = new ConfirmOverlay();
            CaptureView("04-ai-confirm-overlay", 520, 320, confirm, () =>
            {
                _ = confirm.AskAsync("删除服务提供商？", "将移除 magpie-sub2api 及其下 2 个模型配置，本地密钥也会一并清除。", "确认删除", "取消");
                Pump();
            });

            // 5 & 6. UsageDetailView & ContextDetailView
            var breakdown = new ContextBreakdown(
                System: 2400,
                Summary: 850,
                BuiltinTools: [new ContextEntry("run_command", 1450), new ContextEntry("patch_remote_file", 980)],
                McpServers: [new McpServerShare("github-mcp", [new ContextEntry("list_issues", 920), new ContextEntry("create_issue", 640)], Calls: 2)],
                Parts: new Dictionary<ContextPart, int>
                {
                    [ContextPart.ToolResult] = 14_200,
                    [ContextPart.User] = 3_600,
                    [ContextPart.Assistant] = 5_800,
                    [ContextPart.ToolCall] = 2_100
                },
                MessageCount: 14,
                Largest:
                [
                    new ContextLargeItem(ContextPart.ToolResult, "run_command", 6_400),
                    new ContextLargeItem(ContextPart.Assistant, "排查报告", 2_850)
                ]);
            var figures = new UsageFigures(
                Streaming: false, ContextTokens: 32_940, Window: 128_000, WindowWarning: "",
                LastInput: 32_940, LastCacheRead: 26_100, LastCacheWrite: 2_400,
                TotalInput: 98_400, TotalOutput: 11_200, TotalReasoning: 2_600, TotalCacheRead: 76_800, TotalCacheWrite: 4_800,
                Dropped: 0, Cost: 0.24, MaxOutput: 16_384, ReportsCacheWrites: true,
                Breakdown: breakdown, CompactAt: 96_000, CompactionEnabled: true, Model: "gpt-6.3-astra");

            var usageView = new UsageDetailView(loc);
            CaptureView("05-ai-usage-detail", 340, 440, usageView, () =>
            {
                usageView.Update(figures, "上下文 26% · 缓存 79%");
                Pump();
            });

            var ctxView = new ContextDetailView(loc);
            CaptureView("06-ai-context-detail", 680, 580, ctxView, () =>
            {
                ctxView.Update(figures);
                Pump();
            });

            // 7 & 8. SettingsView (Provider 详情 & Model 详情)
            var aiSettingsView = new SettingsView(context, store, settings, loc, () => { });
            CaptureView("07-ai-settings-provider", 960, 680, aiSettingsView, () =>
            {
                aiSettingsView.SelectNav("provider:" + custom.Id);
                Pump();
            });
            CaptureView("08-ai-settings-model", 960, 680, aiSettingsView, () =>
            {
                aiSettingsView.SelectNav("model:" + custom.Models[0].Id);
                Pump();
            });

            // 9. ProviderSetupView
            var setupView = new ProviderSetupView(context, store, settings, loc);
            CaptureView("09-ai-provider-setup", 880, 640, setupView, () =>
            {
                setupView.SelectCatalog("custom-openai");
                Pump();
            });

            // 10. GlobalSettingsView
            var globalView = new GlobalSettingsView(context, store, settings, loc, s => store.SaveAsync(s), _ => { });
            CaptureView("10-ai-global-settings", 860, 680, globalView);

            // 11. McpServersView
            var mcpView = new McpServersView(context, settings, loc, () => store.SaveAsync(settings));
            CaptureView("11-ai-mcp-servers", 880, 640, mcpView);

            // 12. CollaborationView (含 8 个 ArcSegmentedControl 与 ArcCodeBlock)
            var collabView = new CollaborationView(context, loc, () => Task.CompletedTask);
            CaptureView("12-ai-collaboration", 920, 740, collabView, () =>
            {
                collabView.LoadAsync().GetAwaiter().GetResult();
                Pump();
            });

            // 13. ToolPickerView
            var pickerView = new ToolPickerView(context, settings, loc, () => store.SaveAsync(settings), _ => { });
            CaptureView("13-ai-tool-picker", 780, 580, pickerView);

            // 14. TeamConsoleView (多智能体拓扑图)
            var team = new TeamBoardSnapshot(
                "team-42", "排查 PolarDB-X 启动失败与慢查询", "running",
                [
                    new TeamMemberInfo("scout", "日志分析员", null, false, 0),
                    new TeamMemberInfo("fixer", "系统运维", null, true, 1),
                    new TeamMemberInfo("verifier", "回归验收", null, false, 2)
                ],
                [
                    new TeamTaskInfo("t1", "收集 systemd 与内核日志", "scout", "completed", [], null, 1, null, "r1", "", "", TimeSpan.FromSeconds(4)),
                    new TeamTaskInfo("t2", "修正 ExecStart 并重启服务", "fixer", "running", ["t1"], null, 1, null, "r2", "", "", TimeSpan.FromSeconds(7)),
                    new TeamTaskInfo("t3", "验证 4886 端口与健康检查", "verifier", "pending", ["t2"], null, 1, null, "r3", "", "", TimeSpan.Zero)
                ],
                [
                    new TeamMessageInfo(DateTimeOffset.UtcNow.AddSeconds(-8), "scout", "fixer", "peer", "已确认 mysqld_safe 为 POSIX 脚本导致 203/EXEC。"),
                    new TeamMessageInfo(DateTimeOffset.UtcNow.AddSeconds(-2), "fixer", "verifier", "peer", "已完成 unit 修改与 daemon-reload，请复核监听端口。")
                ],
                TimeSpan.FromSeconds(18));
            var teamConsole = new TeamConsoleView(new TeamConsoleSession(team, []), new CaptureTeamHost(loc));
            CaptureView("14-ai-team-console", 960, 680, teamConsole);

            // 15. FileDiffDocumentView
            string beforeText = "[Unit]\nDescription=PolarDB-X Database Server\nAfter=network.target\n\n[Service]\nType=simple\nExecStart=/opt/polardbx_engine/bin/mysqld_safe --defaults-file=/etc/my.cnf\nRestart=on-failure\n";
            string afterText = "[Unit]\nDescription=PolarDB-X Database Server\nAfter=network.target\n\n[Service]\nType=simple\nExecStart=/bin/sh -c 'exec /opt/polardbx_engine/bin/mysqld_safe --defaults-file=/etc/my.cnf'\nRestart=on-failure\nRestartSec=5\n";
            ToolFileDiff toolDiff = ToolDiff.FromChange(new FileChange("patch", "ssh:prod-01", "/etc/systemd/system/polardbx.service", FileChangeKind.Modified, beforeText, afterText))!;
            var diffDoc = new FileDiffDocument("polardbx.service", "ssh", null, toolDiff)
            {
                RawLocation = "ssh:prod-01",
                Before = beforeText,
                After = afterText,
                HasFullText = true
            };
            var diffDocView = new FileDiffDocumentView(diffDoc, loc, new CaptureDiffHost(afterText));
            CaptureView("15-ai-diff-view", 960, 640, diffDocView);
        }
        finally
        {
            UiThreadDispatcher.Current = prevDispatcher;
            SynchronizationContext.SetSynchronizationContext(prevSync);
            CultureInfo.CurrentCulture = prevCulture;
            CultureInfo.CurrentUICulture = prevUi;
        }
    }

    private sealed class CaptureTeamHost(Loc loc) : ITeamConsoleHost
    {
        public Loc Loc => loc;
        public ResolvedModel? FindModel(string? modelId) => null;
        public string ReasoningLabel(ResolvedModel model) => "";
        public void OpenLink(Uri uri) { }
    }

    private sealed class CaptureDiffHost(string diskText) : IFileDiffHost
    {
        public Task<FileTextReadResult> ReadAsync(string location, string path)
            => Task.FromResult(new FileTextReadResult(diskText, true, false, null));
        public Task<string?> WriteAsync(string location, string path, string text, bool withBom)
            => Task.FromResult<string?>(null);
        public void Saved(FileDiffDocument document, string text) { }
        public Task<string?> ReviewAsync(ChangedFileEntry entry, int revision, bool keep) => Task.FromResult<string?>(null);
    }
}
