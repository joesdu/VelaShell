using VelaShell.PluginSdk.Clipboard;

namespace VelaShell.Services.Plugins;

/// <summary>
/// 插件剪贴板能力(<see cref="IClipboardApi" />)的宿主实现:委托给 <see cref="VelaUiHost.Clipboard" />,
/// 调用从任意线程封送到 UI 线程。隔离插件同样路由到这里(经 RPC),语义一致。
/// </summary>
internal sealed class HostClipboard : IClipboardApi
{
    public Task<string?> GetTextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return VelaUiDispatcher.InvokeAsync(async () =>
            await VelaUiHost.Clipboard.GetTextAsync(cancellationToken).ConfigureAwait(false));
    }

    public Task SetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        return VelaUiDispatcher.InvokeAsync(async () =>
        {
            _ = await VelaUiHost.Clipboard.SetTextAsync(text, cancellationToken).ConfigureAwait(false);
            return true;
        });
    }
}
