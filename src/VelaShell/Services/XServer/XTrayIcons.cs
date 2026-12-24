using VelaShell.XServer;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Services.XServer;

/// <summary>已停靠的 X 系统托盘图标快照条目（供宿主托盘栏或状态菜单呈现）。</summary>
internal sealed class XTrayIconEntry(XTopLevelWindow handle, string title, string? toolTip, DecodedImage? icon)
{
    public XTopLevelWindow Handle { get; } = handle;
    public string Title { get; set; } = title;
    public string? ToolTip { get; set; } = toolTip;
    public DecodedImage? Icon { get; set; } = icon;
    public TrayIconImage? TrayImage => Icon is { } img ? new TrayIconImage(img.Width, img.Height, img.Rgba8888Memory) : null;
}

/// <summary>
/// X 程序的托盘图标(F12)状态表:维护每个停靠进来的 X11 嵌入图标的标题、来源提示与渲染像素，
/// 支持去抖刷新像素与向服务端注入左/右键点击。只在 UI 线程上使用。
/// </summary>
internal sealed class XTrayIcons(Func<XTopLevelWindow, X11Server?> server, Func<bool> showSource)
{
    private static readonly TimeSpan RefreshDelay = TimeSpan.FromMilliseconds(200);

    private readonly Dictionary<XTopLevelWindow, XTrayIconEntry> _icons = [];
    private readonly HashSet<XTopLevelWindow> _stale = [];
    private IDisposable? _refreshHandle;

    /// <summary>托盘图标增删、提示变更或像素更新后触发。</summary>
    public event Action? Changed;

    /// <summary>此刻挂着的图标数。</summary>
    internal int Count => _icons.Count;

    /// <summary>当前全部 X 托盘图标条目快照。</summary>
    internal IReadOnlyCollection<XTrayIconEntry> Entries => _icons.Values;

    /// <summary>这个句柄是否是已停靠的托盘图标。</summary>
    public bool Contains(XTopLevelWindow handle) => _icons.ContainsKey(handle);

    /// <summary>图标停靠进来了:记录条目并初次采样像素。</summary>
    public void Add(XTopLevelWindow handle, string title)
    {
        if (_icons.ContainsKey(handle) || !handle.IsAlive)
        {
            return;
        }
        var entry = new XTrayIconEntry(handle, title, ToolTip(handle, title), Render(handle));
        _icons[handle] = entry;
        Changed?.Invoke();
    }

    /// <summary>「标出来源」开关变了:按它重算每个图标的悬停提示。</summary>
    public void RefreshToolTips()
    {
        foreach (XTrayIconEntry entry in _icons.Values)
        {
            entry.ToolTip = ToolTip(entry.Handle, entry.Title);
        }
        Changed?.Invoke();
    }

    private string? ToolTip(XTopLevelWindow handle, string title)
    {
        string? label = handle.Snapshot.ClientLabel;
        string text = title.Length > 0
            ? WowUIXServerHost.WithSource(label, title, showSource())
            : showSource() && !string.IsNullOrEmpty(label) ? label : "";
        return text.Length > 0 ? text : null;
    }

    /// <summary>图标没了:移除条目。</summary>
    public void Remove(XTopLevelWindow handle)
    {
        if (!_icons.Remove(handle))
        {
            return;
        }
        _stale.Remove(handle);
        Changed?.Invoke();
    }

    /// <summary>服务端停了:全部收掉。</summary>
    public void Clear()
    {
        bool hadAny = _icons.Count > 0;
        _icons.Clear();
        _stale.Clear();
        _refreshHandle?.Dispose();
        _refreshHandle = null;
        if (hadAny)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>图标重画了:延迟 200ms 合并多次损伤并重读像素。</summary>
    public void Damaged(XTopLevelWindow handle)
    {
        if (!_icons.ContainsKey(handle))
        {
            return;
        }
        _stale.Add(handle);
        _refreshHandle ??= VelaUiDispatcher.RunOnce(RefreshDelay, RefreshStale);
    }

    private void RefreshStale()
    {
        _refreshHandle = null;
        bool updated = false;
        foreach (XTopLevelWindow handle in _stale)
        {
            if (_icons.TryGetValue(handle, out XTrayIconEntry? entry) && Render(handle) is { } icon)
            {
                entry.Icon = icon;
                updated = true;
            }
        }
        _stale.Clear();
        if (updated)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>在图标中间送一次单击（1 = 左键、3 = 右键菜单）。</summary>
    public void Click(XTopLevelWindow handle, int button)
    {
        if (server(handle) is not { } x || !handle.IsAlive)
        {
            return;
        }
        XTopLevelSnapshot snapshot = handle.Snapshot;
        int cx = snapshot.Width / 2, cy = snapshot.Height / 2;
        x.InjectPointerMotion(handle, cx, cy);
        x.InjectPointerButton(handle, cx, cy, button, pressed: true);
        x.InjectPointerButton(handle, cx, cy, button, pressed: false);
    }

    /// <summary>读嵌入窗口的像素做成预乘 RGBA8888 <see cref="DecodedImage" />。</summary>
    private static DecodedImage? Render(XTopLevelWindow handle)
    {
        DecodedImage? image = null;
        bool opaque = !handle.Snapshot.HasAlpha;
        handle.ReadPixels((pixels, width, height) =>
        {
            if (width <= 0 || height <= 0)
            {
                return;
            }
            byte[] rgba = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<uint> source = pixels.Slice(y * width, width);
                int dstRow = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    uint p = opaque ? source[x] | 0xFF000000u : source[x];
                    int o = dstRow + (x * 4);
                    rgba[o] = (byte)((p >> 16) & 0xFF);
                    rgba[o + 1] = (byte)((p >> 8) & 0xFF);
                    rgba[o + 2] = (byte)(p & 0xFF);
                    rgba[o + 3] = (byte)((p >> 24) & 0xFF);
                }
            }
            image = new DecodedImage(width, height, rgba, isPremultiplied: true, sourceFormat: ImageFormatKind.RawRgba8888);
        });
        return image;
    }
}
