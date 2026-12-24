using VelaShell.Core.Data;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Desktop;

namespace VelaShell.Services.MasterPassword;

/// <summary>
/// 交互式解锁(<see cref="IMasterPasswordPrompt" /> 的界面实现):主窗口在时一律交给主窗口的锁屏,等它解开;
/// 同一时刻只有一个请求由 <c>MasterPasswordService</c> 保证,这里只管等。
/// </summary>
/// <remarks>
/// 解锁框(<see cref="MasterPasswordDialogView" />)只在锁屏用不上时才弹:没有主窗口(headless 外壳),
/// 或者此刻有模态框开着(锁屏在被禁用的主窗口上点不动)。
/// </remarks>
public sealed class MasterPasswordPromptDialogService(
    Func<IMasterPasswordService?> service,
    Action<string>? notify = null,
    Func<MainWindowViewModel?>? lockScreenHost = null)
    : IMasterPasswordPrompt
{
    /// <inheritdoc />
    public Task<bool> PromptUnlockAsync(CancellationToken cancellationToken) =>
        VelaUiDispatcher.InvokeAsync(ShowAsync);

    private async Task<bool> ShowAsync()
    {
        if (service() is not { } masterPassword)
        {
            return false;
        }
        if (lockScreenHost?.Invoke() is { } host && LockScreenUsable())
        {
            bool unlocked = await host.WaitForLockScreenAsync();
            return unlocked && !masterPassword.IsLocked;
        }
        if (Owner() is not { } owner)
        {
            return false;
        }
        var viewModel = new MasterPasswordDialogViewModel(masterPassword, MasterPasswordDialogMode.Unlock);
        bool done = await MasterPasswordDialogView.ShowAsync(viewModel, owner);
        if (viewModel.CompletionNotice is { } notice)
        {
            notify?.Invoke(notice);
        }
        return done && !masterPassword.IsLocked;
    }

    /// <summary>主窗口在,而且没有模态框把它禁用着。</summary>
    private static bool LockScreenUsable() =>
        VelaUiHost.MainSession is { IsClosed: false, HasActiveModalChild: false };

    private static WowUIDesktopSession? Owner()
    {
        if (VelaUiHost.Windows is { OpenWindows: { Count: > 0 } open })
        {
            for (int i = open.Count - 1; i >= 0; i--)
            {
                if (!open[i].IsClosed)
                {
                    return open[i];
                }
            }
        }
        return VelaUiHost.MainSession is { IsClosed: false } main ? main : null;
    }
}
