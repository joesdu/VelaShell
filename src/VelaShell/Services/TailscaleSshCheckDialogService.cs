using VelaShell.Core.Resources;
using VelaShell.Core.Ssh;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Desktop;

namespace VelaShell.Services;

/// <summary>按实际认证跳管理非模态窗口;通知仅等待 UI 操作,不等待用户验证。</summary>
public sealed class TailscaleSshCheckDialogService(Func<WowUIDesktopSession?>? ownerProvider = null)
{
    private readonly Dictionary<Guid, WaitingWindow> _windows = [];

    /// <summary>显示/更新立即返回;结束通知在窗口关闭、取消注册解除后返回。</summary>
    public Task HandleAsync(TailscaleSshCheckNotification notification) =>
        VelaUiDispatcher.InvokeAsync(async () =>
        {
            await HandleOnUiAsync(notification);
            return true;
        });

    private async Task HandleOnUiAsync(TailscaleSshCheckNotification notification)
    {
        if (notification.VerificationUri is null)
        {
            if (_windows.TryGetValue(notification.AttemptId, out WaitingWindow? ending))
            {
                ending.Close();
                await ending.Closed.Task;
            }
            return;
        }
        if (notification.CancellationToken.IsCancellationRequested)
        {
            return;
        }
        if (_windows.TryGetValue(notification.AttemptId, out WaitingWindow? existing))
        {
            existing.ViewModel.UpdateVerificationUri(notification.VerificationUri);
            return;
        }

        WaitingWindow? waiting = null;
        try
        {
            WowUIDesktopSession? owner = ownerProvider?.Invoke() ?? VelaUiHost.MainSession;
            if (!TailscaleSshCheckUri.IsAllowed(notification.VerificationUri)
                || notification.Cancel is not { } cancel
                || owner is not { IsClosed: false })
            {
                throw UiUnavailable();
            }

            TailscaleSshCheckView? view = null;
            var vm = new TailscaleSshCheckViewModel(
                notification.Target,
                notification.VerificationUri,
                static uri => Task.FromResult(VelaUiHost.TryOpenExternalUrl(uri.AbsoluteUri)),
                static text => VelaUiHost.Clipboard.SetTextAsync(text).AsTask(),
                () =>
                {
                    try
                    {
                        cancel();
                    }
                    finally
                    {
                        view?.RequestClose();
                    }
                },
                notification.ExpiresAt);

            view = new TailscaleSshCheckView(vm);
            waiting = new(view, vm);
            WaitingWindow entry = waiting;

            view.Closed += () =>
            {
                vm.Complete();
                entry.Registration.Unregister();
                if (_windows.TryGetValue(notification.AttemptId, out WaitingWindow? current)
                    && ReferenceEquals(current, entry))
                {
                    _windows.Remove(notification.AttemptId);
                }
                entry.Closed.TrySetResult();
            };

            _windows.Add(notification.AttemptId, entry);
            WowUIDesktopSession? session = VelaWindowHost.OpenToolWindow(
                view,
                Strings.Get("Ssh_TailscaleCheckTitle"),
                width: 460,
                height: 280,
                minWidth: 380f,
                minHeight: 220f,
                owner: owner);
            if (session is null)
            {
                throw UiUnavailable();
            }

            entry.Registration = notification.CancellationToken.Register(() =>
                VelaUiDispatcher.Post(entry.Close));
            if (notification.CancellationToken.IsCancellationRequested)
            {
                entry.Close();
            }
        }
        catch (Exception)
        {
            if (waiting is not null)
            {
                waiting.ViewModel.Complete();
                waiting.Registration.Unregister();
                _windows.Remove(notification.AttemptId);
                try
                {
                    waiting.View.RequestClose();
                }
                catch (Exception)
                {
                    // 保留安全的创建失败原因,不传播平台异常。
                }
            }
            // 创建失败不是用户取消,且原平台异常可能含敏感链接。
            throw UiUnavailable();
        }
    }

    private static VelaSshTailscaleAuthenticationException UiUnavailable() =>
        new(Strings.Get("SshErr_TailscaleCheckUiUnavailable"));

    private sealed class WaitingWindow(TailscaleSshCheckView view, TailscaleSshCheckViewModel viewModel)
    {
        public TailscaleSshCheckView View { get; } = view;
        public TailscaleSshCheckViewModel ViewModel { get; } = viewModel;
        public CancellationTokenRegistration Registration { get; set; }
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Close()
        {
            ViewModel.Complete();
            Registration.Unregister();
            if (!Closed.Task.IsCompleted)
            {
                View.RequestClose();
            }
        }
    }
}
