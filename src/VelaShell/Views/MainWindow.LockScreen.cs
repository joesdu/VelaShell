using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Microsoft.Extensions.Logging;
using VelaShell.Services;
using VelaShell.ViewModels;

namespace VelaShell.Views;

/// <summary>
/// 主密码锁屏的窗口层接线(锁屏本身见 <see cref="LockScreenView" />,状态在 <see cref="MainWindowViewModel.IsLockScreenVisible" />)。
/// </summary>
/// <remarks>
/// <para>
/// 锁屏只盖得住主窗口。别的窗口(设置、插件管理、远程文件编辑器、X 窗口、插件面板……)在锁屏出现时一并处理:
/// 模态对话框关掉(等同取消 —— 它把主窗口禁用着,不关的话锁屏点不动);非模态的藏起来,解锁后按原来的所有者再显示。
/// 关不掉的模态框(拦了 Closing)也只能藏起来,再显示时就不再是模态的了。
/// </para>
/// <para>
/// 快捷键:锁屏期间 <c>Window.KeyBindings</c> 一条都不登记(<see cref="ApplyKeymap" />),按键全交给锁屏上的输入框;解锁后按当前键位表重建。
/// </para>
/// </remarks>
public partial class MainWindow
{
    private MainWindowViewModel? _lockScreenHooked;

    /// <summary>为锁屏藏起来的窗口与它原来的所有者(解锁后按这个顺序倒着显示回去)。</summary>
    private readonly List<(Window Window, Window? Owner)> _hiddenForLockScreen = [];

    private void HookLockScreen()
    {
        if (DataContext is not MainWindowViewModel vm || ReferenceEquals(vm, _lockScreenHooked))
        {
            return;
        }
        _lockScreenHooked?.LockScreenVisibilityChanged -= OnLockScreenVisibilityChanged;
        _lockScreenHooked = vm;
        vm.LockScreenVisibilityChanged += OnLockScreenVisibilityChanged;
        if (vm.IsLockScreenVisible)
        {
            OnLockScreenVisibilityChanged(true);
        }
    }

    private void OnLockScreenVisibilityChanged(bool visible) => RunOnUiThread(() =>
    {
        CoverWindowContent(visible);
        if (visible)
        {
            // 焦点留在终端里的话,锁屏表单出来之前的那几拍按键还会打进远端。
            LockScreenHost.Focus(); // 锁屏根自己可聚焦(不画焦点框),表单出来后再移到输入框
            HideOtherWindowsForLockScreen();
        }
        else
        {
            RestoreWindowsAfterLockScreen();
            if (DataContext is MainWindowViewModel vm)
            {
                FocusActiveTerminal(vm);
            }
        }
        ApplyKeymap(_keymapService?.Current ?? ShortcutKeymap.Default);
    });

    /// <summary>
    /// 锁屏盖着时,标题栏以下与它同一行的别的层(会话树、终端、文件栏、状态栏、各种浮层与提示)一律不画、不参与命中。
    /// </summary>
    /// <remarks>
    /// 用 <c>Opacity = 0</c> 而不是 <c>IsVisible = false</c>:不可见的控件不参与布局,终端会被量成零尺寸、把窗口大小改动发给远端;
    /// 透明只是不画,布局与连接都不受影响。底色令牌在设了背景图片时是透明的,所以不能指望锁屏自己的底色把底下盖住。
    /// </remarks>
    private void CoverWindowContent(bool covered)
    {
        foreach (Control child in WindowGrid.Children)
        {
            if (Grid.GetRow(child) != 1 || ReferenceEquals(child, LockScreenHost))
            {
                continue;
            }
            child.Opacity = covered ? 0 : 1;
            child.IsHitTestVisible = !covered;
        }
    }

    private void HideOtherWindowsForLockScreen()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }
        // 后开的先处理:叠在对话框上的对话框先关,它的所有者才关得掉。
        foreach (Window window in desktop.Windows.Reverse().ToArray())
        {
            if (ReferenceEquals(window, this) || !window.IsVisible)
            {
                continue;
            }
            try
            {
                if (window.IsDialog)
                {
                    window.Close();
                    if (!window.IsVisible)
                    {
                        continue;
                    }
                }
                var owner = window.Owner as Window;
                window.Hide();
                _hiddenForLockScreen.Add((window, owner));
            }
            catch (Exception ex)
            {
                SecretsLog.LogWarning("Could not hide {Window} for the lock screen: {Error}", window.GetType().Name, ex.Message);
            }
        }
    }

    private void RestoreWindowsAfterLockScreen()
    {
        (Window Window, Window? Owner)[] hidden = [.. _hiddenForLockScreen];
        _hiddenForLockScreen.Clear();
        for (int i = hidden.Length - 1; i >= 0; i--)
        {
            (Window window, Window? owner) = hidden[i];
            try
            {
                if (owner is { IsVisible: true })
                {
                    window.Show(owner);
                }
                else
                {
                    window.Show();
                }
            }
            catch (InvalidOperationException ex)
            {
                if (SecretsLog.IsEnabled(LogLevel.Debug))
                {
                    // 藏着的时候被代码关掉了(插件面板随插件停用等):不用再显示。
                    SecretsLog.LogDebug("Did not restore {Window} after unlocking: {Error}", window.GetType().Name, ex.Message);
                }
            }
        }
    }
}
