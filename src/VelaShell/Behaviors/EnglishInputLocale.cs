using System.Runtime.InteropServices;
using VelaShell.Services;
using WowUI.Core;

namespace VelaShell.Behaviors;

/// <summary>
/// 在输入节点获得焦点期间临时切换到已加载的英文键盘布局（并在 Windows 上关闭 IME 组字），
/// 失去焦点或卸载时自动恢复原布局与 IME 状态。
/// </summary>
public static partial class EnglishInputLocale
{
    internal static Func<IInputLocaleSwitcher> InputLocaleSwitcherFactory { get; set; } =
        static () => new InputLocaleSwitcher(new WindowsKeyboardLayoutNative());

    /// <summary>
    /// 挂接到指定的 WowUI 节点：监听 <see cref="EventKind.Focus" /> 与 <see cref="EventKind.Blur" />，
    /// 释放返回的 <see cref="IDisposable" /> 即解除监听并恢复原输入法状态。
    /// </summary>
    public static IDisposable Attach(NodeArena arena, NodeId node)
    {
        ArgumentNullException.ThrowIfNull(arena);
        if (node.IsNone || !arena.IsAlive(node))
        {
            return new ActionDisposable(static () => { });
        }

        var state = new NodeLocaleState(InputLocaleSwitcherFactory());

        void OnFocus(RoutedEvent _) => state.Activate();
        void OnBlur(RoutedEvent _) => state.Restore();

        arena.AddEventListener(node, EventKind.Focus, OnFocus);
        arena.AddEventListener(node, EventKind.Blur, OnBlur);

        if ((arena.GetState(node) & ElementStateFlags.Focus) != 0)
        {
            state.Activate();
        }

        return new ActionDisposable(() =>
        {
            if (arena.IsAlive(node))
            {
                arena.RemoveEventListener(node, EventKind.Focus, OnFocus);
                arena.RemoveEventListener(node, EventKind.Blur, OnBlur);
            }
            state.Restore();
        });
    }

    private sealed class NodeLocaleState(IInputLocaleSwitcher switcher)
    {
        private bool _localeSwitched;
        private nint _priorLayout;
        private bool _imeClosed;
        private bool _priorImeOpen;

        public void Activate()
        {
            if (!_localeSwitched && switcher.TrySelectEnglish(out nint prior))
            {
                _localeSwitched = true;
                _priorLayout = prior;
            }
            TrySetImeAsciiMode();
        }

        public void Restore()
        {
            RestoreImeMode();
            if (!_localeSwitched)
            {
                return;
            }
            _localeSwitched = false;
            switcher.Restore(_priorLayout);
            _priorLayout = nint.Zero;
        }

        private void TrySetImeAsciiMode()
        {
            if (!OperatingSystem.IsWindows() || _imeClosed)
            {
                return;
            }
            try
            {
                nint hwnd = GetFocus();
                if (hwnd == nint.Zero)
                {
                    return;
                }
                nint himc = ImmGetContext(hwnd);
                if (himc == nint.Zero)
                {
                    return;
                }
                try
                {
                    bool wasOpen = ImmGetOpenStatus(himc);
                    if (wasOpen)
                    {
                        _priorImeOpen = true;
                        _imeClosed = ImmSetOpenStatus(himc, false);
                    }
                }
                finally
                {
                    _ = ImmReleaseContext(hwnd, himc);
                }
            }
            catch
            {
                // IME 切换为非关键增强；不可用时静默回退。
            }
        }

        private void RestoreImeMode()
        {
            if (!OperatingSystem.IsWindows() || !_imeClosed)
            {
                return;
            }
            _imeClosed = false;
            if (!_priorImeOpen)
            {
                return;
            }
            _priorImeOpen = false;
            try
            {
                nint hwnd = GetFocus();
                if (hwnd == nint.Zero)
                {
                    return;
                }
                nint himc = ImmGetContext(hwnd);
                if (himc == nint.Zero)
                {
                    return;
                }
                try
                {
                    _ = ImmSetOpenStatus(himc, true);
                }
                finally
                {
                    _ = ImmReleaseContext(hwnd, himc);
                }
            }
            catch
            {
                // IME 恢复失败不阻断焦点流转。
            }
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "GetFocus")]
    private static partial nint GetFocus();

    [LibraryImport("imm32.dll", EntryPoint = "ImmGetContext")]
    private static partial nint ImmGetContext(nint hWnd);

    [LibraryImport("imm32.dll", EntryPoint = "ImmGetOpenStatus")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImmGetOpenStatus(nint hImc);

    [LibraryImport("imm32.dll", EntryPoint = "ImmSetOpenStatus")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImmSetOpenStatus(nint hImc, [MarshalAs(UnmanagedType.Bool)] bool fOpen);

    [LibraryImport("imm32.dll", EntryPoint = "ImmReleaseContext")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImmReleaseContext(nint hWnd, nint hImc);
}
