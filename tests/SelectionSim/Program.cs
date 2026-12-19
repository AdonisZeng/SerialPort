using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using SerialPort.UI;

namespace SelectionSim
{
    /// <summary>
    /// 接收区自由选择（逐字选中）离屏自检：不启动主程序，直接编译真实源码
    /// （UI/ReceiveLine.cs、UI/HighlightTextBlock.cs、UI/ReceiveSelection.cs）运行。
    ///
    ///   [1] 行内 Inlines 分段：选区色 / 搜索高亮互不覆盖，文本零丢失
    ///   [2] 选区模型：同行 / 跨行 / 含空行 / 整行 / 全选的复制文本
    ///   [3] 集合变化（FIFO 截头）后选区校验
    ///   [4] 真实 ListBox 虚拟化布局：可见行着色、旧选区清除
    ///   [5] 命中测试：坐标 → 行 + 行内字符偏移
    /// </summary>
    internal static class Program
    {
        private static int _passed;
        private static int _failed;
        private static readonly Brush SelBrush = Brushes.DodgerBlue;
        private static readonly Brush SearchBrush = Brushes.Orange;

        private static readonly string[] Lines = BuildLines();

        private static string[] BuildLines()
        {
            var list = new List<string>
            {
                "MAX <n>          show all 3 current ceilings",
                "RSENSE <mOhm>    calibrate sense resistor",
                "",
                "DACGET           read DAC bits (sw/reg/pin) for HW check",
                "OK",
            };
            for (int i = 5; i < 40; i++) list.Add("LINE " + i.ToString("D2") + " payload abcdef");
            return list.ToArray();
        }

        [STAThread]
        private static int Main()
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine("========== 接收区自由选择 离屏自检 ==========");
            TestInlineSegments();
            TestSelectionModel();
            TestValidateAfterTrim();
            TestHeadRemovedFastPath();
            TestVirtualizedLayout();
            TestHitTest();
            Console.WriteLine();
            Console.WriteLine("===== 结果：通过 " + _passed + "，失败 " + _failed + " =====");
            return _failed == 0 ? 0 : 1;
        }

        // ---------------------------------------------------------------
        // [1] 行内 Inlines 分段
        // ---------------------------------------------------------------
        private static void TestInlineSegments()
        {
            Console.WriteLine("[1] 行内 Inlines：选区色与搜索高亮互不覆盖，文本零丢失");

            // 无选区、有搜索：abcdefghij 里 def 高亮
            HighlightTextBlock b1 = MakeBlock("abcdefghij");
            SearchHighlight.SetTerm(b1, "def");
            SearchHighlight.SetBrush(b1, SearchBrush);
            TextSelectionLook.SetBrush(b1, SelBrush);
            string d1 = Dump(b1);
            Console.WriteLine("    无选区 + 搜索 def  -> " + d1);
            Check(d1 == "[-]abc[SEARCH]def[-]ghij", "无选区时按搜索分段");

            // 有选区（2..5 = cde）、搜索 def：选区内的 ef 不再叠搜索色
            HighlightTextBlock b2 = MakeBlock("abcdefghij");
            SearchHighlight.SetTerm(b2, "def");
            SearchHighlight.SetBrush(b2, SearchBrush);
            TextSelectionLook.SetBrush(b2, SelBrush);
            b2.Selection = new SelectionSpan(2, 5, false);
            string d2 = Dump(b2);
            Console.WriteLine("    选区 2..5 + 搜索 def -> " + d2);
            Check(d2 == "[-]ab[SEL]cde[SEARCH]f[-]ghij", "选区与搜索分段互不覆盖");
            Check(PlainText(b2) == "abcdefghij", "分段拼接后与行文本一致（不丢字符、不重复）");

            // 整行选中
            HighlightTextBlock b3 = MakeBlock("abcdefghij");
            TextSelectionLook.SetBrush(b3, SelBrush);
            b3.Selection = new SelectionSpan(0, 10, true);
            Console.WriteLine("    整行选中 -> " + Dump(b3));
            Check(Dump(b3) == "[SEL]abcdefghij", "整行选中整行着色");

            // 空行整行选中：占位空格也着色（跨行选区才连成一片）
            HighlightTextBlock b4 = MakeBlock("");
            TextSelectionLook.SetBrush(b4, SelBrush);
            b4.Selection = new SelectionSpan(0, 0, true);
            Console.WriteLine("    空行整行选中 -> " + Dump(b4));
            Check(Dump(b4) == "[SEL] ", "空行选区用占位空格着色");

            // 缩回空选区后必须整体还原
            b3.Selection = SelectionSpan.Empty;
            Console.WriteLine("    取消选中 -> " + Dump(b3));
            Check(Dump(b3) == "[-]abcdefghij", "取消选中后重新整行普通着色");

            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // [2] 选区模型 → 复制文本
        // ---------------------------------------------------------------
        private static void TestSelectionModel()
        {
            Console.WriteLine("[2] 选区模型：同行 / 跨行 / 含空行 / 整行 / 全选");

            ReceiveLineCollection col = MakeCollection();
            var lb = new ListBox { ItemsSource = col };
            var sel = new ReceiveSelection(lb, col);

            // 同行：第 0 行 2..7
            Anchor(sel, 0, 2);
            Build(sel, 0, 7);
            string same = sel.GetText();
            Check(same == Lines[0].Substring(2, 5), "同行选中只取区间文本（未整行选中不带换行）");

            // 跨行：第 1 行第 4 字符 → 第 3 行第 6 字符（中间夹一个空行）
            Anchor(sel, 1, 4);
            Build(sel, 3, 6);
            string cross = sel.GetText();
            string expect = Lines[1].Substring(4) + "\r\n" + Lines[2] + "\r\n" + Lines[3].Substring(0, 6);
            Console.WriteLine("    跨行结果（可见换行）：" + Escape(cross));
            Check(cross == expect, "跨行选中：首行尾段 + 整行（含空行） + 末行首段");

            // 反向拖动（焦点在锚点之前）
            Anchor(sel, 3, 6);
            Build(sel, 1, 4);
            Check(sel.GetText() == expect, "反向拖动得到同样文本");

            // 从行首起：首行整行选中（带行尾换行）
            Anchor(sel, 0, 0);
            Build(sel, 1, 3);
            string head = sel.GetText();
            Check(head == Lines[0] + "\r\n" + Lines[1].Substring(0, 3),
                "段首整行选中带行尾换行（与文本编辑器一致）");

            // 拖到末行行首：末行不入选（等同文本框）
            Anchor(sel, 0, 5);
            Build(sel, 2, 0);
            string toLineStart = sel.GetText();
            // 终点落在第 2 行行首：该行不入选，但第 1 行是整行选中，仍带行尾换行
            Check(toLineStart == Lines[0].Substring(5) + "\r\n" + Lines[1] + "\r\n",
                "终点落在行首时该行不入选（前一行整行选中保留行尾换行）");

            // 全选
            sel.SelectAll();
            string all = sel.GetText();
            var expectAll = new StringBuilder();
            foreach (string line in Lines) expectAll.Append(line).Append("\r\n");
            Check(all == expectAll.ToString(), "全选覆盖全部行");
            Console.WriteLine("    全选字符数：" + all.Length);

            sel.Clear();
            Check(!sel.HasSelection && sel.GetText().Length == 0, "Clear 后无选区、文本为空");

            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // [3] 集合变化后的选区校验
        // ---------------------------------------------------------------
        private static void TestValidateAfterTrim()
        {
            Console.WriteLine("[3] FIFO 截头后选区校验（行被移出则选区丢弃）");

            ReceiveLineCollection col = MakeCollection();
            var lb = new ListBox { ItemsSource = col };
            var sel = new ReceiveSelection(lb, col);

            Anchor(sel, 1, 4);
            Build(sel, 3, 6);
            string before = sel.GetText();

            col.RemoveFromHead(1);   // 第 0 行被截掉：原来的第 1..3 行变成 0..2
            sel.Validate();
            string after = sel.GetText();
            Console.WriteLine("    截头前：" + Escape(before));
            Console.WriteLine("    截头后：" + Escape(after));
            Check(after == before, "只截掉选区之前的行：选区内容不变（下标已校正）");

            col.RemoveFromHead(1);   // 这次截掉了选区首行
            sel.Validate();
            string shrunk = sel.GetText();
            Console.WriteLine("    再截一行后：" + Escape(shrunk));
            Check(shrunk != before && sel.HasSelection, "选区首行被截掉：选区收缩但剩余部分保留");

            col.ClearItems();
            sel.Validate();
            Check(!sel.HasSelection, "集合清空后选区随之清空");

            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // [3b] FIFO 截头算术快路径（OnHeadRemoved）
        // ---------------------------------------------------------------
        private static void TestHeadRemovedFastPath()
        {
            Console.WriteLine("[3b] FIFO 截头快路径：OnHeadRemoved 校正下标并丢弃被截行");

            ReceiveLineCollection col = MakeCollection();
            var lb = new ListBox { ItemsSource = col };
            var sel = new ReceiveSelection(lb, col);

            Anchor(sel, 1, 4);
            Build(sel, 3, 6);
            string before = sel.GetText();

            col.RemoveFromHead(1);   // 截掉选区之前的行：下标整体左移，内容不变
            sel.OnHeadRemoved(1);
            Check(sel.GetText() == before, "只截掉选区之前的行：选区内容不变（下标左移）");

            col.RemoveFromHead(1);   // 这次截掉选区首行
            sel.OnHeadRemoved(1);
            Check(sel.GetText() != before && sel.HasSelection, "选区首行被截掉：选区收缩但剩余部分保留");

            int remaining = col.Count;
            col.RemoveFromHead(remaining);   // 剩余行全部截完
            sel.OnHeadRemoved(remaining);
            Check(!sel.HasSelection && sel.GetText().Length == 0, "行全部截完后选区清空");

            // 全选状态下截头：选区覆盖剩余全部行
            ReceiveLineCollection col2 = MakeCollection();
            var sel2 = new ReceiveSelection(new ListBox { ItemsSource = col2 }, col2);
            sel2.SelectAll();
            col2.RemoveFromHead(2);
            sel2.OnHeadRemoved(2);
            var expect = new StringBuilder();
            for (int i = 2; i < Lines.Length; i++) expect.Append(Lines[i]).Append("\r\n");
            Check(sel2.GetText() == expect.ToString(), "全选状态下截头：选区覆盖剩余全部行");

            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // [4] 真实 ListBox 虚拟化布局下的着色
        // ---------------------------------------------------------------
        private static void TestVirtualizedLayout()
        {
            Console.WriteLine("[4] 真实 ListBox 虚拟化：可见行着色、旧选区清除");

            var col = new ReceiveLineCollection();
            for (int i = 0; i < 400; i++) col.Add(new ReceiveLine("ROW " + i.ToString("D3")));

            ListBox lb = MakeListBox(col, 700, 200, out Border root);
            var sel = new ReceiveSelection(lb, col);
            TextSelectionLook.SetBrush(root, SelBrush);

            int realized = CountRealized(lb);
            Console.WriteLine("    400 行数据，实际生成容器：" + realized + " 个");
            Check(realized > 0 && realized < 100, "虚拟化生效（只为可见行生成容器）");

            // 选中第 2 行到第 5 行的一整段，然后重新着色
            Anchor(sel, 2, 0);
            Build(sel, 5, 3);
            UpdateVisual(sel);
            root.UpdateLayout();

            int painted = 0;
            for (int i = 0; i < col.Count; i++)
            {
                HighlightTextBlock block = BlockAt(lb, i);
                if (block == null) continue;
                if (!block.Selection.IsEmpty) painted++;
            }
            Console.WriteLine("    已生成容器中被着色的行：" + painted);
            Check(painted >= 3, "可见范围内的选中行都已着色");

            // 缩成同行一小段：之前着色的行必须被清掉
            Anchor(sel, 2, 1);
            Build(sel, 2, 4);
            UpdateVisual(sel);
            root.UpdateLayout();

            int stale = 0;
            for (int i = 0; i < col.Count; i++)
            {
                HighlightTextBlock block = BlockAt(lb, i);
                if (block == null) continue;
                bool shouldPaint = i == 2;
                if (block.Selection.IsEmpty == shouldPaint) stale++;
            }
            Check(stale == 0, "选区缩小时旧行着色被清除（无残留）");

            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // [5] 命中测试
        // ---------------------------------------------------------------
        private static void TestHitTest()
        {
            Console.WriteLine("[5] 命中测试：坐标 → 行 + 行内字符偏移");

            var col = new ReceiveLineCollection();
            for (int i = 0; i < 60; i++)
                col.Add(new ReceiveLine(i % 7 == 3 ? "" : "ROW " + i.ToString("D2") + " ABCDEFGHIJ"));
            ListBox lb = MakeListBox(col, 700, 200, out Border root);

            var sel = new ReceiveSelection(lb, col);

            int target = 2;
            FrameworkElement container = lb.ItemContainerGenerator.ContainerFromIndex(target) as FrameworkElement;
            if (container == null)
            {
                Console.WriteLine("    ! 未生成容器，跳过");
                Console.WriteLine();
                return;
            }
            Rect box = new Rect(container.TranslatePoint(new Point(0, 0), lb), container.RenderSize);

            // 行中部靠左：命中的应是这一行，偏移落在行首附近
            int index = -1;
            int offset = -1;
            bool ok = HitTest(sel, new Point(box.Left + 3, box.Top + box.Height / 2), out index, out offset);
            Console.WriteLine("    第 " + target + " 行中部点击 -> 行 " + index + " 偏移 " + offset);
            Check(ok && index == target && offset >= 0 && offset <= 2, "行中部点击命中的是正确的行与行首附近偏移");

            // 行中部靠右：偏移应明显大于靠左
            int index2;
            int offset2;
            HitTest(sel, new Point(box.Left + 60, box.Top + box.Height / 2), out index2, out offset2);
            Console.WriteLine("    同行靠右点击 -> 行 " + index2 + " 偏移 " + offset2);
            Check(index2 == target && offset2 > offset, "靠右点击得到更大的字符偏移（逐字定位生效）");

            // 行下方空白：落到邻近行而不是失败
            int index3;
            int offset3;
            bool ok3 = HitTest(sel, new Point(box.Left + 10, box.Top + box.Height + 1), out index3, out offset3);
            Console.WriteLine("    行下方空白点击 -> 行 " + index3 + " 偏移 " + offset3);
            Check(ok3 && index3 >= target, "行间空白仍能落到邻近行（不中断拖动）");

            // 空行：偏移退化为行尾（0）
            int emptyIndex = -1;
            for (int i = 0; i < col.Count; i++)
            {
                if (col[i].Text.Length == 0 && lb.ItemContainerGenerator.ContainerFromIndex(i) != null)
                {
                    emptyIndex = i;
                    break;
                }
            }
            if (emptyIndex >= 0)
            {
                FrameworkElement emptyContainer = lb.ItemContainerGenerator.ContainerFromIndex(emptyIndex) as FrameworkElement;
                Rect emptyBox = new Rect(emptyContainer.TranslatePoint(new Point(0, 0), lb), emptyContainer.RenderSize);
                int ei;
                int eo;
                HitTest(sel, new Point(emptyBox.Left + 20, emptyBox.Top + emptyBox.Height / 2), out ei, out eo);
                Console.WriteLine("    空行点击 -> 行 " + ei + " 偏移 " + eo);
                Check(ei == emptyIndex && eo == 0, "空行命中偏移为 0");
            }

            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // 工具
        // ---------------------------------------------------------------
        private static ReceiveLineCollection MakeCollection()
        {
            var col = new ReceiveLineCollection();
            foreach (string line in Lines) col.Add(new ReceiveLine(line));
            return col;
        }

        private static HighlightTextBlock MakeBlock(string text)
        {
            var block = new HighlightTextBlock();
            block.Line = new ReceiveLine(text);
            return block;
        }

        private static ListBox MakeListBox(ReceiveLineCollection col, int width, int height, out Border root)
        {
            var lb = new ListBox { ItemsSource = col, Padding = new Thickness(4) };
            var tpl = new DataTemplate();
            var factory = new FrameworkElementFactory(typeof(HighlightTextBlock));
            factory.SetBinding(HighlightTextBlock.LineProperty, new Binding());
            factory.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Consolas"));
            tpl.VisualTree = factory;
            lb.ItemTemplate = tpl;

            root = new Border { Child = lb, Width = width, Height = height };
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();
            return lb;
        }

        private static int CountRealized(ListBox lb)
        {
            int count = 0;
            for (int i = 0; i < ((System.Collections.ICollection)lb.Items).Count; i++)
                if (lb.ItemContainerGenerator.ContainerFromIndex(i) != null) count++;
            return count;
        }

        private static HighlightTextBlock BlockAt(ListBox lb, int index)
        {
            FrameworkElement container = lb.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement;
            return container == null ? null : FindChild<HighlightTextBlock>(container);
        }

        private static T FindChild<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) return null;
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                T hit = child as T;
                if (hit != null) return hit;
                T deep = FindChild<T>(child);
                if (deep != null) return deep;
            }
            return null;
        }

        private static void Anchor(ReceiveSelection sel, int index, int offset)
        {
            SetField(sel, "_anchorIndex", index);
            SetField(sel, "_anchorOffset", offset);
        }

        private static void Build(ReceiveSelection sel, int index, int offset)
        {
            Invoke(sel, "Build", index, offset);
        }

        private static void UpdateVisual(ReceiveSelection sel)
        {
            Invoke(sel, "UpdateVisual");
        }

        private static bool HitTest(ReceiveSelection sel, Point p, out int index, out int offset)
        {
            object[] args = { p, 0, 0 };
            MethodInfo mi = typeof(ReceiveSelection).GetMethod("TryHitTest", BindingFlags.NonPublic | BindingFlags.Instance);
            bool ok = (bool)mi.Invoke(sel, args);
            index = (int)args[1];
            offset = (int)args[2];
            return ok;
        }

        private static void Invoke(object target, string method, params object[] args)
        {
            MethodInfo mi = target.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance);
            if (mi == null) throw new InvalidOperationException("缺少方法 " + method);
            mi.Invoke(target, args);
        }

        private static void SetField(object target, string field, object value)
        {
            FieldInfo fi = target.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance);
            if (fi == null) throw new InvalidOperationException("缺少字段 " + field);
            fi.SetValue(target, value);
        }

        private static string Dump(HighlightTextBlock block)
        {
            var sb = new StringBuilder();
            foreach (Inline inline in block.Inlines)
            {
                var run = inline as Run;
                string text = run == null ? "?" : run.Text;
                string tag = run == null ? "?" : run.Background == null
                    ? "-"
                    : (ReferenceEquals(run.Background, SearchBrush) ? "SEARCH" : "SEL");
                sb.Append("[").Append(tag).Append("]").Append(text);
            }
            return sb.ToString();
        }

        private static string PlainText(HighlightTextBlock block)
        {
            var sb = new StringBuilder();
            foreach (Inline inline in block.Inlines)
            {
                var run = inline as Run;
                if (run != null) sb.Append(run.Text);
            }
            return sb.ToString();
        }

        private static string Escape(string text)
        {
            return text.Replace("\r", "\\r").Replace("\n", "\\n");
        }

        private static void Check(bool ok, string what)
        {
            if (ok)
            {
                _passed++;
                Console.WriteLine("    ✓ " + what);
            }
            else
            {
                _failed++;
                Console.WriteLine("    ✗ " + what);
            }
        }
    }
}
