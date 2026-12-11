using System.Security.Cryptography;
using Avalonia.Media.Imaging;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;

namespace VelaShell.Services.Plugins;

/// <summary>
/// 插件管理窗口这一次打开期间的插件图标,按插件目录存。读盘、解码在后台,别的都在 UI 线程上。
/// </summary>
/// <remarks>
/// 列表在插件状态每变一次时整个重建(<c>PluginManager.Changed</c>)。图标跟着行走的话,每次重建都会先闪一下首字母,
/// 所以放在这里:重建时 <see cref="Get" /> 直接给出上次那张,后台再核一遍文件,内容变了(插件升级了)才换。
/// 位图归这里所有:换下来的、插件没了的、窗口关了的都在这里释放,释放前先经 <c>changed</c> 让界面撒手。
/// </remarks>
/// <param name="changed">某个插件目录的图标换了(<see langword="null" /> = 没有,显示首字母);UI 线程上调用。</param>
internal sealed class PluginIconCache(Action<string, Bitmap?> changed) : IDisposable
{
    private static readonly ILogger Log = AppLog.For("PluginIcon");

    /// <param name="Stamp">文件内容的摘要,用不了时是原因。没变就不重新解码、也不重复记日志。</param>
    /// <param name="Icon">位图;用不了时为 <see langword="null" />。</param>
    private sealed record Entry(string Stamp, Bitmap? Icon);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>列表里现在有的插件:目录 → id。</summary>
    private Dictionary<string, string> _wanted = new(StringComparer.Ordinal);

    private bool _running;
    private bool _rerun;
    private bool _disposed;

    /// <summary>已经解出来的图标;没有图标或还没读到时为 <see langword="null" />。</summary>
    /// <param name="directory">插件目录。</param>
    public Bitmap? Get(string directory) => _entries.GetValueOrDefault(directory)?.Icon;

    /// <summary>列表重建之后调一次:放掉已经不在的插件的图标,再在后台把每个插件的图标文件核一遍。</summary>
    /// <param name="plugins">列表里的插件(id 与目录)。</param>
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
                        // 读的这段时间里窗口关了,或者插件卸载了。
                        loaded.Icon?.Dispose();
                        continue;
                    }
                    Bitmap? old = Get(directory);
                    _entries[directory] = loaded;
                    if (old is not null || loaded.Icon is not null)
                    {
                        changed(directory, loaded.Icon);
                    }
                    old?.Dispose();
                }
            }
        }
        finally
        {
            _running = false;
        }
    }

    /// <summary>读一个插件的图标;和 <paramref name="known" /> 那次一样就返回 <see langword="null" />。任何失败只记一条日志。</summary>
    private static Entry? Load(string id, string directory, string? known)
    {
        string stamp = "";
        try
        {
            if (PluginIconFile.Read(directory) is not { } png)
            {
                return known == stamp ? null : new(stamp, null);
            }
            stamp = Convert.ToHexString(SHA256.HashData(png));
            return known == stamp ? null : new(stamp, PluginIconFile.Decode(png));
        }
        catch (Exception ex)
        {
            // 读不出来的拿原因当摘要,解不出来的摘要已经算好:同一个毛病只记一次。
            if (stamp.Length == 0)
            {
                stamp = ex.Message;
            }
            if (known == stamp)
            {
                return null;
            }
            Log.LogWarning("Icon of plugin {Id} ignored: {Error}", id, ex.Message);
            return new(stamp, null);
        }
    }

    private void Remove(string directory)
    {
        if (_entries.Remove(directory, out Entry? entry) && entry.Icon is { } icon)
        {
            changed(directory, null);
            icon.Dispose();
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
