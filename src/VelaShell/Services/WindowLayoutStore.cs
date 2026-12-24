using VelaShell.Core.Data;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Desktop;

namespace VelaShell.Services;

/// <summary>一个辅助窗口记住的几何信息(存进 SonnetDB 的 windowLayout 集合)。</summary>
public sealed class WindowLayout
{
    /// <summary>上次的普通态宽度(逻辑像素)。最大化时不写入,否则还原后会变成整屏尺寸。</summary>
    public double Width { get; set; }

    /// <summary>上次的普通态高度(逻辑像素)。</summary>
    public double Height { get; set; }

    /// <summary>关闭时是否处于最大化。</summary>
    public bool Maximized { get; set; }

    /// <summary>窗口里内容的视图形态(上传选择框:<c>List</c> / <c>Icons</c>);没有视图之分的窗口留空。</summary>
    public string? View { get; set; }

    /// <summary>上次普通态的左上角横坐标(物理像素);没记过时为 null。</summary>
    public int? X { get; set; }

    /// <summary>上次普通态的左上角纵坐标(物理像素);没记过时为 null。</summary>
    public int? Y { get; set; }
}

/// <summary>
/// 文件栏记住的几何(windowLayout 集合里 <c>filePanes</c> 那一条):远端栏各列的宽度与双栏文件标签的分栏比例。
/// </summary>
public sealed class FilePaneLayout
{
    /// <summary>远端栏拖过的列宽(列键 → 逻辑像素)。</summary>
    public Dictionary<string, double>? ColumnWidths { get; set; }

    /// <summary>双栏文件标签左栏占两栏的比例(0–1);没拖过分隔条时为 null,各占一半。</summary>
    public double? SplitRatio { get; set; }

    /// <summary>深拷贝(写库用一份快照,内存里那份接着改)。</summary>
    internal FilePaneLayout Clone() => new()
    {
        ColumnWidths = ColumnWidths is null ? null : new(ColumnWidths, StringComparer.Ordinal),
        SplitRatio = SplitRatio,
    };
}

/// <summary>
/// 辅助窗口(任务管理器等)的尺寸与位置持久化。
/// </summary>
/// <param name="store">文档存储;为 null(无头测试)时所有操作退化为空操作。</param>
public sealed class WindowLayoutStore(IAppDataStore? store)
{
    private const string Collection = "windowLayout";
    private const string FilePanesKey = "filePanes";
    private Task<FilePaneLayout>? _filePanesLoad;

    /// <summary>已经读进内存的文件栏几何;还没读过时为 null。</summary>
    public FilePaneLayout? FilePanes { get; private set; }

    /// <summary>读文件栏几何:只在第一次读库,之后都用内存里那份。</summary>
    public Task<FilePaneLayout> LoadFilePanesAsync() => _filePanesLoad ??= LoadFilePanesCoreAsync();

    private async Task<FilePaneLayout> LoadFilePanesCoreAsync()
    {
        FilePaneLayout? stored = null;
        if (store is not null)
        {
            try
            {
                stored = await store.GetAsync<FilePaneLayout>(Collection, FilePanesKey).ConfigureAwait(false);
            }
            catch
            {
                // 读不出来就按出厂宽度。
            }
        }
        return FilePanes ??= stored ?? new FilePaneLayout();
    }

    /// <summary>改一处文件栏几何,写回存储;失败静默忽略。</summary>
    public async Task SaveFilePanesAsync(Action<FilePaneLayout> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        FilePaneLayout layout = await LoadFilePanesAsync();
        change(layout);
        if (store is null)
        {
            return;
        }
        try
        {
            await store.UpsertAsync(Collection, FilePanesKey, layout.Clone()).ConfigureAwait(false);
        }
        catch
        {
            // 忽略存储写入错误。
        }
    }

    /// <summary>读取某个窗口上次的几何信息;没存过或读取失败时返回 null。</summary>
    public async Task<WindowLayout?> LoadAsync(string key)
    {
        if (store is null)
        {
            return null;
        }
        try
        {
            return await store.GetAsync<WindowLayout>(Collection, key).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>给非模态工具窗口会话挂上尺寸与位置记忆，关闭时自动写回。</summary>
    public async Task RememberAsync(string key, WowUIDesktopSession session, double minWidth = 320, double minHeight = 200)
    {
        ArgumentNullException.ThrowIfNull(session);
        WindowLayout? loaded = await LoadAsync(key);
        Apply(session, loaded, restorePosition: true, minWidth, minHeight);
        session.Closing += e => { _ = SaveAsync(key, session); };
    }

    /// <summary>把窗口会话当前的几何信息写回存储;失败静默忽略。</summary>
    public async Task SaveAsync(string key, WowUIDesktopSession session, string? view = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        await SaveAsync(key, session.Window, view).ConfigureAwait(false);
    }

    /// <summary>把原生桌面窗口当前的几何信息写回存储;失败静默忽略。</summary>
    public async Task SaveAsync(string key, INativeDesktopWindow window, string? view = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (store is null)
        {
            return;
        }
        WindowLayout layout = Capture(window, view, previous: null);
        if (window.WindowState != WindowVisualState.Normal)
        {
            WindowLayout? previous = await LoadAsync(key).ConfigureAwait(false);
            layout.Width = previous?.Width ?? 0;
            layout.Height = previous?.Height ?? 0;
            layout.X = previous?.X;
            layout.Y = previous?.Y;
        }
        try
        {
            await store.UpsertAsync(Collection, key, layout).ConfigureAwait(false);
        }
        catch
        {
            // 记不住尺寸不值得打扰用户。
        }
    }

    /// <summary>直接保存已采集好的窗口几何布局。</summary>
    public async Task SaveAsync(string key, WindowLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (store is null)
        {
            return;
        }
        try
        {
            await store.UpsertAsync(Collection, key, layout).ConfigureAwait(false);
        }
        catch
        {
            // 忽略写入错误。
        }
    }

    /// <summary>取窗口此刻的几何信息:普通态读当下的尺寸与位置;不在普通态时沿用 <paramref name="previous" />。</summary>
    internal static WindowLayout Capture(INativeDesktopWindow window, string? view, WindowLayout? previous)
    {
        WindowLayout layout = new() { Maximized = window.WindowState == WindowVisualState.Maximized, View = view };
        if (window.WindowState == WindowVisualState.Normal)
        {
            layout.Width = window.LogicalWidth;
            layout.Height = window.LogicalHeight;
            if (MainWindowPlacement.TryGetWindowPosition(window) is { } position)
            {
                layout.X = position.X;
                layout.Y = position.Y;
            }
        }
        else
        {
            layout.Width = previous?.Width ?? 0;
            layout.Height = previous?.Height ?? 0;
            layout.X = previous?.X;
            layout.Y = previous?.Y;
        }
        return layout;
    }

    /// <summary>把记录的几何信息套用到已创建的窗口会话。</summary>
    public static void Apply(
        WowUIDesktopSession session,
        WindowLayout? layout,
        bool restorePosition = false,
        double minWidth = 320,
        double minHeight = 200)
    {
        ArgumentNullException.ThrowIfNull(session);
        Apply(session.Window, layout, restorePosition, minWidth, minHeight);
    }

    /// <summary>把记录的几何信息套用到已创建的原生窗口。</summary>
    public static void Apply(
        INativeDesktopWindow window,
        WindowLayout? layout,
        bool restorePosition = false,
        double minWidth = 320,
        double minHeight = 200)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (layout is null)
        {
            return;
        }
        if (layout is { Width: > 0, Height: > 0 })
        {
            (double clampedW, double clampedH) = ClampToPrimaryWorkArea(layout.Width, layout.Height, minWidth, minHeight, window.ScaleFactor);
            window.SetClientSize((int)Math.Round(clampedW), (int)Math.Round(clampedH));
        }
        if (restorePosition && layout is { X: { } x, Y: { } y })
        {
            MainWindowPlacement.TryRestorePosition(window, new WindowPoint(x, y));
        }
        if (layout.Maximized)
        {
            window.Maximize();
        }
    }

    /// <summary>在窗口打开前把保存的尺寸夹取后写入 <see cref="WowUIWindowOpenOptions" />。</summary>
    public static void ApplyToOpenOptions(
        WindowLayout? layout,
        WowUIWindowOpenOptions options,
        double minWidth = 320,
        double minHeight = 200)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (layout is not { Width: > 0, Height: > 0 })
        {
            return;
        }
        (double clampedW, double clampedH) = ClampToPrimaryWorkArea(layout.Width, layout.Height, minWidth, minHeight, 1d);
        options.Width = (int)Math.Round(clampedW);
        options.Height = (int)Math.Round(clampedH);
    }

    private static (double Width, double Height) ClampToPrimaryWorkArea(
        double width,
        double height,
        double minWidth,
        double minHeight,
        double fallbackScaling)
    {
        double maxWidth = double.PositiveInfinity;
        double maxHeight = double.PositiveInfinity;
        if (MainWindowPlacement.TryGetPrimaryWorkAreaLogicalSize(fallbackScaling) is var (workW, workH))
        {
            maxWidth = Math.Max(minWidth, workW);
            maxHeight = Math.Max(minHeight, workH);
        }
        return (Math.Clamp(width, minWidth, maxWidth), Math.Clamp(height, minHeight, maxHeight));
    }
}
