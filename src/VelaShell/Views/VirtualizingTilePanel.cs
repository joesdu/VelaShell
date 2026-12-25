using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// 基于 WowUI <see cref="VirtualListHost{TItem, TKey}" /> 与 <see cref="TileGridMath" /> 的等尺寸虚拟化格子/列表宿主:
/// <see cref="ItemWidth" /> 为 NaN 或 &lt;= 0 时按单列列表排列,否则按等宽多列格子按行分组虚拟化渲染,
/// 只为视口附近的行创建节点,同时提供框选命中(<see cref="IndicesInRect" />)与键盘导航(<see cref="Navigate" />)。
/// </summary>
public sealed class VirtualizingTilePanel<TItem, TKey> : WowComponent
    where TKey : notnull
{
    private readonly Func<TItem, TKey> _keySelector;
    private readonly Func<TItem, int, NodeArena, NodeId, IDisposable?> _mountTile;
    private readonly List<TileRow> _rows = [];
    private NodeId _scrollNode = NodeId.None;
    private VirtualListHost<TileRow, int>? _listHost;
    private IReadOnlyList<TItem> _items = [];
    private double _itemWidth = double.NaN;
    private double _itemHeight = 28d;
    private double _viewportWidth = 400d;

    /// <summary>创建虚拟化格子面板。</summary>
    public VirtualizingTilePanel(
        Func<TItem, TKey> keySelector,
        Func<TItem, int, NodeArena, NodeId, IDisposable?> mountTile)
    {
        _keySelector = keySelector ?? throw new ArgumentNullException(nameof(keySelector));
        _mountTile = mountTile ?? throw new ArgumentNullException(nameof(mountTile));
    }

    /// <summary>格子宽度;NaN 或 &lt;= 0 时退化为单列列表。</summary>
    public double ItemWidth
    {
        get => _itemWidth;
        set
        {
            _itemWidth = value;
            RebuildRows();
        }
    }

    /// <summary>格子高度(列表模式下即行高)。</summary>
    public double ItemHeight
    {
        get => _itemHeight;
        set
        {
            _itemHeight = value > 0 ? value : 28d;
            RebuildRows();
        }
    }

    /// <summary>当前每行格数(列表模式下恒为 1)。</summary>
    public int Columns { get; private set; } = 1;

    /// <summary>当前是否为单列列表模式。</summary>
    public bool IsList => !double.IsFinite(_itemWidth) || _itemWidth <= 0d;

    /// <summary>更新视口宽度并按新列数重算行分组。</summary>
    public void SetViewportWidth(double width)
    {
        if (double.IsFinite(width) && width > 0d && Math.Abs(width - _viewportWidth) > 0.5d)
        {
            _viewportWidth = width;
            RebuildRows();
        }
    }

    /// <summary>替换面板展示的数据集。</summary>
    public void SetItems(IReadOnlyList<TItem> items)
    {
        _items = items ?? [];
        RebuildRows();
    }

    /// <summary>计算内容坐标矩形内被框中的项下标集合(按下标升序)。</summary>
    internal IReadOnlyList<int> IndicesInRect(double x1, double y1, double x2, double y2)
    {
        double tileW = IsList ? _viewportWidth : _itemWidth;
        return TileGridMath.IndicesInRect(x1, y1, x2, y2, tileW, _itemHeight, Columns, _items.Count);
    }

    /// <summary>计算给定下标沿方向键导航的目标下标。</summary>
    internal int Navigate(int fromIndex, TileNavigationDirection direction, double viewportHeight, bool wrap = false)
    {
        if (IsList && direction is TileNavigationDirection.Left or TileNavigationDirection.Right)
        {
            return fromIndex;
        }
        int pageRows = viewportHeight > 0 ? Math.Max(1, (int)Math.Floor(viewportHeight / _itemHeight)) : 1;
        return TileGridMath.Navigate(fromIndex, direction, Columns, _items.Count, pageRows, wrap);
    }

    /// <summary>将指定数据项下标滚入可见区域。</summary>
    public void ScrollIntoView(int itemIndex)
    {
        if (_listHost is null || itemIndex < 0 || itemIndex >= _items.Count)
        {
            return;
        }
        int rowIndex = itemIndex / Math.Max(1, Columns);
        _listHost.ScrollToIndex(rowIndex);
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        _scrollNode = ctx.CreateElement(ElementTag.ScrollView, "VirtualizingTilePanel");
        StyleResolver.SetInlineStyle(ctx.Arena, _scrollNode, new StyleDeclaration { FlexGrow = 1f });
        ref ExtendedLayoutStyle scrollExt = ref LayoutStyleTable.Edit(ctx.Arena, _scrollNode);
        scrollExt.OverflowY = OverflowMode.Scroll;
        scrollExt.OverflowX = OverflowMode.Hidden;

        var options = new VirtualListOptions
        {
            FixedItemHeight = (float)_itemHeight,
            Overscan = 3,
            FallbackViewportHeight = 400f,
        };

        _listHost = new VirtualListHost<TileRow, int>(
            ctx.Arena,
            _scrollNode,
            static row => row.RowIndex,
            MountRow,
            options,
            scheduler: ReactiveScheduler.Current);
        disposables.Add(_listHost);
        disposables.Add(new ActionDisposable(() =>
        {
            _listHost = null;
            _scrollNode = NodeId.None;
        }));

        RebuildRows();
        return _scrollNode;
    }

    private void MountRow(
        TileRow row,
        int index,
        ref ComponentMountContext ctx,
        NodeId parent,
        NodeId insertBefore,
        ref DisposableBag itemDisposables)
    {
        NodeArena arena = ctx.Arena;
        NodeId rowNode = ctx.CreateElement(ElementTag.Div, $"TileRow:{row.RowIndex}");
        StyleResolver.SetInlineStyle(arena, rowNode, new StyleDeclaration
        {
            IsFlexRow = true,
            Height = (float)_itemHeight,
        });
        ref ExtendedLayoutStyle rowExt = ref LayoutStyleTable.Edit(arena, rowNode);
        rowExt.HasFlexShrink = true;
        rowExt.FlexShrink = 0f;
        arena.GetLayoutSpec(rowNode).FlexShrink = 0f;

        if (insertBefore.IsNone)
        {
            arena.AppendChild(parent, rowNode);
        }
        else
        {
            arena.InsertBefore(parent, rowNode, insertBefore);
        }

        int end = Math.Min(_items.Count, row.StartIndex + row.Count);
        for (int itemIndex = row.StartIndex; itemIndex < end; itemIndex++)
        {
            TItem item = _items[itemIndex];
            _ = _keySelector(item);
            if (_mountTile(item, itemIndex, arena, rowNode) is { } handle)
            {
                itemDisposables.Add(handle);
            }
        }
    }

    private void RebuildRows()
    {
        Columns = IsList ? 1 : TileGridMath.Columns(_viewportWidth, _itemWidth);
        _rows.Clear();
        int totalRows = TileGridMath.Rows(_items.Count, Columns);
        for (int r = 0; r < totalRows; r++)
        {
            int start = r * Columns;
            int count = Math.Min(Columns, _items.Count - start);
            _rows.Add(new TileRow(r, start, count));
        }
        _listHost?.SetItems(_rows);
    }

    private readonly record struct TileRow(int RowIndex, int StartIndex, int Count);
}
