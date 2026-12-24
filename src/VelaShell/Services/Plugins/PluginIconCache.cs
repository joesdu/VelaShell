using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Services.Plugins;

/// <summary>
/// 插件管理窗口这一次打开期间的插件图标缓存（按插件目录存 <see cref="DecodedImage" /> 与 <see cref="ImageKey" />）。
/// 读盘、解码在后台，通知回调在 UI 线程。
/// </summary>
/// <param name="changed">某个插件目录的图标换了(<see langword="null" /> = 没有,显示首字母);UI 线程上调用。</param>
internal sealed class PluginIconCache(Action<string, DecodedImage?> changed) : IDisposable
{
    private static readonly ILogger Log = AppLog.For("PluginIcon");

    private sealed record Entry(string Stamp, DecodedImage? Icon, ImageKey Key);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private Dictionary<string, string> _wanted = new(StringComparer.Ordinal);

    private bool _running;
    private bool _rerun;
    private bool _disposed;

    /// <summary>返回指定插件目录对应的稳定 <see cref="ImageKey" />。</summary>
    public static ImageKey KeyFor(string directory) => ImageKey.FromUri($"velashell://plugin-icon/{directory}");

    /// <summary>已经解出来的图标;没有图标或还没读到时为 <see langword="null" />。</summary>
    public DecodedImage? Get(string directory) => _entries.GetValueOrDefault(directory)?.Icon;

    /// <summary>列表重建之后调一次:放掉已经不在的插件的图标,再在后台把每个插件的图标文件核一遍。</summary>
    public void Refresh(IEnumerable<(string Id, string Directory)> plugins)
    {
        if (_disposed)
        {
            return;
        }
        _wanted = new(StringComparer.Ordinal);
        foreach ((string id, string directory) in plugins)
        {
            _wanted[directory] = id;
        }
        foreach (string gone in _entries.Keys.Where(directory => !_wanted.ContainsKey(directory)).ToArray())
        {
            Remove(gone);
        }
        _rerun = true;
        if (!_running)
        {
            _running = true;
            FireAndForget.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        try
        {
            while (_rerun && !_disposed)
            {
                _rerun = false;
                foreach ((string directory, string id) in _wanted.ToArray())
                {
                    string? known = _entries.GetValueOrDefault(directory)?.Stamp;
                    Entry? loaded = await Task.Run(() => Load(id, directory, known)).ConfigureAwait(true);
                    if (loaded is null)
                    {
                        continue;
                    }
                    if (_disposed || !_wanted.ContainsKey(directory))
                    {
                        continue;
                    }
                    DecodedImage? old = Get(directory);
                    _entries[directory] = loaded;
                    SyncImageRegistry(loaded.Key, loaded.Icon);
                    if (old is not null || loaded.Icon is not null)
                    {
                        changed(directory, loaded.Icon);
                    }
                }
            }
        }
        finally
        {
            _running = false;
        }
    }

    private static Entry? Load(string id, string directory, string? known)
    {
        string stamp = "";
        ImageKey key = KeyFor(directory);
        try
        {
            if (PluginIconFile.Read(directory) is not { } png)
            {
                return known == stamp ? null : new(stamp, null, key);
            }
            stamp = Convert.ToHexString(SHA256.HashData(png));
            return known == stamp ? null : new(stamp, PluginIconFile.Decode(png), key);
        }
        catch (Exception ex)
        {
            if (stamp.Length == 0)
            {
                stamp = ex.Message;
            }
            if (known == stamp)
            {
                return null;
            }
            Log.LogWarning("Icon of plugin {Id} ignored: {Error}", id, ex.Message);
            return new(stamp, null, key);
        }
    }

    private void Remove(string directory)
    {
        if (_entries.Remove(directory, out Entry? entry))
        {
            SyncImageRegistry(entry.Key, null);
            if (entry.Icon is not null)
            {
                changed(directory, null);
            }
        }
    }

    private static void SyncImageRegistry(ImageKey key, DecodedImage? image)
    {
        ImageSourceRegistry? registry = VelaUiHost.MainPipeline?.Images;
        if (registry is null || key.IsNone)
        {
            return;
        }
        if (image is not null)
        {
            registry.Register(key, image);
        }
        else
        {
            registry.Unregister(key);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        foreach (string directory in _entries.Keys.ToArray())
        {
            Remove(directory);
        }
    }
}
