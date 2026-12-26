using System.Text;
using NSubstitute;
using VelaShell.Core.Credentials;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Core.Ssh;
using VelaShell.Services;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;
using VelaShell.Tests.TestSupport;
using VelaShell.Tests.ViewModels;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Style;
using InputModifiers = WowUI.Core.KeyModifiers;

namespace VelaShell.Tests.Services;

[TestClass]
[TestCategory("SharedPasswordFill")]
public sealed class SharedPasswordFillTests
{
    [TestMethod]
    [DataRow("Password:", true)]
    [DataRow("Enter password: ", true)]
    [DataRow("[sudo] password for joe:", true)]
    [DataRow("joe@host's password:", true)]
    [DataRow("密码：", true)]
    [DataRow("请输入密码：", true)]
    [DataRow("Verification code:", false)]
    [DataRow("OTP:", false)]
    [DataRow("Enter passphrase for key 'x':", false)]
    [DataRow("log: password:", false)]
    [DataRow("$ echo password:", false)]
    [DataRow("Password: typed", false)]
    // git / svn 把对象引起来,URL 里的冒号不能挡住识别(#638)。
    [DataRow("Password for 'https://git.example.com:8000': ", true)]
    [DataRow("Password for 'https://joe@git.example.com:8000':", true)]
    [DataRow("Password for \"https://git.example.com:8443\":", true)]
    [DataRow("Password for user postgres:", true)]
    [DataRow("Username for 'https://git.example.com:8000':", false)]
    [DataRow("Password for 'https://git.example.com:8000': typed", false)]
    [DataRow("Password for 'https://a': 'b':", false)]
    // sudo-rs(Ubuntu 25.10 起的默认 sudo)
    [DataRow("[sudo: authenticate] Password:", true)]
    [DataRow("[sudo: authenticate] Password: ", true)]
    [DataRow("[sudo-rs: authenticate] Password:", true)]
    [DataRow("[su: authenticate] Password:", true)]
    [DataRow("[sudo: authenticate] 密码：", true)]
    // 本地化的经典 sudo 与 doas
    [DataRow("[sudo] joe 的密码：", true)]
    [DataRow("[sudo] joe のパスワード:", true)]
    [DataRow("[sudo] joe의 암호:", true)]
    [DataRow("doas (joe@host) password:", true)]
    [DataRow("[joe@host ~] password:", false)]
    [DataRow("[sudo: authenticate] Verification code:", false)]
    [DataRow("[sudo: authenticate] Password: typed", false)]
    [DataRow("sudo: Authentication failed, try again.", false)]
    // passwd 设新口令的提问不是登录密码
    [DataRow("New password:", false)]
    [DataRow("Retype new password:", false)]
    [DataRow("Current password:", false)]
    [DataRow("新的密码：", false)]
    [DataRow("重新输入新的密码：", false)]
    [DataRow("当前密码：", false)]
    [DataRow("新的密碼：", false)]
    [DataRow("現在のパスワード: ", false)]
    [DataRow("新しいパスワード: ", false)]
    [DataRow("새 암호: ", false)]
    [DataRow("joe 的密码：", false)]
    public void PromptDetection_IsConservative(string line, bool expected) =>
        Assert.AreEqual(expected, InteractivePromptDetector.IsPasswordFillPrompt(line));

    [TestMethod]
    public Task Fill_UsesRealBridgeAndSessionEncoding_WithoutTypedInput_AndSubmitsInTheSameWrite() => HeadlessUi.RunOnUiAsync(async _ =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        control.Feed("Password:"u8.ToArray());
        control.SetEncoding(Encoding.Unicode);
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        var id = Guid.NewGuid();
        repository.GetPasswordAsync(id).Returns("口令!42");
        int typed = 0;
        control.TypedInput += _ => typed++;
        using var peerControl = new VelaTerminalControl();
        IShellStreamWrapper peerShell = Shell();
        await using var peer = new TerminalTabViewModel(peerControl, peerShell) { ConnectionStatus = SessionStatus.Connected };
        var sync = new SyncInputCoordinator();
        sync.Attach(tab);
        sync.Attach(peer);
        tab.JoinSyncChannel(SyncInputChannel.A);
        peer.JoinSyncChannel(SyncInputChannel.A);
        List<byte> writes = CaptureWrites(shell);
        using var request = new SharedPasswordFillRequest(tab, () => true);
        PasswordFillResult firstResult = await request.FillAsync(repository, id);
        Assert.AreEqual(PasswordFillResult.Queued, firstResult);
        await DrainWritesAsync(tab);
        Assert.AreSequenceEqual([.. Encoding.Unicode.GetBytes("口令!42"), (byte)'\r'], [.. writes]);
        await shell.Received(1).WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        Assert.AreEqual(0, typed);
        await DrainWritesAsync(peer);
        await peerShell.DidNotReceive().WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        sync.Detach(tab);
        sync.Detach(peer);
        Assert.AreEqual("", tab.InputTracker.CurrentInput);
        PasswordFillResult secondResult = await request.FillAsync(repository, id);
        Assert.AreEqual(PasswordFillResult.Expired, secondResult);
        await repository.Received(1).GetPasswordAsync(id);
    });

    [TestMethod]
    public Task Fill_SubmitsWithTheSameBytesAsTheEnterKey_IncludingNewLineMode() => HeadlessUi.RunOnUiAsync(async _ =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        control.Feed("\e[20hPassword:"u8.ToArray());
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.GetPasswordAsync(Arg.Any<Guid>()).Returns("secret");
        List<byte> writes = CaptureWrites(shell);
        using var request = new SharedPasswordFillRequest(tab, () => true);
        PasswordFillResult result = await request.FillAsync(repository, Guid.NewGuid());
        Assert.AreEqual(PasswordFillResult.Queued, result);
        await DrainWritesAsync(tab);
        Assert.AreEqual("secret\r\n", Encoding.UTF8.GetString([.. writes]));
        Assert.AreSequenceEqual(control.EncodeEnterKey(), "\r\n"u8.ToArray());
    });

    [TestMethod]
    [DataRow("bad\r")]
    [DataRow("bad\n")]
    [DataRow("bad\e")]
    [DataRow("bad\t")]
    [DataRow("中文")]
    public Task InvalidPassword_DoesNotSend(string password) => HeadlessUi.RunOnUiAsync(async _ =>
    {
        using var control = new VelaTerminalControl();
        control.SetEncoding(Encoding.ASCII);
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.GetPasswordAsync(Arg.Any<Guid>()).Returns(password);
        using var request = new SharedPasswordFillRequest(tab, () => true);
        PasswordFillResult result = await request.FillAsync(repository, Guid.NewGuid());
        Assert.AreEqual(PasswordFillResult.InvalidPassword, result);
        await DrainWritesAsync(tab);
        await shell.DidNotReceive().WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    });

    [TestMethod]
    [DataRow("input")]
    [DataRow("prompt")]
    [DataRow("screen")]
    [DataRow("disconnect")]
    [DataRow("cancel")]
    [DataRow("inactive")]
    [DataRow("encoding")]
    [DataRow("raw")]
    public Task ContextChangeDuringRead_RejectsLatePassword(string change) => HeadlessUi.RunOnUiAsync(async _ =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.GetPasswordAsync(Arg.Any<Guid>()).Returns(pending.Task);
        bool active = true;
        using var request = new SharedPasswordFillRequest(tab, () => active);
        Task<PasswordFillResult> fill = request.FillAsync(repository, Guid.NewGuid());
        switch (change)
        {
            case "input": control.WriteTextInput("x"); break;
            case "raw": tab.Bridge!.SendRaw("other-session-input"u8.ToArray()); break;
            case "prompt": control.Feed("changed"u8.ToArray()); break;
            case "screen": control.Feed("\e[?1049h\e[?1049l"u8.ToArray()); break;
            case "disconnect":
                tab.ConnectionStatus = SessionStatus.Disconnected;
                tab.ConnectionStatus = SessionStatus.Connected;
                break;
            case "cancel": request.Invalidate(); break;
            case "inactive": active = false; break;
            case "encoding": control.SetEncoding(Encoding.Unicode); break;
        }
        pending.SetResult("do-not-leak");
        PasswordFillResult result = await fill;
        Assert.AreEqual(PasswordFillResult.Expired, result);
        await DrainWritesAsync(tab);
        Assert.DoesNotContain(c => c.GetMethodInfo().Name == nameof(IShellStreamWrapper.WriteAsync)
            && ((byte[])c.GetArguments()[0]!).AsSpan().IndexOf("do-not-leak"u8) >= 0, shell.ReceivedCalls());
    });

    [TestMethod]
    public Task Popup_OpensOnlyOnRealPrompt_ListsUsablePasswords_AndPickingOneFillsAndSubmits() =>
        HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        var metadata = new SharedCredentialMetadata(Guid.NewGuid(), "production", "admin", AuthMethod.Password, true);
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns(
        [
            metadata,
            new(Guid.NewGuid(), "key", "root", AuthMethod.PrivateKey, true),
            new(Guid.NewGuid(), "missing", "", AuthMethod.Password, false),
            new(Guid.NewGuid(), "旧库无口令", "ops", AuthMethod.Password, true),
        ]);
        repository.GetPasswordAsync(metadata.Id).Returns("secret");
        List<byte> writes = CaptureWrites(shell);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        control.Feed("Enter passphrase for key 'x':"u8.ToArray());
        Paint(ui);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest, "passphrase 不是密码提示,不该弹列表。");

        control.Feed("\r\e[2KPassword:"u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        await repository.Received(1).ListMetadataAsync();
        await repository.DidNotReceive().GetPasswordAsync(Arg.Any<Guid>());
        Assert.AreSequenceEqual(
            ["production", "旧库无口令"], [.. fixture.View.PasswordItemsForTest.Select(item => item.Name)]);
        Assert.AreEqual(Strings.Get("PasswordFill_Warning"), fixture.View.PasswordWarningForTest, "告警要说清会替你按回车。");

        fixture.View.PickPasswordItem(metadata);
        await fixture.View.PasswordFillForTest;
        Paint(ui);
        await DrainWritesAsync(tab);
        Assert.AreEqual("secret\r", Encoding.UTF8.GetString([.. writes]));
        await repository.Received(1).GetPasswordAsync(metadata.Id);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);
    }, width: 800, height: 480);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task Popup_RenderedBoundsFollowCursorInOffsetPane(bool bottomRight) => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        await using var tab = new TerminalTabViewModel(control, Shell()) { ConnectionStatus = SessionStatus.Connected };
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        var metadata = new TaskCompletionSource<List<SharedCredentialMetadata>>();
        repository.ListMetadataAsync().Returns(metadata.Task);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);
        NodeArena arena = ui.Arena;
        // 窗格不在窗口原点，终端在窗格里也有偏移。
        StyleResolver.SetInlineStyle(arena, fixture.View.RootNode, new StyleDeclaration { PaddingLeft = 83f, PaddingTop = 47f });
        NodeId host = arena.GetTopology(control.RootNode).Parent;
        StyleResolver.SetInlineStyle(arena, host, new StyleDeclaration { PaddingLeft = 11f, PaddingTop = 7f });
        Paint(ui);
        control.Focus();
        if (bottomRight)
        {
            control.Feed("\e[999;999H"u8.ToArray());
            fixture.View.OpenSharedPasswordPicker();
        }
        else
        {
            control.Feed("\e[6;1HPassword:"u8.ToArray());
        }
        _ = ui.RenderFrame();
        ushort popupClass = CssAtomRegistry.Intern("vela-tt-password-popup");
        NodeId node = ViewModelUiHost.NodesAndSelf(arena, fixture.View.RootNode).Single(n => arena.HasClassAtom(n, popupClass));
        Assert.AreEqual(0f, arena.GetVisualStyle(node).Opacity, "测量时不应在左上角闪现。");
        _ = ui.RenderFrame();
        LayoutRect warningOnly = OverlayPositioner.ComputeNodeViewportRect(arena, node);

        // 列表在警告行布局之后才到达，翻到上方时须按实际增加的高度重新定位。
        metadata.SetResult([new(Guid.NewGuid(), "sample", "test", AuthMethod.Password, true)]);
        _ = ui.RenderFrame();
        LayoutRect popup = OverlayPositioner.ComputeNodeViewportRect(arena, node);
        LayoutRect terminal = OverlayPositioner.ComputeNodeViewportRect(arena, control.RootNode);
        LayoutRect cursor = control.GetCursorRect();
        string bounds = $"terminal={terminal} cursor={cursor} warningOnly={warningOnly} popup={popup}";
        Assert.IsTrue(terminal.X > 83f && terminal.Y > 47f, bounds);
        Assert.IsGreaterThan(warningOnly.Height, popup.Height, bounds);
        Assert.IsGreaterThan(0f, arena.GetVisualStyle(node).Opacity, bounds);
        if (bottomRight)
        {
            Assert.AreEqual(terminal.Y + cursor.Y - 2f, popup.Bottom, 0.5f, bounds);
            Assert.AreEqual(warningOnly.Bottom, popup.Bottom, 0.5f, bounds);
            Assert.AreEqual(terminal.Right, popup.Right, 0.5f, bounds);
            Assert.IsTrue(popup.X >= terminal.X && popup.Y >= terminal.Y, bounds);
        }
        else
        {
            Assert.AreEqual(terminal.X + cursor.X, popup.X, 0.5f, bounds);
            Assert.AreEqual(terminal.Y + cursor.Bottom + 2f, popup.Y, 0.5f, bounds);
            Assert.AreEqual(warningOnly.Y, popup.Y, 0.5f, bounds);
        }

        ushort itemClass = CssAtomRegistry.Intern("vela-tt-popup-item");
        NodeId item = ViewModelUiHost.NodesAndSelf(arena, node).Single(n => arena.HasClassAtom(n, itemClass));
        LayoutRect row = OverlayPositioner.ComputeNodeViewportRect(arena, item);
        float x = row.X + row.Width / 2, y = row.Y + row.Height / 2;
        Assert.IsTrue(popup.Contains(x, y), $"{bounds} row={row}");
        NodeId hit = arena.HitTest(fixture.View.RootNode, x, y);
        Assert.IsTrue(ViewModelUiHost.NodesAndSelf(arena, item).Contains(hit), $"{bounds} row={row} hit={hit}");
        await repository.DidNotReceive().GetPasswordAsync(Arg.Any<Guid>());
    }, width: 800, height: 480);

    [TestMethod]
    public Task Popup_OpensForSudoRsPrompt_AndAgainAfterAFailedAttempt() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        await using var tab = new TerminalTabViewModel(control, Shell()) { ConnectionStatus = SessionStatus.Connected };
        var metadata = new SharedCredentialMetadata(Guid.NewGuid(), "prod", "joe", AuthMethod.Password, true);
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns([metadata]);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        control.Feed("joe@p3tiny:~$ sudo apt update -y\r\n[sudo: authenticate] Password: "u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest, "sudo-rs 的口令提示应自动弹出共享密码列表。");

        control.WriteTextInput("x");
        Paint(ui);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);

        control.Feed("\r\n"u8.ToArray());
        Paint(ui);
        control.Feed("sudo: Authentication failed, try again.\r\n[sudo: authenticate] Password: "u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest, "输错之后的重新提示应再给一次列表。");
    }, width: 800, height: 480);

    [TestMethod]
    public Task Popup_StaysClosedWhenContextIsWrong_AndReopensOnlyForANewPrompt() =>
        HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        await using var tab = new TerminalTabViewModel(control, Shell()) { ConnectionStatus = SessionStatus.Connected };
        var metadata = new SharedCredentialMetadata(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true);
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns([metadata]);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        // 终端没焦点:不能弹出列表
        control.Blur();
        Paint(ui);
        control.Feed("Password:"u8.ToArray());
        Paint(ui);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);

        control.Focus();
        control.Feed("\r\e[2KPassword:"u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        Assert.IsTrue(control.IsFocused, "列表不得把焦点从终端抢走。");

        // 用户开始手敲同一提示:收口,且不再反复重开。
        control.WriteTextInput("x");
        Paint(ui);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);
        control.Feed("\r\e[2KPassword:"u8.ToArray());
        Paint(ui);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest, "同一提示已开始手输时不能再次冒出入口。");

        // 备用屏里不弹
        control.Feed("\e[?1049h\r\e[2KPassword:"u8.ToArray());
        Paint(ui);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);

        // 回主屏后换了一条新提示:重新给出入口
        control.Feed("\e[?1049l\r\e[2Kjoe@host's password:"u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest, "换了一条提示应重新给出入口。");

        // 回滚到历史里时收口
        control.Feed(Encoding.UTF8.GetBytes(string.Join("\r\n", Enumerable.Repeat("x", control.Rows * 2))));
        Paint(ui);
        control.ScrollOffset = control.MaxScrollOffset;
        Paint(ui);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);

        // 卸载视图时收口
        control.ScrollOffset = 0;
        control.Feed("\r\e[2KPassword:"u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        fixture.View.Unmount(ui.Arena);
        Paint(ui);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);
    }, width: 800, height: 480);

    [TestMethod]
    public Task Popup_RecognizesGitPromptWrappedAcrossRows() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        await using var tab = new TerminalTabViewModel(control, Shell()) { ConnectionStatus = SessionStatus.Connected };
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns(
        [
            new(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true),
        ]);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        Paint(ui);
        string prompt = $"Password for 'https://{new string('g', control.Columns)}.example.com:8000': ";
        control.Feed(Encoding.UTF8.GetBytes(prompt));
        Paint(ui);
        Assert.IsFalse(InteractivePromptDetector.IsPasswordFillPrompt(control.GetBufferLine(control.CursorRow)),
                       "前提:光标行单看认不出,提示确实折行了。");
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);

        Press(ui, fixture.View, control, TerminalKey.Escape);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);
        control.Feed("\e[0m"u8.ToArray());
        Paint(ui);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest, "收口过的折行提示不该反复重开。");

        control.Feed("\r\e[2KPassword:"u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
    }, width: 800, height: 480);

    [TestMethod]
    public Task Popup_RecognizesPromptWhoseTrailingSpaceWrappedOntoTheNextRow() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        await using var tab = new TerminalTabViewModel(control, Shell()) { ConnectionStatus = SessionStatus.Connected };
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns(
        [
            new(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true),
        ]);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        Paint(ui);
        const string head = "Password for 'https://";
        string prompt = head + new string('g', control.Columns - head.Length - 2) + "':";
        Assert.AreEqual(control.Columns, prompt.Length);
        control.Feed(Encoding.UTF8.GetBytes(prompt + " "));
        Paint(ui);
        Assert.AreEqual(1, control.CursorRow, "前提:尾随空格折到了下一行。");
        Assert.AreEqual(" ", control.GetBufferLine(control.CursorRow));
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
    }, width: 800, height: 480);

    [TestMethod]
    public Task Popup_KeyThatExpiresTheRequest_ClosesWithoutSuppressing_AndRePromptGetsAFreshRequest() =>
        HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        var metadata = new SharedCredentialMetadata(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true);
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns([metadata]);
        repository.GetPasswordAsync(metadata.Id).Returns("secret");
        List<byte> writes = CaptureWrites(shell);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        Paint(ui);
        control.Feed("[sudo] password for joe: "u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);

        Press(ui, fixture.View, control, TerminalKey.Back);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest, "被键入作废的列表应当收口。");

        control.Feed("\r\e[2K[sudo] password for joe: "u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest, "Backspace 不该把这一行记成已拒绝。");

        control.Feed("\r\nSorry, try again.\r\n[sudo] password for joe: "u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        fixture.View.PickPasswordItem(metadata);
        await fixture.View.PasswordFillForTest;
        Paint(ui);
        await DrainWritesAsync(tab);
        Assert.AreEqual("\u007Fsecret\r", Encoding.UTF8.GetString([.. writes]));
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);
    }, width: 800, height: 480);

    [TestMethod]
    [DataRow("sync")]
    [DataRow("timer-thread")]
    public Task Popup_OutboundInputThatBypassesTyping_ClosesTheListWithoutSuppressing(string source) =>
        HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns([new SharedCredentialMetadata(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true)]);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        Paint(ui);
        control.Feed("Password:"u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);

        if (source == "sync")
        {
            tab.WriteSyncInput("x"u8.ToArray());
        }
        else
        {
            await Task.Run(() => tab.Bridge!.SendRaw([0]));
        }
        Paint(ui);

        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest, "出站输入之后请求已作废,列表不该还开着。");
        control.Feed("\r\e[2KPassword:"u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest, "这不是用户拒绝,提示再画一次入口要回来。");
    }, width: 800, height: 480);

    [TestMethod]
    public Task AutoResponse_ExpiresAnOpenRequest_LikeAnyOtherOutboundInput() => HeadlessUi.RunOnUiAsync(async _ =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        control.Feed("Password:"u8.ToArray());
        using var request = new SharedPasswordFillRequest(tab, () => true);
        int expired = 0;
        request.Expired += () => expired++;
        long generation = tab.Bridge!.InputGeneration;
        Assert.IsTrue(request.IsValid, "前提:请求此刻有效。");

        control.WriteBackgroundInput("yes"u8.ToArray(), submit: true);

        Assert.AreEqual(1, expired);
        Assert.IsFalse(request.IsValid);
        Assert.IsGreaterThan(generation, tab.Bridge.InputGeneration);
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.GetPasswordAsync(Arg.Any<Guid>()).Returns("secret");
        PasswordFillResult result = await request.FillAsync(repository, Guid.NewGuid());
        Assert.AreEqual(PasswordFillResult.Expired, result);
    });

    [TestMethod]
    public Task PalettePicker_TakesTerminalFocus_SoKeysReachTheList() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        var metadata = new SharedCredentialMetadata(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true);
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns([metadata]);
        repository.GetPasswordAsync(metadata.Id).Returns("secret");
        List<byte> writes = CaptureWrites(shell);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        NodeId palette = ui.Arena.CreateNode(ElementTag.Input, "CommandPaletteSearch");
        ui.Arena.SetTabIndex(palette, 0);
        ui.Arena.AppendChild(ui.Session.Context.Root, palette);
        _ = ui.Session.Context.Focus.Focus(palette, FocusOrigin.Programmatic);
        Paint(ui);
        Assert.IsFalse(control.IsFocused, "前提:焦点不在终端上。");

        fixture.View.OpenSharedPasswordPicker();
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        Assert.IsTrue(control.IsFocused, "手动入口应把焦点交回终端,键位才到得了列表。");

        Press(ui, fixture.View, control, TerminalKey.Down);
        Assert.AreEqual(0, fixture.View.PasswordHighlightForTest);
        Press(ui, fixture.View, control, TerminalKey.Enter);
        await fixture.View.PasswordFillForTest;
        Paint(ui);
        await DrainWritesAsync(tab);
        Assert.AreEqual("secret", Encoding.UTF8.GetString([.. writes]));
    }, width: 800, height: 480);

    private const string A = "\e]133;A\e\\";
    private const string B = "\e]133;B\e\\";
    private const string C = "\e]133;C\e\\";

    [TestMethod]
    [DataRow("Password:", true)]
    [DataRow("joe@host:~$ sudo ls\r\n[sudo] password for joe: ", true)]
    [DataRow("joe@host:~$ ", false)]
    [DataRow("-- INSERT --", false)]
    [DataRow(A + "$ " + B + "sudo ls\r\n" + C + "[sudo] password for joe: ", true)]
    [DataRow(A + "joe@host:~$ " + B, false)]
    [DataRow(A + "Password: " + B, false)]
    public Task Fill_PressesEnterOnlyOnARecognisedPasswordPrompt(string screen, bool submits) => HeadlessUi.RunOnUiAsync(async _ =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        control.Feed(Encoding.UTF8.GetBytes(screen));
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.GetPasswordAsync(Arg.Any<Guid>()).Returns("secret");
        List<byte> writes = CaptureWrites(shell);
        using var request = new SharedPasswordFillRequest(tab, () => true);
        Assert.AreEqual(submits, request.SubmitsWithEnter);
        PasswordFillResult result = await request.FillAsync(repository, Guid.NewGuid());
        Assert.AreEqual(PasswordFillResult.Queued, result);
        await DrainWritesAsync(tab);
        Assert.AreEqual(submits ? "secret\r" : "secret", Encoding.UTF8.GetString([.. writes]));
    });

    [TestMethod]
    public Task ManualPicker_OffARecognisedPrompt_FillsWithoutEnter_AndSaysSo() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        var metadata = new SharedCredentialMetadata(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true);
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns([metadata]);
        repository.GetPasswordAsync(metadata.Id).Returns("secret");
        List<byte> writes = CaptureWrites(shell);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        Paint(ui);
        control.Feed(Encoding.UTF8.GetBytes(A + "joe@host:~$ " + B));
        Paint(ui);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest, "前提:shell 提示符上不会自动弹。");
        fixture.View.OpenSharedPasswordPicker();
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        Assert.AreEqual(Strings.Get("PasswordFill_WarningNoEnter"), fixture.View.PasswordWarningForTest, "告警要照实说不按回车。");

        fixture.View.PickPasswordItem(metadata);
        await fixture.View.PasswordFillForTest;
        Paint(ui);
        await DrainWritesAsync(tab);
        Assert.AreEqual("secret", Encoding.UTF8.GetString([.. writes]), "密码留在命令行上,用户还能 Ctrl+U 收回。");

        writes.Clear();
        control.Feed(Encoding.UTF8.GetBytes("sudo ls\r\n" + C + "[sudo] password for joe: "));
        Paint(ui);
        fixture.View.OpenSharedPasswordPicker();
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        Assert.AreEqual(Strings.Get("PasswordFill_Warning"), fixture.View.PasswordWarningForTest);
        fixture.View.PickPasswordItem(metadata);
        await fixture.View.PasswordFillForTest;
        Paint(ui);
        await DrainWritesAsync(tab);
        Assert.AreEqual("secret\r", Encoding.UTF8.GetString([.. writes]));
    }, width: 800, height: 480);

    [TestMethod]
    public Task Picker_ReopenOrClose_DoesNotLeakRequestSubscriptions() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        await using var tab = new TerminalTabViewModel(control, Shell()) { ConnectionStatus = SessionStatus.Connected };
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns(
        [
            new(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true),
        ]);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        Paint(ui);
        int typed = Subscribers(control, nameof(VelaTerminalControl.TypedInput));
        int output = Subscribers(control, nameof(VelaTerminalControl.OutputUpdated));

        fixture.View.OpenSharedPasswordPicker();
        fixture.View.OpenSharedPasswordPicker();
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        Assert.AreEqual(typed + 1, Subscribers(control, nameof(VelaTerminalControl.TypedInput)));
        Assert.AreEqual(output + 1, Subscribers(control, nameof(VelaTerminalControl.OutputUpdated)));

        fixture.View.ClosePasswordPopupForTest();
        Paint(ui);
        Assert.AreEqual(typed, Subscribers(control, nameof(VelaTerminalControl.TypedInput)));
        Assert.AreEqual(output, Subscribers(control, nameof(VelaTerminalControl.OutputUpdated)));
    }, width: 800, height: 480);

    [TestMethod]
    public Task ListingFailure_SaysReadFailed_NotThatNothingExists() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        await using var tab = new TerminalTabViewModel(control, Shell()) { ConnectionStatus = SessionStatus.Connected };
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns(Task.FromException<List<SharedCredentialMetadata>>(new IOException("database is locked")));
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        Paint(ui);
        control.Feed("Password:"u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        Assert.IsEmpty(fixture.View.PasswordItemsForTest);
        Assert.AreEqual(Strings.Get("PasswordFill_ReadFailed"), fixture.View.PasswordStatusForTest);
    }, width: 800, height: 480);

    [TestMethod]
    public Task Keyboard_ArrowsOnlyHighlight_EnterFillsAndSubmits_LaterKeysStayOutOfThePassword() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        var prod = new SharedCredentialMetadata(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true);
        var staging = new SharedCredentialMetadata(Guid.NewGuid(), "staging", "ops", AuthMethod.Password, true);
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns([prod, staging]);
        repository.GetPasswordAsync(staging.Id).Returns("secret");
        List<byte> writes = CaptureWrites(shell);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        Paint(ui);
        control.Feed("Password for 'https://git.example.com:8000': "u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        Assert.AreEqual(-1, fixture.View.PasswordHighlightForTest, "不预先高亮:提示符前直接回车是用户自己的提交。");

        Press(ui, fixture.View, control, TerminalKey.Down);
        Assert.AreEqual(0, fixture.View.PasswordHighlightForTest);
        Press(ui, fixture.View, control, TerminalKey.Up);
        Assert.AreEqual(1, fixture.View.PasswordHighlightForTest);
        await DrainWritesAsync(tab);
        Assert.IsEmpty(writes);
        await repository.DidNotReceive().GetPasswordAsync(Arg.Any<Guid>());
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);

        Press(ui, fixture.View, control, TerminalKey.Enter);
        await fixture.View.PasswordFillForTest;
        Paint(ui);
        await DrainWritesAsync(tab);
        Assert.AreEqual("secret\r", Encoding.UTF8.GetString([.. writes]));
        await repository.Received(1).GetPasswordAsync(staging.Id);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);

        control.WriteTextInput("x");
        Press(ui, fixture.View, control, TerminalKey.Enter);
        await DrainWritesAsync(tab);
        Assert.AreEqual("secret\rx\r", Encoding.UTF8.GetString([.. writes]));
    }, width: 800, height: 480);

    [TestMethod]
    public Task Keyboard_EnterWithoutHighlight_GoesToTerminalAndReadsNothing() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns(
        [
            new(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true),
        ]);
        List<byte> writes = CaptureWrites(shell);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        Paint(ui);
        control.Feed("Password:"u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        Press(ui, fixture.View, control, TerminalKey.Enter);
        await DrainWritesAsync(tab);
        Assert.AreEqual("\r", Encoding.UTF8.GetString([.. writes]));
        await repository.DidNotReceive().GetPasswordAsync(Arg.Any<Guid>());
    }, width: 800, height: 480);

    [TestMethod]
    public Task Keyboard_FocusedTerminal_DesktopInputRouter_InterceptsArrowsAndEnterBeforePty() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        var prod = new SharedCredentialMetadata(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true);
        var staging = new SharedCredentialMetadata(Guid.NewGuid(), "staging", "ops", AuthMethod.Password, true);
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns([prod, staging]);
        repository.GetPasswordAsync(staging.Id).Returns("secret-staging");
        List<byte> writes = CaptureWrites(shell);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        Paint(ui);
        Assert.AreEqual(control.RootNode, ui.Session.Context.Focus.FocusedNode, "前提:焦点在终端控件上。");

        control.Feed("[sudo] password for joe: "u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        Assert.AreEqual(-1, fixture.View.PasswordHighlightForTest);

        // 模拟真实桌面键盘路由（目标直接为聚焦的 VelaTerminalControl.RootNode）。
        ui.Session.Input.OnVirtualKeyDown(VirtualKey.Down, InputModifiers.None);
        Paint(ui);
        Assert.AreEqual(0, fixture.View.PasswordHighlightForTest, "首次按 ↓ 必须高亮第 0 项，不能落入终端。");
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest, "按 ↓ 不得把 \\x1b[B 写入终端导致请求失效关闭弹层。");

        ui.Session.Input.OnVirtualKeyDown(VirtualKey.Down, InputModifiers.None);
        Paint(ui);
        Assert.AreEqual(1, fixture.View.PasswordHighlightForTest);

        ui.Session.Input.OnVirtualKeyDown(VirtualKey.Up, InputModifiers.None);
        Paint(ui);
        Assert.AreEqual(0, fixture.View.PasswordHighlightForTest);

        ui.Session.Input.OnVirtualKeyDown(VirtualKey.Up, InputModifiers.None);
        Paint(ui);
        Assert.AreEqual(1, fixture.View.PasswordHighlightForTest);

        await DrainWritesAsync(tab);
        Assert.IsEmpty(writes, "方向键导航密码弹层期间严禁向远端 PTY 写入任何转义序列（如 \\x1b[B）。");

        ui.Session.Input.OnVirtualKeyDown(VirtualKey.Enter, InputModifiers.None);
        await fixture.View.PasswordFillForTest;
        Paint(ui);
        await DrainWritesAsync(tab);
        Assert.AreEqual("secret-staging\r", Encoding.UTF8.GetString([.. writes]), "回车应仅提交选中的密码，不夹带方向键转义或多余回车。");
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);

        // 再次出现提示时（经过中间输出清除上一条抑制记录），Escape 也不得把 \x1b 泄漏给远端。
        writes.Clear();
        control.Feed("\r\nSorry, try again.\r\n"u8.ToArray());
        Paint(ui);
        control.Feed("[sudo] password for joe: "u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);

        ui.Session.Input.OnVirtualKeyDown(VirtualKey.Escape, InputModifiers.None);
        Paint(ui);
        await DrainWritesAsync(tab);
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);
        Assert.IsEmpty(writes, "Escape 关闭密码弹层不得向远端写入 \\x1b。");

        // 新提示未高亮任何项时直接按 Enter，仍应透传给终端（用户手动回车）。
        control.Feed("\r\nPassword: "u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        Assert.AreEqual(-1, fixture.View.PasswordHighlightForTest);

        ui.Session.Input.OnVirtualKeyDown(VirtualKey.Enter, InputModifiers.None);
        Paint(ui);
        await DrainWritesAsync(tab);
        Assert.AreEqual("\r", Encoding.UTF8.GetString([.. writes]));
    }, width: 800, height: 480);

    [TestMethod]
    public Task Keyboard_EnterDuringRead_IsSwallowedSoItCannotOvertakeThePassword() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        var metadata = new SharedCredentialMetadata(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true);
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns([metadata]);
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.GetPasswordAsync(metadata.Id).Returns(pending.Task);
        List<byte> writes = CaptureWrites(shell);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        Paint(ui);
        control.Feed("Password:"u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        Press(ui, fixture.View, control, TerminalKey.Down);
        Press(ui, fixture.View, control, TerminalKey.Enter);
        await repository.Received(1).GetPasswordAsync(metadata.Id);

        Press(ui, fixture.View, control, TerminalKey.Enter);
        Press(ui, fixture.View, control, TerminalKey.Down);
        Assert.AreEqual(-1, fixture.View.PasswordHighlightForTest);
        await DrainWritesAsync(tab);
        Assert.IsEmpty(writes);
        pending.SetResult("secret");
        await fixture.View.PasswordFillForTest;
        Paint(ui);
        await DrainWritesAsync(tab);
        Assert.AreEqual("secret\r", Encoding.UTF8.GetString([.. writes]));
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);
    }, width: 800, height: 480);

    [TestMethod]
    public Task LatePassword_KeepsPopupOpenAndSaysNothingWasSent() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        var metadata = new SharedCredentialMetadata(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true);
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns([metadata]);
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.GetPasswordAsync(metadata.Id).Returns(pending.Task);
        List<byte> writes = CaptureWrites(shell);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        Paint(ui);
        control.Feed("\r\e[2KPassword:"u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest, $"光标行=[{control.GetBufferLine(control.CursorRow)}]");
        fixture.View.PickPasswordItem(metadata);
        await Task.Yield();

        tab.Bridge!.SendRaw("other-session-input"u8.ToArray());
        pending.SetResult("late-secret");
        await fixture.View.PasswordFillForTest;
        Paint(ui);
        await DrainWritesAsync(tab);
        Assert.AreEqual("other-session-input", Encoding.UTF8.GetString([.. writes]));
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest, "失败要留着弹层,否则状态文字随弹层一起消失。");
        Assert.AreEqual(Strings.Get("PasswordFill_Expired"), fixture.View.PasswordStatusForTest);
    }, width: 800, height: 480);

    [TestMethod]
    public Task Picker_CancelWhileReading_DoesNotSendLateResult() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper shell = Shell();
        await using var tab = new TerminalTabViewModel(control, shell) { ConnectionStatus = SessionStatus.Connected };
        var metadata = new SharedCredentialMetadata(Guid.NewGuid(), "prod", "admin", AuthMethod.Password, true);
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        repository.ListMetadataAsync().Returns([metadata]);
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.GetPasswordAsync(metadata.Id).Returns(pending.Task);
        using TerminalFixture fixture = ShowTerminal(ui, tab, repository);

        control.Focus();
        Paint(ui);
        control.Feed("Password:"u8.ToArray());
        Paint(ui);
        Assert.IsTrue(fixture.View.PasswordPopupOpenForTest);
        fixture.View.PickPasswordItem(metadata);
        await Task.Yield();
        await repository.Received(1).GetPasswordAsync(metadata.Id);

        fixture.View.ClosePasswordPopupForTest();
        Assert.IsFalse(fixture.View.PasswordPopupOpenForTest);
        pending.SetResult("late-secret");
        await fixture.View.PasswordFillForTest;
        Paint(ui);
        await DrainWritesAsync(tab);
        await shell.DidNotReceive().WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }, width: 800, height: 480);

    [TestMethod]
    public Task ReconnectDuringRead_DoesNotSendToOldOrNewTransport() => HeadlessUi.RunOnUiAsync(async _ =>
    {
        using var control = new VelaTerminalControl();
        IShellStreamWrapper oldShell = Shell();
        await using var tab = new TerminalTabViewModel(control, oldShell) { ConnectionStatus = SessionStatus.Connected };
        ISharedCredentialRepository repository = Substitute.For<ISharedCredentialRepository>();
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.GetPasswordAsync(Arg.Any<Guid>()).Returns(pending.Task);
        using var request = new SharedPasswordFillRequest(tab, () => true);
        Task<PasswordFillResult> result = request.FillAsync(repository, Guid.NewGuid());
        IShellStreamWrapper newShell = Shell();
        await tab.AttachTransportAsync(newShell);
        pending.SetResult("late-secret");
        PasswordFillResult fillResult = await result;
        Assert.AreEqual(PasswordFillResult.Expired, fillResult);
        await DrainWritesAsync(tab);
        await oldShell.DidNotReceive().WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await newShell.DidNotReceive().WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    });

    [TestMethod]
    public Task DeferredFocus_DoesNotStealFocusAfterTabSwitch() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        using var control = new VelaTerminalControl();
        await using var tab = new TerminalTabViewModel(control, Shell());
        using var otherControl = new VelaTerminalControl();
        await using var otherTab = new TerminalTabViewModel(otherControl, Shell());
        var main = new MainWindowViewModel();
        System.Reflection.PropertyInfo active = typeof(MainWindowViewModel).GetProperty(nameof(MainWindowViewModel.ActiveTerminalTab))!;
        active.SetValue(main, tab);
        MainWindowViewModel? prevMain = VelaUiHost.MainViewModel;
        VelaUiHost.MainViewModel = main;
        try
        {
            var view = new TerminalTabView(tab);
            ui.Mount(view);
            NodeId input = ui.Arena.CreateNode(ElementTag.Input, "OtherInput");
            ui.Arena.SetTabIndex(input, 0);
            ui.Arena.AppendChild(ui.Session.Context.Root, input);
            Paint(ui);

            _ = ui.Session.Context.Focus.Focus(input, FocusOrigin.Programmatic);
            view.FocusTerminal();
            active.SetValue(main, otherTab);
            Paint(ui);
            Assert.AreEqual(input, ui.Session.Context.Focus.FocusedNode, "排队后切换标签不得抢回焦点。");
            Assert.IsFalse(control.IsFocused);
        }
        finally
        {
            VelaUiHost.MainViewModel = prevMain;
        }
    }, width: 800, height: 480);

    private static Task DrainWritesAsync(TerminalTabViewModel tab) =>
        (Task)typeof(Terminal.SshTerminalBridge)
            .GetMethod("DrainWritesAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(tab.Bridge, null)!;

    private static IShellStreamWrapper Shell()
    {
        IShellStreamWrapper shell = Substitute.For<IShellStreamWrapper>();
        shell.CanRead.Returns(false);
        shell.CanWrite.Returns(true);
        shell.WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        return shell;
    }

    private static TerminalFixture ShowTerminal(
        WowUiTestSession ui,
        TerminalTabViewModel tab,
        ISharedCredentialRepository repository)
    {
        var main = new MainWindowViewModel();
        typeof(MainWindowViewModel).GetProperty(nameof(MainWindowViewModel.ActiveTerminalTab))!.SetValue(main, tab);
        MainWindowViewModel? prevMain = VelaUiHost.MainViewModel;
        Func<ISharedCredentialRepository?> prevRepo = TerminalTabView.RepositoryFactory;
        VelaUiHost.MainViewModel = main;
        TerminalTabView.RepositoryFactory = () => repository;

        var view = new TerminalTabView(tab);
        ui.Mount(view);
        Paint(ui);
        return new TerminalFixture(view, prevMain, prevRepo);
    }

    private static void Paint(WowUiTestSession ui)
    {
        XTestWire.PumpUi();
        _ = ui.RenderFrame();
        XTestWire.PumpUi();
    }

    /// <summary>向视图根节点派发键盘事件；未被密码弹层/视图消费时继续落到终端控件。</summary>
    private static void Press(WowUiTestSession ui, TerminalTabView view, VelaTerminalControl control, TerminalKey key)
    {
        var viewEvt = new RoutedEvent(EventKind.KeyDown, view.RootNode)
        {
            KeyCode = (ushort)key,
            Modifiers = InputModifiers.None
        };
        ui.Arena.DispatchEvent(viewEvt);
        if (!viewEvt.IsDefaultPrevented && !viewEvt.IsPropagationStopped)
        {
            var termEvt = new RoutedEvent(EventKind.KeyDown, control.RootNode)
            {
                KeyCode = (ushort)key,
                Modifiers = InputModifiers.None
            };
            ui.Arena.DispatchEvent(termEvt);
        }
        Paint(ui);
    }

    private static int Subscribers(VelaTerminalControl control, string eventName) =>
        (typeof(VelaTerminalControl)
            .GetField(eventName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(control) as Delegate)?.GetInvocationList().Length ?? 0;

    private static List<byte> CaptureWrites(IShellStreamWrapper shell)
    {
        var writes = new List<byte>();
        shell.WriteAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                writes.AddRange(call.ArgAt<byte[]>(0).AsSpan(call.ArgAt<int>(1), call.ArgAt<int>(2)).ToArray());
                return Task.CompletedTask;
            });
        return writes;
    }

    private sealed class TerminalFixture(
        TerminalTabView view,
        MainWindowViewModel? prevMain,
        Func<ISharedCredentialRepository?> prevRepo) : IDisposable
    {
        public TerminalTabView View { get; } = view;

        public void Dispose()
        {
            TerminalTabView.RepositoryFactory = prevRepo;
            VelaUiHost.MainViewModel = prevMain;
        }
    }
}
