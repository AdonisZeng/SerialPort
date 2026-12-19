using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SerialPort.Services;
using SerialPort.UI;

namespace SerialPort
{
    /// <summary>
    /// 主窗口：上下分栏布局。
    /// 上部 = 接收显示区；下部 = 串口配置 + 发送区。
    /// </summary>
    public partial class MainWindow : Window
    {
        /// <summary>默认波特率（无历史记录时使用）。</summary>
        private const int DefaultBaudRate = 115200;

        private readonly SerialPortService _service = new SerialPortService();
        private readonly UpdateService _updateService = new UpdateService();
        private readonly DispatcherTimer _timerPortCheck = new DispatcherTimer();
        private readonly DispatcherTimer _timerStats = new DispatcherTimer();   // 1 秒刷新统计区
        private bool _manualCheck;   // 手动检查标志：手动触发时结果/失败需要弹窗提示
        private bool _awaitingDevice;    // 已检测到设备拔出、正在等待重新插入（期间冻结端口列表）
        private int _reconnectFailures;  // 连续重连失败次数（达到阈值后状态栏提示一次）
        private FrameParserWindow _frameWindow;   // 帧解析窗口（非空 = 打开中，接收数据喂入）
        private QuickCommandWindow _quickWindow;  // 快捷指令窗口（单实例：多开时各自的命令列表会互相覆盖）
        private bool _loadingSettings;   // 构造函数恢复配置期间抑制即时保存（控件赋值会触发变更事件）
        private long _receivedBytesTotal;
        private long _lastStatsRx;      // 上次统计快照的接收字节（计算速率）
        private long _lastStatsTx;      // 上次统计快照的发送字节（计算速率）
        private DateTime _connectStartedAt;   // 当前连接开始时间（断开后统计区显示 --:--:--）
        private volatile bool _timerSending;   // 定时发送进行中（后台线程循环检查，volatile 保证可见性）
        private int _timerGen;                 // 定时发送代次：每次启动递增，线程捕获自己的代次，代次不匹配立即退出
        private StreamWriter _saveFileWriter;   // 文件保存流（勾选"文件保存"时创建）
        private string _saveFilePath;           // 当前保存文件的完整路径
        private bool _saveFilePending;          // 启动恢复的保存勾选：首次有数据需保存时才惰性创建文件

        // 后台文件写入队列：写盘移出 UI 线程，避免高频数据时阻塞界面（锁内访问）
        private readonly object _saveLock = new object();
        private readonly Queue<string> _saveQueue = new Queue<string>();
        private bool _saveDraining;

        // 接收/发送文本编码与状态保持解码器（跨接收块解码；仅 UI 线程使用）
        private Encoding _textEncoding = Encoding.UTF8;
        private Decoder _textDecoder = Encoding.UTF8.GetDecoder();

        // 接收区行集合（虚拟化 ListBox 数据源）：FIFO 截头 = 集合头部批量移除，不再触发全文重排
        private readonly ReceiveLineCollection _receiveLines = new ReceiveLineCollection();
        private ReceiveLine _pendingItem;   // 显示集合中对应"未完成行"的实时条目（null = 当前无未完成行显示）

        // 跨块行组装器：接收数据不按行对齐，按 \r\n / \r / \n 分行后逐行进管线
        private readonly ReceiveLineAssembler _assembler = new ReceiveLineAssembler();

        // 单块数据完成的行批次：块尾一次性入集合（整批一个集合通知，避免高频数据下海量事件）
        private readonly List<string> _batchLines = new List<string>();

        // 暂停显示缓冲：暂停期间行进暂停缓冲（上限保护），恢复时一次性入集合
        private List<ReceiveLine> _pausedLines = new List<ReceiveLine>();
        private int _pausedChars;               // 暂停缓冲字符合计（容量核算）
        private ReceiveLine _pausedPendingItem; // 暂停缓冲中对应"未完成行"的实时条目

        // 搜索状态（接收区查找）
        private string _searchTerm;
        private bool _searchMatchCase;
        private bool _searchWholeWord;
        private SearchPos _searchPos;   // 当前匹配位置（行引用 + 行内第几个匹配）；null = 无

        /// <summary>当前匹配位置（存行对象引用而非下标：头部截头后经 IndexOf 校验，失效自动复位）。</summary>
        private sealed class SearchPos
        {
            public ReceiveLine Line;
            public int Occurrence;
        }

        // 筛选状态（_filterState 非空表示筛选已启用）
        private FilterState _filterState;

        // 接收区自由选择（鼠标拖动逐字选中 + Ctrl+C 复制）；行集合是虚拟化 ListBox 的数据源
        private readonly ReceiveSelection _selection;

        public MainWindow()
        {
            InitializeComponent();

            _loadingSettings = true;   // 配置恢复期间抑制即时保存（控件赋值会触发变更事件）

            // 文件保存：优先恢复上次路径，否则使用桌面
            string lastSavePath = Properties.Settings.Default.LastSavePath;
            txtSavePath.Text = !string.IsNullOrWhiteSpace(lastSavePath)
                ? lastSavePath
                : GetDefaultSavePath();

            // 启动后台端口扫描线程（内部会先同步取一次初始列表）；此后不再在 UI 线程枚举端口
            StartPortScan();

            // 串口列表（初始填充不提示；运行期由定时器自动检测变化）
            RefreshPortList(GetLastPorts(), false);

            // 波特率：固定速率 + Custom（可编辑输入任意值）
            cboBaudRate.Items.Clear();
            cboBaudRate.Items.Add("Custom");
            foreach (int rate in SerialPortService.StandardBaudRates)
                cboBaudRate.Items.Add(rate);
            cboBaudRate.SelectedItem = DefaultBaudRate;

            // 加载上次关闭前保存的波特率（Custom 数值也能恢复）
            int lastBaudRate = Properties.Settings.Default.LastBaudRate;
            if (lastBaudRate > 0)
                cboBaudRate.Text = lastBaudRate.ToString();

            // 定时发送间隔：恢复上次设置
            int timerInterval = Properties.Settings.Default.TimerSendInterval;
            if (timerInterval > 0)
                txtTimerInterval.Text = timerInterval.ToString();

            // 编码：固定三项（UTF-8 / GBK / ASCII），恢复上次选择
            cboEncoding.Items.Add("UTF-8");
            cboEncoding.Items.Add("GBK");
            cboEncoding.Items.Add("ASCII");
            string lastEncoding = Properties.Settings.Default.Encoding;
            if (string.IsNullOrEmpty(lastEncoding)) lastEncoding = "UTF-8";
            cboEncoding.SelectedItem = lastEncoding;

            // 数据位
            cboDataBits.Items.Clear();
            cboDataBits.Items.Add(5);
            cboDataBits.Items.Add(6);
            cboDataBits.Items.Add(7);
            cboDataBits.Items.Add(8);
            cboDataBits.SelectedItem = 8;

            // 停止位
            cboStopBits.Items.Clear();
            cboStopBits.Items.Add("1");
            cboStopBits.Items.Add("1.5");
            cboStopBits.Items.Add("2");
            cboStopBits.SelectedIndex = 0;

            // 校验位
            cboParity.Items.Clear();
            cboParity.Items.Add("None");
            cboParity.Items.Add("Even");
            cboParity.Items.Add("Odd");
            cboParity.Items.Add("Mark");
            cboParity.Items.Add("Space");
            cboParity.SelectedIndex = 0;

            // 流控
            cboHandshake.Items.Clear();
            cboHandshake.Items.Add("None");
            cboHandshake.Items.Add("RTS/CTS");
            cboHandshake.Items.Add("XOn/XOff");
            cboHandshake.SelectedIndex = 0;

            // 端口自动检测：0.5 秒轮询一次（缩短以便更快捕获设备重启后的启动打印）
            _timerPortCheck.Interval = TimeSpan.FromMilliseconds(500);
            _timerPortCheck.Tick += TimerPortCheck_Tick;
            _timerPortCheck.Start();

            // 数据统计：1 秒刷新一次（累计字节 / 速率 / 连接时长）
            _timerStats.Interval = TimeSpan.FromSeconds(1);
            _timerStats.Tick += TimerStats_Tick;
            _timerStats.Start();

            // 订阅服务事件（服务在 UI 线程构造，事件回调已在 UI 线程，可直接操作控件）
            _service.DataReceived += OnDataReceived;
            _service.ConnectionChanged += OnConnectionChanged;
            _service.DeviceError += OnDeviceError;   // 设备异常（拔出 / IO 错误 / 超时）→ 状态栏提示
            _service.SendCompleted += OnSendCompleted;   // 数据真正写出后才追加 [TX] 回显

            // 接收管线：组装器产出完整行 → 批量入虚拟化集合
            _assembler.LineCompleted += OnAssemblerLineCompleted;
            _assembler.PendingUpdated += OnAssemblerPendingUpdated;
            lstReceive.ItemsSource = _receiveLines;

            // 接收区自由选择：接管左键拖动（逐字选中），Ctrl+C 复制、右键菜单、Esc 清除。
            // 鼠标事件用 Preview 挂：先于 ListBox 的整行选中逻辑拿到事件，SelectionMode 因此可以退回 Single
            // （Extended 的 Ctrl/Shift 余量在自由选择下已无意义，且按住 Ctrl 拖动会变成"追加整行选中"）。
            _selection = new ReceiveSelection(lstReceive, _receiveLines);
            lstReceive.PreviewMouseLeftButtonDown += LstReceive_PreviewMouseLeftButtonDown;
            lstReceive.PreviewMouseMove += LstReceive_PreviewMouseMove;
            lstReceive.PreviewMouseLeftButtonUp += LstReceive_PreviewMouseLeftButtonUp;
            lstReceive.MouseLeave += LstReceive_MouseLeave;
            lstReceive.PreviewKeyDown += LstReceive_PreviewKeyDown;
            // 虚拟化：滚动后新生成的行容器没有选区状态，滚动时补画一次。
            // 用路由事件挂接（构造期模板尚未应用，视觉树里还找不到内部 ScrollViewer）
            lstReceive.AddHandler(System.Windows.Controls.ScrollViewer.ScrollChangedEvent,
                new System.Windows.Controls.ScrollChangedEventHandler(LstReceive_ScrollChanged));

            // 订阅更新服务事件；启动时后台检查一次新版本（不阻塞界面）
            _updateService.CheckCompleted += OnUpdateCheckCompleted;
            _updateService.UpdateError += OnUpdateError;
            _updateService.UpdateApplied += OnUpdateApplied;
            _updateService.CheckForUpdatesAsync();

            Closed += (s, e) =>
            {
                _portScanStopped = true;      // 停止后台端口扫描线程
                _timerPortCheck.Stop();       // 停止端口检测
                _timerStats.Stop();           // 停止统计刷新
                _timerSending = false;        // 停止定时发送（后台线程随进程退出）
                FlushPendingLineForSave();    // 未完成行写入保存文件，避免关窗丢尾巴
                DisposeSaveWriter();          // 关闭保存文件（排空队列后释放）
                _service.Dispose();           // 关闭串口并释放资源（Dispose 幂等）
                SaveSettings();               // 正常关闭：统一保存所有持久化配置
            };

            // 恢复持久化的复选框状态（赋值触发的事件在 _loadingSettings 下不会即时保存）
            chkTimestamp.IsChecked = Properties.Settings.Default.ShowTimestamp;
            chkSendHex.IsChecked = Properties.Settings.Default.SendHex;
            chkReceiveHex.IsChecked = Properties.Settings.Default.ReceiveHex;
            chkPauseReceive.IsChecked = Properties.Settings.Default.PauseDisplay;
            chkLocalEcho.IsChecked = Properties.Settings.Default.LocalEcho;
            chkSendNewLine.IsChecked = Properties.Settings.Default.AppendNewLine;
            chkAutoScroll.IsChecked = Properties.Settings.Default.AutoScroll;
            chkDtr.IsChecked = Properties.Settings.Default.Dtr;
            chkRts.IsChecked = Properties.Settings.Default.Rts;
            chkSaveFile.IsChecked = Properties.Settings.Default.SaveFileChecked;

            _loadingSettings = false;

            // 主题可能在 App.OnStartup 中已从设置恢复为深色，校准按钮文案（XAML 初始文案恒为"深色模式"）
            UpdateThemeButtonText();
            UpdateSearchHighlightBrush();   // 搜索高亮色按当前主题取资源（主题切换时再次刷新）
            UpdateTextSelectionBrush();     // 选区色同上

            UpdateStatus("就绪");
        }

        // ============================================================
        // 端口自动检测（0.5 秒轮询一次；拔出保持连接，重插自动重连）
        // ============================================================
        private void TimerPortCheck_Tick(object sender, EventArgs e)
        {
            // 端口枚举已移到后台扫描线程，这里只读快照：避免每 0.5 秒在 UI 线程做同步 I/O
            string[] ports = GetLastPorts();

            if (_service.IsConnected)
            {
                if (Array.IndexOf(ports, _service.PortName) >= 0)
                {
                    // 端口已出现：物理连接缺失（拔出 / IO 错误后）则尝试自动重连
                    if (!_service.IsOpen)
                    {
                        if (_service.TryReconnect())
                        {
                            _awaitingDevice = false;
                            _reconnectFailures = 0;
                            _connectStartedAt = DateTime.Now;   // 重连后重新计时：物理断开期不计入连接时长
                            ApplyPinStates();   // 重连重建了端口实例：按当前勾选重写引脚
                            LogService.Info($"检测到 {_service.PortName} 已重新连接。");
                            UpdateStatus($"检测到 {_service.PortName} 已重新连接");
                        }
                        else if (++_reconnectFailures == 10)
                        {
                            // 连续重连失败（端口被占用等）：提示一次，继续每轮静默重试
                            LogService.Warn($"串口 {_service.PortName} 连续重连失败 10 次，请检查端口是否被其他程序占用。");
                            UpdateStatus("重连失败，请检查端口是否被其他程序占用");
                        }
                    }
                    else
                    {
                        _awaitingDevice = false;   // 物理连接已在：防御性复位
                    }
                }
                else if (!_awaitingDevice)
                {
                    // 首次检测到端口消失：置位冻结标志并提示一次（不刷屏）
                    _awaitingDevice = true;
                    LogService.Warn($"检测到串口 {_service.PortName} 已拔出，等待重新插入。");
                    UpdateStatus($"检测到 {_service.PortName} 已拔出，等待重新插入…");
                }
            }
            else
            {
                _awaitingDevice = false;   // 未连接：防御性复位
            }

            // 等待重插期间冻结端口列表（跳过刷新，避免重建列表丢失选中项）
            if (_awaitingDevice) return;
            // 下拉展开时不改 Items（避免重绘异常）；DropDownOpened 事件（每次打开下拉）会补刷
            if (cboPortName.IsDropDownOpen) return;
            RefreshPortList(ports);
        }

        /// <summary>打开下拉时刷新一次，保证用户看到的列表是最新的（PortListEquals 兜底去重）。</summary>
        private void cboPortName_DropDown(object sender, EventArgs e)
        {
            // 等待重插期间冻结列表：不刷新，避免重建列表丢失选中项
            if (_awaitingDevice) return;

            string[] ports = GetLastPorts();
            if (!PortListEquals(ports))
            {
                RefreshPortList(ports);   // 集合有变化：走常规重建（下拉刚弹出，尚未真正展开）
                return;
            }
            // 集合未变：可能上次描述查询被跳过（展开中 / 结果过期），此处补一次回填。
            // 回填走"就地替换单个 Item"，对已展开的下拉是安全的。
            // 必须以"上次补查时的集合"去重：某些端口在 WMI 中确实没有描述时
            // HasMissingDescription() 恒为 true，不去重会导致每次展开下拉都重跑一次 WMI 查询，
            // 而查回来的结果完全相同、全部被丢弃。
            if (!HasMissingDescription() || PortListEquals(_lastBackfillPorts)) return;
            _lastBackfillPorts = ports;
            ScheduleDescriptionBackfill(ports);
        }

        // ============ 端口枚举（后台扫描线程） ============

        /// <summary>
        /// 端口扫描周期。注意与 UI 的 _timerPortCheck（0.5 秒）相位独立：
        /// 快照最多滞后一轮 + tick 最多滞后一轮，端口变化到 UI 反映最坏约"扫描间隔 + 0.5 秒"。
        /// 后台枚举代价很低（一次注册表查询），取 200 毫秒把最坏延迟从约 1 秒压回约 0.7 秒。
        /// </summary>
        private static readonly TimeSpan PortScanInterval = TimeSpan.FromMilliseconds(200);

        // 后台扫描线程的端口快照（后台写、UI 读）
        private readonly object _portsLock = new object();
        private string[] _lastPorts = new string[0];
        private volatile bool _portScanStopped;   // 关窗后置位，扫描线程随进程退出

        // 上次为哪个端口集合补查过设备描述（下拉补查去重：端口在 WMI 中确实无描述时
        // HasMissingDescription() 恒为 true，不去重会导致每次展开下拉都重跑一次 WMI 查询）
        private string[] _lastBackfillPorts = new string[0];

        /// <summary>读取最近一次扫描到的端口列表（返回副本，调用方在 UI 线程使用）。</summary>
        private string[] GetLastPorts()
        {
            lock (_portsLock) return (string[])_lastPorts.Clone();
        }

        /// <summary>启动后台端口扫描线程：枚举串口涉及注册表查询，放在 UI 线程会周期性卡顿。</summary>
        private void StartPortScan()
        {
            // 先同步取一次，保证构造函数中的首次 RefreshPortList 有数据
            string[] initial = SerialPortService.GetAvailablePorts();
            lock (_portsLock) _lastPorts = initial;

            var thread = new Thread(PortScanLoop) { IsBackground = true };
            thread.Start();
        }

        private void PortScanLoop()
        {
            while (!_portScanStopped)
            {
                try
                {
                    string[] ports = SerialPortService.GetAvailablePorts();
                    lock (_portsLock) _lastPorts = ports;
                }
                catch (Exception ex)
                {
                    // 枚举失败（极罕见）：保留上一次快照，下轮重试，后台线程不留下未处理异常
                    LogService.Warn("枚举串口失败（保留上一次快照，下轮重试）。", ex);
                }
                Thread.Sleep(PortScanInterval);
            }
        }

        private void RefreshPortList(string[] ports, bool notify = true)
        {
            if (PortListEquals(ports)) return;   // 集合无变化：不动列表，也不触发描述查询

            // 先以纯端口号占位重建（列表立即反映真实端口，描述查询完成后回填）
            RebuildPortItems(ports);

            if (notify) UpdateStatus("检测到端口变化，已更新列表");

            ScheduleDescriptionBackfill(ports);
        }

        /// <summary>
        /// 异步查询设备描述；完成后切回 UI 线程回填。
        /// 集合再次变化时丢弃本次结果（不直接触发新查询），由下轮 tick 自然补查——收敛无循环。
        /// 回填走 <see cref="ApplyDescriptionsInPlace"/>（就地替换单个 Item），
        /// 因此下拉处于展开状态时也能安全执行，不会像 RebuildPortItems 那样清空重建。
        /// </summary>
        private void ScheduleDescriptionBackfill(string[] ports)
        {
            Task.Run(() => PortDeviceInfo.GetDescriptions()).ContinueWith(t =>
            {
                // 先判故障：直接读 t.Result 会在任务异常时抛 AggregateException，
                // 且该异常无人观察（ContinueWith 的返回任务被丢弃），等于静默吞错
                if (t.IsFaulted || t.IsCanceled)
                {
                    LogService.Warn("查询串口设备描述失败。", t.Exception);
                    return;
                }
                if (t.Result == null) return;
                if (!PortListEquals(ports)) return;   // 集合已变化：丢弃本次结果
                ApplyDescriptionsInPlace(t.Result);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        /// <summary>
        /// 就地回填设备描述：仅替换描述确有变化的项，不动列表结构与选中项。
        /// 下拉展开时 Clear + 重建会导致下拉重绘 / 高亮丢失，故普通回填一律走这里。
        /// </summary>
        private void ApplyDescriptionsInPlace(Dictionary<string, string> descriptions)
        {
            if (descriptions == null || descriptions.Count == 0) return;

            int selected = cboPortName.SelectedIndex;
            for (int i = 0; i < cboPortName.Items.Count; i++)
            {
                var item = cboPortName.Items[i] as SerialPortItem;
                if (item == null) continue;
                string desc;
                if (!descriptions.TryGetValue(item.PortName, out desc)) continue;
                if (desc == item.Description) continue;   // 无变化：不触碰该项
                cboPortName.Items[i] = new SerialPortItem(item.PortName, desc);
            }
            // 就地替换会清掉选中，按原下标恢复
            if (selected >= 0 && selected < cboPortName.Items.Count) cboPortName.SelectedIndex = selected;
        }

        /// <summary>是否存在尚未补上设备描述的端口项（用于下拉展开时判断是否值得再查一次）。</summary>
        private bool HasMissingDescription()
        {
            foreach (object o in cboPortName.Items)
            {
                var item = o as SerialPortItem;
                if (item != null && string.IsNullOrEmpty(item.Description)) return true;
            }
            return false;
        }

        /// <summary>
        /// 重建端口下拉框 Items（SerialPortItem 列表）：先以纯端口号占位，
        /// 设备描述由 <see cref="ScheduleDescriptionBackfill"/> 查完后经
        /// <see cref="ApplyDescriptionsInPlace"/> 就地回填。
        /// 选中恢复规则：优先保留当前选中（用户可能已手动改选）；
        /// 失效且已连接时回落到当前连接端口；失效且未连接时选第一个 / 清空。
        /// </summary>
        private void RebuildPortItems(string[] ports)
        {
            string keep = (cboPortName.SelectedItem as SerialPortItem)?.PortName;

            cboPortName.Items.Clear();
            foreach (string port in ports)
                cboPortName.Items.Add(new SerialPortItem(port, null));

            int keepIndex = keep != null ? Array.IndexOf(ports, keep) : -1;
            if (keepIndex >= 0)
                cboPortName.SelectedIndex = keepIndex;   // 保留当前选中项
            else if (_service.IsConnected)
            {
                // 已连接但原选中项消失（拔插后重建列表）：回落到当前连接端口，
                // 否则下拉呈空选中，用户看不到正在使用哪个端口
                int connectedIndex = Array.IndexOf(ports, _service.PortName);
                if (connectedIndex >= 0) cboPortName.SelectedIndex = connectedIndex;
            }
            else
                cboPortName.SelectedIndex = ports.Length > 0 ? 0 : -1;   // 选中项消失且未连接 → 选第一个 / 清空
        }

        /// <summary>集合比较（GetPortNames 顺序不稳，用存在性判断而非按下标；只比较端口名，不分配临时数组）。</summary>
        private bool PortListEquals(string[] ports)
        {
            if (cboPortName.Items.Count != ports.Length) return false;
            foreach (string port in ports)
            {
                bool found = false;
                for (int i = 0; i < cboPortName.Items.Count; i++)
                {
                    if (((SerialPortItem)cboPortName.Items[i]).PortName == port)
                    {
                        found = true;
                        break;
                    }
                }
                if (!found) return false;
            }
            return true;
        }

        // ============================================================
        // 打开 / 关闭串口（单个切换按钮）
        // ============================================================
        private void BtnToggleConnect_Click(object sender, RoutedEventArgs e)
        {
            if (_service.IsConnected)
            {
                _service.Close();
                return;
            }

            var item = cboPortName.SelectedItem as SerialPortItem;
            if (item == null)
            {
                MessageBox.Show("请先选择串口。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            try
            {
                int baudRate = ParseBaudRate(cboBaudRate.Text);
                var config = new SerialPortConfig
                {
                    PortName = item.PortName,
                    BaudRate = baudRate,
                    DataBits = (DataBits)Convert.ToInt32(cboDataBits.SelectedItem),
                    StopBits = ParseStopBits(cboStopBits.SelectedItem.ToString()),
                    Parity = ParseParity(cboParity.SelectedItem.ToString()),
                    Handshake = ParseHandshake(cboHandshake.SelectedItem.ToString())
                };
                _service.Open(config);
                UpdateStatus($"已连接 {config.PortName} @ {config.BaudRate}");
            }
            catch (Exception ex)
            {
                // 打开失败：记录完整异常（弹窗只有一句提示，无法据此定位问题）
                LogService.Error($"打开串口失败：{item.PortName}", ex);
                MessageBox.Show($"打开串口失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// 设备异常提示（服务已节流：同一文本 2 秒内最多一次）。
        /// 只写状态栏不弹窗：串口高频收发时错误可能每秒成百上千次，弹窗会刷屏。
        /// </summary>
        private void OnDeviceError(object sender, string message)
        {
            // 状态栏只显示一句提示，原始异常已在服务层写入日志
            LogService.Warn("设备错误提示：" + message);
            UpdateStatus(message);
        }

        private void OnConnectionChanged(object sender, bool connected)
        {
            // 连接状态由按钮文字（打开/关闭串口）与颜色（绿/红）体现；
            // 已连接时的端口详情由 BtnToggleConnect_Click 写入状态栏，这里只处理断开侧，避免覆盖
            btnToggleConnect.Content = connected ? "关闭串口" : "打开串口";
            btnToggleConnect.Background = connected
                ? (Brush)FindResource("PortCloseBrush")
                : (Brush)FindResource("PortOpenBrush");
            UpdateFileEditState(connected);   // 串口打开时禁止修改文件名
            chkDtr.IsEnabled = connected;     // 引脚开关连接后可用
            chkRts.IsEnabled = connected;
            if (connected)
            {
                _connectStartedAt = DateTime.Now;   // 连接时长计时起点
                ApplyPinStates();                    // 按当前勾选写入引脚
            }
            else
            {
                _awaitingDevice = false;   // 手动关闭等：解除冻结，恢复列表刷新
                _frameWindow?.FlushPendingFrame();   // 帧头定界模式的末帧无帧尾，断开时补输出
                UpdateStatus("已断开");
            }
        }

        // ============================================================
        // 主题切换（右上角按钮）
        // ============================================================
        private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
        {
            ThemeManager.Toggle();
            UpdateThemeButtonText();
            UpdateSearchHighlightBrush();   // 高亮色随主题切换（可继承附加属性传播到所有行容器）
            UpdateTextSelectionBrush();     // 选区色同上
            SaveSettings();   // 主题持久化：立即保存，下次启动恢复
        }

        /// <summary>把主题按钮文案同步到当前主题（按钮显示的是"切换后"的目标主题）。
        /// 启动时 App.OnStartup 可能已恢复深色主题，而 XAML 里的初始文案恒为"深色模式"，必须校准。</summary>
        private void UpdateThemeButtonText() =>
            btnThemeToggle.Content = ThemeManager.Current == ThemeMode.Dark ? "浅色模式" : "深色模式";

        /// <summary>编码下拉切换：重建对应状态保持 Decoder（从干净状态开始），发送编码联动。</summary>
        private void CboEncoding_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            string name = cboEncoding.SelectedItem as string;
            if (string.IsNullOrEmpty(name)) return;
            _textEncoding = name == "GBK" ? Encoding.GetEncoding("GBK")
                : name == "ASCII" ? Encoding.ASCII
                : Encoding.UTF8;
            _textDecoder = _textEncoding.GetDecoder();   // 新编码从干净状态开始
            if (!_loadingSettings) SaveSettings();
        }

        /// <summary>波特率下拉变更或失焦：立即持久化（可编辑 ComboBox 手动输入时仅 LostFocus 触发）。</summary>
        private void CboBaudRate_Changed(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings) return;
            SaveSettings();
        }

        /// <summary>定时发送间隔失焦：立即持久化（避免逐键写盘）。</summary>
        private void TxtTimerInterval_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings) return;
            SaveSettings();
        }

        /// <summary>通用复选框持久化：时间戳 / 16进制发送 / 16进制显示 / 追加换行 / 自动滚动 / 本地回显。</summary>
        private void ChkOption_Changed(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings) return;
            SaveSettings();
        }

        // ============================================================
        // 数据接收（跨块行组装 → 批量入虚拟化集合 → FIFO 截头）
        // ============================================================

        /// <summary>
        /// 显示集合 / 筛选缓冲 / 暂停缓冲共用的容量上限（字符数）。超限后从头部整行移除（FIFO），
        /// 虚拟化列表只重建受影响行，不再像旧版 TextBox 截头那样整段重建 + TextWrapping 全文重排冻结 UI。
        /// </summary>
        private const int MaxReceiveChars = 200_000;

        /// <summary>截断余量：超过"上限 + 余量"才批量截头，避免高频接收时每块都触发移除。</summary>
        private const int TrimKeepMargin = 50_000;

        private void OnDataReceived(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null || e.Data.Length == 0) return;

            // 帧解析窗口打开时：把原始字节副本喂给解析器（窗口关闭即停止，无常驻开销）
            _frameWindow?.PushData(e.Data);

            _receivedBytesTotal += e.Data.Length;

            // 跨块行组装：完整行经回调进批次；块尾 PendingUpdated 统一入集合（整批一个集合通知）
            _assembler.Append(GetIncrementText(e.Data));

            // 未完成行超限截头（无换行的持续数据流防无界增长；截掉的头部不再进显示与文件）
            _assembler.TrimPendingIfNeeded(MaxReceiveChars + TrimKeepMargin, MaxReceiveChars);

            if (chkAutoScroll.IsChecked == true && _receiveLines.Count > 0)
                lstReceive.ScrollIntoView(_receiveLines[_receiveLines.Count - 1]);
        }

        /// <summary>计算本次接收数据对应的文本（hex 模式每字节 "XX " 一行，文本模式为状态保持解码结果）。</summary>
        private string GetIncrementText(byte[] data)
        {
            if (chkReceiveHex.IsChecked == true)
            {
                _textDecoder.Reset();   // 切到 hex 模式：丢弃文本模式残留的未完成多字节序列
                StringBuilder sb = new StringBuilder(data.Length * 3 + 2);
                foreach (byte b in data)
                    sb.Append(b.ToString("X2")).Append(' ');
                sb.AppendLine();
                return sb.ToString();
            }
            // 状态保持的 Decoder 跨块解码：多字节序列被拆到相邻块时不会产生 U+FFFD 乱码
            int charCount = _textDecoder.GetCharCount(data, 0, data.Length);
            char[] chars = new char[charCount];
            _textDecoder.GetChars(data, 0, data.Length, chars, 0);
            return new string(chars);
        }

        /// <summary>
        /// 行格式化统一入口：行文本 = (时间戳) + (方向前缀) + 内容。
        /// 勾选"本地回显"时接收行加 [RX]、发送回显加 [TX]（均位于时间戳之后）；空行不加任何前缀。
        /// </summary>
        private string FormatLine(string content, bool isTx)
        {
            if (string.IsNullOrEmpty(content)) return string.Empty;
            var sb = new StringBuilder(content.Length + 24);
            if (chkTimestamp.IsChecked == true)
                sb.Append('[').Append(DateTime.Now.ToString("HH:mm:ss")).Append("] ");
            if (chkLocalEcho.IsChecked == true)
                sb.Append(isTx ? "[TX] " : "[RX] ");
            sb.Append(content);
            return sb.ToString();
        }

        /// <summary>组装器回调：一行完成 → 写盘 + 进批次（批次在块尾统一入集合）。</summary>
        private void OnAssemblerLineCompleted(string line)
        {
            EmitCompletedLine(line);
        }

        /// <summary>
        /// 接收完整行入管线：保存 + 加入行批次。组装器传出的是整行（已含未完成阶段累积的文本），
        /// 因此只按行写盘，不再拼"未完成行片段"——否则跨块行在文件里会重复前缀、双重时间戳。
        /// 发送回显不走这里（`AppendLocalEcho` 自成一行、独立写盘），故无方向参数。
        /// </summary>
        private void EmitCompletedLine(string line)
        {
            string formatted = FormatLine(line, false);
            EnqueueSaveText(formatted + "\r\n");   // 保存内容与显示一致（含前缀与时间戳）
            _batchLines.Add(formatted);
        }

        /// <summary>组装器回调：一块数据处理完毕 → 批次入集合 + 同步未完成行显示条目。</summary>
        private void OnAssemblerPendingUpdated()
        {
            FlushBatchLines();

            string formattedPending = FormatLine(_assembler.PendingText, false);

            if (chkPauseReceive.IsChecked == true)
            {
                // 暂停：未完成行同步到暂停缓冲条目（恢复时随批次一并入集合）
                if (formattedPending.Length == 0)
                {
                    _pausedPendingItem = null;
                }
                else if (_pausedPendingItem == null)
                {
                    _pausedPendingItem = new ReceiveLine(formattedPending);
                    PausedAddLine(_pausedPendingItem);
                }
                else
                {
                    SetPausedPendingText(formattedPending);
                }
                TrimPausedLines();
                return;
            }

            if (_filterState != null) return;   // 筛选模式：未完成行不上屏（整行完成并匹配后才显示）

            // 正常模式：未完成行在集合末尾原位更新（数据续到时"长"在同一行，与旧版连续显示一致）
            if (formattedPending.Length == 0)
            {
                _pendingItem = null;
            }
            else if (_pendingItem == null)
            {
                _pendingItem = _receiveLines.AddLine(formattedPending);
                TrimDisplay();
            }
            else
            {
                _receiveLines.SetText(_pendingItem, formattedPending);
                TrimDisplay();
            }
        }

        /// <summary>行批次入显示集合 / 暂停缓冲 / 筛选缓冲（按当前模式分流，整批一次集合通知）。</summary>
        private void FlushBatchLines()
        {
            if (_batchLines.Count == 0) return;

            // 筛选启用时：全量行先记入筛选缓冲（与是否暂停无关，恢复筛选视图需要完整历史）
            if (_filterState != null)
            {
                for (int i = 0; i < _batchLines.Count; i++)
                    _filterState.Lines.Add(new ReceiveLine(_batchLines[i]));
                _filterState.CharCount += BatchChars(_batchLines);
                TrimFilterBuffer();
            }

            if (chkPauseReceive.IsChecked == true)
            {
                for (int i = 0; i < _batchLines.Count; i++)
                {
                    if (_pausedPendingItem != null)
                    {
                        // 第一行并入未完成行条目（整行替换部分行），保持内容连续
                        SetPausedPendingText(_batchLines[i]);
                        _pausedPendingItem = null;
                    }
                    else
                    {
                        PausedAddLine(new ReceiveLine(_batchLines[i]));
                    }
                }
                _batchLines.Clear();
                TrimPausedLines();
                return;
            }

            if (_filterState != null)
            {
                // 筛选模式：显示集合只追加匹配行
                var shown = new List<ReceiveLine>();
                for (int i = 0; i < _batchLines.Count; i++)
                    if (MatchesFilter(_batchLines[i])) shown.Add(new ReceiveLine(_batchLines[i]));
                _receiveLines.AddRange(shown);
                _batchLines.Clear();
                TrimDisplay();
                return;
            }

            // 正常模式：首行并入未完成行条目（Replace），其余整批追加（单次 Add 通知）
            if (_pendingItem != null)
            {
                _receiveLines.SetText(_pendingItem, _batchLines[0]);
                _pendingItem = null;
                if (_batchLines.Count > 1)
                {
                    var rest = new List<ReceiveLine>(_batchLines.Count - 1);
                    for (int i = 1; i < _batchLines.Count; i++)
                        rest.Add(new ReceiveLine(_batchLines[i]));
                    _receiveLines.AddRange(rest);
                }
            }
            else
            {
                var lines = new List<ReceiveLine>(_batchLines.Count);
                for (int i = 0; i < _batchLines.Count; i++)
                    lines.Add(new ReceiveLine(_batchLines[i]));
                _receiveLines.AddRange(lines);
            }
            _batchLines.Clear();
            TrimDisplay();
        }

        /// <summary>显示集合容量截头：按字符数从头部移除整行（FIFO，虚拟化下无全文重排）。</summary>
        private void TrimDisplay()
        {
            int overflow = _receiveLines.TotalChars - (MaxReceiveChars + TrimKeepMargin);
            if (overflow <= 0) return;
            int remove = 0;
            int chars = 0;
            foreach (ReceiveLine line in _receiveLines)   // 顺序扫描至覆盖溢出量（低频操作，开销可忽略）
            {
                if (chars > overflow) break;
                chars += line.Text.Length + 2;
                remove++;
            }
            _receiveLines.RemoveFromHead(remove);
            // 截头可能把正在原位更新的未完成行一并移出集合：条目已失效则置空，
            // 下个数据块会重建（否则 SetText 静默跳过，显示永久冻结）。
            // 未完成行恒在集合末尾：只查末位即可（避免高频截头路径上再做一次全表 IndexOf）
            if (_pendingItem != null &&
                (_receiveLines.Count == 0 || !ReferenceEquals(_receiveLines[_receiveLines.Count - 1], _pendingItem)))
                _pendingItem = null;
            _selection.OnHeadRemoved(remove);   // 截头后选区按移除行数左移（纯算术，高频路径不做全表查找）
        }

        /// <summary>暂停缓冲追加一行（含字符计数）。</summary>
        private void PausedAddLine(ReceiveLine line)
        {
            _pausedLines.Add(line);
            _pausedChars += line.Text.Length + 2;
        }

        /// <summary>原位更新暂停缓冲中的未完成行条目，同步维护字符合计
        /// （否则容量核算低估，暂停缓冲实际可越过上限）。</summary>
        private void SetPausedPendingText(string text)
        {
            if (_pausedPendingItem == null) return;
            _pausedChars += text.Length - _pausedPendingItem.Text.Length;
            _pausedPendingItem.Text = text;
        }

        /// <summary>暂停缓冲容量截头（与接收区同阈值，防止长时间暂停内存无界增长）。</summary>
        private void TrimPausedLines()
        {
            int overflow = _pausedChars - (MaxReceiveChars + TrimKeepMargin);
            if (overflow <= 0) return;
            int remove = 0;
            int chars = 0;
            while (remove < _pausedLines.Count && chars <= overflow)
            {
                chars += _pausedLines[remove].Text.Length + 2;
                remove++;
            }
            if (remove >= _pausedLines.Count)
            {
                _pausedLines.Clear();
                _pausedChars = 0;
                _pausedPendingItem = null;   // 下个数据块会重建未完成行条目
            }
            else
            {
                _pausedLines.RemoveRange(0, remove);
                _pausedChars -= chars;
            }
        }

        /// <summary>批次字符合计（容量核算，与集合 Weight 口径一致）。</summary>
        private static int BatchChars(List<string> lines)
        {
            int sum = 0;
            for (int i = 0; i < lines.Count; i++) sum += lines[i].Length + 2;
            return sum;
        }

        /// <summary>关窗兜底：把未完成行写入保存文件（仅补写一次，随后 DisposeSaveWriter 排空队列并释放）。</summary>
        private void FlushPendingLineForSave()
        {
            string pending = FormatLine(_assembler.PendingText, false);
            if (pending.Length > 0) EnqueueSaveText(pending + "\r\n");
        }

        /// <summary>1 秒统计刷新：累计接收/发送字节、双向实时速率、连接时长（UI 线程定时器）。</summary>
        private void TimerStats_Tick(object sender, EventArgs e)
        {
            long rx = _receivedBytesTotal;
            long tx = _service.SentBytes;   // 发送计数由服务维护（仅统计真正写出的字节）
            double rxKb = (rx - _lastStatsRx) / 1024.0;
            double txKb = (tx - _lastStatsTx) / 1024.0;
            _lastStatsRx = rx;
            _lastStatsTx = tx;
            string duration = "--:--:--";
            if (_service.IsConnected)
            {
                TimeSpan elapsed = DateTime.Now.Subtract(_connectStartedAt);
                // 超过 1 天时把天数并入格式，否则 hh 只取 24 小时内的部分（长连接时长会"回绕"变小）
                duration = elapsed.ToString(
                    elapsed.TotalDays >= 1 ? @"d\.hh\:mm\:ss" : @"hh\:mm\:ss");
            }
            txtStats.Text = $"累计收 {rx} B / 发 {tx} B　|　↓ {rxKb:F1} KB/s　↑ {txKb:F1} KB/s　|　连接 {duration}";
        }

        /// <summary>暂停显示开关：勾选暂停刷新，取消时一次性补齐暂停期间的数据。</summary>
        private void ChkPauseReceive_Changed(object sender, RoutedEventArgs e)
        {
            if (chkPauseReceive.IsChecked == true)
            {
                UpdateStatus("接收显示已暂停，数据继续接收中");
            }
            else
            {
                ResumeDisplay();
                UpdateStatus("已恢复接收显示");
            }
            if (!_loadingSettings) SaveSettings();
        }

        /// <summary>恢复显示：把暂停期间累积的行一次性入集合（筛选模式只补显示匹配行，缓冲在暂停期间已记录）。</summary>
        private void ResumeDisplay()
        {
            if (_pausedLines.Count == 0) return;
            List<ReceiveLine> lines = _pausedLines;
            ReceiveLine pendingItem = _pausedPendingItem;
            _pausedLines = new List<ReceiveLine>();
            _pausedChars = 0;
            _pausedPendingItem = null;

            if (_filterState != null)
            {
                // 筛选模式：未完成行片段不参与匹配显示，其余行逐行过滤
                var shown = new List<ReceiveLine>();
                for (int i = 0; i < lines.Count; i++)
                    if (lines[i] != pendingItem && MatchesFilter(lines[i].Text)) shown.Add(lines[i]);
                _receiveLines.AddRange(shown);
                if (pendingItem != null)
                    _pendingItem = _receiveLines.AddLine(pendingItem.Text);   // 未完成行恢复实时更新
            }
            else
            {
                _receiveLines.AddRange(lines);
                _pendingItem = pendingItem;   // 未完成行条目已随批入集合，保持原位更新
            }
            TrimDisplay();
            if (chkAutoScroll.IsChecked == true && _receiveLines.Count > 0)
                lstReceive.ScrollIntoView(_receiveLines[_receiveLines.Count - 1]);
        }

        /// <summary>字节数组转 "AA BB CC" 形式（本地回显 hex 模式用）。</summary>
        private static string FormatHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 3);
            foreach (byte b in bytes)
                sb.Append(b.ToString("X2")).Append(' ');
            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// 本地回显：把已真正写出的发送内容以 [TX] 前缀追加到接收区（含时间戳与文件保存）。
        /// 由 <see cref="OnSendCompleted"/> 触发——回显必须晚于"数据离开本机"，
        /// 入队即回显会让设备拔出 / 写超时导致的丢弃也显示成已发送。
        /// 独立于接收批次：TX 行不是任何未完成接收行的完成态，一旦进入 _batchLines，
        /// 批次首行合并逻辑会把它当作未完成接收行整行替换，导致半行内容被 TX 文本覆盖。
        /// 因此这里直接写盘并自行入集合 / 暂停缓冲 / 筛选缓冲。
        /// </summary>
        private void AppendLocalEcho(string content)
        {
            if (chkLocalEcho.IsChecked != true) return;
            string text = content.TrimEnd('\r', '\n');
            if (text.Length == 0) return;
            string formatted = FormatLine(text, true);
            EnqueueSaveText(formatted + "\r\n");

            if (chkPauseReceive.IsChecked == true)
            {
                PausedAddLine(new ReceiveLine(formatted));
                TrimPausedLines();
            }
            else if (_filterState != null)
            {
                // 与接收行一致：先记全量缓冲，仅匹配项上屏
                _filterState.Lines.Add(new ReceiveLine(formatted));
                _filterState.CharCount += formatted.Length + 2;
                TrimFilterBuffer();
                if (MatchesFilter(formatted)) _receiveLines.AddLine(formatted);
                TrimDisplay();
            }
            else
            {
                _receiveLines.AddLine(formatted);
                TrimDisplay();
            }

            if (chkAutoScroll.IsChecked == true && _receiveLines.Count > 0)
                lstReceive.ScrollIntoView(_receiveLines[_receiveLines.Count - 1]);
        }

        /// <summary>
        /// 服务层回调：数据已真正写出（已在 UI 线程），此时才追加本地回显。
        /// 回显内容由提交时随数据一起传给服务，写线程写出成功后原样交回，
        /// 因此顺序与真正发出的顺序一致，被丢弃的数据不会留下 [TX] 行。
        /// </summary>
        private void OnSendCompleted(object sender, string echoText)
        {
            AppendLocalEcho(echoText);
        }

        // ============================================================
        // 发送
        // ============================================================
        private void BtnSend_Click(object sender, RoutedEventArgs e)
        {
            if (!_service.IsConnected)
            {
                MessageBox.Show("串口未连接，无法发送。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            SendText(txtSend.Text);
        }

        /// <summary>
        /// 发送界面文本：按当前模式（hex/文本、追加换行、编码）解析并提交发送，
        /// 发送字节由服务层计数、回显由服务层在真正写出后回调（均只对真正写出的数据生效）。
        /// 发送按钮、定时发送、快捷指令共用此入口；hex 解析失败时弹窗提示并返回 false。
        /// </summary>
        internal bool SendText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;

            try
            {
                if (chkSendNewLine.IsChecked == true && chkSendHex.IsChecked != true)
                    text += "\r\n";

                if (chkSendHex.IsChecked == true)
                {
                    byte[] bytes = HexStringToBytes(text);
                    // 回显文本随数据一起入队，写出成功后才回显（丢弃 / 超时不留 [TX] 痕迹）
                    _service.SendBytes(bytes, FormatHex(bytes));
                }
                else
                {
                    byte[] bytes = _textEncoding.GetBytes(text);   // 编码一次：字节数直接取自数组，不再二次 GetByteCount
                    _service.SendBytes(bytes, text);
                }
                return true;
            }
            catch (Exception ex)
            {
                // 设备拔出等待重连期间的发送已在服务层静默丢弃，这里只报告其余错误
                LogService.Error("发送失败。", ex);
                MessageBox.Show($"发送失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        private void BtnClearSend_Click(object sender, RoutedEventArgs e) => txtSend.Clear();

        /// <summary>
        /// 打开快捷指令窗口（非模态：发送指令时不阻塞主窗口操作）。
        /// 单实例：窗口各自持有独立的命令列表副本，保存是"全量覆盖写"，
        /// 多开时后保存的窗口会覆盖另一窗口的修改，造成命令丢失。
        /// </summary>
        private void BtnQuickCommands_Click(object sender, RoutedEventArgs e)
        {
            if (_quickWindow == null)
            {
                _quickWindow = new QuickCommandWindow(this);
                _quickWindow.Owner = this;   // 设所有者：主窗口关闭时子窗口随之关闭，进程才能正常退出
                _quickWindow.Closed += (s, args) => _quickWindow = null;
            }
            if (_quickWindow.IsVisible)
            {
                _quickWindow.Activate();
                return;
            }
            _quickWindow.Show();
        }

        // ============================================================
        // RTS / DTR 引脚控制（连接后启用，重连后按勾选重写）
        // ============================================================
        private void ChkPin_Changed(object sender, RoutedEventArgs e)
        {
            if (_service.IsConnected)
                ApplyPinStates();   // 连接时按勾选写引脚
            if (!_loadingSettings) SaveSettings();   // 无论是否连接，勾选状态都持久化
        }

        /// <summary>把当前勾选的引脚状态写入端口（手动连接 / 自动重连后端口实例重建，需重新应用）。</summary>
        private void ApplyPinStates()
        {
            _service.SetDtr(chkDtr.IsChecked == true);
            _service.SetRts(chkRts.IsChecked == true);
        }

        // ============================================================
        // 定时发送（后台线程按间隔循环发送发送框内容）
        // ============================================================
        private void BtnTimerSend_Click(object sender, RoutedEventArgs e)
        {
            if (_timerSending)
            {
                _timerSending = false;
                _timerGen++;   // 代次递增：旧线程（可能在 Sleep 中）醒来后立即退出
                btnTimerSend.Content = "定时发送";
                UpdateStatus("已停止定时发送");
                LogService.Info("定时发送已停止。");
                return;
            }
            if (!_service.IsConnected)
            {
                MessageBox.Show("串口未连接，无法定时发送。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!int.TryParse(txtTimerInterval.Text.Trim(), out int interval) || interval <= 0)
            {
                MessageBox.Show("定时发送间隔必须是正整数（毫秒）。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _timerSending = true;
            int gen = ++_timerGen;
            btnTimerSend.Content = "停止定时";
            UpdateStatus($"定时发送已启动：每 {interval} ms");
            LogService.Info($"定时发送已启动：间隔 {interval} ms。");
            var thread = new Thread(() => TimerSendLoop(interval, gen)) { IsBackground = true };
            thread.Start();
        }

        /// <summary>
        /// 定时发送循环：每次经 Dispatcher.Invoke 回 UI 线程取发送框内容并发送（控件只能 UI 线程访问），
        /// 间隔 = 发送耗时 + Sleep(interval)，后台线程不触碰任何控件。
        /// 代次（gen）守卫：停止后立即重启不会产生双线程并发发送；发送失败（hex 格式错误等）即停止。
        /// </summary>
        private void TimerSendLoop(int interval, int gen)
        {
            try
            {
                while (_timerSending && gen == _timerGen)
                {
                    Dispatcher.Invoke(() =>
                    {
                        // 停止标志在 Invoke 排队期间可能已被置位：再查一次，避免停止后仍发送一轮
                        if (!_timerSending || gen != _timerGen || !_service.IsConnected) return;
                        if (!SendText(txtSend.Text))
                        {
                            // 发送失败（如发送框被改成非法 hex）：停止定时，避免按间隔无限弹窗
                            _timerSending = false;
                            _timerGen++;
                            btnTimerSend.Content = "定时发送";
                        }
                    });
                    Thread.Sleep(interval);
                }
            }
            catch (Exception ex)
            {
                // 窗口关闭 / 应用退出时 Invoke 可能抛异常：静默退出（后台线程不留下未处理异常）
                LogService.Warn("定时发送线程异常退出。", ex);
            }
        }

        /// <summary>打开帧解析窗口（单实例，重复点击激活；关闭后引用置空，再次点击重建）。</summary>
        private void BtnFrameParser_Click(object sender, RoutedEventArgs e)
        {
            if (_frameWindow == null)
            {
                _frameWindow = new FrameParserWindow();
                _frameWindow.Owner = this;   // 设所有者：主窗口关闭时子窗口随之关闭，进程才能正常退出
                _frameWindow.Closed += (s, args) => _frameWindow = null;
            }
            if (_frameWindow.IsVisible)
            {
                _frameWindow.Activate();
                return;
            }
            _frameWindow.Show();
        }

        private void BtnClearReceive_Click(object sender, RoutedEventArgs e)
        {
            _receivedBytesTotal = 0;
            _lastStatsRx = 0;   // 速率快照同步复位，避免清空后速率虚高
            // 清空接收区同时复位双侧统计：发送计数由服务维护，这里一并清零并同步速率快照
            _service.ResetSentBytes();
            _lastStatsTx = 0;
            _textDecoder.Reset();   // 视觉清空后解码状态同步复位，避免新数据开头残留乱码
            // 行管线与各缓冲全部复位，保证清空后显示 / 保存 / 搜索 / 筛选状态一致
            _assembler.Reset();
            _batchLines.Clear();
            _pendingItem = null;
            _pausedLines.Clear();
            _pausedChars = 0;
            _pausedPendingItem = null;
            _searchPos = null;
            _filterState = null;
            _receiveLines.ClearItems();
            _selection.Clear();                            // 清空后选区没有意义，一并清掉
            SearchHighlight.SetTerm(this, string.Empty);   // 清除高亮状态
            UpdateStatus("已清空接收区");
        }

        // ============================================================
        // 搜索 / 筛选（接收区左下角悬浮按钮）
        // ============================================================
        private void BtnSearchReceive_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SearchFilterWindow(this, false);
            dlg.ShowDialog();   // 模态打开；期间接收数据仍在追加，查找始终基于当前接收区内容
        }

        private void BtnFilterReceive_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SearchFilterWindow(this, true);
            dlg.ShowDialog();
        }

        /// <summary>在接收区中行级查找匹配项：高亮全部匹配片段并滚动定位到目标行，返回"第几处/共几处"。</summary>
        internal FindResult Find(string term, bool matchCase, bool wholeWord, bool backward)
        {
            var miss = new FindResult();
            if (string.IsNullOrEmpty(term) || _receiveLines.Count == 0) return miss;
            UpdateSearchState(term, matchCase, wholeWord);
            ValidateSearchPos();

            int curLine = -1;
            int curOcc = -1;
            if (_searchPos != null)
            {
                curLine = _receiveLines.IndexOf(_searchPos.Line);
                curOcc = curLine >= 0 ? _searchPos.Occurrence : -1;
            }

            // 单趟扫描：统计全部匹配处数，同时记录第一个 / 最后一个匹配，
            // 以及严格晚于当前位置（forward 用）/ 早于当前位置（backward 用）的匹配
            int total = 0;
            int firstLine = -1, firstOcc = 0, firstRank = 0;
            int lastLine = -1, lastOcc = 0, lastRank = 0;
            int fwdLine = -1, fwdOcc = 0, fwdRank = 0;
            int bwdLine = -1, bwdOcc = 0, bwdRank = 0;

            for (int li = 0; li < _receiveLines.Count; li++)
            {
                string text = _receiveLines[li].Text;
                int occ = 0;
                int idx = 0;
                while ((idx = TextMatch.FindMatchIndex(text, term, idx, matchCase, wholeWord)) >= 0)
                {
                    total++;
                    if (firstLine < 0) { firstLine = li; firstOcc = occ; firstRank = total; }
                    lastLine = li; lastOcc = occ; lastRank = total;
                    if (li > curLine || (li == curLine && occ > curOcc))
                    {
                        if (fwdLine < 0) { fwdLine = li; fwdOcc = occ; fwdRank = total; }
                    }
                    else
                    {
                        bwdLine = li; bwdOcc = occ; bwdRank = total;
                    }
                    occ++;
                    idx += term.Length;
                }
            }
            if (total == 0) return miss;

            // 方向选择 + 环绕：向后找不到回绕到最后一个；向前找不到回绕到第一个
            int tLine, tOcc, tRank;
            if (backward)
            {
                if (bwdLine >= 0) { tLine = bwdLine; tOcc = bwdOcc; tRank = bwdRank; }
                else { tLine = lastLine; tOcc = lastOcc; tRank = lastRank; }
            }
            else
            {
                if (fwdLine >= 0) { tLine = fwdLine; tOcc = fwdOcc; tRank = fwdRank; }
                else { tLine = firstLine; tOcc = firstOcc; tRank = firstRank; }
            }

            _searchPos = new SearchPos { Line = _receiveLines[tLine], Occurrence = tOcc };
            lstReceive.ScrollIntoView(_receiveLines[tLine]);
            return new FindResult { Found = true, Current = tRank, Total = total };
        }

        /// <summary>搜索词或匹配选项变化时重置查找位置，并把搜索状态同步到窗口（可继承附加属性传播驱动行高亮重建）。</summary>
        private void UpdateSearchState(string term, bool matchCase, bool wholeWord)
        {
            if (_searchTerm != term || _searchMatchCase != matchCase || _searchWholeWord != wholeWord)
                _searchPos = null;
            _searchTerm = term;
            _searchMatchCase = matchCase;
            _searchWholeWord = wholeWord;
            SearchHighlight.SetTerm(this, term);
            SearchHighlight.SetMatchCase(this, matchCase);
            SearchHighlight.SetWholeWord(this, wholeWord);
        }

        /// <summary>当前匹配位置有效性校验：行被 FIFO 截头移除后自动复位（下一次查找从头 / 尾开始）。</summary>
        private void ValidateSearchPos()
        {
            if (_searchPos != null && _receiveLines.IndexOf(_searchPos.Line) < 0)
                _searchPos = null;
        }

        /// <summary>搜索高亮色按当前主题取资源（构造时与主题切换后调用）。</summary>
        private void UpdateSearchHighlightBrush()
        {
            SearchHighlight.SetBrush(this, TryFindResource("SearchHighlightBrush") as Brush);
        }

        /// <summary>选区色按当前主题取资源（构造时与主题切换后调用）。</summary>
        private void UpdateTextSelectionBrush()
        {
            TextSelectionLook.SetBrush(this, TryFindResource("TextSelectionBrush") as Brush);
        }

        /// <summary>清除搜索状态与高亮（搜索窗口关闭时调用，避免高亮残留在接收区）。</summary>
        internal void ClearSearchHighlight()
        {
            _searchTerm = null;
            _searchPos = null;
            SearchHighlight.SetTerm(this, string.Empty);
        }

        // ============================================================
        // 接收区自由选择（左键拖动逐字选中 / Ctrl+C / 右键菜单 / Esc）
        // ============================================================

        /// <summary>左键按下：命中文本行则开始框选（同时接管事件，避免 ListBox 整行选中把视觉选中态盖上来）。</summary>
        private void LstReceive_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (_selection.Begin(e)) e.Handled = true;
        }

        /// <summary>拖动中：把选区延伸到鼠标所在字符。</summary>
        private void LstReceive_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                _selection.End();   // 左键在别处松开（失焦 / 拖出窗口）：结束本次拖动
                return;
            }
            if (_selection.Extend(e)) e.Handled = true;
        }

        /// <summary>左键释放：结束拖动，选区保留供复制。</summary>
        private void LstReceive_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            _selection.End();
            if (_selection.HasSelection) e.Handled = true;
        }

        /// <summary>鼠标移出接收区：结束本次拖动（拖动期间有鼠标捕获，正常不会中断）。</summary>
        private void LstReceive_MouseLeave(object sender, MouseEventArgs e)
        {
            _selection.End();
        }

        /// <summary>滚动后新生成的行容器需要补画选区（虚拟化只画已生成容器）。</summary>
        private void LstReceive_ScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
        {
            if (e.VerticalChange != 0) _selection.RepaintVisible();
        }

        /// <summary>Ctrl+C 复制选区文本、Ctrl+A 全选、Esc 清除选区（其余按键交给 ListBox）。</summary>
        private void LstReceive_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // 输入法激活时 WPF 把按键报成 Key.ImeProcessed，真实键在 ImeProcessedKey（不取它 Ctrl+C 会失效）
            Key key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
            bool ctrl = Keyboard.Modifiers == ModifierKeys.Control;
            if (ctrl && key == Key.C)
            {
                if (!_selection.HasSelection) return;   // 无选区：不拦截，交给系统处理
                CopySelectionToClipboard();
                e.Handled = true;
                return;
            }
            if (ctrl && key == Key.A)
            {
                _selection.SelectAll();
                UpdateStatus($"已全选接收区 {_receiveLines.Count} 行");
                e.Handled = true;
                return;
            }
            if (key == Key.Escape && _selection.HasSelection)
            {
                _selection.Clear();
                e.Handled = true;
            }
        }

        /// <summary>复制当前选区（无选区时不动剪贴板）；剪贴板被占用时短暂重试，仍失败则提示而不静默吞掉。</summary>
        private void CopySelectionToClipboard()
        {
            string text = _selection.GetText();
            if (text.Length == 0) return;
            if (!TrySetClipboardText(text))
            {
                UpdateStatus("复制失败：剪贴板被其他程序占用，请稍后重试");
                return;
            }
            UpdateStatus($"已复制 {text.Length} 个字符");
        }

        /// <summary>
        /// 写入剪贴板：WPF 的 Clipboard.SetText 不重试，剪贴板被其他进程短暂占用时会直接抛 COMException，
        /// 此前被 catch 静默吞掉，表现为"按了 Ctrl+C 却什么都没复制"。这里短暂等待后重试几次。
        /// </summary>
        private static bool TrySetClipboardText(string text)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Clipboard.SetText(text);
                    return true;
                }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    Thread.Sleep(20);   // 剪贴板被占用：短暂等待后重试（最多约 100 ms）
                }
                catch (Exception ex)
                {
                    LogService.Warn("写入剪贴板失败。", ex);
                    return false;
                }
            }
            LogService.Warn("写入剪贴板失败：剪贴板持续被其他程序占用。");
            return false;
        }

        /// <summary>「清空」按钮右键菜单：复制（有选区时可用）/ 全选 / 清空接收区。左键仍由按钮 Click 处理。</summary>
        private void BtnReceiveMenu_RightClick(object sender, MouseButtonEventArgs e)
        {
            var button = sender as System.Windows.Controls.Button;
            if (button == null || button.ContextMenu == null) return;
            e.Handled = true;
            foreach (object entry in button.ContextMenu.Items)
            {
                var item = entry as System.Windows.Controls.MenuItem;
                if (item != null && string.Equals(item.Tag as string, "copy", StringComparison.Ordinal))
                    item.IsEnabled = _selection.HasSelection;
            }
            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.IsOpen = true;
        }

        /// <summary>右键菜单「复制」。</summary>
        private void MenuCopySelection_Click(object sender, RoutedEventArgs e)
        {
            CopySelectionToClipboard();
        }

        /// <summary>右键菜单「全选」。</summary>
        private void MenuSelectAll_Click(object sender, RoutedEventArgs e)
        {
            _selection.SelectAll();
            UpdateStatus($"已全选接收区 {_receiveLines.Count} 行");
        }

        /// <summary>右键菜单「清空接收区」：与左下角「清空」按钮同一处理。</summary>
        private void MenuClearReceive_Click(object sender, RoutedEventArgs e)
        {
            BtnClearReceive_Click(sender, e);
        }


        /// <summary>应用筛选：接收区仅显示包含筛选内容的行，新数据只追加匹配行。</summary>
        internal void ApplyFilter(string term, bool matchCase, bool wholeWord)
        {
            if (string.IsNullOrEmpty(term))
            {
                ClearFilter();
                return;
            }
            if (_filterState == null)
            {
                // 首次启用：以当前已完成行作为全量缓冲快照（此后新数据同时记入缓冲）。
                // 未完成行不能入选：它完成时整行还会再进一次缓冲，否则出现半行 + 整行重复
                _filterState = new FilterState();
                foreach (ReceiveLine line in _receiveLines)
                    if (!ReferenceEquals(line, _pendingItem)) _filterState.Lines.Add(line);
                _filterState.CharCount = _receiveLines.TotalChars
                    - (_pendingItem == null ? 0 : _pendingItem.Text.Length + 2);
            }
            _filterState.Term = term;
            _filterState.MatchCase = matchCase;
            _filterState.WholeWord = wholeWord;
            RebuildFilteredView();
            UpdateStatus($"筛选已启用：{term}");
        }

        /// <summary>清除筛选：恢复显示全量缓冲内容。</summary>
        internal void ClearFilter()
        {
            if (_filterState == null) return;
            List<ReceiveLine> lines = _filterState.Lines;
            _filterState = null;
            _receiveLines.ClearItems();
            _pendingItem = null;      // 未完成行条目随视图重建，待下个数据块重新建立
            _searchPos = null;
            _receiveLines.AddRange(lines);
            TrimDisplay();
            _selection.Validate();   // 视图重建后行对象重新分配，旧选区按下标校正
            if (chkAutoScroll.IsChecked == true && _receiveLines.Count > 0)
                lstReceive.ScrollIntoView(_receiveLines[_receiveLines.Count - 1]);
            UpdateStatus("已清除筛选");
        }

        /// <summary>按当前筛选条件重建接收区显示内容。</summary>
        private void RebuildFilteredView()
        {
            _receiveLines.ClearItems();
            _pendingItem = null;
            _searchPos = null;
            if (_filterState == null) return;
            var shown = new List<ReceiveLine>();
            for (int i = 0; i < _filterState.Lines.Count; i++)
                if (MatchesFilter(_filterState.Lines[i].Text)) shown.Add(_filterState.Lines[i]);
            _receiveLines.AddRange(shown);
            _selection.Validate();   // 筛选视图重建：行对象重新分配，旧选区按下标校正
            if (chkAutoScroll.IsChecked == true && _receiveLines.Count > 0)
                lstReceive.ScrollIntoView(_receiveLines[_receiveLines.Count - 1]);
        }

        /// <summary>整行包含筛选内容时返回 true（与查找相同的匹配语义）。</summary>
        private bool MatchesFilter(string line)
        {
            return TextMatch.FindMatchIndex(line, _filterState.Term, 0, _filterState.MatchCase, _filterState.WholeWord) >= 0;
        }

        /// <summary>筛选缓冲容量截头：按字符数从头部移除整行，防止长时运行内存无界。</summary>
        private void TrimFilterBuffer()
        {
            FilterState fs = _filterState;
            int overflow = fs.CharCount - (MaxReceiveChars + TrimKeepMargin);
            if (overflow <= 0) return;
            int remove = 0;
            int chars = 0;
            while (remove < fs.Lines.Count && chars <= overflow)
            {
                chars += fs.Lines[remove].Text.Length + 2;
                remove++;
            }
            if (remove > 0)
            {
                fs.Lines.RemoveRange(0, remove);
                fs.CharCount -= chars;
            }
        }

        /// <summary>筛选状态：启用筛选时保存全量行缓冲与筛选条件；禁用时 _filterState 为 null。</summary>
        private sealed class FilterState
        {
            public readonly List<ReceiveLine> Lines = new List<ReceiveLine>();   // 全量已完成行（含格式化前缀）
            public int CharCount;   // 缓冲字符合计（容量核算）
            public string Term;
            public bool MatchCase;
            public bool WholeWord;
        }

        // ============================================================
        // 文件保存（勾选后生成 yyyy-MM-dd_HH-mm-ss.txt，随接收数据追加写入）
        // ============================================================
        private void ChkSaveFile_Changed(object sender, RoutedEventArgs e)
        {
            if (chkSaveFile.IsChecked == true)
            {
                if (_loadingSettings)
                {
                    _saveFilePending = true;   // 启动恢复勾选：不立即建文件，首次数据到达时惰性创建
                    UpdateFileEditState(false);   // 启动时未连接且尚无文件：改名按钮保持禁用
                }
                else
                    StartSaveFile();
            }
            else
            {
                // 取消勾选：关闭当前保存文件（排空队列后释放）
                _saveFilePending = false;
                DisposeSaveWriter();
                txtSaveFileName.Text = string.Empty;
                UpdateFileEditState(_service.IsConnected);
            }
            if (!_loadingSettings) SaveSettings();
        }

        /// <summary>默认文件保存路径：桌面；桌面不可用时回退到"我的文档"。</summary>
        private static string GetDefaultSavePath()
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            if (!string.IsNullOrWhiteSpace(desktop)) return desktop;
            return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        /// <summary>在保存路径下以默认文件名（年月日时分秒）新建文件；路径为空时回退到桌面。</summary>
        private void StartSaveFile()
        {
            string dir = txtSavePath.Text.Trim();
            if (string.IsNullOrEmpty(dir))
            {
                dir = GetDefaultSavePath();
                txtSavePath.Text = dir;
            }
            string name = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + ".txt";
            if (TryOpenSaveWriter(Path.Combine(dir, name)))
            {
                txtSaveFileName.Text = name;
                UpdateStatus($"开始保存到 {_saveFilePath}");
            }
            UpdateFileEditState(_service.IsConnected);
        }

        /// <summary>在指定路径打开保存流（AutoFlush 关闭，由后台写队列批量刷盘）；失败取消勾选并提示。</summary>
        private bool TryOpenSaveWriter(string filePath)
        {
            _saveFilePending = false;
            try
            {
                var writer = new StreamWriter(filePath, true, new UTF8Encoding(false))
                {
                    AutoFlush = false   // 由后台写队列批量写盘，避免高频 flush 阻塞 UI
                };
                lock (_saveLock) _saveFileWriter = writer;   // 与后台写线程同步可见
                _saveFilePath = filePath;
                return true;
            }
            catch (Exception ex)
            {
                lock (_saveLock) _saveFileWriter = null;
                chkSaveFile.IsChecked = false;   // 创建失败则取消勾选，保持状态一致
                LogService.Error($"创建保存文件失败：{filePath}", ex);
                MessageBox.Show($"创建保存文件失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        /// <summary>浏览按钮：弹出文件夹选择窗口，选择文件保存路径。</summary>
        private void BtnBrowsePath_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "选择文件保存路径",
                SelectedPath = txtSavePath.Text.Trim()
            };
            // 指定主窗口为所有者，避免对话框跑到主窗口后面
            if (dlg.ShowDialog(new Win32Window(new WindowInteropHelper(this).Handle)) != System.Windows.Forms.DialogResult.OK) return;

            txtSavePath.Text = dlg.SelectedPath;
            SaveSettings();   // 路径选择后立即持久化
            // 保存已开启时路径变更：关闭旧文件，以新路径重新生成默认文件名文件
            if (chkSaveFile.IsChecked == true)
            {
                DisposeSaveWriter();
                StartSaveFile();
            }
        }

        /// <summary>修改文件名（仅串口关闭时可用）：重命名磁盘上的当前保存文件。
        /// 重命名前必须释放 StreamWriter 持有的句柄（FileShare.Read 不含删除共享，句柄打开时 Move 必失败）。</summary>
        private void BtnModifyFileName_Click(object sender, RoutedEventArgs e)
        {
            if (_service.IsConnected)
            {
                MessageBox.Show("串口已连接，无法修改文件名。请先关闭串口。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            lock (_saveLock) { if (_saveFileWriter == null) return; }   // 未勾选文件保存，无文件可改名

            string name = txtSaveFileName.Text.Trim();
            if (string.IsNullOrEmpty(name))
            {
                MessageBox.Show("文件名不能为空。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                MessageBox.Show("文件名包含非法字符。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                name += ".txt";

            string newPath = Path.Combine(Path.GetDirectoryName(_saveFilePath), name);
            if (string.Equals(newPath, _saveFilePath, StringComparison.OrdinalIgnoreCase)) return;   // 名字未变
            if (File.Exists(newPath))
            {
                MessageBox.Show($"同名文件已存在：{name}", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            DisposeSaveWriter();   // 排空队列并释放句柄，文件解除占用后才能改名
            try
            {
                File.Move(_saveFilePath, newPath);
                _saveFilePath = newPath;
                txtSaveFileName.Text = name;
                UpdateStatus($"保存文件已重命名为 {name}");
            }
            catch (Exception ex)
            {
                MessageBox.Show($"重命名失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            // 无论是否改名成功，都按当前路径重建保存流（TryOpen 失败会自动取消勾选），保持勾选状态继续保存
            if (chkSaveFile.IsChecked == true) TryOpenSaveWriter(_saveFilePath);
        }

        /// <summary>文件名编辑状态：未勾选文件保存、串口已打开或尚无保存文件时均禁止修改文件名。</summary>
        private void UpdateFileEditState(bool connected)
        {
            bool saveChecked = chkSaveFile.IsChecked == true;
            // 尚无保存文件（启动恢复勾选、首次数据未到）时文件名没有可改的对象：
            // 此刻放开编辑只会让输入内容在建立文件时被默认文件名覆盖
            bool hasFile = !string.IsNullOrEmpty(_saveFilePath);
            txtSaveFileName.IsReadOnly = !saveChecked || connected || !hasFile;
            btnModifyFileName.IsEnabled = saveChecked && !connected && hasFile;
        }

        /// <summary>把接收文本加入后台写盘队列（写盘不阻塞 UI 线程；队列空则启动排空任务）。</summary>
        private void EnqueueSaveText(string text)
        {
            if (_saveFilePending)
            {
                // 启动恢复的保存勾选：首次有数据需要保存时才真正创建文件（避免每次启动即建新文件）
                StartSaveFile();
                lock (_saveLock) { if (_saveFileWriter == null) return; }   // 创建失败（已取消勾选）：放弃保存
            }
            lock (_saveLock)
            {
                if (_saveFileWriter == null) return;   // 未开启文件保存
                _saveQueue.Enqueue(text);
                if (_saveDraining) return;
                _saveDraining = true;
            }
            Task.Run(() => DrainSaveQueue());
        }

        /// <summary>
        /// 后台排空保存队列：串行写入 StreamWriter，队列空时刷盘并退出。
        /// AutoFlush 已关闭，由本循环控制写盘时机，高频数据下显著降低 flush 开销。
        /// 写盘失败（磁盘满等）：释放 writer 并在 UI 线程复位勾选，避免队列永久停摆。
        /// </summary>
        private void DrainSaveQueue()
        {
            while (true)
            {
                string text;
                lock (_saveLock)
                {
                    if (_saveQueue.Count == 0)
                    {
                        try { _saveFileWriter?.Flush(); } catch { }   // 刷盘失败不阻塞：下次 Enqueue 重新排空
                        _saveDraining = false;
                        return;
                    }
                    text = _saveQueue.Dequeue();
                    if (_saveFileWriter != null)
                    {
                        try
                        {
                            _saveFileWriter.Write(text);
                        }
                        catch (Exception ex)
                        {
                            // 写盘失败（磁盘满等）：放弃剩余数据、释放 writer，UI 复位保存勾选
                            LogService.Error($"文件保存失败（写入 {_saveFilePath}）。", ex);
                            _saveQueue.Clear();
                            try { _saveFileWriter.Dispose(); } catch { }
                            _saveFileWriter = null;
                            _saveDraining = false;
                            // 窗口关闭的窄竞态下 BeginInvoke 可能抛异常：包住，不影响后台线程退出
                            try
                            {
                                Dispatcher.BeginInvoke(new Action(() =>
                                {
                                    chkSaveFile.IsChecked = false;
                                    UpdateStatus("文件保存失败（磁盘错误），已停止保存");
                                }));
                            }
                            catch { }
                            return;
                        }
                    }
                }
            }
        }

        /// <summary>关闭并释放保存文件流（线程安全：锁内排空队列后释放，取消勾选不丢已接收数据）。</summary>
        private void DisposeSaveWriter()
        {
            lock (_saveLock)
            {
                // 把队列中剩余数据写完再关闭，避免取消勾选/关窗瞬间丢失已接收数据
                while (_saveQueue.Count > 0 && _saveFileWriter != null)
                {
                    try { _saveFileWriter.Write(_saveQueue.Dequeue()); }
                    catch { _saveQueue.Clear(); break; }   // 写盘失败：放弃剩余数据
                }
                try { _saveFileWriter?.Dispose(); } catch { }
                _saveFileWriter = null;
            }
        }

        // ============================================================
        // 软件更新（状态栏"检查更新"入口；启动时自动检查一次）
        // ============================================================
        private void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            _manualCheck = true;
            UpdateStatus("正在检查更新…");
            _updateService.CheckForUpdatesAsync(forceRefresh: true);   // 手动检查：绕过本地缓存强制联网
        }

        private void OnUpdateCheckCompleted(object sender, UpdateCheckResult result)
        {
            if (result.IsUpdateAvailable)
            {
                UpdateStatus($"发现新版本 v{result.LatestVersion}");
                if (_manualCheck)
                {
                    // 手动检查：弹窗升级。检查流程到此结束，立即复位标志——后续下载错误由
                    // UpdateDialog 展示（UpdateError 为多订阅事件，不复位会叠加双弹窗）
                    _manualCheck = false;
                    var dlg = new UpdateDialog(_updateService, result);
                    dlg.ShowDialog();
                }
                // 自动检查（如启动时）：仅状态栏提示，不打断用户，点"检查更新"再弹升级窗口
            }
            else
            {
                // 已是最新：无论手动/自动都统一更新状态栏，手动检查才弹窗提示
                UpdateStatus($"已是最新版本 v{result.CurrentVersion}");
                if (_manualCheck)
                {
                    _manualCheck = false;
                    MessageBox.Show($"当前已是最新版本（v{result.CurrentVersion}）。", "检查更新",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
        }

        private void OnUpdateError(object sender, string message)
        {
            UpdateStatus(message);
            if (_manualCheck)
            {
                _manualCheck = false;
                MessageBox.Show(message, "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>更新完成、新版本已启动：关闭串口后退出应用（由 UpdateService 在新版本进程启动后触发）。</summary>
        private void OnUpdateApplied(object sender, EventArgs e)
        {
            _service.Close();
            Application.Current.Shutdown();
        }

        // ============================================================
        // 工具方法
        // ============================================================
        private void UpdateStatus(string message) => txtStatus.Text = "  " + message;

        /// <summary>
        /// 把全部持久化配置从 UI 控件写入 Settings 并立即落盘。
        /// 由各控件变更事件、窗口关闭与 App 级全局异常兜底共同调用：
        /// "改动即存"保证崩溃/强杀前的配置已写入磁盘，正常关闭再兜底一次。
        /// </summary>
        private void SaveSettings()
        {
            var s = Properties.Settings.Default;

            if (int.TryParse(cboBaudRate.Text, out int baudRate) && baudRate > 0)
                s.LastBaudRate = baudRate;

            if (int.TryParse(txtTimerInterval.Text.Trim(), out int timerInterval) && timerInterval > 0)
                s.TimerSendInterval = timerInterval;

            s.Encoding = cboEncoding.SelectedItem?.ToString() ?? "UTF-8";

            string savePath = txtSavePath.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(savePath))
                s.LastSavePath = savePath;

            s.Theme = (int)ThemeManager.Current;

            s.ShowTimestamp = chkTimestamp.IsChecked == true;
            s.SendHex = chkSendHex.IsChecked == true;
            s.ReceiveHex = chkReceiveHex.IsChecked == true;
            s.PauseDisplay = chkPauseReceive.IsChecked == true;
            s.LocalEcho = chkLocalEcho.IsChecked == true;
            s.AppendNewLine = chkSendNewLine.IsChecked == true;
            s.AutoScroll = chkAutoScroll.IsChecked == true;
            s.Dtr = chkDtr.IsChecked == true;
            s.Rts = chkRts.IsChecked == true;
            s.SaveFileChecked = chkSaveFile.IsChecked == true;

            s.Save();
        }

        private static StopBits ParseStopBits(string s)
        {
            switch (s)
            {
                case "1": return StopBits.One;
                case "1.5": return StopBits.OnePointFive;
                case "2": return StopBits.Two;
                default: return StopBits.One;
            }
        }

        private static Parity ParseParity(string s)
        {
            switch (s)
            {
                case "None": return Parity.None;
                case "Even": return Parity.Even;
                case "Odd": return Parity.Odd;
                case "Mark": return Parity.Mark;
                case "Space": return Parity.Space;
                default: return Parity.None;
            }
        }

        private static Handshake ParseHandshake(string s)
        {
            switch (s)
            {
                case "None": return Handshake.None;
                case "RTS/CTS": return Handshake.RequestToSend;
                case "XOn/XOff": return Handshake.XOnXOff;
                default: return Handshake.None;
            }
        }

        /// <summary>解析波特率：Custom 占位项或未输入时抛出异常提示用户。</summary>
        private static int ParseBaudRate(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Trim() == "Custom")
                throw new FormatException("请选择或输入具体波特率数值。");

            if (!int.TryParse(text.Trim(), out int value) || value <= 0)
                throw new FormatException("波特率必须是正整数。");

            return value;
        }

        /// <summary>将 "A1 B2 3C" 形式的字符串解析为字节数组，忽略空格/换行；非法字符给出明确中文提示。</summary>
        private static byte[] HexStringToBytes(string hex)
        {
            string cleaned = hex.Replace(" ", "").Replace("\r", "").Replace("\n", "").Replace("\t", "");
            if (cleaned.Length % 2 != 0)
                throw new FormatException("Hex 格式错误：字符数必须为偶数。");

            byte[] bytes = new byte[cleaned.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                if (!byte.TryParse(cleaned.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                    throw new FormatException("Hex 格式错误：包含非法字符（仅允许 0-9 / A-F / a-f 和空白）。");
            return bytes;
        }
    }

    /// <summary>IWin32Window 包装：给 WinForms 对话框提供 WPF 窗口句柄作为所有者。</summary>
    internal sealed class Win32Window : System.Windows.Forms.IWin32Window
    {
        public Win32Window(IntPtr handle) { Handle = handle; }
        public IntPtr Handle { get; }
    }
}
