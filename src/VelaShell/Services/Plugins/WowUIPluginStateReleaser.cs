using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Infrastructure.Plugins;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Services.Plugins;

/// <summary>
/// 进程内插件卸载前清理宿主 WowUI 侧与该插件关联的共享状态（如图片注册表条目与插件登记的缓存回调），
/// 避免残留强引用阻止可收集 ALC 回收。
/// </summary>
internal sealed class WowUIPluginStateReleaser : IPluginSharedStateReleaser
{
    private static readonly ILogger Log = AppLog.For("Plugins");
    private static readonly ConcurrentDictionary<string, ConcurrentBag<ImageKey>> PluginImageKeys = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, ConcurrentBag<Action>> PluginCleanupActions = new(StringComparer.Ordinal);

    /// <summary>登记插件在宿主图片注册表中注册的 <see cref="ImageKey" />，卸载时自动注销。</summary>
    public static void TrackImageKey(string pluginId, ImageKey key)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || key.IsNone)
        {
            return;
        }
        PluginImageKeys.GetOrAdd(pluginId, static _ => []).Add(key);
    }

    /// <summary>登记插件卸载时需要在 UI 线程执行的附加状态清理动作。</summary>
    public static void TrackCleanup(string pluginId, Action cleanup)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || cleanup is null)
        {
            return;
        }
        PluginCleanupActions.GetOrAdd(pluginId, static _ => []).Add(cleanup);
    }

    /// <inheritdoc />
    public void Release(string pluginId, IReadOnlyList<Type> types)
    {
        _ = types;
        VelaUiDispatcher.Post(() =>
        {
            try
            {
                if (PluginImageKeys.TryRemove(pluginId, out ConcurrentBag<ImageKey>? keys)
                    && VelaUiHost.MainPipeline?.Images is { } registry)
                {
                    while (keys.TryTake(out ImageKey key))
                    {
                        registry.Unregister(key);
                    }
                }
                if (PluginCleanupActions.TryRemove(pluginId, out ConcurrentBag<Action>? actions))
                {
                    while (actions.TryTake(out Action? action))
                    {
                        action();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.LogWarning("Could not release WowUI state of '{PluginId}': {Error}", pluginId, ex.Message);
            }
        });
    }
}
