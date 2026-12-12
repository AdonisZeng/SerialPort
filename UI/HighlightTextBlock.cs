using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;

namespace SerialPort.UI
{
    /// <summary>
    /// 搜索高亮状态（可继承附加属性）：挂在主窗口上，接收区所有行元素自动继承。
    /// 属性变化经 WPF 继承传播触达每一个已生成的行容器，无需手动刷新列表。
    /// </summary>
    public static class SearchHighlight
    {
        public static readonly DependencyProperty TermProperty = DependencyProperty.RegisterAttached(
            "Term", typeof(string), typeof(SearchHighlight),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.Inherits));

        public static readonly DependencyProperty MatchCaseProperty = DependencyProperty.RegisterAttached(
            "MatchCase", typeof(bool), typeof(SearchHighlight),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

        public static readonly DependencyProperty WholeWordProperty = DependencyProperty.RegisterAttached(
            "WholeWord", typeof(bool), typeof(SearchHighlight),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

        /// <summary>匹配片段背景色（主题相关，主题切换后由主窗口重新设置）。</summary>
        public static readonly DependencyProperty BrushProperty = DependencyProperty.RegisterAttached(
            "Brush", typeof(Brush), typeof(SearchHighlight),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

        public static string GetTerm(DependencyObject obj) { return (string)obj.GetValue(TermProperty); }
        public static void SetTerm(DependencyObject obj, string value) { obj.SetValue(TermProperty, value); }

        public static bool GetMatchCase(DependencyObject obj) { return (bool)obj.GetValue(MatchCaseProperty); }
        public static void SetMatchCase(DependencyObject obj, bool value) { obj.SetValue(MatchCaseProperty, value); }

        public static bool GetWholeWord(DependencyObject obj) { return (bool)obj.GetValue(WholeWordProperty); }
        public static void SetWholeWord(DependencyObject obj, bool value) { obj.SetValue(WholeWordProperty, value); }

        public static Brush GetBrush(DependencyObject obj) { return (Brush)obj.GetValue(BrushProperty); }
        public static void SetBrush(DependencyObject obj, Brush value) { obj.SetValue(BrushProperty, value); }
    }

    /// <summary>
    /// 行内选中区间（可继承附加属性）：挂在主窗口上，接收区所有行元素自动继承，
    /// 主题切换后主窗口重设画刷即可整体改色（做法同 SearchHighlight）。
    /// </summary>
    public static class TextSelectionLook
    {
        /// <summary>选中片段背景色（主题相关，主题切换后由主窗口重新设置）。</summary>
        public static readonly DependencyProperty BrushProperty = DependencyProperty.RegisterAttached(
            "Brush", typeof(Brush), typeof(TextSelectionLook),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

        public static Brush GetBrush(DependencyObject obj) { return (Brush)obj.GetValue(BrushProperty); }
        public static void SetBrush(DependencyObject obj, Brush value) { obj.SetValue(BrushProperty, value); }
    }

    /// <summary>
    /// 接收区行文本块：显示一行 <see cref="ReceiveLine"/>，并按继承到的搜索状态
    /// 把行内匹配片段以背景色高亮（独立着色，不依赖控件选中态）；
    /// 同时按 <see cref="SelectionProperty"/> 把行内选中区间画成选区色（支持逐字选中）。
    /// 虚拟化下只为可见行构建 Inlines，搜索状态变化时已生成容器经继承传播自动重建。
    /// internal：属性 Line 的类型 ReceiveLine 为 internal，类型可见性须一致（同程序集 XAML 可用）。
    /// </summary>
    internal class HighlightTextBlock : TextBlock
    {
        public static readonly DependencyProperty LineProperty = DependencyProperty.Register(
            "Line", typeof(ReceiveLine), typeof(HighlightTextBlock),
            new PropertyMetadata(null, OnLineChanged));

        /// <summary>行内选中区间（由 <see cref="ReceiveSelection"/> 逐行写入；变化即重建本行 Inlines）。</summary>
        public static readonly DependencyProperty SelectionProperty = DependencyProperty.Register(
            "Selection", typeof(SelectionSpan), typeof(HighlightTextBlock),
            new PropertyMetadata(SelectionSpan.Empty, OnRebuild));

        // 仅用于接收可继承搜索状态的内部依赖属性（绑定源 = 自身附加属性）
        private static readonly DependencyProperty TermProperty = DependencyProperty.Register(
            "Term", typeof(string), typeof(HighlightTextBlock), new PropertyMetadata(string.Empty, OnRebuild));
        private static readonly DependencyProperty MatchCaseProperty = DependencyProperty.Register(
            "MatchCase", typeof(bool), typeof(HighlightTextBlock), new PropertyMetadata(false, OnRebuild));
        private static readonly DependencyProperty WholeWordProperty = DependencyProperty.Register(
            "WholeWord", typeof(bool), typeof(HighlightTextBlock), new PropertyMetadata(false, OnRebuild));
        private static readonly DependencyProperty BrushProperty = DependencyProperty.Register(
            "Brush", typeof(Brush), typeof(HighlightTextBlock), new PropertyMetadata(null, OnRebuild));
        private static readonly DependencyProperty SelectionBrushProperty = DependencyProperty.Register(
            "SelectionBrush", typeof(Brush), typeof(HighlightTextBlock), new PropertyMetadata(null, OnRebuild));

        public ReceiveLine Line
        {
            get { return (ReceiveLine)GetValue(LineProperty); }
            set { SetValue(LineProperty, value); }
        }

        /// <summary>本行被选中的区间（Empty = 未选中）。</summary>
        public SelectionSpan Selection
        {
            get { return (SelectionSpan)GetValue(SelectionProperty); }
            set { SetValue(SelectionProperty, value); }
        }

        /// <summary>
        /// 监听行文本变化：未完成行是**同一实例原位更新**（集合抛 Replace，容器不重建、
        /// Line 依赖属性值不变），只有靠模型自身的 PropertyChanged 才能刷新显示。
        /// 不监听的话行文本会永久停在容器创建那一刻的内容（现场"每行行尾丢字符"的根因）。
        /// 用弱事件订阅：行被移出显示（筛选重建 / FIFO 截头）后容器可回收，
        /// 而筛选缓冲仍持有那些行——强订阅会让行反过来把已废弃的容器一直吊住。
        /// </summary>
        private static void OnLineChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var block = (HighlightTextBlock)d;
            var oldLine = e.OldValue as INotifyPropertyChanged;
            if (oldLine != null)
                WeakEventManager<INotifyPropertyChanged, PropertyChangedEventArgs>.RemoveHandler(
                    oldLine, nameof(INotifyPropertyChanged.PropertyChanged), block.OnLinePropertyChanged);
            var newLine = e.NewValue as INotifyPropertyChanged;
            if (newLine != null)
                WeakEventManager<INotifyPropertyChanged, PropertyChangedEventArgs>.AddHandler(
                    newLine, nameof(INotifyPropertyChanged.PropertyChanged), block.OnLinePropertyChanged);
            block.Rebuild();
        }

        private void OnLinePropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(ReceiveLine.Text))
                Rebuild();
        }

        public HighlightTextBlock()
        {
            // 把继承链上的搜索状态"转发"为本类依赖属性：祖先（主窗口）上 Set* 后自动收到变化回调
            SetBinding(TermProperty, new Binding { Path = new PropertyPath(SearchHighlight.TermProperty), Source = this });
            SetBinding(MatchCaseProperty, new Binding { Path = new PropertyPath(SearchHighlight.MatchCaseProperty), Source = this });
            SetBinding(WholeWordProperty, new Binding { Path = new PropertyPath(SearchHighlight.WholeWordProperty), Source = this });
            SetBinding(BrushProperty, new Binding { Path = new PropertyPath(SearchHighlight.BrushProperty), Source = this });
            SetBinding(SelectionBrushProperty, new Binding { Path = new PropertyPath(TextSelectionLook.BrushProperty), Source = this });
        }

        private static void OnRebuild(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ((HighlightTextBlock)d).Rebuild();
        }

        /// <summary>
        /// 按当前搜索状态与选中区间重建行内 Inlines：先切"选区 / 非选区"，
        /// 再在非选区片段内切"搜索匹配 / 普通"，两类着色互不覆盖。
        /// </summary>
        private void Rebuild()
        {
            Inlines.Clear();
            ReceiveLine line = Line;
            if (line == null) return;

            string text = line.Text;
            SelectionSpan selection = Selection;
            Brush selectionBrush = (Brush)GetValue(SelectionBrushProperty);

            // 空行用一个空格占位保持行高（否则虚拟化下空行视觉上消失）
            if (text.Length == 0)
            {
                var placeholder = new Run(" ");
                if (selection.Whole && selectionBrush != null) placeholder.Background = selectionBrush;
                Inlines.Add(placeholder);
                return;
            }

            string term = (string)GetValue(TermProperty);
            bool searchable = !string.IsNullOrEmpty(term) &&
                TextMatch.FindMatchIndex(text, term, 0,
                    (bool)GetValue(MatchCaseProperty), (bool)GetValue(WholeWordProperty)) >= 0;
            Brush searchBrush = searchable ? (Brush)GetValue(BrushProperty) : null;

            int selStart = 0;
            int selEnd = 0;
            if (!selection.IsEmpty && selectionBrush != null)
            {
                selStart = selection.Whole ? 0 : Clamp(selection.Start, text.Length);
                selEnd = selection.Whole ? text.Length : Clamp(selection.End, text.Length);
            }
            if (selEnd <= selStart)
            {
                AppendRuns(text, 0, text.Length, searchBrush, null, term);   // 无选区：整行按搜索高亮
                return;
            }

            AppendRuns(text, 0, selStart, searchBrush, null, term);
            // 选中片段不再叠搜索高亮：选区色本就醒目，叠加反而分不清两套状态
            AppendRuns(text, selStart, selEnd, null, selectionBrush, term);
            AppendRuns(text, selEnd, text.Length, searchBrush, null, term);
        }

        /// <summary>输出 [start, end) 的 Run：搜索匹配片段用 searchBrush，其余用 selectionBrush（可为 null）。</summary>
        private void AppendRuns(string text, int start, int end, Brush searchBrush, Brush selectionBrush, string term)
        {
            if (end <= start) return;

            int pos = start;
            if (searchBrush != null)
            {
                List<MatchSegment> matches = TextMatch.GetMatchSegments(text, term,
                    (bool)GetValue(MatchCaseProperty), (bool)GetValue(WholeWordProperty));
                for (int i = 0; i < matches.Count; i++)
                {
                    int mStart = matches[i].Start;
                    int mEnd = mStart + matches[i].Length;
                    if (mEnd <= start || mStart >= end) continue;

                    int cutStart = Math.Max(mStart, start);
                    int cutEnd = Math.Min(mEnd, end);
                    if (cutStart > pos)
                        Inlines.Add(new Run(text.Substring(pos, cutStart - pos)));
                    var hit = new Run(text.Substring(cutStart, cutEnd - cutStart));
                    hit.Background = searchBrush;
                    Inlines.Add(hit);
                    pos = cutEnd;
                }
            }

            if (pos < end)
            {
                var rest = new Run(text.Substring(pos, end - pos));
                if (selectionBrush != null) rest.Background = selectionBrush;
                Inlines.Add(rest);
            }
        }

        private static int Clamp(int value, int max)
        {
            if (value < 0) return 0;
            if (value > max) return max;
            return value;
        }
    }
}
