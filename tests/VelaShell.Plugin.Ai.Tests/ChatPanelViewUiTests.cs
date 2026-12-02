using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using LiveMarkdown.Avalonia;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>
/// 聊天面板的 headless 装载与交互:XAML 真装载一次(Popup/资源引用等编译期看不出的问题在此暴露),
/// 并验证历史开关、输入框 ↑↓ 回溯这两条新接线。
/// </summary>
[TestClass]
[TestCategory("Plugins")]
public sealed partial class ChatPanelViewUiTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(ChatPanelViewUiTests).Assembly);

    /// <summary>一个供应商带一个模型(OpenAI Chat Completions 协议)—— 用例只需要"有个能指向假端点的模型"。</summary>
    private static AiProvider StubProvider(string name, string baseUrl, string model, int maxInputTokens = 128000)
        => new()
        {
            ModelsExpanded = true,
            Name = name,
            BaseUrl = baseUrl,
            DefaultProtocol = ChatProtocol.OpenAiChatCompletions,
            Models = [new AiModelConfig { Model = model, MaxInputTokens = maxInputTokens }]
        };

    /// <summary>把面板挂进一个窗口(控件要拿到 TopLevel 才算真正装载),并等初始化跑完。</summary>
    private static async Task<(Window Window, ChatPanelView Panel)> ShowAsync(TestPluginContext context)
    {
        // 补试退避按 1/20 等(400 / 800 ms → 20 / 40 ms):先后次序不变,每条走补试 / 故障转移的用例省一两秒
        var panel = new ChatPanelView(context, new AiSettingsStore(context)) { RetryDelayOverride = (wait, token) => Task.Delay(wait / 20, token) };
        var window = new Window { Width = 800, Height = 600, Content = panel };
        window.Show();
        await PumpAsync();
        return (window, panel);
    }

    /// <summary>
    /// 面板的初始化是 fire-and-forget 的异步链,跑几拍调度器让它落定。
    /// 默认拍数<b>不保证</b>盖过 <c>@</c> 补全的防抖(180ms,见 <see cref="HeadlessPump" />):
    /// 要断言弹层弹出,用 <see cref="WaitForAsync" /> 等它真弹出来。
    /// </summary>
    private static Task PumpAsync(int rounds = 60) => HeadlessPump.RunAsync(rounds);

    private static T Find<T>(ChatPanelView panel, string name) where T : Control
        // 消息流现在按对话各持一条 StackPanel,当前那条挂在 ChatScroll.Content 上(不再有静态 x:Name)——
        // "MessagesPanel" 就解析成当前显示这份对话的那条面板(见 ChatPanelView.SwitchConversation)。
        => name == "MessagesPanel"
            ? (T)(object)(StackPanel)panel.GetControl<ScrollViewer>("ChatScroll").Content!
            : panel.GetControl<T>(name);

    /// <summary>
    /// 在 headless UI 线程上跑一段<b>异步</b>测试体,并把里面的异常/断言失败带回本线程。
    /// </summary>
    /// <remarks>
    /// 千万别直接写 <c>_session.Dispatch(async () =&gt; { … }, ct).GetAwaiter().GetResult()</c>:
    /// <see cref="HeadlessUnitTestSession" /> <b>没有 <c>Func&lt;Task&gt;</c> 重载</b>,那样会命中
    /// <c>Dispatch&lt;TResult&gt;(Func&lt;TResult&gt;)</c>,TResult 被推成 <c>Task</c> ——
    /// 拿回来的是一个<b>从没被等待过的 <c>Task&lt;Task&gt;</c></b>:测试体只跑到第一个 await 就返回,
    /// 之后的断言全在后台默默地跑、失败也丢了,测试永远"通过"(本文件此前 6 个用例都是如此,
    /// 2ms 就"跑完"了)。这里让 lambda 带一个返回值,命中 <c>Func&lt;Task&lt;TResult&gt;&gt;</c> 重载,
    /// 才是真的等到底。
    /// </remarks>
    private static void OnUi(Func<Task> body) =>
        _session.Dispatch(async () =>
        {
            await body();
            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();

    [TestMethod]
    public void Panel_Loads_WithoutHostThemeTokens()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                // 顶栏三件套 + 输入区 + 新增的历史区都应在可视树里
                ToggleButton history = Find<ToggleButton>(panel, "HistoryToggle");
                foreach (string name in new[] { "NewChatButton", "CollaborationButton", "SettingsButton" })
                {
                    Button action = Find<Button>(panel, name);
                    Assert.AreEqual(history.Bounds.Size, action.Bounds.Size, name);
                    Assert.AreEqual(history.BorderBrush, action.BorderBrush, name);
                    Assert.AreEqual(history.BorderThickness, action.BorderThickness, name);
                    Assert.AreEqual(history.CornerRadius, action.CornerRadius, name);
                }
                // 设置与"配置工具"按钮分别位于顶栏和模型入口右侧,均打开独立窗口
                Assert.IsNotNull(Find<Button>(panel, "SettingsButton"));
                Assert.IsNotNull(Find<Button>(panel, "ToolsButton"));
                Assert.IsNotNull(Find<DockPanel>(panel, "HistoryHost"));
                Assert.IsNotNull(Find<Popup>(panel, "FilePopup"));
                Assert.IsFalse(Find<Popup>(panel, "FilePopup").IsOpen, "没输入 @ 时文件选择器不该弹出");
                Assert.IsFalse(Find<DockPanel>(panel, "HistoryHost").IsVisible);
                Assert.IsTrue(Find<ToggleButton>(panel, "HistoryToggle").IsEnabled, "时序能力可用时历史按钮应可点");
                // 裸测试宿主里一个供应商都没配。这时中部摆的是空状态(图标 + 标题 + 说明 +
                // 「添加模型接入」按钮 + 起手示例),而不是状态行里一句陈述 —— 第一次打开面板的人
                // 需要的是下一步动作。面板仍不自动弹窗:它可能是随宿主启动一起开的。
                Assert.IsTrue(Find<ScrollViewer>(panel, "ChatScroll").IsVisible);
                StackPanel empty = Find<StackPanel>(panel, "EmptyStateHost");
                Assert.IsTrue(empty.IsVisible, "没配模型时中部要摆空状态");
                Assert.IsNotEmpty(empty.Children.OfType<Button>().ToList(), "空状态得给一个可点的主按钮");
                List<Border> examples = [.. empty.Children.OfType<Border>()];
                Assert.HasCount(4, examples);
                Border suspiciousPrograms = examples[3];
                suspiciousPrograms.RaiseEvent(new PointerPressedEventArgs(suspiciousPrograms, new Pointer(0, PointerType.Mouse, true),
                    suspiciousPrograms, default, 0, new PointerPointProperties(), KeyModifiers.None));
                Assert.AreEqual(new Loc(context.Host.Locale)["Starter4"], Find<TextEditor>(panel, "InputBox").Text,
                    "未配置模型时点击检查可疑程序应填入输入框");
                Assert.IsTrue(empty.IsVisible, "未配置模型时不应发送提示或退出空状态");
                Find<TextEditor>(panel, "InputBox").Text = "";
                Assert.IsEmpty(Find<TextBlock>(panel, "StatusText").Text ?? "", "空状态接手之后,状态行不再重复说一遍");
                // 审批下拉的三档:形状与颜色挂在数据项上,而这些颜色取自宿主令牌 ——
                // 这个测试宿主一个 Vela 令牌都不给,正是"画笔解析不出来"的那种环境。
                // 曾经把项建在构造期,那时控件还没 TopLevel,TryFindResource 全返回 null,
                // 结果文字与盾牌一起变成隐形的,表象是"下拉框空空如也"。兜底画笔与
                // OnLoaded 里的重建就是钉这个的。
                List<ApprovalNavItem> approvals = [.. Find<ComboBox>(panel, "ApprovalCombo").ItemsSource!.Cast<ApprovalNavItem>()];
                Assert.HasCount(3, approvals);
                foreach (ApprovalNavItem item in approvals)
                {
                    Assert.IsNotEmpty(item.Text);
                    Assert.IsNotNull(item.Tone, $"「{item.Text}」没有前景画笔,文字会是隐形的");
                }
                // 输入框是 AvaloniaEdit(要 Markdown 着色与 @ 芯片),不是 TextBox
                Assert.IsNotNull(Find<TextEditor>(panel, "InputBox"));
                Assert.IsNotNull(Find<TextEditor>(panel, "InputBox").SyntaxHighlighting, "输入框应挂上 Markdown 着色");
                Assert.IsTrue(Find<TextBlock>(panel, "InputPlaceholder").IsVisible, "空输入框要显示占位提示");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 历史行尾那三枚按钮(重命名 / 导出 / 删除)必须真的能点。
    /// </summary>
    /// <remarks>
    /// 它们曾经<b>整整三个全是死的</b>:为了"别让点击冒泡成打开这个会话",给按钮挂了一个
    /// Tunnel 阶段的 PointerPressed 直接 <c>Handled = true</c> —— 那会在 Button 自己的
    /// <c>OnPointerPressed</c> 之前就把事件吃掉,按钮进不了按下态,<c>Click</c> 永不触发。
    /// 那个 handler 现在已经删了 —— 本来也不需要:Avalonia 的 Button 自己就会把
    /// PointerPressed 标成 Handled,行上那个默认订阅的处理器根本收不到。
    ///
    /// <para>这个用例钉的是"三枚按钮的 Click 确实接了活"(拿删除验:唯一不弹系统对话框、
    /// 效果又直接可观察的)。<b>钉不住"按下会不会被隧道阶段吞掉"</b> —— 那需要 headless 的
    /// 真实命中测试,试过,坐标算得出来但 <c>InputHitTest</c> 落不到按钮上,成本不划算。</para>
    /// </remarks>
    [TestMethod]
    public void HistoryRowButtons_AreClickable_AndDoNotOpenTheConversation()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            var store = new ChatHistoryStore(context);
            await store.InitAsync();
            DateTimeOffset created = DateTimeOffset.UtcNow;
            string id = ChatHistoryStore.NewConversationId();
            await store.AppendAsync(id, created, 0, "user", "磁盘满了怎么查?");

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                Find<ToggleButton>(panel, "HistoryToggle").IsChecked = true;
                await PumpAsync();
                StackPanel list = Find<StackPanel>(panel, "HistoryList");
                // 列表按日期分组,所以行前面还有一条组标题(今天 / 昨天 / 更早);会话行是那些 Border
                List<Border> rows = [.. list.Children.OfType<Border>()];
                Assert.HasCount(1, rows);

                List<Button> tools = [.. rows[0].GetVisualDescendants().OfType<Button>()];
                Assert.HasCount(3, tools, "行尾是 重命名 / 导出 / 删除 三枚");

                tools[2].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await PumpAsync();
                Assert.IsEmpty(await store.ListSessionsAsync(), "删除要真的删掉那个会话");
                Assert.IsEmpty(Find<StackPanel>(panel, "HistoryList").Children, "列表要跟着刷新");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void HistoryToggle_SwitchesCentreView_AndListsSavedConversations()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            var store = new ChatHistoryStore(context);
            await store.InitAsync();
            DateTimeOffset created = DateTimeOffset.UtcNow;
            string id = ChatHistoryStore.NewConversationId();
            await store.AppendAsync(id, created, 0, "user", "磁盘满了怎么查?");
            await store.AppendAsync(id, created, 1, "assistant", "先看 df -h。");

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                Find<ToggleButton>(panel, "HistoryToggle").IsChecked = true;
                await PumpAsync();

                Assert.IsTrue(Find<DockPanel>(panel, "HistoryHost").IsVisible);
                Assert.IsFalse(Find<ScrollViewer>(panel, "ChatScroll").IsVisible, "历史与聊天流是二选一");
                StackPanel list = Find<StackPanel>(panel, "HistoryList");
                // 会话行前面先有一条日期组标题(刚写进去的会话必然落在"今天"这一组)
                Assert.IsInstanceOfType<TextBlock>(list.Children[0]);
                Assert.Contains("histGroup", ((TextBlock)list.Children[0]).Classes,
                    "分组标题用 histGroup 这个类");
                List<Border> rows = [.. list.Children.OfType<Border>()];
                Assert.HasCount(1, rows);
                Assert.Contains("磁盘满了怎么查?",
                    [.. rows[0].GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "")]);

                // 再点一次回到聊天流
                Find<ToggleButton>(panel, "HistoryToggle").IsChecked = false;
                await PumpAsync(3);
                Assert.IsTrue(Find<ScrollViewer>(panel, "ChatScroll").IsVisible);
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void AtSign_OpensRemoteFilePicker_AndEnterInsertsThePath()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            PluginSdk.Sessions.SessionInfo session = context.FakeSessions.AddConnected();
            context.FakeRemoteFs.AddFile(session.SessionId, "/etc/hosts", "127.0.0.1 localhost"u8.ToArray());
            context.FakeRemoteFs.AddFile(session.SessionId, "/etc/hostname", "web-01"u8.ToArray());
            context.FakeRemoteFs.AddDirectory(session.SessionId, "/etc/nginx");

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                TextEditor input = Find<TextEditor>(panel, "InputBox");
                input.TextArea.Focus();
                input.Text = "看看 #/etc/host";
                input.CaretOffset = input.Text.Length;

                // 弹层要等过 180 ms 的防抖与一次远端列目录:等它真弹出来,不靠拍数凑时间
                Popup popup = Find<Popup>(panel, "FilePopup");
                Assert.IsTrue(await WaitForAsync(() => popup.IsOpen && Find<StackPanel>(panel, "FileList").Children.Count > 0),
                    "@ 后应弹出远端文件选择器");
                StackPanel list = Find<StackPanel>(panel, "FileList");
                Assert.HasCount(2, list.Children, "只应列出匹配 host 前缀的两个文件(nginx 目录被过滤掉)");

                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                await PumpAsync();

                Assert.AreEqual("看看 #/etc/hostname ", input.Text, "回车插入完整路径并补空格收尾");
                Assert.IsFalse(popup.IsOpen, "选中文件后弹层收起");
                Assert.IsEmpty(Find<StackPanel>(panel, "MessagesPanel").Children, "补全不该顺手把消息发出去");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void ArrowUp_RecallsPreviouslySentMessages_AndArrowDownRestoresDraft()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            var store = new ChatHistoryStore(context);
            await store.InitAsync();
            DateTimeOffset created = DateTimeOffset.UtcNow;
            string id = ChatHistoryStore.NewConversationId();
            await store.AppendAsync(id, created, 0, "user", "第一条");
            await store.AppendAsync(id, created, 1, "assistant", "回复");
            await store.AppendAsync(id, created, 2, "user", "第二条");

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                TextEditor input = Find<TextEditor>(panel, "InputBox");
                input.TextArea.Focus();
                input.Text = "写到一半的草稿";
                input.CaretOffset = input.Text.Length;
                await PumpAsync(3);

                window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
                await PumpAsync(3);
                Assert.AreEqual("第二条", input.Text, "↑ 先给最近发过的一条");

                window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
                await PumpAsync(3);
                Assert.AreEqual("第一条", input.Text);

                window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                await PumpAsync(3);
                Assert.AreEqual("写到一半的草稿", input.Text, "翻回头要还回草稿,别把用户没发的内容吃掉");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 一段没有换行、但长到自动折行的输入:光标不在显示的首行时 ↑ 是上移一行,
    /// 只有到了首行才翻历史;↓ 同理(末行才往回翻)。
    /// </summary>
    [TestMethod]
    public void ArrowUp_InWrappedLongInput_MovesCaretUntilFirstVisualRow()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            var store = new ChatHistoryStore(context);
            await store.InitAsync();
            string id = ChatHistoryStore.NewConversationId();
            await store.AppendAsync(id, DateTimeOffset.UtcNow, 0, "user", "旧消息");

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                TextEditor input = Find<TextEditor>(panel, "InputBox");
                input.TextArea.Focus();
                string longText = string.Concat(Enumerable.Repeat("很长的一段输入内容 ", 40));
                input.Text = longText;
                input.CaretOffset = longText.Length;
                await PumpAsync(3);
                Assert.IsGreaterThan(1, input.TextArea.TextView.GetOrConstructVisualLine(input.Document.GetLineByNumber(1)).TextLines.Count,
                    "前提:内容要真的折成了多行");

                window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
                await PumpAsync(3);
                Assert.AreEqual(longText, input.Text, "光标不在显示首行时 ↑ 只移动光标,不该换成历史消息");
                Assert.IsLessThan(longText.Length, input.CaretOffset, "↑ 应把光标上移一行");

                window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                await PumpAsync(3);
                Assert.AreEqual(longText, input.Text);

                input.CaretOffset = 0;
                await PumpAsync(3);
                window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
                await PumpAsync(3);
                Assert.AreEqual("旧消息", input.Text, "在显示首行时 ↑ 才翻历史");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 同一个目录里继续敲过滤词,不该再发列目录请求 —— 列目录在真机上是一次 SFTP 往返,
    /// "敲一个字符列一次、还要取消上一次"正是输入卡顿与调试输出刷屏的来源。
    /// </summary>
    [TestMethod]
    public void FilePicker_ListsEachDirectoryOnce_WhileTheFilterKeepsChanging()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            PluginSdk.Sessions.SessionInfo session = context.FakeSessions.AddConnected();
            context.FakeRemoteFs.AddFile(session.SessionId, "/etc/hosts", "127.0.0.1"u8.ToArray());
            context.FakeRemoteFs.AddFile(session.SessionId, "/etc/hostname", "web-01"u8.ToArray());
            context.FakeRemoteFs.AddFile(session.SessionId, "/etc/passwd", "root:x:0:0"u8.ToArray());

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                TextEditor input = Find<TextEditor>(panel, "InputBox");
                input.TextArea.Focus();
                Type(input, "看看 #/etc/");
                Assert.IsTrue(await WaitForAsync(() => Find<Popup>(panel, "FilePopup").IsOpen),
                    "应等到目录补全弹层打开后再检查列目录次数");
                int afterFirstListing = context.FakeRemoteFs.ListDirectoryCalls;
                Assert.AreEqual(1, afterFirstListing, "进到一个目录只列一次");

                // 逐字符敲过滤词:目录没变,应当纯本地筛,不再碰网络
                foreach (char c in "hostn")
                {
                    Type(input, input.Text + c);
                    await PumpAsync(3);
                }
                await PumpAsync();

                Assert.AreEqual(afterFirstListing, context.FakeRemoteFs.ListDirectoryCalls,
                    "过滤词变化不该触发新的列目录(同目录结果有缓存)");
                Assert.HasCount(1, Find<StackPanel>(panel, "FileList").Children,
                    "过滤仍然生效:hostn 只剩 hostname");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 补全落定的文件引用是一整块(Claude Code / OpenCode 里那枚芯片):
    /// 一次退格整块删掉,而不是一个字符一个字符地啃回去(啃一次就列一次目录)。
    /// </summary>
    [TestMethod]
    public void Backspace_RemovesTheWholeAcceptedReference_WithoutAnotherListing()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            PluginSdk.Sessions.SessionInfo session = context.FakeSessions.AddConnected();
            context.FakeRemoteFs.AddFile(session.SessionId, "/etc/hostname", "web-01"u8.ToArray());

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                TextEditor input = Find<TextEditor>(panel, "InputBox");
                input.TextArea.Focus();
                Type(input, "看看 #/etc/hostname ");
                await PumpAsync();
                int listings = context.FakeRemoteFs.ListDirectoryCalls;

                window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
                await PumpAsync();

                Assert.AreEqual("看看 ", input.Text, "一次退格删掉整条引用(含补全时补上的尾空格)");
                Assert.AreEqual("看看 ".Length, input.CaretOffset, "光标落在被删块的起点");
                Assert.IsFalse(Find<Popup>(panel, "FilePopup").IsOpen);
                Assert.AreEqual(listings, context.FakeRemoteFs.ListDirectoryCalls,
                    "退格不该再引发列目录:删完已经不在引用里了");

                // 还在敲、没落定的 token 仍按字符退格(用户在改自己刚打错的那几位)
                Type(input, "看看 #/etc/hostn");
                await PumpAsync();
                window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
                await PumpAsync();
                Assert.AreEqual("看看 #/etc/host", input.Text, "未落定的引用照常一个字符一个字符退");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 落定的 <c>@</c> 引用在输入框里显示成一枚只写文件名的芯片(OpenCode 那种观感),
    /// 但文档里存的仍是全路径 —— 发送、附件展开都读文档,不受渲染影响。
    /// </summary>
    [TestMethod]
    public void CompletedReference_RendersAsChipShowingOnlyTheFileName()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            PluginSdk.Sessions.SessionInfo session = context.FakeSessions.AddConnected();
            context.FakeRemoteFs.AddFile(session.SessionId, "/root/abc.txt", "x"u8.ToArray());

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                TextEditor input = Find<TextEditor>(panel, "InputBox");
                input.TextArea.Focus();
                Type(input, "看看 #/root/abc.txt 这个");
                await PumpAsync();
                input.TextArea.TextView.EnsureVisualLines();

                Assert.AreEqual("看看 #/root/abc.txt 这个", input.Text, "文档里仍是全路径");
                List<FormattedTextElement> chips = ChipsOf(input);
                Assert.HasCount(1, chips, "落定的引用应被替换成一枚芯片元素");
                Assert.AreEqual("#/root/abc.txt".Length, chips[0].DocumentLength, "芯片正好覆盖整条引用");
                Assert.AreEqual(1, chips[0].VisualLength,
                    "芯片只占一个视觉列:光标整枚跨过,与整块退格的语义一致");

                // 还在敲、没落定的那条不做芯片:那时用户要看清自己敲的每个字符
                Type(input, "看看 #/root/ab");
                await PumpAsync(5);
                input.TextArea.TextView.EnsureVisualLines();
                Assert.IsEmpty(ChipsOf(input));
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 芯片不能把行撑高:AvaloniaEdit 的光标按所在行的行高画,行一高,光标就变成一根
    /// 突兀的长条(这正是把芯片从"内联控件"改成"替换文本"的原因)。
    /// </summary>
    [TestMethod]
    public void Chip_DoesNotInflateLineHeight_SoTheCaretStaysNormal()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            PluginSdk.Sessions.SessionInfo session = context.FakeSessions.AddConnected();
            context.FakeRemoteFs.AddFile(session.SessionId, "/root/.bashrc", "x"u8.ToArray());

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                TextEditor input = Find<TextEditor>(panel, "InputBox");
                input.TextArea.Focus();

                Type(input, "为我简单解释下这个文件的内容");
                await PumpAsync(5);
                input.TextArea.TextView.EnsureVisualLines();
                double plain = input.TextArea.TextView.VisualLines[0].Height;

                Type(input, "#/root/.bashrc 为我简单解释下这个文件的内容");
                await PumpAsync(5);
                input.TextArea.TextView.EnsureVisualLines();
                double withChip = input.TextArea.TextView.VisualLines[0].Height;

                Assert.HasCount(1, ChipsOf(input), "前提:这一行确实带一枚芯片");
                Assert.AreEqual(plain, withChip, 0.01, "带芯片的行与纯文字行必须等高");
                Assert.AreEqual(plain, input.TextArea.Caret.CalculateCaretRectangle().Height, 0.01,
                    "光标高度跟着行高走,行不变高光标才正常");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 用户气泡与 VSCode 的 Copilot 对齐:引用的文件以芯片列出(短名 + 全路径提示),
    /// 正文按 Markdown 渲染,且正文里的引用同样收成短名 —— 与输入框所见一致。
    /// </summary>
    [TestMethod]
    public void UserBubble_ShowsFileChips_AndRendersMarkdown()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            PluginSdk.Sessions.SessionInfo session = context.FakeSessions.AddConnected();
            context.FakeRemoteFs.AddFile(session.SessionId, "/root/.bashrc", "export PATH=/usr/bin"u8.ToArray());
            // 没有供应商时 SendAsync 会直接引导到设置页、不发消息,所以先配一个(不会真去连它:
            // 本用例只看用户气泡长什么样,后面那半轮请求失败与否都不影响断言)。
            AiProvider provider = StubProvider("test", "http://127.0.0.1:1/v1", "m");
            await new AiSettingsStore(context).SaveAsync(new AiSettings
            {
                Providers = [provider],
                ActiveModelId = provider.Models[0].Id
            });

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                panel.SendExternal("#/root/.bashrc 为我**简单**解释下这个文件");
                await PumpAsync();

                Border bubble = Find<StackPanel>(panel, "MessagesPanel").Children
                    .OfType<Border>().First(b => b.Classes.Contains("userMsg"));

                List<string> chips = [.. bubble.GetVisualDescendants()
                    .OfType<Border>()
                    .Where(b => b.Classes.Contains("refChip"))
                    .SelectMany(b => b.GetVisualDescendants().OfType<TextBlock>())
                    .Select(t => t.Text ?? "")];
                Assert.AreSequenceEqual([".bashrc"], chips, "引用的文件以短名芯片列出");

                // 正文走 Markdown 渲染器(而不是一块纯文本),且不再出现长路径
                Assert.IsNotEmpty(bubble.GetVisualDescendants().OfType<MarkdownRenderer>().ToList(),
                    "用户正文也该按 Markdown 渲染");
                List<string> texts = [.. bubble.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "")];
                Assert.DoesNotContain(t => t.Contains("/root/.bashrc", StringComparison.Ordinal), texts,
                    "气泡里不该再出现长路径(输入框里看到的是短名,发出去也该是短名)");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 输入区的版式对齐 GitHub Copilot:模型选择与对话模式跟输入框同处一个描边容器
    /// (而不是散在顶栏),用量与审批模式落在容器正下方那条细行上,编辑区本身默认就有几行高。
    /// </summary>
    [TestMethod]
    public void InputArea_KeepsModelPickerAndUsage_AroundTheEditor()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                Border wrap = Find<Border>(panel, "InputWrap");
                foreach (string name in (string[])["ModelButton", "ModeCombo", "SendButton", "InputBox"])
                {
                    Assert.Contains(c => c.Name == name, wrap.GetVisualDescendants().OfType<Control>(),
                        $"{name} 应当在输入容器里(决定这条消息怎么发的东西要挨着输入框)");
                }

                // 用量与审批模式在容器之外的细行上,免得跟模型下拉抢宽度
                Grid statusBar = Find<Grid>(panel, "InputStatusBar");
                Assert.DoesNotContain(c => c.Name == "ModelButton", statusBar.GetVisualDescendants().OfType<Control>());
                Assert.DoesNotContain(c => c.Name == "ModeCombo", statusBar.GetVisualDescendants().OfType<Control>());
                Assert.IsNotNull(Find<TextBlock>(panel, "UsageText"));
                Assert.IsNotNull(Find<ComboBox>(panel, "ApprovalCombo"));

                TextEditor input = Find<TextEditor>(panel, "InputBox");
                Assert.IsGreaterThanOrEqualTo(82, input.Bounds.Height,
                    "输入框默认要有多行的余量,写长提示词不必先撑开");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>一轮结束后回复气泡底部要挂出"复制整段"与"时间 · 模型"(不显示积分与点赞/差评)。</summary>
    [TestMethod]
    public void AssistantReply_EndsWithCopyButton_AndModelStamp()
    {
        OnUi(async () =>
        {
            await using var stub = new SseStub("""
            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"content":"好的。"},"finish_reason":"stop"}]}

            data: [DONE]


            """);

            using var context = new TestPluginContext();
            AiProvider provider = StubProvider("test", stub.BaseUrl, "some-model-id");
            await new AiSettingsStore(context).SaveAsync(new AiSettings
            {
                Providers = [provider],
                ActiveModelId = provider.Models[0].Id,
                SuggestFollowUps = false
            });

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                panel.SendExternal("随便说点什么");
                StackPanel messages = Find<StackPanel>(panel, "MessagesPanel");
                Assert.IsTrue(await WaitForAsync(() => Footers(messages).Count > 0),
                    "一轮结束后回复气泡应当挂出底部元信息条");

                Border footer = Footers(messages)[^1];
                Assert.IsNotEmpty(footer.GetVisualDescendants().OfType<Button>().ToList(),
                    "底部要有一个复制整段回复的按钮");
                string meta = string.Join("|", footer.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? ""));
                Assert.Contains("some-model-id", meta, "底部要写明这一段是哪个模型答的");
                Assert.MatchesRegex(TimeStamp(), meta, "底部要带上这条回复的时刻");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 处理中输入框边框走流光,答完立刻收回主题色 —— 有没有在跑,扫一眼边框就知道。
    /// </summary>
    [TestMethod]
    public void InputBorder_FlowsWhileBusy_AndReturnsToTheThemeColourWhenDone()
    {
        OnUi(async () =>
        {
            await using var stub = new SseStub("""
            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":"stop"}]}

            data: [DONE]


            """, delay: TimeSpan.FromMilliseconds(900));

            using var context = new TestPluginContext();
            AiProvider provider = StubProvider("stub", stub.BaseUrl, "m");
            await new AiSettingsStore(context).SaveAsync(new AiSettings
            {
                Providers = [provider],
                ActiveModelId = provider.Models[0].Id,
                SuggestFollowUps = false // 这个用例只看边框,别再多发一次请求
            });

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                Border wrap = Find<Border>(panel, "InputWrap");
                BorderGlowOverlay glow = panel.GetControl<BorderGlowOverlay>("InputGlow");
                Assert.IsFalse(glow.IsRunning, "空闲时不该有光在跑");
                object? idleBorder = wrap.BorderBrush;

                panel.SendExternal("hi");
                Assert.IsTrue(await WaitForAsync(() => glow.IsRunning, maxRounds: 40),
                    "请求在途时应点亮边框流光");

                // 相位在推进 = 真的在跑,而不是画了一枚不动的光斑
                double first = glow.Phase;
                Assert.IsTrue(await WaitForAsync(() => Math.Abs(glow.Phase - first) > 1e-6, maxRounds: 40),
                    "彗尾要沿着边框跑起来");

                // 光是盖在边框上画的(自带暗色轨道),但不改边框自己的画刷 ——
                // 于是焦点态/悬停态那几条选择器照常生效,熄灭时也不用恢复什么
                Assert.AreSame(idleBorder, wrap.BorderBrush, "流光不该改动边框自身的画刷");

                Assert.IsTrue(await WaitForAsync(() => !glow.IsRunning), "一轮结束后熄灭");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 思考过程要<b>边到边显示</b>,而不是攒到正文一起冒出来 —— 这是各家 AI 工具的通行做法,
    /// 也是"模型正在想什么"这件事唯一有用的呈现方式。
    /// 这里让假端点按真实节奏逐事件下发,断言正文还没来之前思考区就已经在长。
    /// </summary>
    [TestMethod]
    public void DetachAsync_WaitsForModelRunAndHistorySettlement()
    {
        OnUi(async () =>
        {
            await using var stub = new SseStub("""
            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"content":"partial"},"finish_reason":null}]}

            data: [DONE]


            """, holdAfterFirstChunk: true);
            using var context = new TestPluginContext();
            AiProvider provider = StubProvider("stub", stub.BaseUrl, "m");
            await new AiSettingsStore(context).SaveAsync(new AiSettings
            { Providers = [provider], ActiveModelId = provider.Models[0].Id, SuggestFollowUps = false });
            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                panel.SendExternal("go");
                Assert.IsTrue(await WaitForAsync(() => AnswerRenderers(Find<StackPanel>(panel, "MessagesPanel")).Count > 0));
                panel.SendExternal("queued must never revive after detach");
                await panel.DetachAsync();
                panel.SendExternal("late must never revive after detach");
                await PumpAsync(3);
                Assert.HasCount(1, stub.Requests);
                Assert.IsFalse(Find<Viewbox>(panel, "StopIcon").IsVisible);
                var history = new ChatHistoryStore(context);
                await history.InitAsync();
                IReadOnlyList<ChatSessionSummary> sessions = await history.ListSessionsAsync();
                IReadOnlyList<ChatEntry> entries = await history.LoadAsync(sessions.Single().Id);
                Assert.Contains(e => e.Role == "assistant" && e.Text == "partial", entries);
            }
            finally { stub.Release(); await panel.DetachAsync(); window.Close(); }
        });
    }

    [TestMethod]
    public void Thinking_StreamsWhileItArrives_NotAfterTheAnswer()
    {
        OnUi(async () =>
        {
            await using var stub = new SseStub("""
            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"先看看磁盘"}}]}

            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"reasoning_content":",再看看服务"}}]}

            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"content":"结论是没问题。"},"finish_reason":"stop"}]}

            data: [DONE]


            """, chunkDelay: TimeSpan.FromMilliseconds(400));

            using var context = new TestPluginContext();
            AiProvider provider = StubProvider("stub", stub.BaseUrl, "m");
            await new AiSettingsStore(context).SaveAsync(new AiSettings
            {
                Providers = [provider],
                ActiveModelId = provider.Models[0].Id,
                SuggestFollowUps = false,
                AgentMode = true
            });

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                StackPanel messages = Find<StackPanel>(panel, "MessagesPanel");
                panel.SendExternal("这台机器还好吗");

                // 思考一到就出卡片,但默认是收起的(用户决策)
                Assert.IsTrue(await WaitForAsync(() => ThinkingHeader(messages) is not null),
                    "第一段思考到了就该出思考卡片");
                Assert.IsFalse(ThinkingBody(messages)?.IsVisible ?? false, "默认收起");
                Assert.IsEmpty(AnswerRenderers(messages), "此时正文一个字都还没来");

                // 展开之后就该看到边到边长出来的内容
                ClickHeader(messages);
                Assert.IsTrue(await WaitForAsync(() => ThinkingText(messages).Contains("先看看磁盘")),
                    $"展开后应看到已到达的思考。当前思考区:「{ThinkingText(messages)}」");
                Assert.IsEmpty(AnswerRenderers(messages),
                    "正文还没开始,思考却已经在长 —— 这才叫流式");

                // 第二段追加上去(仍在正文之前)
                Assert.IsTrue(await WaitForAsync(() => ThinkingText(messages).Contains("再看看服务")),
                    "后续思考要继续往上追加");

                Assert.IsTrue(await WaitForAsync(() => AnswerRenderers(messages).Count > 0),
                    "正文随后照常渲染");

                // 用户已经手动点开了,收尾时就不能再替他折起来 —— 别在人正读的时候把内容抽走
                Assert.IsTrue(ThinkingBody(messages)!.IsVisible, "用户展开过就一直开着");
                Assert.Contains("先看看磁盘,再看看服务", ThinkingText(messages), "收尾时思考补齐完整");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// OpenRouter 一系用 <c>delta.reasoning</c>(不是 DeepSeek 的 <c>reasoning_content</c>)。
    /// M.E.AI 的 OpenAI 适配器不认这个字段,那一帧解析出来<b>一个 AIContent 都没有</b> ——
    /// 思考只能靠 <c>ReasoningPeek</c> 从原始报文里捞。这条守的就是那条兜底路真的接住了。
    /// </summary>
    [TestMethod]
    public void Thinking_FromTheOpenRouterStyleReasoningField_StillShowsUp()
    {
        OnUi(async () =>
        {
            await using var stub = new SseStub("""
            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","reasoning":"先看看磁盘"}}]}

            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"reasoning":",再看看服务"}}]}

            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"content":"结论是没问题。"},"finish_reason":"stop"}]}

            data: [DONE]


            """, chunkDelay: TimeSpan.FromMilliseconds(300));

            using var context = new TestPluginContext();
            AiProvider provider = StubProvider("stub", stub.BaseUrl, "m");
            await new AiSettingsStore(context).SaveAsync(new AiSettings
            {
                Providers = [provider],
                ActiveModelId = provider.Models[0].Id,
                SuggestFollowUps = false,
                AgentMode = true
            });

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                StackPanel messages = Find<StackPanel>(panel, "MessagesPanel");
                panel.SendExternal("这台机器还好吗");

                Assert.IsTrue(await WaitForAsync(() => ThinkingHeader(messages) is not null),
                    "delta.reasoning 也该长出思考卡片");
                ClickHeader(messages);
                Assert.IsTrue(await WaitForAsync(() => ThinkingText(messages).Contains("先看看磁盘")),
                    $"展开后应看到思考。当前思考区:「{ThinkingText(messages)}」");
                Assert.IsTrue(await WaitForAsync(() => ThinkingText(messages).Contains("再看看服务")),
                    "后续思考要继续追加");
                Assert.IsTrue(await WaitForAsync(() => AnswerRenderers(messages).Count > 0), "正文照常渲染");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 一轮下来一点思考都没有,而模型的"思考过程"正是「不请求」时,得说明为什么 ——
    /// 否则用户只看到"思考过程没了",而原因在另一个窗口的一个下拉里。
    /// (实测:档位为 Default 时请求体里连 thinking / reasoning_effort 都不发。)
    /// </summary>
    [TestMethod]
    public void NoThinking_WithThinkingNotRequested_ExplainsWhy()
    {
        OnUi(async () =>
        {
            await using var stub = new SseStub("""
            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":"结论是没问题。"},"finish_reason":"stop"}]}

            data: [DONE]


            """);

            using var context = new TestPluginContext();
            AiProvider provider = StubProvider("stub", stub.BaseUrl, "m");
            // 出厂档位就是 Default = 不请求思考
            Assert.AreEqual(ReasoningLevel.Default, provider.Models[0].Reasoning);
            await new AiSettingsStore(context).SaveAsync(new AiSettings
            {
                Providers = [provider],
                ActiveModelId = provider.Models[0].Id,
                SuggestFollowUps = false
            });

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                StackPanel messages = Find<StackPanel>(panel, "MessagesPanel");
                TextBlock status = Find<TextBlock>(panel, "StatusText");
                panel.SendExternal("这台机器还好吗");

                Assert.IsTrue(await WaitForAsync(() => AnswerRenderers(messages).Count > 0), "正文该渲染出来");
                Assert.IsTrue(await WaitForAsync(() => (status.Text ?? "").Length > 0),
                    "没有思考且档位是「不请求」时,状态行该说明原因");
                Assert.IsNull(ThinkingHeader(messages), "本来就没有思考,不该凭空长出思考卡片");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>反过来:思考真的来了,就别再多嘴解释。</summary>
    [TestMethod]
    public void WithThinking_TheExplanationStaysQuiet()
    {
        OnUi(async () =>
        {
            await using var stub = new SseStub("""
            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"先看看磁盘"}}]}

            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"content":"结论是没问题。"},"finish_reason":"stop"}]}

            data: [DONE]


            """);

            using var context = new TestPluginContext();
            AiProvider provider = StubProvider("stub", stub.BaseUrl, "m");
            await new AiSettingsStore(context).SaveAsync(new AiSettings
            {
                Providers = [provider],
                ActiveModelId = provider.Models[0].Id,
                SuggestFollowUps = false
            });

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                StackPanel messages = Find<StackPanel>(panel, "MessagesPanel");
                TextBlock status = Find<TextBlock>(panel, "StatusText");
                panel.SendExternal("这台机器还好吗");

                Assert.IsTrue(await WaitForAsync(() => AnswerRenderers(messages).Count > 0));
                await PumpAsync();
                Assert.IsEmpty(status.Text ?? "", "思考已经显示出来了,状态行不该再解释一遍");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>点一下思考折叠区的头部(开/合)。</summary>
    private static void ClickHeader(StackPanel messages)
    {
        Grid header = ThinkingHeader(messages)!;
        header.RaiseEvent(new PointerPressedEventArgs(header, new Pointer(0, PointerType.Mouse, true),
            header, default, 0, new PointerPointProperties(), KeyModifiers.None));
    }

    /// <summary>思考折叠区的可点头部(点它开合)。</summary>
    private static Grid? ThinkingHeader(StackPanel messages)
        => messages.GetVisualDescendants().OfType<Border>()
            .Where(b => b.Classes.Contains("toolCard"))
            .SelectMany(b => b.GetVisualDescendants().OfType<Grid>())
            .FirstOrDefault();

    /// <summary>思考折叠区的正文容器(展开与否看它的 IsVisible)。</summary>
    private static ScrollViewer? ThinkingBody(StackPanel messages)
        => messages.GetVisualDescendants().OfType<Border>()
            .Where(b => b.Classes.Contains("toolCard"))
            .SelectMany(b => b.GetVisualDescendants().OfType<ScrollViewer>())
            .FirstOrDefault();

    /// <summary>思考折叠区里的正文(没有工具卡时,消息流里唯一的 toolCard 就是它)。</summary>
    private static string ThinkingText(StackPanel messages)
        => string.Concat(messages.GetVisualDescendants().OfType<Border>()
            .Where(b => b.Classes.Contains("toolCard"))
            .SelectMany(b => b.GetVisualDescendants().OfType<SelectableTextBlock>())
            .Select(t => t.Text ?? ""));

    /// <summary>助手正文的 Markdown 渲染器(有它就说明正文已经开始渲染)。</summary>
    private static List<MarkdownRenderer> AnswerRenderers(StackPanel messages)
        => [.. messages.Children.OfType<Border>()
            .Where(b => b.Classes.Contains("msg") && !b.Classes.Contains("userMsg"))
            .SelectMany(b => b.GetVisualDescendants().OfType<MarkdownRenderer>())];

    /// <summary>
    /// 空会话的起手提示长在<b>居中的空状态里</b>(本地文案,不请求模型),点一下就发出去。
    /// 输入框上方那排药丸只留给对话开始<b>之后</b>由模型给的后续提问 ——
    /// 两处同时摆着同样的起手示例只是重复(用户实测反馈)。
    /// </summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(3)]
    public void EmptyState_OffersStarterPrompts_AndClickingOneSendsIt(int exampleIndex)
    {
        OnUi(async () =>
        {
            await using var stub = new SseStub("""
            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":"stop"}]}

            data: [DONE]


            """);

            using var context = new TestPluginContext();
            AiProvider provider = StubProvider("stub", stub.BaseUrl, "m");
            await new AiSettingsStore(context).SaveAsync(new AiSettings
            {
                Providers = [provider],
                ActiveModelId = provider.Models[0].Id,
                SuggestFollowUps = false
            });

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                StackPanel empty = Find<StackPanel>(panel, "EmptyStateHost");
                Assert.IsTrue(empty.IsVisible, "空会话该摆空状态");
                Assert.IsFalse(Find<WrapPanel>(panel, "SuggestionBar").IsVisible,
                    "起手示例在空状态里了,输入框上方不该再重复一排");
                List<Border> examples = [.. empty.Children.OfType<Border>()];
                Assert.HasCount(4, examples);
                Assert.AreEqual(new Loc(context.Host.Locale)["Starter4"],
                    examples[3].GetVisualDescendants().OfType<TextBlock>().Single().Text);
                Assert.IsNotNull(examples[3].GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single().Data,
                    "可疑程序检查的 virus 图标在没有宿主图标资源时也应显示");

                Border chip = examples[exampleIndex];
                string prompt = chip.GetVisualDescendants().OfType<TextBlock>().First().Text!;
                chip.RaiseEvent(new PointerPressedEventArgs(chip, new Pointer(0, PointerType.Mouse, true),
                    chip, default, 0, new PointerPointProperties(), KeyModifiers.None));
                await PumpAsync(10);

                Assert.IsFalse(empty.IsVisible, "发出去之后消息流接手,空状态该退场");
                // 气泡正文是 Markdown 渲染的,拿不到平整的 TextBlock.Text —— 直接看发给模型的是什么
                string body = await stub.RequestBodyAsync.WaitAsync(TimeSpan.FromSeconds(10));
                using var request = JsonDocument.Parse(body);
                string sent = request.RootElement.GetProperty("messages")
                    .EnumerateArray().Last().GetProperty("content").GetString() ?? "";
                Assert.AreEqual(prompt, sent, "点中的那条应当原样作为用户消息发出去");
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>一轮答完后,模型给的后续提问显示成药丸(开关打开时)。</summary>
    [TestMethod]
    public void Suggestions_ShowFollowUps_AfterAReply()
    {
        OnUi(async () =>
        {
            // 聊天走流式;"给几条后续提问"那一问是非流式的,由 jsonContent 回它
            await using var stub = new SseStub("""
            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"content":"磁盘看着还行。"},"finish_reason":"stop"}]}

            data: [DONE]


            """, jsonContent: "1. 磁盘还够吗\n- 有哪些服务在跑\n\"要不要看日志\"");

            using var context = new TestPluginContext();
            AiProvider provider = StubProvider("stub", stub.BaseUrl, "m");
            await new AiSettingsStore(context).SaveAsync(new AiSettings
            {
                Providers = [provider],
                ActiveModelId = provider.Models[0].Id,
                SuggestFollowUps = true
            });

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                WrapPanel bar = Find<WrapPanel>(panel, "SuggestionBar");
                panel.SendExternal("看看这台机器");
                Assert.IsTrue(await WaitForAsync(() => bar.IsVisible && bar.Children.Count == 3),
                    "答完之后应当给出三条后续提问");

                List<string> chips = [.. bar.Children.OfType<Border>()
                    .SelectMany(c => c.GetVisualDescendants().OfType<TextBlock>())
                    .Select(t => t.Text ?? "")];
                // 序号、项目符号、引号都该被洗掉 —— 模型很少按格式要求老实输出
                Assert.AreSequenceEqual(["磁盘还够吗", "有哪些服务在跑", "要不要看日志"], chips);
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 一轮真实回复之后,输入框下方那块用量要给出:上下文占比、缓存命中率,
    /// 以及悬停里的完整明细。走的是真 SDK + 真适配器 —— 用量字段的口径差异只有这样才测得出。
    /// </summary>
    [TestMethod]
    public void Usage_ShowsContextRatioAndCacheHitRate_AfterARealResponse()
    {
        OnUi(async () =>
        {
            // prompt_tokens 含 cached_tokens(OpenAI 口径):1000 里命中 800
            await using var stub = new SseStub("""
            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"content":"streaming text"},"finish_reason":null}]}

            data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m","choices":[],"usage":{"prompt_tokens":1000,"completion_tokens":50,"total_tokens":1050,"prompt_tokens_details":{"cached_tokens":800}}}

            data: [DONE]


            """, holdAfterFirstChunk: true);

            using var context = new TestPluginContext();
            AiProvider provider = StubProvider("stub", stub.BaseUrl, "m", maxInputTokens: 10000);
            await new AiSettingsStore(context).SaveAsync(new AiSettings
            {
                Providers = [provider],
                ActiveModelId = provider.Models[0].Id,
                SuggestFollowUps = false
            });

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                TextBlock usage = Find<TextBlock>(panel, "UsageText");
                Assert.IsEmpty(usage.Text ?? "", "还没发过消息时不显示用量");
                TextBlock flow = Find<TextBlock>(panel, "TokenFlowText");
                Assert.IsFalse(flow.IsVisible);

                panel.SendExternal("hi");
                Assert.IsTrue(await WaitForAsync(() => flow.IsVisible), "首次请求开始即显示计数");
                Assert.IsTrue(await WaitForAsync(() => AnswerRenderers(Find<StackPanel>(panel, "MessagesPanel")).Count > 0));
                Assert.Contains("↓~4", flow.Text ?? "", "流尚未结束时按文本增量刷新");
                Assert.IsTrue(Find<Border>(panel, "UsageMeterTrack").IsVisible);
                Assert.Contains("~", usage.Text ?? "", "首次生成期间已有上下文占比估算");
                Assert.Contains("ctx ~", usage.Text ?? "", "可见文字带上「上下文」标签");
                Assert.IsTrue(Find<Viewbox>(panel, "StopIcon").IsVisible);
                stub.Release();
                Assert.IsTrue(await WaitForAsync(() => !string.IsNullOrEmpty(usage.Text)
                    && !usage.Text.Contains('~')),
                    "一轮结束后应当显示用量");

                // 上下文 1000/10000 = 10%,缓存命中 800/1000 = 80%
                Assert.Contains("10%", usage.Text!, "上下文占比");
                Assert.Contains("80%", usage.Text!, "缓存命中率就显示在占比旁边");
                Assert.IsTrue(flow.IsVisible);
                Assert.AreEqual("↑1k ↓50", flow.Text);

                string tip = ToolTip.GetTip(Find<Grid>(panel, "UsageArea"))?.ToString() ?? "";
                Assert.Contains("800", tip, "悬停给出命中的具体 token 数");
                Assert.Contains("1,000", tip, "以及这一轮的输入总量");

                // 悬停面板是分段的控件,不是一长串文字:上下文一段、缓存一段(命中率 + 读取 / 写入 / 未命中三截)
                var detail = (UsageDetailView)ToolTip.GetTip(Find<Grid>(panel, "UsageArea"))!;
                string[] shown = [.. detail.GetLogicalDescendants().OfType<TextBlock>().Where(t => t.IsVisible).Select(t => t.Text ?? "")];
                Assert.Contains("Context window", shown);
                Assert.Contains("1k", shown);
                Assert.Contains("/ 10k", shown);
                Assert.Contains("10%", shown, "占窗百分比在标题右侧的徽标里");
                Assert.Contains("80% hit", shown);
                Assert.Contains("Read 800", shown);
                Assert.Contains("Written 0", shown);
                Assert.Contains("Uncached 200", shown);
                Assert.Contains(t => t.Contains("usually doesn't report cache writes", StringComparison.Ordinal), shown,
                    "OpenAI 系协议写入为 0 时说明是「没报」而不是「没写」");
            }
            finally
            {
                stub.Release();
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 输入框下那条细行:高度与内容无关(审批选择器只在带工具的模式下出现,
    /// 行一变高整个输入区就会跳),且它与右侧的用量文字共用同一条中心线。
    /// </summary>
    [TestMethod]
    public void InputStatusBar_KeepsItsHeight_WhenTheApprovalPickerAppears()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                Grid bar = Find<Grid>(panel, "InputStatusBar");
                ComboBox approval = Find<ComboBox>(panel, "ApprovalCombo");
                TextBlock usage = Find<TextBlock>(panel, "UsageText");

                double withoutTools = bar.Bounds.Height;
                approval.IsVisible = true;
                window.Measure(window.ClientSize);
                window.Arrange(new Rect(window.ClientSize));
                await PumpAsync(5);

                Assert.AreEqual(withoutTools, bar.Bounds.Height, 0.01,
                    "审批选择器显隐不该改变这一行的高度,否则输入区会跳一下");
                Assert.AreEqual(CentreY(approval, bar), CentreY(usage, bar), 0.75,
                    "审批选择器与用量文字要在同一条中心线上");

                Button tools = Find<Button>(panel, "ToolsButton");
                Button send = Find<Button>(panel, "SendButton");
                Grid toolbar = Find<Grid>(panel, "InputToolbar");
                Button model = Find<Button>(panel, "ModelButton");
                ComboBox mode = Find<ComboBox>(panel, "ModeCombo");
                Assert.Contains(tools, toolbar.GetVisualDescendants(), "工具配置应在模型选择右侧的操作行");
                Assert.IsNotNull(tools.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single().Data,
                    "工具图标在没有宿主图标资源时也应可用");
                usage.Text = new string('8', 100);
                TextBlock flow = Find<TextBlock>(panel, "TokenFlowText");
                flow.Text = "↑999k ↓999k";
                flow.IsVisible = true;
                Find<Border>(panel, "UsageMeterTrack").IsVisible = true;
                foreach (double width in new[] { 800d, 300d })
                {
                    window.Width = width;
                    window.Measure(window.ClientSize);
                    window.Arrange(new Rect(window.ClientSize));
                    await PumpAsync(5);

                    Assert.AreEqual(withoutTools, bar.Bounds.Height, 0.01);
                    Assert.AreEqual(CentreY(flow, bar), CentreY(usage, bar), 0.75);
                    Assert.AreEqual(CentreY(send, toolbar), CentreY(tools, toolbar), 0.75,
                        "工具按钮与发送按钮应在同一条中心线上");
                    Point toolsOrigin = tools.TranslatePoint(default, toolbar)!.Value;
                    Point modelOrigin = model.TranslatePoint(default, toolbar)!.Value;
                    Point modeOrigin = mode.TranslatePoint(default, toolbar)!.Value;
                    Assert.AreEqual(modelOrigin.X + model.Bounds.Width + tools.Margin.Left, toolsOrigin.X, 1,
                        "工具入口应紧邻模型选择右侧");
                    Assert.IsLessThanOrEqualTo(modeOrigin.X, toolsOrigin.X + tools.Bounds.Width,
                        "工具入口应位于模式选择左侧");
                }
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 对话模式三选一(对齐 Copilot),选中项写回设置;审批方式只在<b>有工具</b>的模式下露出 ——
    /// 纯对话里摆着它会让人以为还有什么能被自动执行。
    /// </summary>
    [TestMethod]
    public void ModeCombo_DrivesTheApprovalPickerVisibility()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                ComboBox mode = Find<ComboBox>(panel, "ModeCombo");
                ComboBox approval = Find<ComboBox>(panel, "ApprovalCombo");

                Assert.HasCount(3, mode.ItemsSource!.Cast<object>().ToList(), "对话 / 计划 / Agent");

                mode.SelectedIndex = (int)ChatMode.Chat;
                await PumpAsync(3);
                Assert.IsFalse(approval.IsVisible, "纯对话模式下没有工具,审批方式无意义");

                mode.SelectedIndex = (int)ChatMode.Plan;
                await PumpAsync(3);
                Assert.IsTrue(approval.IsVisible, "计划模式仍会调只读工具");

                mode.SelectedIndex = (int)ChatMode.Agent;
                await PumpAsync(3);
                Assert.IsTrue(approval.IsVisible);
            }
            finally
            {
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 设置与"配置工具"都开成独立窗口(而不是占掉面板中间那块):侧栏往往只有三成宽,
    /// 那些两列三列的表单在里头铺不开,改设置时也不该看不见对话。
    /// </summary>
    /// <remarks>
    /// 窗体<b>走 SDK 的 <c>PanelDisplayMode.Window</c></b>,不自己 new Window ——
    /// 那样拿到的是宿主的自绘卡片窗口(和链路追踪、资源监视同一套规格);
    /// 插件自开原生标题栏的窗口跟整体风格打架,而自绘那套要配 Win32 的 DWM 调用才不掉圆角,
    /// 是宿主的事。面板关闭时这些窗口要跟着走,别孤零零留在屏幕上。
    /// </remarks>
    [TestMethod]
    public void SettingsAndTools_OpenAsHostChromedWindows_AndCloseWithThePanel()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                Click(panel, "SettingsButton");
                Click(panel, "ToolsButton");
                await PumpAsync(5);

                List<FakePanel> panels = context.FakeUi.Panels;
                Assert.HasCount(2, panels, "设置与配置工具各开一个窗口");
                Assert.IsTrue(panels.TrueForAll(p => p.Options.DisplayMode == PluginSdk.Ui.PanelDisplayMode.Window),
                    "要的是宿主那套自绘卡片窗口,不是插件自己 new 的原生标题栏窗口");
                Assert.Contains(p => p.CreateContent() is SettingsView, panels, "其中一个装着设置表单");
                Assert.Contains(p => p.CreateContent() is ToolPickerView, panels, "另一个装着工具勾选列表");

                // 再点一次不该开出第二个 —— 但也不能什么都不做,那像是按钮坏了
                Click(panel, "SettingsButton");
                await PumpAsync(3);
                Assert.HasCount(2, context.FakeUi.Panels, "已经开着的窗口只带到前面,不重复开");
                Assert.AreEqual(1, panels.Single(p => p.CreateContent() is SettingsView).ActivateCount);

                panel.Detach();
                await PumpAsync(3);
                Assert.IsTrue(panels.TrueForAll(p => !p.IsOpen), "面板关了,两个窗口要跟着关");
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 这几个配置窗口要能按 Esc 关掉,和宿主其它窗口一致。
    /// </summary>
    /// <remarks>
    /// <para>
    /// Esc 挂在<b>窗口(TopLevel)</b>上,不是挂在内容控件上:冒泡是从焦点所在的元素往上走的,
    /// 而窗口刚开出来时焦点还在窗体铬色那一侧 —— 挂内容上的处理器一次都收不到,
    /// 表象就是"按 Esc 没反应"。
    /// </para>
    /// <para>
    /// 所以这个用例<b>必须把内容真的装进窗口</b>,并且分两种来源各打一次:
    /// 从窗口自己发(焦点没进内容)和从内容里发(用户点过某个字段)。
    /// 此前这里是直接对着一个<b>没有装进任何窗口</b>的控件打 Esc —— 那是旧实现唯一能通过的姿势,
    /// 于是功能坏了一路而用例一直是绿的。
    /// </para>
    /// <para>
    /// 也不把这件事推给宿主对所有插件面板统一处理:聊天面板也能以窗口形态打开,
    /// 那里 Esc 必须留给输入框 —— 正打着字被关掉窗口很糟。
    /// </para>
    /// </remarks>
    [TestMethod]
    public void ConfigWindows_CloseOnEscape()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                // ① 焦点还没进内容:按键从窗口自己发出
                await OpenAndEscapeAsync(fromWindow: true);
                // ② 用户点过内容里的某个字段:按键从内容发出,冒泡到窗口
                await OpenAndEscapeAsync(fromWindow: false);
            }
            finally
            {
                panel.Detach();
                window.Close();
            }

            async Task OpenAndEscapeAsync(bool fromWindow)
            {
                Click(panel, "SettingsButton");
                await PumpAsync(5);
                FakePanel opened = context.FakeUi.LastPanel;
                var content = (Control)opened.CreateContent();
                Window host = Host(content);
                try
                {
                    await PumpAsync(3);
                    Assert.IsTrue(opened.IsOpen);

                    Control source = fromWindow ? host : content;
                    source.RaiseEvent(new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.Escape,
                        Source = source
                    });
                    await PumpAsync(5);

                    Assert.IsFalse(opened.IsOpen,
                        fromWindow ? "焦点在窗体上时 Esc 也要关窗" : "焦点在内容里时 Esc 要关窗");
                }
                finally
                {
                    host.Close();
                }
            }
        });
    }

    /// <summary>
    /// 「配置工具」左栏是 MCP 服务器概览、右栏是它们带来的工具(设计图 G):
    /// 配完一台紧接着就能在同一屏勾选。服务器<b>表单</b>仍旧自己占一个窗口 ——
    /// 它是一整套左列表右表单,塞不进 270 宽的左栏;入口从原来的标题栏 ⚙ 挪到了左栏。
    /// 加完服务器,右栏的分组要<b>当场</b>多出一块,不用关掉重开。
    /// </summary>
    [TestMethod]
    public void McpServers_LiveInTheirOwnWindow_AndAddingOneRebuildsTheToolGroups()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            (Window window, ChatPanelView panel) = await ShowAsync(context);
            Window? toolsHost = null, mcpHost = null;
            try
            {
                Click(panel, "ToolsButton");
                await PumpAsync(5);
                FakePanel tools = context.FakeUi.LastPanel;
                var picker = (ToolPickerView)tools.CreateContent();
                toolsHost = Host(picker);
                Assert.IsEmpty(picker.GetVisualDescendants().OfType<McpServersView>(),
                    "服务器表单不该挤在勾选列表上面");
                Assert.IsEmpty(tools.Options.TitleActions,
                    "入口从标题栏 ⚙ 挪到左栏了,标题栏不该再挂动作");
                Assert.AreEqual(ToolPickerView.Page.Tools, picker.CurrentPage, "默认打开「工具」页");
                Assert.IsNotEmpty(Sources(picker), "至少有内置工具的几类");

                // 「MCP 服务器」页页头的「新增服务器」—— 现在的入口
                picker.ShowPage(ToolPickerView.Page.McpServers);
                await PumpAsync(2);
                Assert.AreEqual("0", NavCount(picker, ToolPickerView.Page.McpServers));
                picker.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "McpAddButton")
                      .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await PumpAsync(5);

                FakePanel mcp = context.FakeUi.LastPanel;
                Assert.AreNotSame(tools, mcp, "服务器表单要开在第二个窗口里");
                // 内容工厂跑起来的同时就进了"新增一台"的状态(见 OpenMcpDialog 的 ApplySelection)
                var servers = (McpServersView)mcp.CreateContent();
                mcpHost = Host(servers);
                await PumpAsync(5);

                Assert.AreEqual("1", NavCount(picker, ToolPickerView.Page.McpServers), "左栏计数当场跟着变");
                Assert.HasCount(1, Sources(picker).Where(s => ((string?)s.Tag)?.StartsWith("srv:", StringComparison.Ordinal) == true),
                    "新服务器要当场在这一页出现一行,不用关掉重开");

                // 勾选列表都没了,单剩一个服务器配置窗口飘着没有意义
                await tools.CloseAsync();
                await PumpAsync(3);
                Assert.IsFalse(mcp.IsOpen);
            }
            finally
            {
                mcpHost?.Close();
                toolsHost?.Close();
                panel.Detach();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void McpServerDelete_RequiresSecondClickOnSameSelection()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            var first = new McpServerConfig { Name = "tickets" };
            var second = new McpServerConfig { Name = "logs" };
            var settings = new AiSettings { McpServers = [first, second] };
            var loc = new Loc("en");
            int saves = 0, notifications = 0;
            var view = new McpServersView(context, settings, loc, () => { saves++; return Task.CompletedTask; });
            view.ServersChanged += () => notifications++;
            Window host = Host(view);
            try
            {
                await PumpAsync(2);
                var delete = view.FindControl<Button>("McpDeleteButton")!;
                var label = view.FindControl<TextBlock>("McpDeleteText")!;
                void PressDelete() => delete.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

                PressDelete();
                Assert.AreEqual(loc["ConfirmClear"], label.Text);
                view.Select(second.Id);
                Assert.AreEqual(loc["Delete"], label.Text);
                view.Select(first.Id);
                PressDelete();
                Assert.HasCount(2, settings.McpServers);
                Assert.AreEqual(0, saves);
                Assert.AreEqual(0, notifications);

                PressDelete();
                Assert.AreSame(second, settings.McpServers.Single());
                Assert.AreEqual(loc["Delete"], label.Text);
                Assert.AreEqual(1, saves);
                Assert.AreEqual(1, notifications);
            }
            finally
            {
                host.Close();
            }
        });
    }

    /// <summary>
    /// 设置窗口的 保存/测试/删除 固定在编辑区底部的操作栏内、靠右,不会随表单滚动。
    /// 全局设置(系统提示词/压缩/后续提问)不在这页:它从窗口标题栏、最小化键左侧的 ⚙
    /// (<c>PanelOptions.TitleActions</c>)进另一个窗口。
    /// </summary>
    [TestMethod]
    public void SettingsDialog_PutsTheActionRow_AtTheEndOfTheFormAndOnTheRight()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            // 配一个模型:右侧表单只在选中了模型时才展开,空着的时候没有"最后一个字段"可比
            AiProvider seeded = StubProvider("stub", "http://127.0.0.1:1/v1", "m");
            await new AiSettingsStore(context).SaveAsync(new AiSettings { Providers = [seeded], ActiveModelId = seeded.Models[0].Id });
            (Window window, ChatPanelView panel) = await ShowAsync(context);
            Window? host = null;
            try
            {
                Click(panel, "SettingsButton");
                await PumpAsync(5);
                var settings = (SettingsView)context.FakeUi.LastPanel.CreateContent();
                host = Host(settings);

                Button save = settings.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SaveButton");
                ScrollViewer form = settings.GetControl<ScrollViewer>("EditorScroller");

                Assert.DoesNotContain(save, form.GetVisualDescendants().OfType<Button>(),
                    "操作行固定在编辑区底部,不应随表单滚动");
                Assert.IsGreaterThan(settings.Bounds.Width / 2, CentreX(save, settings), "靠右");

                // 侧栏宽度不该出现在设置页的任何地方:它由用户拖分割条决定,拖完自动记住
                // (见 PanelWidthMemoryTests)。让人来填一个百分比,不如直接记住他拖出来的结果。
                Assert.IsEmpty(settings.GetVisualDescendants().OfType<TextBox>()
                        .Where(t => t.Name == "PanelWidthBox"),
                    "侧栏宽度不再是一个设置项");

                // 全局设置搬走了:这页不再有系统提示词/压缩/后续提问,入口是窗口标题栏上的一枚 ⚙
                Assert.IsEmpty(settings.GetVisualDescendants().OfType<TextBox>().Where(t => t.Name == "SystemPromptBox"));
                Assert.IsEmpty(settings.GetVisualDescendants().OfType<CheckBox>().Where(c => c.Name == "SuggestFollowUpsCheck"));
                PluginSdk.Ui.PanelTitleAction gear = context.FakeUi.LastPanel.Options.TitleActions.Single();
                Assert.IsFalse(string.IsNullOrWhiteSpace(gear.IconPathData));
                int before = context.FakeUi.Panels.Count;
                gear.OnClick();
                await PumpAsync(5);
                Assert.HasCount(before + 1, context.FakeUi.Panels, "点标题栏的 ⚙ 要开出全局设置窗口");
                var global = (GlobalSettingsView)context.FakeUi.LastPanel.CreateContent();
                Assert.IsNotNull(global.GetControl<TextBox>("SystemPromptBox"));
                Assert.IsEmpty(context.FakeUi.LastPanel.Options.TitleActions, "全局设置窗口自己没有再套一层动作按钮");
            }
            finally
            {
                host?.Close();
                panel.Detach();
                window.Close();
            }
        });
    }

    /// <summary>
    /// 分组标题行的折叠箭头得真的<b>画出图标</b>来:几何与描边都要用 <c>DynamicResource</c> 绑。
    /// <c>FindResource</c> 取一次是不行的 —— Vela* 颜色令牌住在 ThemeDictionaries 里,
    /// 一次性取值经常拿到 null,结果就是"框在、图标不见了"。
    /// 同时钉住新版式(仿 VS Code Copilot 的配置界面):左栏四节带计数,默认「工具」页;
    /// 来源行默认折起、点标题行折 / 展、重建后保持;类别开关一次启停整类、部分启用显示中间态;
    /// MCP 行尾开关是服务器本身的启停;搜索只留匹配的项并自动展开。
    /// </summary>
    [TestMethod]
    public void ToolsWindow_NavSourcesSwitchesAndSearch()
    {
        OnUi(async () =>
        {
            Avalonia.Media.Geometry geometry = Avalonia.Media.StreamGeometry.Parse("M0,0 L10,10");
            Application.Current!.Resources["Icon.chevron-down"] = geometry;
            using var context = new TestPluginContext();
            var server = new McpServerConfig
            {
                Name = "srv",
                KnownTools = [new McpToolInfo { Name = "alpha_tool", ReadOnly = true }, new McpToolInfo { Name = "beta_tool" }]
            };
            await new AiSettingsStore(context).SaveAsync(new AiSettings { McpServers = [server] });
            (Window window, ChatPanelView panel) = await ShowAsync(context);
            Window? host = null;
            try
            {
                Click(panel, "ToolsButton");
                await PumpAsync(5);
                var picker = (ToolPickerView)context.FakeUi.LastPanel.CreateContent();
                host = Host(picker);
                string mcpKey = "mcp:" + server.Id;
                string readKey = "builtin:" + ToolKind.Read;

                Assert.AreSequenceEqual(["NavExtensions", "NavMcpServers", "NavSkills", "NavMemory", "NavTools"], picker.GetVisualDescendants().OfType<ListBoxItem>().Select(i => i.Name).ToArray(), "左栏五节");
                Assert.AreEqual("1", NavCount(picker, ToolPickerView.Page.McpServers));
                Assert.AreEqual((Agent.AgentToolbox.Catalog.Count + 2).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    NavCount(picker, ToolPickerView.Page.Tools), "工具计数 = 内置 + 启用中服务器的工具");

                Assert.AreSame(geometry, Source(picker, mcpKey).GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().First().Data,
                    "箭头几何要真的解析出来,不能是空的");
                Assert.IsFalse(Rows(Source(picker, mcpKey)).IsVisible, "来源行默认折起");
                Assert.IsFalse(Rows(Source(picker, readKey)).IsVisible);
                Assert.AreEqual("2/2", Count(Source(picker, mcpKey)), "折起时也带着计数");

                // 点标题行展开;重建(改服务器 / 刷新工具库后都会)不丢折 / 展的样子
                Press(Header(Source(picker, mcpKey)));
                await PumpAsync(2);
                Assert.IsTrue(Rows(Source(picker, mcpKey)).IsVisible);
                picker.Rebuild();
                await PumpAsync(2);
                Assert.IsTrue(Rows(Source(picker, mcpKey)).IsVisible);

                // 分区标题:点「内置」把所有内置类别一起收起(MCP 区不受影响),再点展开回来
                Border BuiltinSection() => picker.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Classes.Contains("sectionHeader") && (string?)b.Tag == $"section:{ToolPickerView.Page.Tools}:Built-in");
                Press(BuiltinSection());
                await PumpAsync(2);
                Assert.DoesNotContain(s => ((string?)s.Tag)!.StartsWith("builtin:", StringComparison.Ordinal), Sources(picker), "折起内置区");
                Assert.IsNotNull(Source(picker, mcpKey), "MCP 区仍在");
                Press(BuiltinSection());
                await PumpAsync(2);
                Assert.IsNotNull(Source(picker, readKey), "再点展开");

                // 类别开关:一次停掉整类;再开回其中一个 → 部分启用(中间态)
                int readTools = Agent.AgentToolbox.Catalog.Count(t => ToolIcons.KindOf(t.Name) == ToolKind.Read);
                SwitchOf(Source(picker, readKey)).IsChecked = false;
                await PumpAsync(2);
                Assert.AreEqual($"0/{readTools}", Count(Source(picker, readKey)));
                Assert.IsFalse(SwitchOf(Source(picker, readKey)).IsChecked);
                Press(Header(Source(picker, readKey)));
                await PumpAsync(2);
                Rows(Source(picker, readKey)).GetVisualDescendants().OfType<CheckBox>().First(c => c.Name == "Switch").IsChecked = true;
                await PumpAsync(2);
                if (readTools > 1) Assert.IsNull(SwitchOf(Source(picker, readKey)).IsChecked, "有开有关显示中间态");
                Assert.HasCount(readTools - 1, PanelSettings(panel).DisabledBuiltinTools.Split('\n', StringSplitOptions.RemoveEmptyEntries));

                // MCP 行尾开关 = 服务器本身的启停
                SwitchOf(Source(picker, mcpKey)).IsChecked = false;
                await PumpAsync(2);
                Assert.IsFalse(PanelSettings(panel).McpServers.Single().Enabled);
                Assert.Contains(t => (t.Text ?? "").Contains("disabled", StringComparison.Ordinal),
                    Source(picker, mcpKey).GetVisualDescendants().OfType<TextBlock>(), "副标题标出已停用");

                // 搜索:只留匹配的工具,含匹配的来源自动展开;什么都没匹配时给一句话
                TextBox search = picker.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "ToolsSearch");
                search.Text = "beta_tool";
                await PumpAsync(2);
                Border filtered = Sources(picker).Single();
                Assert.AreEqual(mcpKey, filtered.Tag);
                Assert.IsTrue(Rows(filtered).IsVisible, "搜索时自动展开");
                Assert.AreSequenceEqual(["beta_tool"], filtered.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("itemRow")).Select(b => (string?)b.Tag).ToArray());
                search.Text = "no-such-tool-anywhere";
                await PumpAsync(2);
                Assert.IsEmpty(Sources(picker));
                Assert.Contains(t => t.Name == "ToolsNoMatch", picker.GetVisualDescendants().OfType<TextBlock>());
            }
            finally
            {
                host?.Close();
                panel.Detach();
                window.Close();
                Application.Current!.Resources.Remove("Icon.chevron-down");
            }
        });

        static Border Header(Border source)
            => source.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("sourceRow"));

        // 展开后的子项容器(视图给它挂了 toolRows 语义标记)
        static StackPanel Rows(Border source)
            => source.GetVisualDescendants().OfType<StackPanel>().First(s => s.Classes.Contains("toolRows"));

        static string Count(Border source)
            => source.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "SourceCount").Text!;

        static void Press(Border toggle)
            => toggle.RaiseEvent(new PointerPressedEventArgs(toggle, new Pointer(0, PointerType.Mouse, true),
                toggle, new Point(1, 1), 0, new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
    }

    /// <summary>
    /// 把面板内容挂进一个真窗口。断言布局和动态资源解析都需要它真的在树上 ——
    /// <see cref="FakeUi" /> 只记账,不建窗口。
    /// </summary>
    private static Window Host(Control content)
    {
        var window = new Window { Width = 940, Height = 760, Content = content };
        window.Show();
        window.Measure(new Size(940, 760));
        window.Arrange(new Rect(0, 0, 940, 760));
        return window;
    }

    /// <summary>「配置工具」当前这一页上的来源行(一类内置工具 / 一台 MCP 服务器 / 一个技能 / 一个扩展包)。</summary>
    private static List<Border> Sources(ToolPickerView picker)
        => [.. picker.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("toolSource"))];

    /// <summary>按键找来源行(<c>builtin:类别</c> / <c>mcp:服务器id</c> / <c>srv:服务器id</c> / <c>skill:名字</c> / <c>pack:id</c>)。</summary>
    private static Border Source(ToolPickerView picker, string key)
        => Sources(picker).Single(b => (string?)b.Tag == key);

    /// <summary>来源行行尾的那枚开关(标题行里的第一个)。</summary>
    private static CheckBox SwitchOf(Border source)
        => source.GetVisualDescendants().OfType<CheckBox>().First(c => c.Name == "Switch");

    /// <summary>左栏某一节的计数。</summary>
    private static string NavCount(ToolPickerView picker, ToolPickerView.Page page)
        => picker.GetVisualDescendants().OfType<ListBoxItem>().Single(i => i.Name == "Nav" + page)
            .GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("count")).Text!;

    private static void Click(ChatPanelView panel, string name)
        => Find<Button>(panel, name).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    /// <summary>控件在某个祖先坐标系里的垂直中心。</summary>
    private static double CentreY(Visual visual, Visual relativeTo)
    {
        Matrix transform = visual.TransformToVisual(relativeTo) ?? Matrix.Identity;
        return new Point(0, visual.Bounds.Height / 2).Transform(transform).Y;
    }

    /// <summary>控件在某个祖先坐标系里的水平中心。</summary>
    private static double CentreX(Visual visual, Visual relativeTo)
    {
        Matrix transform = visual.TransformToVisual(relativeTo) ?? Matrix.Identity;
        return new Point(visual.Bounds.Width / 2, 0).Transform(transform).X;
    }

    /// <summary><c>HH:mm</c> 形式的时刻。</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\d{1,2}:\d{2}")]
    private static partial System.Text.RegularExpressions.Regex TimeStamp();

    /// <summary>模型下拉一律"供应商·模型":只配一家时也带前缀,两家挂同名模型时分得清;长名字收成省略号。</summary>
    [TestMethod]
    public void ModelCombo_LabelsEveryModelWithItsProvider()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            AiProvider routin = StubProvider("Routin", "http://127.0.0.1:1/v1", "gpt-5.5");
            await new AiSettingsStore(context).SaveAsync(new AiSettings { Providers = [routin], ActiveModelId = routin.Models[0].Id });

            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                ListBox combo = Find<ListBox>(panel, "ProviderList");
                Assert.AreSequenceEqual(["Routin·gpt-5.5"], combo.Items.Cast<object>().ToArray());
                TextBlock shown = Find<TextBlock>(panel, "ModelSummary");
                Assert.Contains("Routin·gpt-5.5", shown.Text!);
                Assert.AreEqual(Avalonia.Media.TextTrimming.CharacterEllipsis, shown.TextTrimming, "选中框里的长名字要收成省略号");

                AiSettings live = PanelSettings(panel);
                AiProvider other = StubProvider("Other", "http://127.0.0.1:2/v1", "gpt-5.5");
                live.Providers.Add(other);
                typeof(ChatPanelView).GetMethod("ReloadProviderCombo",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(panel, null);
                Assert.AreSequenceEqual(["Routin·gpt-5.5", "Other·gpt-5.5"], combo.Items.Cast<object>().ToArray());
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>消息流里所有已收尾的回复底部条(时间 · 模型那一行)。</summary>
    private static List<Border> Footers(StackPanel messages)
        => [.. messages.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("replyFooter"))];

    /// <summary>边跑调度器边等某个条件成立;超时返回 false(上限约 15 秒)。</summary>
    private static async Task<bool> WaitForAsync(Func<bool> condition, int maxRounds = 600)
    {
        for (int i = 0; i < maxRounds; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return true;
            }
            await Task.Delay(25);
        }
        return false;
    }

    /// <summary>当前可视行里的引用芯片元素。</summary>
    private static List<FormattedTextElement> ChipsOf(TextEditor input)
        => [.. input.TextArea.TextView.VisualLines.SelectMany(l => l.Elements).OfType<FormattedTextElement>()];

    /// <summary>照用户打字那样改写输入框:文本 + 光标落到末尾。</summary>
    private static void Type(TextEditor input, string text)
    {
        input.Text = text;
        input.CaretOffset = text.Length;
    }
}
