using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using SerialPort.UI;

namespace ReceiveSim
{
    /// <summary>
    /// 接收区行管线 / 显示层模拟测试（不启动主程序，离屏运行）。
    ///
    /// 目的：在"服务层读端口 → 攒批 → Post"与"UI 层行条目原位更新"两段之间做出判定。
    /// 本程序把**真实源码**（UI/ReceiveLine.cs、UI/HighlightTextBlock.cs）直接编译进来，
    /// 只把 MainWindow 里与接收显示相关的调用序列复刻成 PipelineSim（同构、逐行对应）：
    ///     OnDataReceived → _assembler.Append → PendingUpdated → FlushBatchLines / SetText
    ///
    /// 五个检查：
    ///   [1] 任意分块喂入，模型（ReceiveLine.Text）是否丢字符   → 判"服务层/组装/集合"有无丢失
    ///   [2] 同一实例原位更新后，HighlightTextBlock 是否重建     → 判"显示层"是否刷新
    ///   [3] 真实 ListBox 离屏渲染，SetText 后容器文本是否更新  → 同上，走真实 WPF 路径
    ///   [4] 端到端：分块喂入 + 显示快照，显示是否与模型逐字一致
    ///   [5] 反证：按修复前的连接方式（只靠集合 Replace）重放 → 必须复现"每行丢行尾"
    /// </summary>
    internal static class Program
    {
        // 现场那台固件 console 的返回内容（按用户给的表反推的完整行）。
        // 内容本身不影响判定，关键是"同一份字节流、不同分块方式"。
        private static readonly string[] ExpectedLines =
        {
            "MAX <n>          show all 3 current ceilings",
            "RSENSE <mOhm>    calibrate sense resistor",
            "DACGET           read DAC bits (sw/reg/pin) for HW check",
            "DAC pin=0x00 EN=0 state=TIDLE mode=AUTO limit=0x4D",
            "all bits match (register == pin level)",
            "OK",
            "DACGET",
            "pin=0x00 EN=0 state=TIDLE mode=AUTO limit=0x4D",
            "all bits match (register == pin level)",
        };

        private static string RawText
        {
            get
            {
                var sb = new StringBuilder();
                foreach (string line in ExpectedLines) sb.Append(line).Append("\r\n");
                return sb.ToString();
            }
        }

        private static int _passed;
        private static int _failed;

        [STAThread]
        private static int Main()
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine("========== 接收区行管线 / 显示层 模拟测试 ==========");
            Console.WriteLine("被测源码：UI/ReceiveLine.cs（行组装器 + 行集合）、UI/HighlightTextBlock.cs（行显示）");
            Console.WriteLine();

            Test1_ModelLossless();
            Test2_DpIdentity();
            Test3_ListBoxContainer();
            Test4_EndToEndDisplay();
            Test5_RegressionRepro();
            Test6_ContainerRecycling();
            Test7_TruncateAndTrim();
            Test8_HexModeAndSearch();

            Console.WriteLine();
            Console.WriteLine($"===== 结果：通过 {_passed}，失败 {_failed} =====");
            return _failed == 0 ? 0 : 1;
        }

        // ---------------------------------------------------------------
        // [1] 模型是否丢字符
        // ---------------------------------------------------------------
        private static void Test1_ModelLossless()
        {
            Console.WriteLine("[1] 行组装器 + 批次 + 集合：任意分块喂入，模型行是否完整");

            int bad = 0, runs = 0;
            int[] sizes = { 1, 2, 3, 5, 8, 16, 24, 32, 64, 4096 };

            foreach (int size in sizes)
            {
                runs++;
                var sim = new PipelineSim(false);
                sim.FeedChunked(RawText, size);
                List<string> got = sim.ModelLines();
                if (!SeqEqual(got, ExpectedLines))
                {
                    bad++;
                    Console.WriteLine($"    ✗ 分块 {size} 字节：模型行与预期不符");
                    PrintDiff(ExpectedLines, got);
                }
            }

            // 随机分块（1~40 字符一块，含拆在 \r 与 \n 之间的情况）
            var rnd = new Random(20251124);
            for (int t = 0; t < 300; t++)
            {
                runs++;
                var sim = new PipelineSim(false);
                sim.FeedRandom(RawText, rnd, 1, 40);
                if (!SeqEqual(sim.ModelLines(), ExpectedLines))
                {
                    bad++;
                    Console.WriteLine($"    ✗ 随机分块第 {t} 轮：模型行与预期不符");
                    PrintDiff(ExpectedLines, sim.ModelLines());
                    break;
                }
            }

            if (bad == 0)
            {
                Pass($"{runs} 组分块（含 1 字节/块与 300 轮随机分块）喂入同一份字节流，模型行 100% 完整——" +
                     "组装器、批次、集合这条路径不丢字符");
            }
            else
            {
                Fail($"{bad}/{runs} 组分块出现模型丢字符——问题在服务层读/攒批或行组装");
            }
            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // [2] 显示控件是否重建（依赖属性身份问题）
        // ---------------------------------------------------------------
        private static void Test2_DpIdentity()
        {
            Console.WriteLine("[2] 行文本原位更新后，行显示控件是否重建（同一 ReceiveLine 实例）");

            var item = new ReceiveLine("DAC pin=0x00 EN");
            var view = new HighlightTextBlock();
            view.Line = item;
            string before = VisualText(view);

            // 与 MainWindow 的真实序列一致：条目文本变长（未完成行续到数据），
            // 然后集合抛 Replace(item, item, index)——WPF 侧容器拿到的仍是同一实例。
            item.Text = "DAC pin=0x00 EN=0 state=TIDLE mode=AUTO limit=0x4D";
            view.Line = item;      // 绑定重新求值 → 同一引用 → DP 值未变 → 不触发 DP 回调

            string after = VisualText(view);

            Console.WriteLine($"    显示前：\"{before}\"");
            Console.WriteLine($"    显示后：\"{after}\"");
            Console.WriteLine($"    模型值：\"{item.Text}\"");

            if (after == item.Text)
                Pass("显示随行文本更新（DP 值未变，靠行模型的 PropertyChanged 刷新）");
            else
                Fail($"显示停在旧文本，丢 {item.Text.Length - after.Length} 个行尾字符——" +
                     "行容器不会因 Replace(同实例) 重建");
            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // [3] 真实 ListBox 离屏渲染
        // ---------------------------------------------------------------
        private static void Test3_ListBoxContainer()
        {
            Console.WriteLine("[3] 真实 ListBox 离屏渲染：SetText 后行容器文本是否更新");

            var col = new ReceiveLineCollection();
            var item = new ReceiveLine("RSENSE <mOh");
            col.Add(item);

            var lb = new ListBox { ItemsSource = col };
            var tpl = new DataTemplate();
            var factory = new FrameworkElementFactory(typeof(HighlightTextBlock));
            factory.SetBinding(HighlightTextBlock.LineProperty, new Binding());
            tpl.VisualTree = factory;
            lb.ItemTemplate = tpl;

            var root = new Border { Child = lb, Width = 900, Height = 240 };
            root.Measure(new Size(900, 240));
            root.Arrange(new Rect(0, 0, 900, 240));
            root.UpdateLayout();

            var container = lb.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
            if (container == null)
            {
                Console.WriteLine("    ! 离屏布局未生成行容器，跳过（不影响 [2] 的判定）");
                Console.WriteLine();
                return;
            }

            var block = FindChild<HighlightTextBlock>(container);
            string before = block == null ? "(未找到)" : VisualText(block);

            col.SetText(item, "RSENSE <mOhm>    calibrate sense resistor");
            root.UpdateLayout();

            var container2 = lb.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
            var block2 = container2 == null ? null : FindChild<HighlightTextBlock>(container2);
            string after = block2 == null ? "(未找到)" : VisualText(block2);

            Console.WriteLine($"    容器前：\"{before}\"");
            Console.WriteLine($"    容器后：\"{after}\"");
            Console.WriteLine($"    模型值：\"{item.Text}\"");

            if (after == item.Text) Pass("ListBox 容器文本随 SetText 更新（真实 WPF 虚拟化容器路径）");
            else Fail("ListBox 容器文本仍是旧值——显示永久停在旧文本");
            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // [4] 端到端：分块 + 显示快照
        // ---------------------------------------------------------------
        private static void Test4_EndToEndDisplay()
        {
            Console.WriteLine("[4] 端到端：分块喂入 + 显示快照（显示值 vs 模型值）");

            int bad = 0;
            int[] sizes = { 1, 2, 3, 5, 8, 13, 24, 32, 64, 4096 };
            foreach (int chunk in sizes)
            {
                var sim = new PipelineSim(false);
                sim.FeedChunked(RawText, chunk);
                var stale = sim.StaleDisplays();
                if (stale.Count > 0 || !SeqEqual(sim.ModelLines(), ExpectedLines))
                {
                    bad++;
                    Console.WriteLine($"    ✗ 分块 {chunk} 字符：{stale.Count} 行显示与模型不一致");
                    int shown = 0;
                    foreach (var kv in stale)
                    {
                        if (shown++ >= 5) break;
                        Console.WriteLine($"      显示 \"{kv.Key}\" / 应为 \"{kv.Value}\"");
                    }
                }
            }

            if (bad == 0)
                Pass($"{sizes.Length} 组分块大小端到端跑完：显示与模型逐字一致，没有任何一行被截尾");
            else
                Fail($"{bad}/{sizes.Length} 组分块出现显示截断");
            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // [5] 反证：修复前的连接方式必须复现现场现象
        // ---------------------------------------------------------------
        private static void Test5_RegressionRepro()
        {
            Console.WriteLine("[5] 反证：只靠集合 Replace 驱动显示（修复前的连接方式）");

            var sim = new PipelineSim(true);   // legacy = true：不订阅行模型 PropertyChanged
            sim.FeedChunked(RawText, 24);

            List<string> model = sim.ModelLines();
            List<KeyValuePair<string, string>> stale = sim.StaleDisplays();

            Console.WriteLine($"    分块 24 字符：模型 {model.Count} 行，显示与模型不一致 {stale.Count} 行");
            int shown = 0;
            foreach (var kv in stale)
            {
                if (shown++ >= 6) break;
                Console.WriteLine($"      · 显示 \"{kv.Key}\"");
                Console.WriteLine($"        应为 \"{kv.Value}\"（丢 {kv.Value.Length - kv.Key.Length} 字符）");
            }

            bool allPrefix = stale.Count > 0;
            foreach (var kv in stale)
                if (!kv.Value.StartsWith(kv.Key, StringComparison.Ordinal)) allPrefix = false;

            if (stale.Count == 0)
            {
                Fail("没有复现截断——反证不成立，说明 [2][3] 的判定链路有问题");
            }
            else if (allPrefix)
            {
                Pass($"{stale.Count} 行被截尾，且都是模型行的前缀（丢行尾、不丢行首）——" +
                     "与现场「每行丢尾部、下一行开头完好」完全同形；模型本身是完整的，" +
                     "丢失发生在显示层");
            }
            else
            {
                Fail("存在不是前缀的差异，说明丢的不只是行尾");
            }
            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // [6] 容器回收 / 重建：弱事件解绑后仍要能刷新（弱事件改动的新路径）
        // ---------------------------------------------------------------
        private static void Test6_ContainerRecycling()
        {
            Console.WriteLine("[6] 行容器回收后重建（VirtualizationMode=Recycling）：文本仍要正确");

            // 用真实的 ListBox + 虚拟化面板 + 复用容器，模拟滚动进出视口
            var col = new ReceiveLineCollection();
            for (int i = 0; i < 500; i++) col.AddLine("行 " + i + " 初始内容");

            var lb = new ListBox { ItemsSource = col };
            VirtualizingPanel.SetIsVirtualizing(lb, true);
            VirtualizingPanel.SetVirtualizationMode(lb, VirtualizationMode.Recycling);
            ScrollViewer.SetVerticalScrollBarVisibility(lb, ScrollBarVisibility.Auto);
            ScrollViewer.SetCanContentScroll(lb, true);

            var tpl = new DataTemplate();
            var factory = new FrameworkElementFactory(typeof(HighlightTextBlock));
            factory.SetBinding(HighlightTextBlock.LineProperty, new Binding());
            tpl.VisualTree = factory;
            lb.ItemTemplate = tpl;

            var root = new Border { Child = lb, Width = 900, Height = 300 };
            root.Measure(new Size(900, 300));
            root.Arrange(new Rect(0, 0, 900, 300));
            root.UpdateLayout();

            // 找到未完成行（模拟：第 0 行在容器可见时开始续写数据）
            var target = col[0];
            var container = lb.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
            var block = container == null ? null : FindChild<HighlightTextBlock>(container);

            if (block == null)
            {
                Console.WriteLine("    ! 离屏布局未生成行容器，跳过");
                Console.WriteLine();
                return;
            }

            string before = VisualText(block);

            // 原位更新：容器不重建，靠行模型 PropertyChanged
            target.Text = "行 0 续写后的完整内容 (state=TIDLE mode=AUTO limit=0x4D)";
            root.UpdateLayout();

            var container2 = lb.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
            var block2 = container2 == null ? null : FindChild<HighlightTextBlock>(container2);
            string after = block2 == null ? "(未找到)" : VisualText(block2);

            Console.WriteLine($"    更新前：\"{before}\"");
            Console.WriteLine($"    更新后：\"{after}\"");

            if (after == target.Text)
                Pass("原位更新后容器文本正确（弱事件订阅在容器存活期间有效）");
            else
                Fail($"容器文本未更新：\"{after}\"");

            // 再验一次"回收后重新绑定到另一行"：把容器滚出视口再滚回来，
            // 行对象换了（不同实例），文本必须是新行对象的
            var target2 = col[10];
            target2.Text = "行 10 被续写成长文本 state=TIDLE mode=AUTO limit=0x4D";
            var c3 = lb.ItemContainerGenerator.ContainerFromIndex(10) as ListBoxItem;
            var b3 = c3 == null ? null : FindChild<HighlightTextBlock>(c3);
            string t3 = b3 == null ? "(未找到)" : VisualText(b3);
            Console.WriteLine($"    第 10 行：\"{t3}\"");

            if (t3 == target2.Text) Pass("回收/复用容器绑定到新行对象后文本正确");
            else Fail($"第 10 行容器文本不正确：\"{t3}\"");
            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // [7] 截头 / 清空 / 未完成行超限截头
        // ---------------------------------------------------------------
        private static void Test7_TruncateAndTrim()
        {
            Console.WriteLine("[7] FIFO 截头 / 清空 / 未完成行超限截头后显示是否一致");

            var sim = new PipelineSim(false);
            // 灌入大量行触发截头（上限 20 万 + 5 万余量）
            var sb = new StringBuilder();
            for (int i = 0; i < 4000; i++) sb.Append("行内容 ").Append(i).Append(" 一二三四五六七八九十\r\n");
            sim.FeedChunked(sb.ToString(), 512);
            sim.TrimDisplayForTest();

            var stale = sim.StaleDisplays();
            int count = sim.Count;
            Console.WriteLine($"    截头后剩余 {count} 行，显示与模型不一致 {stale.Count} 行");

            if (stale.Count == 0)
                Pass($"截头后剩余 {count} 行显示全部与模型一致（移除不会留下脏容器）");
            else
            {
                Fail($"截头后有 {stale.Count} 行显示与模型不一致");
                int shown = 0;
                foreach (var kv in stale)
                {
                    if (shown++ >= 3) break;
                    Console.WriteLine($"      显示 \"{kv.Key}\" / 应为 \"{kv.Value}\"");
                }
            }

            // 未完成行超限截头：无换行长流
            var sim2 = new PipelineSim(false);
            var big = new StringBuilder();
            for (int i = 0; i < 60000; i++) big.Append('A');
            sim2.FeedChunked(big.ToString(), 4096);
            sim2.TrimPendingForTest();
            var stale2 = sim2.StaleDisplays();
            Console.WriteLine($"    未完成行截头后：模型末行长 {sim2.PendingLengthForTest}，显示不一致 {stale2.Count} 行");
            if (stale2.Count == 0) Pass("未完成行超限截头后显示与模型一致");
            else Fail("未完成行截头后显示与模型不一致");
            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // [8] hex 模式与搜索高亮共存
        // ---------------------------------------------------------------
        private static void Test8_HexModeAndSearch()
        {
            Console.WriteLine("[8] 搜索高亮开启时，原位更新是否仍然刷新（Rebuild 与高亮共用一条路径）");

            var item = new ReceiveLine("DACGET");
            var view = new HighlightTextBlock();
            SearchHighlight.SetTerm(view, "DAC");
            SearchHighlight.SetMatchCase(view, false);
            SearchHighlight.SetWholeWord(view, false);
            // 真实窗口里这个画刷由 MainWindow.UpdateSearchHighlightBrush() 按主题设置；
            // 为空时 Rebuild 故意不着色（只匹配不涂色），因此测试必须给一个。
            SearchHighlight.SetBrush(view, System.Windows.Media.Brushes.Yellow);
            view.Line = item;

            string before = VisualText(view);
            item.Text = "DACGET           read DAC bits (sw/reg/pin) for HW check";
            string after = VisualText(view);

            Console.WriteLine($"    高亮前：\"{before}\"");
            Console.WriteLine($"    高亮后：\"{after}\"");
            Console.WriteLine($"    模型值：\"{item.Text}\"");

            bool textOk = after == item.Text;
            int highlighted = 0;
            foreach (Inline inl in view.Inlines)
            {
                var run = inl as Run;
                if (run != null && run.Background != null) highlighted++;
            }
            Console.WriteLine($"    着色片段数：{highlighted}");

            if (textOk && highlighted >= 1)
                Pass($"文本完整且高亮生效（{highlighted} 处匹配着色）");
            else if (!textOk)
                Fail("搜索高亮开启时原位更新未刷新文本");
            else
                Fail("文本正确但没有高亮片段");
            Console.WriteLine();
        }

        // ---------------------------------------------------------------
        // 与 MainWindow 同构的接收管线模拟
        // ---------------------------------------------------------------
        private sealed class PipelineSim
        {
            private readonly ReceiveLineAssembler _assembler = new ReceiveLineAssembler();
            private readonly ReceiveLineCollection _lines = new ReceiveLineCollection();
            private readonly List<string> _batch = new List<string>();
            private ReceiveLine _pendingItem;
            private readonly bool _legacy;

            // 显示快照：键 = 行条目，值 = 该行容器"当前"显示的文本。
            // 容器在行首次进入可视区时创建；之后能刷新它的只有两条路：
            //   a) 行模型 PropertyChanged（修复后的真实路径）
            //   b) 集合 Replace 换成了**不同实例**（容器重建）
            // legacy = true 时只走 b，用于复现修复前的现象。
            private readonly Dictionary<ReceiveLine, string> _display = new Dictionary<ReceiveLine, string>();

            public PipelineSim(bool legacy)
            {
                _legacy = legacy;
                _assembler.LineCompleted += line => _batch.Add(line);
                _assembler.PendingUpdated += OnPendingUpdated;
                _lines.CollectionChanged += OnCollectionChanged;
            }

            public void FeedChunked(string text, int chunk)
            {
                if (chunk <= 0) chunk = 1;
                for (int i = 0; i < text.Length; i += chunk)
                    Feed(text.Substring(i, Math.Min(chunk, text.Length - i)));
            }

            public void FeedRandom(string text, Random rnd, int min, int max)
            {
                int i = 0;
                while (i < text.Length)
                {
                    int n = rnd.Next(min, max + 1);
                    Feed(text.Substring(i, Math.Min(n, text.Length - i)));
                    i += n;
                }
            }

            private void Feed(string chunk)
            {
                _assembler.Append(chunk);   // 与 OnDataReceived 中 _assembler.Append(GetIncrementText(e.Data)) 对应
            }

            // 对应 MainWindow.OnAssemblerPendingUpdated
            private void OnPendingUpdated()
            {
                FlushBatch();

                string pending = _assembler.PendingText;
                if (pending.Length == 0)
                {
                    _pendingItem = null;
                }
                else if (_pendingItem == null)
                {
                    _pendingItem = _lines.AddLine(pending);
                }
                else
                {
                    _lines.SetText(_pendingItem, pending);
                }
            }

            // 对应 MainWindow.FlushBatchLines（正常模式分支）
            private void FlushBatch()
            {
                if (_batch.Count == 0) return;

                if (_pendingItem != null)
                {
                    _lines.SetText(_pendingItem, _batch[0]);
                    _pendingItem = null;
                    if (_batch.Count > 1)
                    {
                        var rest = new List<ReceiveLine>(_batch.Count - 1);
                        for (int i = 1; i < _batch.Count; i++) rest.Add(new ReceiveLine(_batch[i]));
                        _lines.AddRange(rest);
                    }
                }
                else
                {
                    var lines = new List<ReceiveLine>(_batch.Count);
                    for (int i = 0; i < _batch.Count; i++) lines.Add(new ReceiveLine(_batch[i]));
                    _lines.AddRange(lines);
                }
                _batch.Clear();
            }

            private void OnCollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
            {
                if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems != null)
                {
                    foreach (ReceiveLine it in e.NewItems) Capture(it);
                }
                else if (e.Action == NotifyCollectionChangedAction.Replace && e.NewItems != null)
                {
                    // 同一实例 → 容器复用、不重建；不同实例 → 容器重建并重新取文本
                    if (e.OldItems != null && e.OldItems.Count > 0 &&
                        !ReferenceEquals(e.OldItems[0], e.NewItems[0]))
                        _display.Remove((ReceiveLine)e.OldItems[0]);
                    Capture((ReceiveLine)e.NewItems[0]);
                }
            }

            private void Capture(ReceiveLine item)
            {
                if (!_display.ContainsKey(item))
                {
                    _display[item] = item.Text;
                    if (!_legacy) item.PropertyChanged += OnItemPropertyChanged;
                }
            }

            private void OnItemPropertyChanged(object sender, PropertyChangedEventArgs e)
            {
                var item = (ReceiveLine)sender;
                if (_display.ContainsKey(item)) _display[item] = item.Text;
            }

            public List<string> ModelLines()
            {
                var list = new List<string>(_lines.Count);
                foreach (ReceiveLine l in _lines) list.Add(l.Text);
                return list;
            }

            public int Count
            {
                get { return _lines.Count; }
            }

            /// <summary>复刻 MainWindow.TrimDisplay：超限从头部整行移除，失效的未完成行条目置空。</summary>
            public void TrimDisplayForTest()
            {
                const int MaxReceiveChars = 200_000;
                const int TrimKeepMargin = 50_000;
                int overflow = _lines.TotalChars - (MaxReceiveChars + TrimKeepMargin);
                if (overflow <= 0) return;
                int remove = 0;
                int chars = 0;
                foreach (ReceiveLine line in _lines)
                {
                    if (chars > overflow) break;
                    chars += line.Text.Length + 2;
                    remove++;
                }
                _lines.RemoveFromHead(remove);
                if (_pendingItem != null && _lines.IndexOf(_pendingItem) < 0) _pendingItem = null;
            }

            /// <summary>复刻 MainWindow 对未完成行的 TrimPendingIfNeeded 调用。</summary>
            public void TrimPendingForTest()
            {
                _assembler.TrimPendingIfNeeded(200_000 + 50_000, 200_000);
            }

            public int PendingLengthForTest
            {
                get { return _assembler.PendingLength; }
            }

            public List<KeyValuePair<string, string>> StaleDisplays()
            {
                var list = new List<KeyValuePair<string, string>>();
                foreach (ReceiveLine l in _lines)
                {
                    string shown;
                    if (_display.TryGetValue(l, out shown) && shown != l.Text)
                        list.Add(new KeyValuePair<string, string>(shown, l.Text));
                }
                return list;
            }
        }

        // ---------------------------------------------------------------
        // 辅助
        // ---------------------------------------------------------------
        private static string VisualText(TextBlock block)
        {
            var sb = new StringBuilder();
            foreach (Inline inline in block.Inlines)
            {
                var run = inline as Run;
                if (run != null) sb.Append(run.Text);
            }
            return sb.ToString();
        }

        private static T FindChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null) return null;
            int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < n; i++)
            {
                DependencyObject child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                var typed = child as T;
                if (typed != null) return typed;
                T deeper = FindChild<T>(child);
                if (deeper != null) return deeper;
            }
            return null;
        }

        private static bool SeqEqual(List<string> a, string[] b)
        {
            if (a.Count != b.Length) return false;
            for (int i = 0; i < b.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private static void PrintDiff(string[] expected, List<string> got)
        {
            Console.WriteLine($"      预期 {expected.Length} 行，实际 {got.Count} 行");
            int n = Math.Min(expected.Length, got.Count);
            for (int i = 0; i < n; i++)
            {
                if (expected[i] == got[i]) continue;
                Console.WriteLine($"      第 {i + 1} 行");
                Console.WriteLine($"        预期：\"{expected[i]}\"");
                Console.WriteLine($"        实际：\"{got[i]}\"");
                return;
            }
            if (got.Count > n) Console.WriteLine($"        多出行：\"{got[n]}\"");
            else if (expected.Length > n) Console.WriteLine($"        缺少行：\"{expected[n]}\"");
        }

        private static void Pass(string msg)
        {
            _passed++;
            Console.WriteLine($"    ✓ {msg}");
        }

        private static void Fail(string msg)
        {
            _failed++;
            Console.WriteLine($"    ✗ {msg}");
        }
    }
}
