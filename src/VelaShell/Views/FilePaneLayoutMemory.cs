using Microsoft.Extensions.DependencyInjection;
using VelaShell.Services;
using VelaShell.ViewModels;

namespace VelaShell.Views;

/// <summary>
/// 文件栏的列宽与分栏比例跨重启记忆:全局一份,存文档存储的 windowLayout 集合
/// (见 <see cref="FilePaneLayout" />),不进设置页。
/// </summary>
internal static class FilePaneLayoutMemory
{
    /// <summary>左栏比例的取值范围:两栏各有 280px 的最小宽度。</summary>
    public const double MinRatio = 0.15;

    public const double MaxRatio = 0.85;

    /// <summary>取存储;测试里可替换为内存存储。</summary>
    internal static Func<WindowLayoutStore?> StoreResolver { get; set; } = static () =>
        VelaUiHost.Services?.GetService<WindowLayoutStore>();

    /// <summary>给远端栏面板套上记下的列宽;还没读进内存时读完再套。</summary>
    public static void RestoreColumns(Func<FileBrowserViewModel?> currentPaneProvider, FileBrowserViewModel pane)
    {
        ArgumentNullException.ThrowIfNull(currentPaneProvider);
        ArgumentNullException.ThrowIfNull(pane);
        if (StoreResolver() is not { } store)
        {
            return;
        }
        if (store.FilePanes is { } cached)
        {
            ApplyColumns(pane, cached);
            return;
        }
        _ = ApplyColumnsWhenLoadedAsync(store, currentPaneProvider, pane);
    }

    private static async Task ApplyColumnsWhenLoadedAsync(
        WindowLayoutStore store,
        Func<FileBrowserViewModel?> currentPaneProvider,
        FileBrowserViewModel pane)
    {
        FilePaneLayout layout = await store.LoadFilePanesAsync();
        VelaUiDispatcher.Post(() =>
        {
            if (ReferenceEquals(currentPaneProvider(), pane))
            {
                ApplyColumns(pane, layout);
            }
        });
    }

    private static void ApplyColumns(FileBrowserViewModel pane, FilePaneLayout layout)
    {
        foreach ((string column, double width) in layout.ColumnWidths ?? [])
        {
            if (width > 0 && double.IsFinite(width) && column is "name" or "size" or "permissions" or "owner" or "group" or "type")
            {
                pane.SetColumnWidth(column, width);
            }
        }
    }

    /// <summary>用户调完列宽(拖完、双击自适应):把六个可调列的宽度写回。</summary>
    public static void SaveColumns(FileBrowserViewModel pane)
    {
        ArgumentNullException.ThrowIfNull(pane);
        if (StoreResolver() is not { } store)
        {
            return;
        }
        Dictionary<string, double> widths = [with(StringComparer.Ordinal)];
        foreach (string column in (string[])["name", "size", "permissions", "owner", "group", "type"])
        {
            widths[column] = pane.GetColumnWidth(column);
        }
        _ = store.SaveFilePanesAsync(layout => layout.ColumnWidths = widths);
    }

    /// <summary>读取已保存的双栏分割比例并通过 <paramref name="applyRatio" /> 回调应用。</summary>
    public static void RestoreSplit(Action<float> applyRatio)
    {
        ArgumentNullException.ThrowIfNull(applyRatio);
        if (StoreResolver() is not { } store)
        {
            return;
        }
        if (store.FilePanes is { SplitRatio: { } cachedRatio } && double.IsFinite(cachedRatio))
        {
            applyRatio((float)Math.Clamp(cachedRatio, MinRatio, MaxRatio));
            return;
        }
        _ = RestoreSplitWhenLoadedAsync(store, applyRatio);
    }

    /// <summary>将拖动后的双栏比例持久化到文档存储。</summary>
    public static void SaveSplit(double ratio)
    {
        if (!double.IsFinite(ratio) || StoreResolver() is not { } store)
        {
            return;
        }
        double clamped = Math.Clamp(ratio, MinRatio, MaxRatio);
        _ = store.SaveFilePanesAsync(layout => layout.SplitRatio = clamped);
    }

    private static async Task RestoreSplitWhenLoadedAsync(WindowLayoutStore store, Action<float> applyRatio)
    {
        FilePaneLayout layout = await store.LoadFilePanesAsync();
        if (layout.SplitRatio is { } ratio && double.IsFinite(ratio))
        {
            float clamped = (float)Math.Clamp(ratio, MinRatio, MaxRatio);
            VelaUiDispatcher.Post(() => applyRatio(clamped));
        }
    }
}
