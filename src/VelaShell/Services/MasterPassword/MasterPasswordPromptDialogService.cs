using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using VelaShell.Core.Data;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Services.MasterPassword;

/// <summary>
/// 交互式解锁(<see cref="IMasterPasswordPrompt" /> 的界面实现):主窗口在时一律交给主窗口的锁屏,等它解开;
/// 同一时刻只有一个请求由 <c>MasterPasswordService</c> 保证,这里只管等。
/// </summary>
/// <remarks>
/// 解锁框(<see cref="MasterPasswordDialogView" />)只在锁屏用不上时才弹:没有主窗口(headless 外壳),
/// 或者此刻有模态框开着(锁屏在被禁用的主窗口上点不动)—— 后者只发生在解不了锁、用户选了先不解锁之后。
/// </remarks>
public sealed class MasterPasswordPromptDialogService(
    Func<IMasterPasswordService?> service,
    Action<string>? notify = null,
    Func<MainWindowViewModel?>? lockScreenHost = null)
    : IMasterPasswordPrompt
{
    /// <inheritdoc />
    public Task<bool> PromptUnlockAsync(CancellationToken cancellationToken) =>
        Dispatcher.UIThread.InvokeAsync(ShowAsync);

    private async Task<bool> ShowAsync()
    {
        if (service() is not { } masterPassword)
        {
            return false;
        }
        if (lockScreenHost?.Invoke() is { } host && LockScreenUsable())
        {
            return await host.WaitForLockScreenAsync() && !masterPassword.IsLocked;
        }
        if (Owner() is not { } owner)
        {
            return false;
        }
        var viewModel = new MasterPasswordDialogViewModel(masterPassword, MasterPasswordDialogMode.Unlock);
        var dialog = new MasterPasswordDialogView { DataContext = viewModel };
        bool done = await dialog.ShowDialog<bool>(owner);
        if (viewModel.CompletionNotice is { } notice)
        {
            notify?.Invoke(notice); // 忘记主密码:说明旧密钥留在哪、已存的密码要重输
        }
        return done && !masterPassword.IsLocked;
    }

    /// <summary>主窗口在,而且没有模态框把它禁用着。</summary>
    private static bool LockScreenUsable()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow main } desktop)
        {
            return false;
        }
        return !desktop.Windows.Any(w => !ReferenceEquals(w, main) && w.IsVisible && w.IsDialog);
    }

    private static Window? Owner()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return null;
        }
        Window? active = desktop.Windows.FirstOrDefault(static w => w.IsActive && w.IsVisible);
        return active ?? (desktop.MainWindow is { IsVisible: true } main ? main : null);
    }
}
