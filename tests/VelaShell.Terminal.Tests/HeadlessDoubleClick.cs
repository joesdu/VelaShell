using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace VelaShell.Terminal.Tests;

/// <summary>headless 下不受机器快慢影响的双击。</summary>
/// <remarks>
/// <para>
/// 连着两次 <c>window.MouseDown</c> 不一定算双击:Avalonia 的 <c>MouseDevice</c> 按事件时间戳数次数,
/// 两次按下相隔超过 <c>DefaultPlatformSettings.GetDoubleTapTime</c> 的 500 ms 就把第二次当成新的单击
/// (<c>ClickCount</c> = 1),而 headless 窗口的时间戳取的是真实的 <c>Stopwatch</c>。CI 的 macOS 机器偶尔
/// 一卡就超过,双击选词变成一次空的单击选区(run 48148117354,<c>SoftWrapCopyTests</c>)。
/// </para>
/// <para>
/// 这个时长改不了:它来自 <c>AvaloniaLocator</c> 里登记的 <c>IPlatformSettings</c>,属 Avalonia 私有 API。
/// 所以第一下照常走 headless 输入,第二下直接派发 <c>ClickCount</c> = 2 的按下与松开。
/// 终端控件只看 <see cref="PointerPressedEventArgs.ClickCount" />,数次数本来就是 Avalonia 的事,
/// 这里绕开的只是它的计时。
/// </para>
/// </remarks>
internal static class HeadlessDoubleClick
{
    private const RawInputModifiers KeyboardModifiers =
        RawInputModifiers.Alt | RawInputModifiers.Control | RawInputModifiers.Shift | RawInputModifiers.Meta;

    /// <summary>在窗口坐标 <paramref name="point" /> 处用左键双击。</summary>
    public static void DoubleClick(Window window, Point point, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.MouseDown(point, MouseButton.Left, modifiers);
        window.MouseUp(point, MouseButton.Left, modifiers);
        Dispatcher.UIThread.RunJobs();

        Interactive target = window.InputHitTest(point) as Interactive
            ?? throw new InvalidOperationException($"窗口坐标 {point} 处没有能接收输入的元素。");
        var keys = (KeyModifiers)(int)(modifiers & KeyboardModifiers);
        var timestamp = (ulong)Environment.TickCount64;
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);

        target.RaiseEvent(new PointerPressedEventArgs(
            target, pointer, window, point, timestamp,
            new PointerPointProperties(modifiers | RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            keys, clickCount: 2));
        target.RaiseEvent(new PointerReleasedEventArgs(
            target, pointer, window, point, timestamp,
            new PointerPointProperties(modifiers, PointerUpdateKind.LeftButtonReleased),
            keys, MouseButton.Left));
        Dispatcher.UIThread.RunJobs();
    }
}
