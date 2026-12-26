using System.Runtime.InteropServices;
using VelaShell.Terminal.Emulation;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Terminal.Rendering;

public sealed partial class VelaTerminalControl
{
    // 每四行一个独立的 RepaintBoundary 绘制层。只在实时备用屏上保留，不随回滚历史增长。
    private const int RowsPerBand = 4;
    private readonly List<AlternateBand> _alternateBands = [];
    private (double X, double Y, double Scale, double Gutter, bool Reverse, double CellW, double CellH, double FontSize) _bandGeometry;

    /// <summary>备用屏分带累计重绘次数（仅测试读取，用于锁住局部增量更新）。</summary>
    internal int AlternateBandRenderCountForTest { get; private set; }

    private bool IsAlternateBandEligible(LayoutRect bounds)
    {
        TerminalScreen screen = Emulator.Screen;
        return Emulator.IsAlternateScreen
            && _scrollOffset == 0
            && !_foldModel.HasFolds
            && !HasSelectionAnchor
            && _selectionMatchQuery is null
            && _searchHighlights is null
            && _bellFlashUntil <= DateTime.UtcNow
            && bounds.Width > 0f
            && bounds.Height > 0f
            && screen.Rows <= Math.Ceiling(bounds.Height / CellHeightForTest)
            && screen.Columns <= Math.Ceiling(bounds.Width / CellWidthForTest);
    }

    private bool SyncAlternateBands(NodeArena arena, RenderFramePipeline? pipeline, LayoutRect bounds, bool force)
    {
        TerminalScreen screen = Emulator.Screen;
        bool eligible = IsAlternateBandEligible(bounds);
        int count = eligible ? (screen.Rows + RowsPerBand - 1) / RowsPerBand : 0;
        bool changed = false;

        while (_alternateBands.Count > count)
        {
            int last = _alternateBands.Count - 1;
            _alternateBands[last].Destroy(arena, pipeline);
            _alternateBands.RemoveAt(last);
            changed = true;
        }

        if (count == 0)
        {
            return changed;
        }

        var geometry = (
            _pixels.OriginX,
            _pixels.OriginY,
            _pixels.Scale,
            GutterWidth(),
            Emulator.Modes.ReverseVideo,
            CellWidthForTest,
            CellHeightForTest,
            FontSize);
        force |= _bandGeometry != geometry;
        _bandGeometry = geometry;

        float contentLeft = (float)(ContentPadding + GutterWidth());
        float contentTop = (float)ContentPadding;
        float contentWidth = MathF.Max(0f, (float)(screen.Columns * CellWidthForTest));
        List<SelectionSpan> spans = SelectionSpans();

        for (int i = 0; i < count; i++)
        {
            bool added = i == _alternateBands.Count;
            if (added)
            {
                var band = new AlternateBand(i * RowsPerBand);
                band.EnsureCreated(arena, _alternateBandsHostNode);
                _alternateBands.Add(band);
                changed = true;
            }

            AlternateBand current = _alternateBands[i];
            int bandRows = Math.Min(RowsPerBand, screen.Rows - i * RowsPerBand);
            float bandTop = contentTop + (float)(i * RowsPerBand * CellHeightForTest);
            float bandHeight = (float)(bandRows * CellHeightForTest);
            var bandRect = new LayoutRect(contentLeft, bandTop, contentWidth, bandHeight);

            if (force || added)
            {
                current.SetBounds(arena, bandRect);
                changed = true;
            }

            if (force || added || !current.Matches(screen))
            {
                current.RenderBand(this, arena, pipeline, screen, Emulator.Palette, spans, bandRect);
                AlternateBandRenderCountForTest++;
                changed = true;
            }
        }

        return changed;
    }

    private void DestroyAlternateBands(NodeArena? arena, RenderFramePipeline? pipeline)
    {
        if (arena is not null)
        {
            for (int i = _alternateBands.Count - 1; i >= 0; i--)
            {
                _alternateBands[i].Destroy(arena, pipeline);
            }
        }
        _alternateBands.Clear();
    }

    /// <summary>
    /// 备用屏 4 行独立 <see cref="NodeBoundaryFlags.RepaintBoundary" /> 分带。
    /// 精确比对上次已同步的单元格字节快照，未变化的带不触碰任何节点，由 <see cref="RenderFramePipeline" /> 复用缓存层。
    /// </summary>
    private sealed class AlternateBand(int firstRow)
    {
        private NodeId _bandNode = NodeId.None;
        private LayoutRect _lastRect;
        private readonly List<RowVisualSlot> _slots = [];
        private TerminalCell[] _snapshot = [];
        private bool _hadLinks;
        private int _columns;

        public void EnsureCreated(NodeArena arena, NodeId parent)
        {
            if (!_bandNode.IsNone && arena.IsAlive(_bandNode))
            {
                return;
            }
            _bandNode = arena.CreateNode(ElementTag.Div, $"TerminalAltBand_{firstRow}");
            arena.SetBoundaries(_bandNode, NodeBoundaryFlags.RepaintBoundary | NodeBoundaryFlags.IgnoreHitTest);
            ref ExtendedLayoutStyle ext = ref LayoutStyleTable.Edit(arena, _bandNode);
            ext.Position = PositionType.Absolute;
            arena.AppendChild(parent, _bandNode);
            _lastRect = default;
        }

        public void SetBounds(NodeArena arena, LayoutRect rect)
        {
            if (_bandNode.IsNone || !arena.IsAlive(_bandNode) || _lastRect == rect)
            {
                return;
            }
            _lastRect = rect;
            SetAbsoluteNodeRect(arena, _bandNode, rect);
        }

        public bool Matches(TerminalScreen screen)
        {
            int rows = Math.Min(RowsPerBand, screen.Rows - firstRow);
            if (_hadLinks || _columns != screen.Columns || _snapshot.Length != rows * _columns)
            {
                return false;
            }
            for (int i = 0; i < rows; i++)
            {
                TerminalRow row = screen.ActiveLine(firstRow + i);
                if (row.HasLinks || row.Span.Length != _columns || !MemoryMarshal.AsBytes(row.Span)
                    .SequenceEqual(MemoryMarshal.AsBytes(_snapshot.AsSpan(i * _columns, _columns))))
                {
                    return false;
                }
            }
            return true;
        }

        public void RenderBand(
            VelaTerminalControl owner,
            NodeArena arena,
            RenderFramePipeline? pipeline,
            TerminalScreen screen,
            TerminalPalette palette,
            List<SelectionSpan> spans,
            LayoutRect bandRect)
        {
            int rows = Math.Min(RowsPerBand, screen.Rows - firstRow);
            if (rows <= 0 || _bandNode.IsNone || !arena.IsAlive(_bandNode))
            {
                return;
            }

            _columns = screen.Columns;
            if (_snapshot.Length != rows * _columns)
            {
                _snapshot = new TerminalCell[rows * _columns];
            }
            _hadLinks = false;

            while (_slots.Count < rows)
            {
                var slot = new RowVisualSlot();
                slot.EnsureCreated(arena, _bandNode, $"AltRow_{firstRow + _slots.Count}");
                _slots.Add(slot);
            }
            for (int i = rows; i < _slots.Count; i++)
            {
                _slots[i].Hide(arena, pipeline);
            }

            for (int i = 0; i < rows; i++)
            {
                int sr = firstRow + i;
                TerminalRow row = screen.ActiveLine(sr);
                // 单元格在正文坐标系中的 Y 用于设备像素对齐，再折算到带内局部坐标。
                double contentY = sr * owner.CellHeightForTest;
                double localOffsetY = i * owner.CellHeightForTest - contentY;
                owner.SyncRowSlot(
                    arena,
                    pipeline,
                    _slots[i],
                    palette,
                    row,
                    _columns,
                    contentY,
                    localOffsetY,
                    sr,
                    spans,
                    bandRect.Width);

                Span<TerminalCell> saved = _snapshot.AsSpan(i * _columns, _columns);
                row.Span.CopyTo(saved);
                saved[row.Span.Length..].Clear();
                _hadLinks |= row.HasLinks;
            }

            arena.MarkDirty(_bandNode, DirtyFlags.Paint);
        }

        public void Destroy(NodeArena arena, RenderFramePipeline? pipeline)
        {
            for (int i = 0; i < _slots.Count; i++)
            {
                _slots[i].ClearPipelineMetadata(pipeline);
            }
            _slots.Clear();
            if (!_bandNode.IsNone && arena.IsAlive(_bandNode))
            {
                arena.DestroySubtree(_bandNode);
            }
            _bandNode = NodeId.None;
            _snapshot = [];
            _columns = 0;
            _hadLinks = false;
        }
    }
}
