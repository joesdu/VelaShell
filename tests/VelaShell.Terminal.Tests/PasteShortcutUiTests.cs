using System.Reflection;
using System.Runtime.CompilerServices;
using VelaShell.Terminal.Emulation;
using VelaShell.Terminal.Rendering;
using WowUI.Core;

namespace VelaShell.Terminal.Tests;

/// <summary>
/// 回归 #265：Ctrl+Shift+V 的多行粘贴确认框弹两次、粘贴两遍。
/// 断言落在「事件同步返回时已停止冒泡并阻止默认行为」以及父级冒泡监听器不会收到事件。
/// </summary>
[TestClass]
[TestCategory("PasteShortcutUi")]
public class PasteShortcutUiTests
{
    [TestMethod]
    public void CtrlShiftV_WithMultilineClipboard_IsHandledSynchronouslyAndDoesNotBubbleUnconsumed()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { ConfirmMultilinePaste = true }, 480f, 320f);
        host.Control.Focus();

        Assert.IsTrue(host.Clipboard.SetText("hostname\r\nwhoami\r\n"));

        var neverCompletes = new TaskCompletionSource<bool>();
        int confirmCalls = 0;
        host.Control.MultilinePasteConfirmation = _ =>
        {
            confirmCalls++;
            return neverCompletes.Task;
        };

        int bubbledToParent = 0;
        host.Arena.AddEventListener(host.RootNode, EventKind.KeyDown, _ => bubbledToParent++, useCapture: false);

        RoutedEvent evt = host.KeyDown(TerminalKey.V, KeyModifiers.Control | KeyModifiers.Shift);

        Assert.IsTrue(evt.IsPropagationStopped, "Ctrl+Shift+V 必须在处理器同步返回前停止冒泡。");
        Assert.IsTrue(evt.IsDefaultPrevented, "Ctrl+Shift+V 必须同步标记阻止默认行为。");
        Assert.AreEqual(0, bubbledToParent, "事件不得冒泡到父级，否则父级会再粘贴一次。");
        Assert.AreEqual(1, confirmCalls, "多行确认框只应弹一次。");

        neverCompletes.TrySetResult(false);
        host.Dispatcher.DrainPending();
    }

    [TestMethod]
    public void ShiftInsert_TakesSamePastePath_AndIsHandledSynchronously()
    {
        using var host = TerminalTestHost.Create(new VelaTerminalControl { ConfirmMultilinePaste = true }, 480f, 320f);
        host.Control.Focus();

        Assert.IsTrue(host.Clipboard.SetText("a\r\nb\r\n"));

        var neverCompletes = new TaskCompletionSource<bool>();
        host.Control.MultilinePasteConfirmation = _ => neverCompletes.Task;

        RoutedEvent evt = host.KeyDown(TerminalKey.Insert, KeyModifiers.Shift);

        Assert.IsTrue(evt.IsPropagationStopped);
        Assert.IsTrue(evt.IsDefaultPrevented);

        neverCompletes.TrySetResult(false);
        host.Dispatcher.DrainPending();
    }

    [TestMethod]
    public void OnKeyDown_IsNotAsync_SoHandledCanNeverBeSetTooLate()
    {
        MethodInfo? onKeyDown = typeof(VelaTerminalControl).GetMethod(
            "OnKeyDown",
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(RoutedEvent)]);

        Assert.IsNotNull(onKeyDown);
        Assert.IsNull(
            onKeyDown.GetCustomAttribute<AsyncStateMachineAttribute>(),
            "VelaTerminalControl.OnKeyDown 必须是同步方法：async 处理器一遇 await 就地返回，"
            + "事件会继续冒泡到父级导致重复粘贴（#265）。");
    }
}
