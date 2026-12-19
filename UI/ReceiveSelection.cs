using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace SerialPort.UI
{
    /// <summary>
    /// 行内选中区间：Start 含、End 不含；Whole = 整行选中（空行也画一个占位块，跨行选区才连续）。
    /// 作为依赖属性值使用，必须按值比较（否则每次拖动都无谓重建行内 Inlines）。
    /// </summary>
    internal struct SelectionSpan : IEquatable<SelectionSpan>
    {
        public static readonly SelectionSpan Empty = new SelectionSpan(0, 0, false);

        public readonly int Start;
        public readonly int End;
        public readonly bool Whole;

        public SelectionSpan(int start, int end, bool whole)
        {
            Start = start;
            End = end;
            Whole = whole;
        }

        public bool IsEmpty
        {
            get { return !Whole && End <= Start; }
        }

        public bool Equals(SelectionSpan other)
        {
            return Start == other.Start && End == other.End && Whole == other.Whole;
        }

        public override bool Equals(object obj)
        {
            return obj is SelectionSpan && Equals((SelectionSpan)obj);
        }

        public override int GetHashCode()
        {
            return (Start * 397) ^ End ^ (Whole ? 0x5BF0 : 0);
        }
    }

    /// <summary>一条行选区：行引用 + 行内区间 + 行下标（下标在 <see cref="ReceiveSelection.Validate"/> 校正后有效）。</summary>
    internal sealed class SelectionSegment
    {
        public ReceiveLine Line;
        public int Index;
        public SelectionSpan Span;
    }

    /// <summary>
    /// 接收区自由文本选择：鼠标左键按住拖动即可逐字选中（与复制普通文本一致），Ctrl+C / 右键复制。
    ///
    /// 接收区是按行虚拟化的 ListBox，原生选中态只能**整行**，无法表达"从第 3 行第 7 个字符
    /// 到第 9 行第 4 个字符"。本类因此自带选区模型：
    ///   模型 = 若干条 <see cref="SelectionSegment"/>（首行末段 / 中间整行 / 末行首段）；
    ///   视觉 = 逐行把区间写进已生成的行元素（<see cref="HighlightTextBlock.Selection"/>），
    ///          行内按字符着色、行尾断开，观感与文本框选中一致。
    ///
    /// 性能：拖动时只按**已生成的可见行**重画（几十行），既不遍历全表（可能 5 万行），
    /// 也不重建行容器；未生成容器的行自动跳过。全部操作在 UI 线程执行。
    /// </summary>
    internal sealed class ReceiveSelection
    {
        private readonly ListBox _list;
        private readonly IList<ReceiveLine> _lines;
        private readonly List<SelectionSegment> _segments = new List<SelectionSegment>(3);

        // 拖动状态：锚点 = 左键按下命中的"行 + 行内字符偏移"，焦点随鼠标移动
        private bool _dragging;
        private int _anchorIndex;
        private int _anchorOffset;

        // 全选（Ctrl+A）：行数可能达 5 万，不建逐行段，复制与绘制各按需展开
        private bool _allSelected;

        public ReceiveSelection(ListBox list, IList<ReceiveLine> lines)
        {
            if (list == null) throw new ArgumentNullException("list");
            if (lines == null) throw new ArgumentNullException("lines");
            _list = list;
            _lines = lines;
        }

        /// <summary>当前是否有选区（Ctrl+C / 右键菜单据此决定是否动作）。</summary>
        public bool HasSelection
        {
            get { return _allSelected || _segments.Count > 0; }
        }

        /// <summary>
        /// 左键按下：命中某行文本则重新起锚点（单击本身不产生选区，与文本框一致）。
        /// 返回 true 表示已接管该次点击，调用方应把事件标记为已处理（避免 ListBox 整行选中）。
        /// </summary>
        public bool Begin(MouseButtonEventArgs e)
        {
            // 滚动条上的按下不能当作文本选择：否则接管事件后滚动条拖不动
            if (IsOverScrollBar(e.OriginalSource as DependencyObject)) return false;

            // 点击接收区即取得键盘焦点：ListBox 的鼠标按下被 Preview 拦截（整行选中被禁用），
            // 不主动聚焦的话键盘焦点会留在原控件上，Ctrl+C / Ctrl+A / Esc 根本到不了 ListBox。
            _list.Focus();

            int index;
            int offset;
            if (!TryHitTest(e.GetPosition(_list), out index, out offset)) return false;

            _dragging = true;
            _anchorIndex = index;
            _anchorOffset = offset;
            ClearCore();               // 单击只是重新定位：拖动才产生选区
            UpdateVisual();
            _list.CaptureMouse();      // 拖出控件边界后仍能继续延伸
            return true;
        }

        /// <summary>拖动中：把焦点移到鼠标位置（选区随之延伸）。返回 true 表示拖动仍在进行。</summary>
        public bool Extend(MouseEventArgs e)
        {
            if (!_dragging) return false;

            int index;
            int offset;
            if (TryHitTest(e.GetPosition(_list), out index, out offset))
            {
                if (index == _anchorIndex && offset == _anchorOffset)
                    ClearCore();   // 拖回起点：选区消失
                else
                    Build(index, offset);
                UpdateVisual();
            }
            return true;
        }

        /// <summary>左键释放：结束拖动，选区保留供复制。</summary>
        public void End()
        {
            if (!_dragging) return;
            _dragging = false;
            if (_list.IsMouseCaptured) _list.ReleaseMouseCapture();
        }

        /// <summary>彻底清除选区并结束拖动（清空接收区 / Esc 时调用）。</summary>
        public void Clear()
        {
            _dragging = false;
            if (_list.IsMouseCaptured) _list.ReleaseMouseCapture();
            ClearCore();
            UpdateVisual();
        }

        /// <summary>全选（替代 ListBox 默认的 Ctrl+A 整行选中，支持逐字复制）。</summary>
        public void SelectAll()
        {
            _dragging = false;
            _segments.Clear();
            _allSelected = _lines.Count > 0;
            UpdateVisual();
        }

        /// <summary>滚动后新生成的行容器需要补画（虚拟化只为可见行生成容器）。</summary>
        public void RepaintVisible()
        {
            UpdateVisual();
        }

        /// <summary>
        /// 集合内容变化（筛选重建 / 暂停恢复等）后校正选区：行已不在显示集合中的段直接丢弃，其余段重新定位下标。
        /// 一次性建立"行 → 下标"映射，复杂度 O(行数 + 段数)；FIFO 截头请用 <see cref="OnHeadRemoved"/> 的算术快路径。
        /// </summary>
        public void Validate()
        {
            if (_allSelected)
            {
                if (_lines.Count == 0) Clear();
                return;
            }
            if (_segments.Count == 0) return;

            // 不能逐段 _lines.IndexOf：段数 × 行数是百万级比较，且每次截头都会跑，会把 UI 线程卡死
            var indexOf = new Dictionary<ReceiveLine, int>(_lines.Count);
            for (int i = 0; i < _lines.Count; i++)
                indexOf[_lines[i]] = i;

            bool changed = false;
            for (int i = _segments.Count - 1; i >= 0; i--)
            {
                SelectionSegment seg = _segments[i];
                int index;
                if (seg.Line == null || !indexOf.TryGetValue(seg.Line, out index))
                {
                    _segments.RemoveAt(i);   // 行已被移出显示区：选区跟着消失
                    changed = true;
                }
                else if (index != seg.Index)
                {
                    seg.Index = index;
                    changed = true;
                }
            }
            if (changed) UpdateVisual();
        }

        /// <summary>
        /// FIFO 截头（显示集合从头部移除 count 行）后校正选区：段下标整体左移，落在被移除行上的段丢弃。
        /// 纯算术 O(段数)，可安全用于高频接收路径（截头几乎每块数据都会发生）。
        /// </summary>
        public void OnHeadRemoved(int count)
        {
            if (count <= 0) return;
            if (_allSelected)
            {
                if (_lines.Count == 0) Clear();
                else UpdateVisual();   // 可见行重新绑定到新下标，补画整行选区
                return;
            }
            if (_segments.Count == 0) return;

            for (int i = _segments.Count - 1; i >= 0; i--)
            {
                SelectionSegment seg = _segments[i];
                seg.Index -= count;
                if (seg.Index < 0)
                    _segments.RemoveAt(i);   // 该行已被截头移除：选区跟着丢弃
            }
            UpdateVisual();   // 可见行对应的新下标变了，按新下标重画
        }

        /// <summary>按行序取出选中文本（整行选中的段带行尾换行，与文本编辑器一致）。</summary>
        public string GetText()
        {
            if (_allSelected)
            {
                var all = new StringBuilder();
                for (int i = 0; i < _lines.Count; i++)
                    all.Append(_lines[i].Text).Append("\r\n");
                return all.ToString();
            }
            if (_segments.Count == 0) return string.Empty;

            var sb = new StringBuilder();
            for (int i = 0; i < _segments.Count; i++)
            {
                SelectionSegment seg = _segments[i];
                string text = seg.Line == null ? string.Empty : seg.Line.Text;
                if (seg.Span.Whole)
                {
                    sb.Append(text);
                }
                else if (!seg.Span.IsEmpty)
                {
                    int start = Clamp(seg.Span.Start, text.Length);
                    int end = Clamp(seg.Span.End, text.Length);
                    if (end > start) sb.Append(text, start, end - start);
                }

                // 段与段之间补换行；末段若是整行选中，连同行尾换行一起复制
                if (i < _segments.Count - 1 || seg.Span.Whole) sb.Append("\r\n");
            }
            return sb.ToString();
        }

        // ============================================================
        // 选区模型
        // ============================================================

        private void ClearCore()
        {
            _allSelected = false;
            _segments.Clear();
        }

        /// <summary>按"锚点 → 焦点"构造选区（自动处理反向拖动）。</summary>
        private void Build(int focusIndex, int focusOffset)
        {
            int startIndex = _anchorIndex;
            int startOffset = _anchorOffset;
            int endIndex = focusIndex;
            int endOffset = focusOffset;
            if (startIndex > endIndex || (startIndex == endIndex && startOffset > endOffset))
            {
                int t = startIndex;
                startIndex = endIndex;
                endIndex = t;
                t = startOffset;
                startOffset = endOffset;
                endOffset = t;
            }

            _allSelected = false;
            _segments.Clear();

            if (startIndex == endIndex)
            {
                int len = LengthOf(startIndex);
                startOffset = Clamp(startOffset, len);
                endOffset = Clamp(endOffset, len);
                if (endOffset > startOffset)
                    _segments.Add(Segment(startIndex, new SelectionSpan(startOffset, endOffset, false)));
                return;
            }

            // 首行：起点 → 行尾
            int firstLen = LengthOf(startIndex);
            startOffset = Clamp(startOffset, firstLen);
            _segments.Add(Segment(startIndex, startOffset <= 0
                ? new SelectionSpan(0, firstLen, true)
                : new SelectionSpan(startOffset, firstLen, false)));

            // 中间行：整行（空行也占位，跨行选区才连成一片）
            for (int i = startIndex + 1; i < endIndex; i++)
                _segments.Add(Segment(i, new SelectionSpan(0, LengthOf(i), true)));

            // 末行：行首 → 终点；终点正好在行首则该行不入选（等同文本框拖到行首）
            int lastLen = LengthOf(endIndex);
            endOffset = Clamp(endOffset, lastLen);
            if (endOffset > 0)
                _segments.Add(Segment(endIndex, endOffset >= lastLen
                    ? new SelectionSpan(0, lastLen, true)
                    : new SelectionSpan(0, endOffset, false)));
        }

        private SelectionSegment Segment(int index, SelectionSpan span)
        {
            var seg = new SelectionSegment();
            seg.Line = _lines[index];
            seg.Index = index;
            seg.Span = span;
            return seg;
        }

        private int LengthOf(int index)
        {
            if (index < 0 || index >= _lines.Count) return 0;
            return _lines[index].Text.Length;
        }

        private static int Clamp(int value, int max)
        {
            if (value < 0) return 0;
            if (value > max) return max;
            return value;
        }

        private SelectionSpan SpanAt(int index)
        {
            if (index < 0 || index >= _lines.Count) return SelectionSpan.Empty;
            if (_allSelected) return new SelectionSpan(0, LengthOf(index), true);
            // 段按下标升序排列：二分查找，避免拖动时每个可见行都线性扫全部段
            int lo = 0, hi = _segments.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int midIndex = _segments[mid].Index;
                if (midIndex == index) return _segments[mid].Span;
                if (midIndex < index) lo = mid + 1;
                else hi = mid - 1;
            }
            return SelectionSpan.Empty;
        }

        /// <summary>把当前选区画到已生成的行容器上：只枚举可见容器（虚拟化下几十个），不碰全表。</summary>
        private void UpdateVisual()
        {
            VirtualizingStackPanel panel = FindVisualChild<VirtualizingStackPanel>(_list);
            if (panel == null) return;

            int count = VisualTreeHelper.GetChildrenCount(panel);
            for (int i = 0; i < count; i++)
            {
                FrameworkElement child = VisualTreeHelper.GetChild(panel, i) as FrameworkElement;
                if (child == null) continue;
                int index = _list.ItemContainerGenerator.IndexFromContainer(child);
                if (index < 0) continue;
                HighlightTextBlock block = FindVisualChild<HighlightTextBlock>(child);
                if (block == null) continue;
                block.Selection = SpanAt(index);
            }
        }

        // ============================================================
        // 命中测试（鼠标坐标 → 行 + 行内字符偏移）
        // ============================================================

        /// <summary>
        /// 把控件坐标换算成"行下标 + 行内字符偏移"。行取纵向最近者（行间空隙、拖出列表边界都能落到邻近行），
        /// 行内偏移用 <see cref="TextBlock.GetPositionFromPoint"/> 精确到字符。
        /// </summary>
        private bool TryHitTest(Point p, out int index, out int offset)
        {
            index = -1;
            offset = 0;
            if (_lines.Count == 0) return false;

            VirtualizingStackPanel panel = FindVisualChild<VirtualizingStackPanel>(_list);
            if (panel == null) return false;

            FrameworkElement best = null;
            int bestIndex = -1;
            double bestDistance = double.MaxValue;
            int count = VisualTreeHelper.GetChildrenCount(panel);
            for (int i = 0; i < count; i++)
            {
                FrameworkElement child = VisualTreeHelper.GetChild(panel, i) as FrameworkElement;
                if (child == null || child.RenderSize.Height <= 0) continue;
                int childIndex = _list.ItemContainerGenerator.IndexFromContainer(child);
                if (childIndex < 0 || childIndex >= _lines.Count) continue;

                Rect box = BoundsOf(child);
                double distance;
                if (p.Y < box.Top) distance = box.Top - p.Y;
                else if (p.Y > box.Bottom) distance = p.Y - box.Bottom;
                else
                {
                    best = child;
                    bestIndex = childIndex;
                    bestDistance = 0;
                    break;
                }
                if (distance < bestDistance)
                {
                    best = child;
                    bestIndex = childIndex;
                    bestDistance = distance;
                }
            }
            if (best == null) return false;

            index = bestIndex;
            offset = ResolveOffset(best, p, LengthOf(bestIndex));
            return true;
        }

        /// <summary>事件源是否位于滚动条（含滑块）上：滚动条的拖动必须留给 ScrollViewer。</summary>
        private bool IsOverScrollBar(DependencyObject source)
        {
            DependencyObject node = source;
            while (node != null)
            {
                if (node is ScrollBar) return true;
                if (ReferenceEquals(node, _list)) return false;

                DependencyObject parent;
                try
                {
                    parent = VisualTreeHelper.GetParent(node);
                }
                catch (InvalidOperationException)
                {
                    parent = null;   // 非 Visual（如 Run）：退化为逻辑树查找
                }
                if (parent == null) parent = LogicalTreeHelper.GetParent(node);
                node = parent;
            }
            return false;
        }

        private Rect BoundsOf(FrameworkElement container)
        {
            Point origin = container.TranslatePoint(new Point(0, 0), _list);
            return new Rect(origin, container.RenderSize);
        }

        /// <summary>行内字符偏移：命中文本则取精确位置；命不中文本（空行 / 行下方空白）按行尾处理。</summary>
        private int ResolveOffset(FrameworkElement container, Point p, int length)
        {
            HighlightTextBlock block = FindVisualChild<HighlightTextBlock>(container);
            if (block == null || length == 0) return length;

            Point local;
            try
            {
                local = _list.TranslatePoint(p, block);
            }
            catch (InvalidOperationException)
            {
                return length;   // 布局尚未完成：退化为行尾
            }

            TextPointer position = block.GetPositionFromPoint(local, true);   // 吸附到最近字符：点在行首缩进/行尾空白也能落到正确一侧
            if (position == null) return length;

            return Clamp(block.ContentStart.GetOffsetToPosition(position), length);
        }

        /// <summary>在视觉树中查找指定类型的后代（行容器 / 列表面板的层级都很浅）。</summary>
        private static T FindVisualChild<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) return null;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                T match = child as T;
                if (match != null) return match;
                T deep = FindVisualChild<T>(child);
                if (deep != null) return deep;
            }
            return null;
        }
    }
}
