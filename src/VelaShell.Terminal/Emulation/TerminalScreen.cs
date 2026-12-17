using System.Runtime.InteropServices;

namespace VelaShell.Terminal.Emulation;

/// <summary>
/// 终端网格:一个由 <see cref="TerminalRow" /> 构成的活动屏幕,外加主屏(非备用屏)缓冲区的
/// 回滚历史。持有光标、垂直滚动区域(DECSTBM)以及仿真器驱动的所有结构性编辑原语。
/// 本类刻意保持 UI 无关且单线程;渲染控件仅在 UI 线程上读取它。
/// </summary>
public sealed class TerminalScreen
{
    /// <summary>头部搬移的攒批粒度:每退休这么多行才做一次 RemoveRange 物理搬移。</summary>
    private const int ScrollbackTrimChunk = 1024;

    private readonly List<TerminalRow> _scrollback = [];

    /// <summary>
    /// 头部已裁剪但尚未物理搬移的行数。scrollback 满容量后每滚动一行都退休一行,
    /// 逐行 RemoveAt(0) 是 O(n) 整表搬移(1 万行缓冲下 cat 大文件 = O(n²) 卡死 UI 线程);
    /// 改为头指针前移 O(1),攒满 <see cref="ScrollbackTrimChunk" /> 行才搬移一次,
    /// 对外的 <see cref="ScrollbackCount" /> 语义与逐行裁剪完全一致。
    /// </summary>
    private int _scrollbackStart;

    private TerminalRow[] _lines;

    /// <summary>创建指定大小、具有给定回滚容量的屏幕。</summary>
    public TerminalScreen(int columns, int rows, int maxScrollback = 10_000)
    {
        Columns = Math.Max(1, columns);
        Rows = Math.Max(1, rows);
        MaxScrollback = maxScrollback; // setter 负责钳到非负并当场裁剪
        _lines = NewLines(Rows, Columns);
        ScrollTop = 0;
        ScrollBottom = Rows - 1;
    }

    /// <summary>活动屏幕的列数。</summary>
    public int Columns { get; private set; }

    /// <summary>活动屏幕的行数。</summary>
    public int Rows { get; private set; }

    /// <summary>为主屏保留的最大回滚行数。</summary>
    /// <remarks>
    /// <b>调小当场生效</b>:setter 立刻把超出的历史裁掉,而不是等下一次滚动时顺手裁。
    /// 用户调小这个值几乎都是为了收回内存(200 列 × 20 万行 × 16 B ≈ 640 MB / 标签页,
    /// 见 <see cref="TerminalRow" /> 的类型注释),而一个跑完就停在那儿的标签页可能
    /// 再也不会滚动一次 —— 那样就等于「调了不生效」。
    /// </remarks>
    public int MaxScrollback
    {
        get;
        set
        {
            field = Math.Max(0, value);
            TrimScrollbackToMax();
        }
    }

    /// <summary>当前光标列(从 0 开始)。</summary>
    public int CursorX { get; private set; }

    /// <summary>活动屏幕内的当前光标行(从 0 开始)。</summary>
    public int CursorY { get; private set; }

    /// <summary>滚动区域的上边界(从 0 开始,含)。</summary>
    public int ScrollTop { get; private set; }

    /// <summary>滚动区域的下边界(从 0 开始,含)。</summary>
    public int ScrollBottom { get; private set; }

    /// <summary>回滚区当前持有的行数。</summary>
    public int ScrollbackCount => _scrollback.Count - _scrollbackStart;

    /// <summary>视口可用的总行数(回滚 + 活动屏幕)。</summary>
    public int TotalRows => ScrollbackCount + Rows;

    /// <summary>
    /// 自屏幕创建以来从回滚区头部被淘汰(或清空)的累计行数。
    /// 终端搜索借此精确换算旧命中行号与锚点行的偏移,避免长会话满回滚后高亮错位。
    /// </summary>
    public long EvictedScrollbackCount { get; private set; }

    private static TerminalRow[] NewLines(int rows, int cols)
    {
        var lines = new TerminalRow[rows];
        for (int i = 0; i < rows; i++)
        {
            lines[i] = new(cols);
        }
        return lines;
    }

    /// <summary>返回给定索引处的活动屏幕行(已裁剪到范围内)。</summary>
    public TerminalRow ActiveLine(int screenRow) => _lines[Math.Clamp(screenRow, 0, Rows - 1)];

    /// <summary>
    /// 返回以"总"空间寻址的行:0..ScrollbackCount-1 为历史,
    /// ScrollbackCount..TotalRows-1 为活动屏幕。供渲染层使用。
    /// </summary>
    public TerminalRow ViewLine(int absoluteRow)
    {
        // 调用方可能持有过期的行索引(改变列宽前所做的选区、拖到顶边之外的指针);
        // 此处裁剪而非抛异常。
        absoluteRow = Math.Clamp(absoluteRow, 0, TotalRows - 1);
        if (absoluteRow < ScrollbackCount)
        {
            return _scrollback[_scrollbackStart + absoluteRow];
        }
        return _lines[absoluteRow - ScrollbackCount];
    }

    /// <summary>
    /// 退休语义裁剪:超出容量时头指针前移(O(1)),被裁行置空让 GC 尽早回收;
    /// 攒满一块才做一次 RemoveRange 物理搬移,把逐行 O(n) 摊薄为 O(1)。
    /// </summary>
    private void TrimScrollbackToMax()
    {
        while (ScrollbackCount > MaxScrollback)
        {
            _scrollback[_scrollbackStart] = null!;
            _scrollbackStart++;
            EvictedScrollbackCount++;
        }
        if (_scrollbackStart >= ScrollbackTrimChunk)
        {
            _scrollback.RemoveRange(0, _scrollbackStart);
            _scrollbackStart = 0;
        }
    }

    /// <summary>
    /// 把头部已裁剪区立即物理搬移掉,使 <c>_scrollback[0]</c> 重新对齐逻辑首行。
    /// 需要整表遍历/展平 scrollback 的冷路径(resize/reflow)先调用它,
    /// 之后即可按无偏移方式直接使用列表。
    /// </summary>
    private void CompactScrollback()
    {
        if (_scrollbackStart > 0)
        {
            _scrollback.RemoveRange(0, _scrollbackStart);
            _scrollbackStart = 0;
        }
    }

    /// <summary>返回 (<paramref name="x" />, <paramref name="y" />) 处单元格的可变引用。</summary>
    public ref TerminalCell CellRef(int x, int y) => ref _lines[y].CellRef(x);

    /// <summary>在 (<paramref name="x" />, <paramref name="y" />) 处写入单元格;超出范围的坐标被忽略。</summary>
    /// <remarks>
    /// 不带 <c>link</c> 的重载写入的是「无链接」的格 —— 覆写一个 OSC 8 链接格时那条链接随之消失。
    /// 这是刻意的默认值:漏掉链接参数的调用点只会丢链接,绝不会留下一个指向旧地址的幽灵链接。
    /// </remarks>
    public void SetCell(int x, int y, in TerminalCell cell) => SetCell(x, y, cell, 0);

    /// <inheritdoc cref="SetCell(int,int,in TerminalCell)" />
    /// <param name="x">列。</param>
    /// <param name="y">行。</param>
    /// <param name="cell">要写入的单元格。</param>
    /// <param name="link">该格的 OSC 8 超链接句柄(<see cref="HyperlinkTable" /> 分配);0 表示无链接。</param>
    public void SetCell(int x, int y, in TerminalCell cell, ushort link)
    {
        if ((uint)x < (uint)Columns && (uint)y < (uint)Rows)
        {
            _lines[y][x] = cell;
            _lines[y].SetLink(x, link);
        }
    }

    /// <summary>读取 (<paramref name="x" />, <paramref name="y" />) 处的单元格;超出范围时返回 <see cref="TerminalCell.Empty" />。</summary>
    public TerminalCell GetCell(int x, int y)
    {
        if ((uint)x < (uint)Columns && (uint)y < (uint)Rows)
        {
            return _lines[y][x];
        }
        return TerminalCell.Empty;
    }

    // ---- 光标 -------------------------------------------------------------

    /// <summary>把光标移动到 (<paramref name="x" />, <paramref name="y" />),并裁剪到屏幕边界内。</summary>
    public void SetCursor(int x, int y)
    {
        CursorX = Math.Clamp(x, 0, Columns - 1);
        CursorY = Math.Clamp(y, 0, Rows - 1);
    }

    /// <summary>设置光标列,裁剪到范围内。</summary>
    public void SetCursorX(int x) => CursorX = Math.Clamp(x, 0, Columns - 1);

    /// <summary>设置光标行,裁剪到范围内。</summary>
    public void SetCursorY(int y) => CursorY = Math.Clamp(y, 0, Rows - 1);

    /// <summary>设置垂直滚动区域(DECSTBM);范围无效时回退为整屏。</summary>
    public void SetMargins(int top, int bottom)
    {
        if (top < 0)
        {
            top = 0;
        }
        if (bottom > Rows - 1)
        {
            bottom = Rows - 1;
        }
        if (top >= bottom)
        {
            top = 0;
            bottom = Rows - 1;
        }
        ScrollTop = top;
        ScrollBottom = bottom;
    }

    /// <summary>把滚动区域重置为覆盖整屏。</summary>
    public void ResetMargins()
    {
        ScrollTop = 0;
        ScrollBottom = Rows - 1;
    }

    // ---- 垂直移动 --------------------------------------------------

    /// <summary>换行 / Index:下移一行,在底部边界处让区域向上滚动。</summary>
    public void Index(in TerminalCell blank)
    {
        if (CursorY == ScrollBottom)
        {
            ScrollUp(1, blank);
        }
        else if (CursorY < Rows - 1)
        {
            CursorY++;
        }
    }

    /// <summary>反向 Index:上移一行,在顶部边界处让区域向下滚动。</summary>
    public void ReverseIndex(in TerminalCell blank)
    {
        if (CursorY == ScrollTop)
        {
            ScrollDown(1, blank);
        }
        else if (CursorY > 0)
        {
            CursorY--;
        }
    }

    /// <summary>
    /// 把滚动区域向上滚动 <paramref name="count" /> 行。区域上边界在屏幕首行时,
    /// 退休的顶部行会被压入回滚区(下边界到不到底都一样)。
    /// </summary>
    /// <remarks>
    /// 只看上边界、不要求整屏,是为了底部钉着状态行的程序:apt 的进度条把区域设成
    /// 「首行到倒数第二行」,整场安装日志都在这个区域里滚。要求整屏的话,滚出去的每一行
    /// 都被直接丢掉,装完回滚区是空的(#634)。区域下方的固定行留在活动屏上原地不动;
    /// 上边界不在首行时,滚出去的行夹在上方固定行与区域之间,历史里没有它的位置,照旧丢弃。
    /// xterm.js、VTE、Alacritty 都是这个行为。
    /// </remarks>
    public void ScrollUp(int count, in TerminalCell blank)
    {
        count = Math.Clamp(count, 0, ScrollBottom - ScrollTop + 1);
        if (count == 0)
        {
            return;
        }

        bool intoHistory = ScrollTop == 0 && MaxScrollback > 0;
        if (intoHistory)
        {
            // Keep the retired objects in their original order. They may be referenced by
            // folds, search results, or output-trigger state after leaving the viewport.
            for (int i = 0; i < count; i++)
            {
                TerminalRow retired = _lines[ScrollTop + i];
                retired.TrimToContent();
                _scrollback.Add(retired);
            }
            TrimScrollbackToMax();
        }

        int remaining = ScrollBottom - ScrollTop + 1 - count;
        if (remaining > 0)
        {
            Array.Copy(_lines, ScrollTop + count, _lines, ScrollTop, remaining);
        }
        for (int i = 0; i < count; i++)
        {
            TerminalRow fresh = new(Columns);
            fresh.Fill(blank);
            _lines[ScrollBottom - count + 1 + i] = fresh;
        }
    }

    /// <summary>把滚动区域向下滚动 <paramref name="count" /> 行,在顶部边界插入空白行。</summary>
    public void ScrollDown(int count, in TerminalCell blank)
    {
        count = Math.Clamp(count, 0, ScrollBottom - ScrollTop + 1);
        if (count == 0)
        {
            return;
        }

        int remaining = ScrollBottom - ScrollTop + 1 - count;
        if (remaining > 0)
        {
            Array.Copy(_lines, ScrollTop, _lines, ScrollTop + count, remaining);
        }
        for (int i = 0; i < count; i++)
        {
            TerminalRow fresh = new(Columns);
            fresh.Fill(blank);
            _lines[ScrollTop + i] = fresh;
        }
    }

    // ---- 行编辑(滚动区域内) ----------------------------------------

    /// <summary>IL —— 在光标行插入 <paramref name="count" /> 个空行,将区域中的其余行下移。</summary>
    public void InsertLines(int count, in TerminalCell blank)
    {
        if (CursorY < ScrollTop || CursorY > ScrollBottom)
        {
            return;
        }
        count = Math.Clamp(count, 0, ScrollBottom - CursorY + 1);
        if (count == 0)
        {
            return;
        }

        int remaining = ScrollBottom - CursorY + 1 - count;
        if (remaining > 0)
        {
            Array.Copy(_lines, CursorY, _lines, CursorY + count, remaining);
        }
        for (int i = 0; i < count; i++)
        {
            TerminalRow fresh = new(Columns);
            fresh.Fill(blank);
            _lines[CursorY + i] = fresh;
        }
    }

    /// <summary>DL —— 删除光标行的 <paramref name="count" /> 行,将区域中的其余行上移。</summary>
    public void DeleteLines(int count, in TerminalCell blank)
    {
        if (CursorY < ScrollTop || CursorY > ScrollBottom)
        {
            return;
        }
        count = Math.Clamp(count, 0, ScrollBottom - CursorY + 1);
        if (count == 0)
        {
            return;
        }

        int remaining = ScrollBottom - CursorY + 1 - count;
        if (remaining > 0)
        {
            Array.Copy(_lines, CursorY + count, _lines, CursorY, remaining);
        }
        for (int i = 0; i < count; i++)
        {
            TerminalRow fresh = new(Columns);
            fresh.Fill(blank);
            _lines[ScrollBottom - count + 1 + i] = fresh;
        }
    }

    /// <summary>ICH —— 在光标处插入 <paramref name="count" /> 个空单元格,将本行其余部分右移。</summary>
    public void InsertChars(int count, in TerminalCell blank) => _lines[CursorY].InsertCells(CursorX, count, blank);

    /// <summary>DCH —— 删除光标处的 <paramref name="count" /> 个单元格,将本行其余部分左移。</summary>
    public void DeleteChars(int count, in TerminalCell blank) => _lines[CursorY].DeleteCells(CursorX, count, blank);

    /// <summary>ECH —— 从光标开始擦除 <paramref name="count" /> 个单元格,不移动本行。</summary>
    public void EraseChars(int count, in TerminalCell blank) => _lines[CursorY].FillRange(CursorX, CursorX + count, blank);

    // ---- 擦除 --------------------------------------------------------------

    /// <summary>ED —— 整屏擦除。模式 0:光标→行尾,1:行首→光标,2:全部,3:回滚区。</summary>
    public void EraseInDisplay(int mode, in TerminalCell blank)
    {
        switch (mode)
        {
            case 0:
                if (CursorX == 0)
                {
                    // 从行首擦起 = 这一行整个不要了,它也就不再是上一行折过来的那一截。
                    SeverFromPreviousRow(CursorY);
                }
                _lines[CursorY].FillRange(CursorX, Columns, blank);
                // 该行不再延续到下一行;陈旧的软换行标志会让改变列宽时的重排合并无关的行(提示符重绘 bug)。
                _lines[CursorY].Wrapped = false;
                for (int y = CursorY + 1; y < Rows; y++)
                {
                    _lines[y].Fill(blank);
                }
                break;
            case 1:
                _lines[CursorY].FillRange(0, CursorX + 1, blank);
                for (int y = 0; y < CursorY; y++)
                {
                    _lines[y].Fill(blank);
                }
                break;
            case 2:
                SeverFromPreviousRow(0);
                for (int y = 0; y < Rows; y++)
                {
                    _lines[y].Fill(blank);
                }
                break;
            case 3:
                EvictedScrollbackCount += ScrollbackCount;
                _scrollback.Clear();
                _scrollbackStart = 0;
                break;
        }
    }

    /// <summary>
    /// 把活动屏第 <paramref name="screenRow" /> 行从上一行(首行则是回滚区末行)的软换行里摘出来:
    /// 上一行不再「折进」这一行。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 软换行标志记在<b>上一行</b>上,擦这一行的那些路径原先只清这一行自己的标志 ——
    /// 于是「从行首把整行擦掉、再在这里写新内容」之后,重排仍把新内容当成上一行的续段并进去。
    /// </para>
    /// <para>
    /// 真机上撞见的是 zsh:上一条命令的输出没以换行收尾(<c>printf</c>、<c>curl</c>)时,PROMPT_SP
    /// 在行尾补一个 <c>%</c> 再用一整行空格把光标折到下一行,回到行首 <c>ESC[J</c> 擦掉,
    /// 再在那一行画提示符。一改列宽,提示符就被并进输出那一行,命令块的提示符标记跟着没了
    /// (一条逻辑行只保留第一段的标记,而第一段是输出)。xterm.js 同样在「ED 0 从第 0 列起」与
    /// ED 2 时断开续行。只动 ED:readline 改命令行用的是 EL(<c>ESC[K</c>),那条路不碰。
    /// </para>
    /// </remarks>
    private void SeverFromPreviousRow(int screenRow)
    {
        if (screenRow > 0)
        {
            _lines[screenRow - 1].Wrapped = false;
        }
        else if (ScrollbackCount > 0)
        {
            _scrollback[^1].Wrapped = false;
        }
    }

    /// <summary>EL —— 整行擦除。模式 0:光标→行尾,1:行首→光标,2:整行。</summary>
    public void EraseInLine(int mode, in TerminalCell blank)
    {
        switch (mode)
        {
            case 0:
                _lines[CursorY].FillRange(CursorX, Columns, blank);
                // 擦到行尾会切断其软换行延续——这正是 readline 的 "\r ESC[K + 提示符" 重绘在每次
                // WINCH 时发出的内容;此处陈旧的 Wrapped 标志会让改变列宽的重排把重绘后的提示符与
                // 其后的内容合并(反复拖拽时逐步破坏缓冲区)。
                _lines[CursorY].Wrapped = false;
                break;
            case 1:
                _lines[CursorY].FillRange(0, CursorX + 1, blank);
                break;
            case 2:
                _lines[CursorY].Fill(blank);
                break;
        }
    }

    // ---- 缓冲区切换与改变大小 -----------------------------------------

    /// <summary>把所有活动行清空为空白,光标归位,并重置滚动边距。</summary>
    public void ResetToBlank(in TerminalCell blank)
    {
        foreach (TerminalRow line in _lines)
        {
            line.Fill(blank);
        }
        CursorX = 0;
        CursorY = 0;
        ResetMargins();
    }

    /// <summary>将主屏最后一行内容及其之前的行移入回滚，不让屏尾未用的空行挤掉历史。</summary>
    internal void ArchiveVisibleRows()
    {
        if (MaxScrollback == 0)
        {
            return;
        }
        int count = Rows;
        while (count > 0 && _lines[count - 1].LastOccupied() < 0)
        {
            count--;
        }
        for (int i = 0; i < count; i++)
        {
            _lines[i].TrimToContent();
            _scrollback.Add(_lines[i]);
            _lines[i] = new(Columns);
        }
        TrimScrollbackToMax();
    }

    /// <summary>丢弃全部回滚历史。</summary>
    public void ClearScrollback()
    {
        EvictedScrollbackCount += ScrollbackCount;
        _scrollback.Clear();
        _scrollbackStart = 0;
    }

    /// <summary>
    /// 把屏幕调整为 <paramref name="columns" />×<paramref name="rows" />,列变化时重新排版主缓冲区,
    /// 行变化时通过回滚区退休/拉取行。
    /// </summary>
    public void Resize(int columns, int rows, in TerminalCell blank)
    {
        columns = Math.Max(1, columns);
        rows = Math.Max(1, rows);
        if (columns == Columns && rows == Rows)
        {
            return;
        }

        // resize/reflow 要整表遍历或展平 scrollback,先把头部裁剪区搬移掉,
        // 后续逻辑保持无偏移访问(冷路径,一次 O(n) 可接受)。
        CompactScrollback();

        // 主屏的列变化会对整个缓冲区重新排版(主流做法 —— Windows Terminal / iTerm2 / VTE / kitty):
        // 软换行行被重新合并为逻辑行,并按新宽度重新换行,因此变窄不会破坏内容,变宽则会重新接回。
        // 备用屏(MaxScrollback 为 0 —— htop/vim/tmux)不做重排:这些程序在 SIGWINCH 时自行重绘,
        // 与所有主流终端一致。
        if (columns != Columns && MaxScrollback > 0)
        {
            ReflowResize(columns, rows, blank);
            return;
        }

        // 备用屏列尺寸变化:就地硬性地增缩每一行。
        if (columns != Columns)
        {
            foreach (TerminalRow line in _lines)
            {
                line.Resize(columns, blank);
            }
            foreach (TerminalRow line in _scrollback)
            {
                line.Resize(columns, blank);
            }
        }

        // 行尺寸变化:缩小时,只丢弃真正空白的底部行;其余行从顶部退休进入回滚区。
        // (旧逻辑会丢弃光标下方的任意行——在拖拽改变大小的风暴中,光标可能位于缓冲区中部,
        // 这会悄悄吃掉真实内容,每次缩小几行。)增大时,若回滚区有内容则把行拉回。
        if (rows < Rows)
        {
            int remove = Rows - rows;
            int blankBottom = 0;
            for (int y = Rows - 1; y > CursorY && blankBottom < remove; y--)
            {
                if (_lines[y].Wrapped || _lines[y].LastNonBlank() >= 0)
                {
                    break;
                }
                blankBottom++;
            }
            int fromBottom = blankBottom;
            int fromTop = remove - fromBottom;
            var next = new TerminalRow[rows];
            for (int i = 0; i < fromTop; i++)
            {
                if (MaxScrollback > 0)
                {
                    // 与 ScrollUp 同理:进了回滚区就是只读了,按内容截短。
                    _lines[i].TrimToContent();
                    _scrollback.Add(_lines[i]);
                    TrimScrollbackToMax();
                }
            }
            Array.Copy(_lines, fromTop, next, 0, rows);
            _lines = next;
            CursorY = Math.Max(0, CursorY - fromTop);
        }
        else if (rows > Rows)
        {
            int add = rows - Rows;
            var next = new TerminalRow[rows];
            int pulled = Math.Min(add, _scrollback.Count);
            for (int i = 0; i < pulled; i++)
            {
                next[i] = _scrollback[_scrollback.Count - pulled + i];
            }
            _scrollback.RemoveRange(_scrollback.Count - pulled, pulled);
            Array.Copy(_lines, 0, next, pulled, Rows);
            for (int i = pulled + Rows; i < rows; i++)
            {
                var fresh = new TerminalRow(columns);
                fresh.Fill(blank);
                next[i] = fresh;
            }
            _lines = next;
            CursorY += pulled;
        }
        Columns = columns;
        Rows = rows;
        ScrollTop = 0;
        ScrollBottom = Rows - 1;
        CursorX = Math.Clamp(CursorX, 0, Columns - 1);
        CursorY = Math.Clamp(CursorY, 0, Rows - 1);
    }

    // ---- 重新排版(主屏列尺寸变化) -------------------------------

    /// <summary>
    /// 以新宽度重建整个缓冲区:物理行沿其 <see cref="TerminalRow.Wrapped" /> 标志合并为逻辑行,
    /// 每条逻辑行按 <paramref name="newCols" /> 重新换行(宽字符保持原子性),结果再拆分为
    /// 回滚区 + 一个底部锚定的屏幕。光标以(逻辑行,单元格偏移)的形式被带过,
    /// 从而落在同一个字符上。
    /// </summary>
    private void ReflowResize(int newCols, int newRows, in TerminalCell blank)
    {
        int cursorAbs = _scrollback.Count + CursorY;

        // 1. 将回滚区与屏幕展平为一个物理行列表。
        var physical = new List<TerminalRow>(_scrollback.Count + Rows);
        physical.AddRange(_scrollback);
        physical.AddRange(_lines);

        // 丢弃光标下方末尾的空白、未换行行——它们只是屏幕未使用的底部,否则会用空行填充回滚区。
        while (physical.Count > cursorAbs + 1)
        {
            TerminalRow last = physical[^1];
            if (last.Wrapped || last.LastNonBlank() >= 0)
            {
                break;
            }
            physical.RemoveAt(physical.Count - 1);
            Recycle(last); // 这些行到此确定无人引用,直接进回收池。
        }

        // 2. 按新宽度重新生成逻辑行。
        var rebuilt = new List<TerminalRow>(physical.Count);
        // 收集缓冲跨逻辑行复用:拖拽改宽会对整个缓冲区反复 reflow,若每条逻辑行
        // 都 new 一个 List 再逐格 Add,就是一场 O(缓冲区) 的分配风暴。
        var cells = new List<TerminalCell>(newCols * 2);
        // 与 cells 平行的 OSC 8 句柄:链接必须穿过 reflow,否则拖一下窗口宽度所有可点链接就没了。
        // 不做"整段都是 0 就跳过"的优化 —— 两个列表下标必须永远对齐,任何一处漏 Add 都会
        // 让链接整体错位到别的字符上,那比多存几个 0 糟得多。
        var links = new List<ushort>(newCols * 2);
        // OSC 133 的 B / C 列位置(命令文本的起止,见 TerminalRow.InputStart)同样要穿过 reflow:
        // 列会整体挪位,所以像光标那样换算成逻辑行内偏移,重新换行后再落回新行的新列。
        // 绝大多数逻辑行一个都没有,列表跨逻辑行复用、空着就什么都不做。
        var inputMarks = new List<InputMark>(4);
        int newCursorRow = -1, newCursorCol = 0;
        int i = 0;
        while (i < physical.Count)
        {
            // 逻辑行跨越 [i..j]:除最后一行外每行都带有软换行标志。
            int j = i;
            while (j < physical.Count - 1 && physical[j].Wrapped)
            {
                j++;
            }

            // 收集其单元格:被换行的段落贡献其完整宽度,最后一段
            // 在最后一个非空单元格处截断(扩展以覆盖光标)。
            cells.Clear();
            links.Clear();
            inputMarks.Clear();
            int cursorOffset = -1;
            DateTime? lineTimestamp = null;
            // OSC 133 标记同样必须穿过 reflow —— 否则拖一下窗口宽度,命令块的边界与失败标记全没了。
            // 取该逻辑行各物理段中<b>第一个</b>非 None 的标记:标记标的是"这条逻辑行是块的边界",
            // 一条逻辑行被换行拆成几段时,边界只在头一段上。
            PromptMark lineMark = PromptMark.None;
            int? lineExit = null;
            // 「这一行触发器答过了」(TerminalRow.TriggerSettled)同样按逻辑行搬:答过的不再答第二次,
            // 还没答的(等对端安静、等冷却)照样等着答。曾经重排之后把屏上有字的行一律记成答过 ——
            // 冷却里排着的第二条提示,开关一下侧栏、拖一下分屏就再也答不上了。
            bool lineSettled = false;
            for (int r = i; r <= j; r++)
            {
                TerminalRow row = physical[r];
                lineSettled |= row.TriggerSettled;
                // 行时间戳(时间/行号侧栏)必须穿过 reflow —— 否则改列宽(含开关侧栏导致的列变化)
                // 会把历史行的时间戳清空。取该逻辑行各物理段中最后一个非空时间戳(= 最后收到输出的时间)。
                if (row.Timestamp is { } t)
                {
                    lineTimestamp = t;
                }
                if (lineMark == PromptMark.None && row.Mark != PromptMark.None)
                {
                    lineMark = row.Mark;
                    lineExit = row.ExitCode;
                }
                // 取到"最后一个被占用的格"为止,而不是整行宽度。
                //
                // 被换行的段落原先按 row.Columns 整行收:对普通换行没差别(整行都是内容),
                // 但双宽字符在行尾只剩一列放不下时,自动换行会在那里留下一个永远不会被写入的
                // 空格子 —— 按整行收就把这个填充格当成了内容,每经一次 reflow 就在断点处多出
                // 一个空格("触发" → "触 发",反复拖拽改宽会越积越多)。
                //
                // 不能改用 LastNonBlank:宽字符的尾格 Rune 同样是 0,砍掉它前导格就会被当成
                // 单宽字符,宽字符散架。LastOccupied 正是为区分这两者而设。
                int len = row.LastOccupied() + 1;
                if (r == cursorAbs)
                {
                    int cursorCol = Math.Min(CursorX, row.Columns - 1);
                    len = Math.Max(len, cursorCol + 1);
                    cursorOffset = cells.Count + cursorCol;
                }
                // B / C 落在内容之后时(提示符以光标右移而非空格收尾、命令还一个字没敲)同样把收集
                // 延到那一列,与光标同理:否则重排后 B 被挤到提示符末字之后,与光标不再重合,
                // 「重跑」据以判断「命令行是空的」的那条比较就对不上了。
                if (row.InputStart >= 0)
                {
                    len = Math.Max(len, Math.Min(row.InputStart, row.Columns));
                }
                if (row.InputEnd >= 0)
                {
                    len = Math.Max(len, Math.Min(row.InputEnd, row.Columns));
                }
                // 回滚行的存储可能比逻辑列宽短(退休时按内容截过)。len 取自 LastOccupied,
                // 天然落在存储内;上面那条光标分支才可能超出去,而光标那一行永远在活动屏上、
                // 从不截短。仍夹一道:宁可少收几个尾部空格,也不该在拖拽改窗口大小时抛出。
                int take = Math.Min(len, row.StoredColumns);
                CollectInputMarks(row, cells.Count, take, inputMarks);
                cells.AddRange(row.Span[..take]);
                if (row.HasLinks)
                {
                    for (int c = 0; c < take; c++)
                    {
                        links.Add(row.LinkAt(c));
                    }
                }
                else
                {
                    // 绝大多数行没有链接:补等量的 0 保持下标对齐,不必逐格问行。
                    // SetCount 不会初始化新露出来的元素(可能是上一条逻辑行留下的旧句柄),必须显式清零。
                    int before = links.Count;
                    CollectionsMarshal.SetCount(links, before + take);
                    CollectionsMarshal.AsSpan(links).Slice(before, take).Clear();
                }
            }

            // 内容已整段复制进 cells,physical[i..j] 这些行对象到此确定无人再读 ——
            // 立刻回收,下面 EmitLogicalLine 就地取用。滚动回收使池的驻留量只有
            // 「一条逻辑行所跨的物理行数」(通常 1~3 行),不额外占内存:
            // physical 本来就把全部旧行持有到本方法结束,2 倍峰值是既有事实,这里只是不再重新分配。
            for (int r = i; r <= j; r++)
            {
                Recycle(physical[r]);
            }
            int emittedStart = rebuilt.Count;
            EmitLogicalLine(cells, links, cursorOffset, inputMarks, newCols, blank, rebuilt, ref newCursorRow, ref newCursorCol);
            for (int r = emittedStart; r < rebuilt.Count; r++)
            {
                rebuilt[r].Timestamp = lineTimestamp;
            }
            // 时间戳铺满这条逻辑行重排出的每一行(侧栏按行显示时间),标记只落头一行 ——
            // 一条逻辑行是<b>一个</b>块边界,不是每段各算一个;铺满会让一条被换行的提示符
            // 在侧栏上冒出好几个标记,跳转也会在同一条提示符上原地跳。
            if (lineMark != PromptMark.None && emittedStart < rebuilt.Count)
            {
                rebuilt[emittedStart].Mark = lineMark;
                rebuilt[emittedStart].ExitCode = lineExit;
            }
            // 与标记同理只落头一行:触发器按逻辑行的首行判。
            if (lineSettled && emittedStart < rebuilt.Count)
            {
                rebuilt[emittedStart].TriggerSettled = true;
            }
            i = j + 1;
        }
        if (rebuilt.Count == 0)
        {
            rebuilt.Add(NewBlankRow(newCols, blank));
        }
        if (newCursorRow < 0)
        {
            newCursorRow = rebuilt.Count - 1;
            newCursorCol = 0;
        }

        // 3. 切回:屏幕是最底部 newRows 行(内容像所有终端一样锚定在底部)。拆分绝不丢弃行:
        //    屏幕之上的所有内容都进入回滚区,而映射到窗口之上的光标会被裁剪进窗口,
        //    而非把窗口上拖并悄悄丢弃尾部行(正是这种丢弃在反复拖拽改变大小时吃掉了缓冲区)。
        int screenStart = Math.Max(0, rebuilt.Count - newRows);
        _scrollback.Clear();
        _scrollbackStart = 0;
        for (int r = 0; r < screenStart; r++)
        {
            // reflow 重排出来的行是按新列宽满宽发的。落进回滚区的这一批同样只读,
            // 不在这里截一次的话,拖一下窗口大小就把之前省下的内存全还回去了。
            rebuilt[r].TrimToContent();
            _scrollback.Add(rebuilt[r]);
        }
        if (_scrollback.Count > MaxScrollback)
        {
            int trimmed = _scrollback.Count - MaxScrollback;
            _scrollback.RemoveRange(0, trimmed);
            EvictedScrollbackCount += trimmed;
        }
        var lines = new TerminalRow[newRows];
        int idx = 0;
        for (int r = screenStart; r < rebuilt.Count && idx < newRows; r++, idx++)
        {
            lines[idx] = rebuilt[r];
        }
        for (; idx < newRows; idx++)
        {
            lines[idx] = NewBlankRow(newCols, blank);
        }
        _lines = lines;
        Columns = newCols;
        Rows = newRows;
        ScrollTop = 0;
        ScrollBottom = newRows - 1;
        CursorY = Math.Clamp(newCursorRow - screenStart, 0, newRows - 1);
        CursorX = Math.Clamp(newCursorCol, 0, newCols - 1);

        // 回收池不跨调用驻留:留着就等于让屏幕长期多占一份行内存,而它的收益只在本次重排内。
        _reflowPool.Clear();
    }

    /// <summary>
    /// 把一条逻辑行的单元格换行成若干 <paramref name="cols" /> 宽的行,使宽字符的前导/尾随成对
    /// 留在同一行,除最后一行外每行都标记为软换行,并报告 <paramref name="cursorOffset" /> 落点、
    /// 把 <paramref name="inputMarks" />(按偏移升序)落到新行的新列上。
    /// </summary>
    private void EmitLogicalLine(List<TerminalCell> cells,
        List<ushort> links,
        int cursorOffset,
        List<InputMark> inputMarks,
        int cols,
        in TerminalCell blank,
        List<TerminalRow> output,
        ref int cursorRow,
        ref int cursorCol)
    {
        TerminalRow row = NewBlankRow(cols, blank);
        output.Add(row);
        int col = 0;
        int nextMark = 0;
        for (int k = 0; k < cells.Count; k++)
        {
            TerminalCell cell = cells[k];
            // 宽字符对(前导 + 尾随标记)必须留在同一行。
            bool wide = cols >= 2 &&
                        !cell.IsWideTrailing &&
                        k + 1 < cells.Count &&
                        cells[k + 1].IsWideTrailing;
            int need = wide ? 2 : 1;
            if (col + need > cols)
            {
                row.Wrapped = true;
                row = NewBlankRow(cols, blank);
                output.Add(row);
                col = 0;
            }
            if (k == cursorOffset)
            {
                cursorRow = output.Count - 1;
                cursorCol = col;
            }
            // B / C 标的是「这个字符之前」:换行判定之后再落,被挤到下一行的字符把它一起带过去。
            nextMark = PlaceInputMarks(inputMarks, nextMark, k, row, col);
            row[col] = cell;
            row.SetLink(col, links[k]);
            col++;
            if (wide)
            {
                if (k + 1 == cursorOffset)
                {
                    cursorRow = output.Count - 1;
                    cursorCol = col - 1;
                }
                nextMark = PlaceInputMarks(inputMarks, nextMark, k + 1, row, col);
                row[col] = cells[k + 1];
                row.SetLink(col, links[k + 1]);
                col++;
                k++;
            }
        }

        // 光标落在已收集内容之后紧邻的(空白)单元格上。
        if (cursorOffset == cells.Count && cursorOffset >= 0)
        {
            cursorRow = output.Count - 1;
            cursorCol = Math.Min(col, cols - 1);
        }
        // 落在内容末尾之后的 B / C(命令一个字都没敲、或 C 紧跟在命令末字之后)记在末行的 col 上 ——
        // 末行恰好排满时 col == cols,与「光标停在行尾等着折行」时记的值同义。
        PlaceInputMarks(inputMarks, nextMark, int.MaxValue, row, col);
    }

    /// <summary>
    /// 一条 B / C 列位置在 reflow 期间的逻辑行内偏移(见 <see cref="TerminalRow.InputStart" />)。
    /// </summary>
    /// <param name="Offset">在所属逻辑行收集缓冲里的下标:标的是「这个下标的字符之前」。</param>
    /// <param name="IsEnd">true = C(<see cref="TerminalRow.InputEnd" />),false = B。</param>
    private readonly record struct InputMark(int Offset, bool IsEnd);

    /// <summary>
    /// 收集一行物理行上的 B / C,换算成逻辑行内偏移(<paramref name="baseOffset" /> + 列,
    /// 夹到本行实际收进去的 <paramref name="taken" /> 格以内),按偏移升序追加。
    /// </summary>
    private static void CollectInputMarks(TerminalRow row, int baseOffset, int taken, List<InputMark> marks)
    {
        if (row.InputStart < 0 && row.InputEnd < 0)
        {
            return;
        }
        int start = row.InputStart >= 0 ? baseOffset + Math.Min(row.InputStart, taken) : -1;
        int end = row.InputEnd >= 0 ? baseOffset + Math.Min(row.InputEnd, taken) : -1;
        // 同一行上两个都有时按偏移先后排:后面落位时是一路往前扫的。
        if (start >= 0 && (end < 0 || start <= end))
        {
            marks.Add(new(start, false));
            if (end >= 0)
            {
                marks.Add(new(end, true));
            }
        }
        else
        {
            marks.Add(new(end, true));
            if (start >= 0)
            {
                marks.Add(new(start, false));
            }
        }
    }

    /// <summary>
    /// 把偏移不超过 <paramref name="offset" /> 的那些 B / C 落到 (<paramref name="row" />, <paramref name="col" />),
    /// 返回下一个待落的下标。同一新行上先到先得:两段物理行在变宽后并进同一行时,保留靠前的那个。
    /// </summary>
    private static int PlaceInputMarks(List<InputMark> marks, int next, int offset, TerminalRow row, int col)
    {
        for (; next < marks.Count && marks[next].Offset <= offset; next++)
        {
            if (marks[next].IsEnd)
            {
                if (row.InputEnd < 0)
                {
                    row.InputEnd = col;
                }
            }
            else if (row.InputStart < 0)
            {
                row.InputStart = col;
            }
        }
        return next;
    }

    /// <summary>
    /// reflow 期间的行对象回收池。
    /// </summary>
    /// <remarks>
    /// 只在 <see cref="ReflowResize" /> 这一次调用内有效,方法结束即清空 —— 不跨调用驻留,
    /// 因此不会让屏幕长期多占一份行内存。往里放的必须是「内容已复制走、确定无人引用」的行。
    /// </remarks>
    private readonly Stack<TerminalRow> _reflowPool = new();

    /// <summary>把一个确定已无人引用的行交还回收池。</summary>
    private void Recycle(TerminalRow row) => _reflowPool.Push(row);

    /// <summary>取一个指定宽度的空白行:优先复用回收池里的旧行对象。</summary>
    private TerminalRow NewBlankRow(int cols, in TerminalCell blank)
    {
        if (_reflowPool.TryPop(out TerminalRow? recycled))
        {
            recycled.ResetFor(cols, blank);
            return recycled;
        }
        var row = new TerminalRow(cols);
        row.Fill(blank);
        return row;
    }
}
