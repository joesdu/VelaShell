using Microsoft.Extensions.Logging;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.Platform.Abstractions;

namespace VelaShell.Views;

/// <summary>
/// 主密码锁屏的窗口层接线（锁屏本身见 <see cref="LockScreenView" />，状态在 <see cref="MainWindowViewModel.IsLockScreenVisible" />）。
/// </summary>
public partial class MainWindow
{
    private MainWindowViewModel? _lockScreenHooked;

    /// <summary>当前由主窗口打开的非模态工具窗口集合；锁屏时自动最小化/关闭，避免泄密。</summary>
    private readonly List<VelaToolWindowComponent> _trackedToolWindows = [];

    /// <summary>锁屏期间最小化的工具窗口，解锁后按原序恢复。</summary>
    private readonly List<VelaToolWindowComponent> _minimizedForLockScreen = [];

    private void TrackToolWindow(VelaToolWindowComponent window)
    {
        _trackedToolWindows.RemoveAll(w => w.WindowSession is null || w.WindowSession.IsClosed);
        if (!_trackedToolWindows.Contains(window))
        {
            _trackedToolWindows.Add(window);
            window.Closed += () =>
            {
                _trackedToolWindows.Remove(window);
                _minimizedForLockScreen.Remove(window);
            };
        }
    }

    private void HookLockScreen()
    {
        if (ViewModel is not { } vm || ReferenceEquals(vm, _lockScreenHooked))
        {
            return;
        }
        if (_lockScreenHooked is not null)
        {
            _lockScreenHooked.LockScreenVisibilityChanged -= OnLockScreenVisibilityChanged;
        }
        _lockScreenHooked = vm;
        vm.LockScreenVisibilityChanged += OnLockScreenVisibilityChanged;
        if (vm.IsLockScreenVisible)
        {
            OnLockScreenVisibilityChanged(true);
        }
    }

    private void OnLockScreenVisibilityChanged(bool visible) => VelaUiDispatcher.Post(() =>
    {
        _contentCovered.Value = visible;
        if (visible)
        {
            _lockScreen?.FocusRoot();
            HideOtherWindowsForLockScreen();
        }
        else
        {
            RestoreWindowsAfterLockScreen();
            if (ViewModel is { } vm)
            {
                FocusActiveTerminal(vm);
            }
        }
    });

    private void HideOtherWindowsForLockScreen()
    {
        _trackedToolWindows.RemoveAll(w => w.WindowSession is null || w.WindowSession.IsClosed);
        foreach (VelaToolWindowComponent tool in _trackedToolWindows.ToArray())
        {
            try
            {
                if (tool.WindowSession is { IsClosed: false } session
                    && session.Window.WindowState != WindowVisualState.Minimized)
                {
                    session.Window.Minimize();
                    if (!_minimizedForLockScreen.Contains(tool))
                    {
                        _minimizedForLockScreen.Add(tool);
                    }
                }
            }
            catch (Exception ex)
            {
                SecretsLog.LogWarning("Could not minimize {Window} for the lock screen: {Error}", tool.GetType().Name, ex.Message);
            }
        }
    }

    private void RestoreWindowsAfterLockScreen()
    {
        VelaToolWindowComponent[] hidden = [.. _minimizedForLockScreen];
        _minimizedForLockScreen.Clear();
        foreach (VelaToolWindowComponent tool in hidden)
        {
            try
            {
                if (tool.WindowSession is { IsClosed: false } session)
                {
                    session.Window.Restore();
                }
            }
            catch (Exception ex)
            {
                if (SecretsLog.IsEnabled(LogLevel.Debug))
                {
                    SecretsLog.LogDebug("Did not restore {Window} after unlocking: {Error}", tool.GetType().Name, ex.Message);
                }
            }
        }
    }
}
