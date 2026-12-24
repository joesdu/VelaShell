using VelaShell.Core.Ssh;
using VelaShell.Views;
using WowUI.Desktop;

namespace VelaShell.Services;

/// <summary>
/// keyboard-interactive(2FA / OTP):在 UI 线程弹 <see cref="KeyboardInteractivePromptDialog" />,交回用户的答案。
/// </summary>
public sealed class KeyboardInteractivePromptDialogService : IKeyboardInteractivePrompt
{
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>?> AskAsync(KeyboardInteractiveRequest request, CancellationToken cancellationToken)
    {
        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<string>? answers = await VelaUiDispatcher.InvokeAsync(async () =>
            {
                if (cancellationToken.IsCancellationRequested
                    || VelaUiHost.MainSession is not { IsClosed: false } owner)
                {
                    return null;
                }
                try
                {
                    return await KeyboardInteractivePromptDialog.ShowAsync(request, cancellationToken, owner);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    return null;
                }
            });
            cancellationToken.ThrowIfCancellationRequested();
            return answers;
        }
        finally
        {
            _oneAtATime.Release();
        }
    }
}
