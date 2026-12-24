using VelaShell.Terminal.Emulation;

namespace VelaShell.Views;

/// <summary>平台无关的格子网格键盘导航方向。</summary>
internal enum TileNavigationDirection
{
    None = 0,
    Next,
    Previous,
    First,
    Last,
    Left,
    Right,
    Up,
    Down,
    PageUp,
    PageDown
}

/// <summary>
/// 图标视图(等尺寸格子从左到右、从上到下排)的纯几何:每行几格、哪些格子落在一段高度里、
/// 一个矩形框中了哪些格子、方向键从哪一格走到哪一格。
/// </summary>
internal static class TileGridMath
{
    /// <summary>宽度 <paramref name="width" /> 里能并排放几格(至少一格)。</summary>
    public static int Columns(double width, double tileWidth)
    {
        if (tileWidth <= 0 || !double.IsFinite(width))
        {
            return 1;
        }
        return Math.Max(1, (int)Math.Floor((width + 0.001) / tileWidth));
    }

    /// <summary><paramref name="count" /> 项排成每行 <paramref name="columns" /> 格要几行。</summary>
    public static int Rows(int count, int columns) =>
        count <= 0 || columns <= 0 ? 0 : ((count - 1) / columns) + 1;

    /// <summary>
    /// 与内容坐标区间 <paramref name="top" />..<paramref name="bottom" /> 相交的那几行里的全部下标(闭区间)。
    /// 一项都不沾时返回 <c>(-1, -1)</c>。
    /// </summary>
    public static (int First, int Last) IndexRange(double top, double bottom, double tileHeight, int columns, int count)
    {
        int rows = Rows(count, columns);
        if (rows == 0 || tileHeight <= 0 || bottom <= top || bottom <= 0 || top >= rows * tileHeight)
        {
            return (-1, -1);
        }
        int firstRow = Math.Clamp((int)Math.Floor(Math.Max(top, 0) / tileHeight), 0, rows - 1);
        int lastRow = Math.Clamp((int)Math.Ceiling(bottom / tileHeight) - 1, firstRow, rows - 1);
        return (firstRow * columns, Math.Min(count - 1, ((lastRow + 1) * columns) - 1));
    }

    /// <summary>
    /// 内容坐标里的矩形(两角可任意顺序给出)碰到的格子下标,按下标升序。
    /// 矩形整个落在格子区域之外时一项都不选。
    /// </summary>
    public static IReadOnlyList<int> IndicesInRect(
        double x1, double y1, double x2, double y2,
        double tileWidth, double tileHeight, int columns, int count)
    {
        int rows = Rows(count, columns);
        if (rows == 0 || tileWidth <= 0 || tileHeight <= 0)
        {
            return [];
        }
        (double left, double right) = x1 <= x2 ? (x1, x2) : (x2, x1);
        (double top, double bottom) = y1 <= y2 ? (y1, y2) : (y2, y1);
        if (right <= 0 || bottom <= 0 || left >= columns * tileWidth || top >= rows * tileHeight)
        {
            return [];
        }

        int firstColumn = Math.Clamp((int)Math.Floor(Math.Max(left, 0) / tileWidth), 0, columns - 1);
        int lastColumn = Math.Clamp((int)Math.Ceiling(right / tileWidth) - 1, firstColumn, columns - 1);
        int firstRow = Math.Clamp((int)Math.Floor(Math.Max(top, 0) / tileHeight), 0, rows - 1);
        int lastRow = Math.Clamp((int)Math.Ceiling(bottom / tileHeight) - 1, firstRow, rows - 1);

        var hits = new List<int>();
        for (int row = firstRow; row <= lastRow; row++)
        {
            for (int column = firstColumn; column <= lastColumn; column++)
            {
                int index = (row * columns) + column;
                if (index >= count)
                {
                    break;
                }
                hits.Add(index);
            }
        }
        return hits;
    }

    /// <summary>把 <see cref="TerminalKey" /> 映射为网格导航方向。</summary>
    public static TileNavigationDirection FromKey(TerminalKey key) => key switch
    {
        TerminalKey.Home => TileNavigationDirection.First,
        TerminalKey.End => TileNavigationDirection.Last,
        TerminalKey.Left => TileNavigationDirection.Left,
        TerminalKey.Right => TileNavigationDirection.Right,
        TerminalKey.Up => TileNavigationDirection.Up,
        TerminalKey.Down => TileNavigationDirection.Down,
        TerminalKey.PageUp => TileNavigationDirection.PageUp,
        TerminalKey.PageDown => TileNavigationDirection.PageDown,
        _ => TileNavigationDirection.None
    };

    /// <summary>
    /// 从第 <paramref name="from" /> 格按方向键走到哪一格,规矩照资源管理器。
    /// </summary>
    public static int Navigate(int from, TileNavigationDirection direction, int columns, int count, int pageRows, bool wrap)
    {
        if (count <= 0 || columns <= 0)
        {
            return -1;
        }
        from = Math.Clamp(from, 0, count - 1);
        pageRows = Math.Max(1, pageRows);
        return direction switch
        {
            TileNavigationDirection.First => 0,
            TileNavigationDirection.Last => count - 1,
            TileNavigationDirection.Left or TileNavigationDirection.Previous => Step(from, -1, count, wrap),
            TileNavigationDirection.Right or TileNavigationDirection.Next => Step(from, 1, count, wrap),
            TileNavigationDirection.Up => RowsUp(from, 1, columns),
            TileNavigationDirection.Down => RowsDown(from, 1, columns, count),
            TileNavigationDirection.PageUp => RowsUp(from, pageRows, columns),
            TileNavigationDirection.PageDown => RowsDown(from, pageRows, columns, count),
            _ => -1
        };
    }

    private static int Step(int from, int delta, int count, bool wrap)
    {
        int to = from + delta;
        if (to >= 0 && to < count)
        {
            return to;
        }
        return wrap ? (to + count) % count : from;
    }

    private static int RowsUp(int from, int rows, int columns) =>
        from - (columns * Math.Min(rows, from / columns));

    private static int RowsDown(int from, int rows, int columns, int count)
    {
        int steps = Math.Min(rows, (count - 1 - from) / columns);
        if (steps > 0)
        {
            return from + (columns * steps);
        }
        return from / columns < (count - 1) / columns ? count - 1 : from;
    }
}
