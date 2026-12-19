# AGENTS.md

本文件为 AI Coding Tool 在此代码库中工作时提供指导。

## 项目概述

SerialPort 是一个 Windows Presentation Foundation（WPF）串口调试助手，由 WinForms 版本 SerialAdonis 移植而来。它可以列出可用的 COM 端口，以可配置的波特率 / 数据位 / 停止位 / 校验位 / 握手协议打开端口，发送文本或十六进制字节，并以文本或十六进制格式显示接收到的数据，支持自动滚动。项目目标框架为 **.NET Framework 4.8.1**，使用旧式（非 SDK）MSBuild 工程格式，**无 NuGet 依赖**。所有代码注释和界面字符串均为 **中文** —— 新增代码或界面文字时请保持一致。

## 构建

Visual Studio 2026 安装在 `D:\Microsoft Visual Studio\18\Community`。构建方法如下：

```bash
# dotnet build 不支持旧式 WPF 工程的标记编译（任务程序集 PresentationBuildTasks 是 .NET Framework 程序集，
# dotnet CLI 的 MSBuild 运行在 .NET 上无法加载）。请用 VS 的 MSBuild.exe 构建：
"/d/Microsoft Visual Studio/18/Community/MSBuild/Current/Bin/MSBuild.exe" SerialPort.csproj
# 或直接在 Visual Studio 中 F5 调试（推荐）
# 若本机只装了 .NET Framework 4.8 目标包（无 4.8.1），可临时加 /p:TargetFrameworkVersion=v4.8 做编译验证
```

解决方案文件为 `SerialPort.slnx`（新 XML 解决方案格式，单工程）。没有测试，也没有 NuGet 依赖——只引用框架程序集。

## 重要规则：构建完成后不要运行

**构建完成之后，不要尝试运行程序。** 由开发者（用户）自己运行查看效果，并据此给出反馈。Claude 只负责修改代码与构建；验证运行效果是开发者的事，不要替开发者运行。

## 架构

两层结构，按命名空间划分（继承自 WinForms 原版）：

- **`SerialPort`** —— `MainWindow`（XAML + 代码隐藏）。窗口为垂直分割布局：上半部分为接收显示区（按行存储的虚拟化 `ListBox`，带悬浮按钮组：筛选 / 搜索 / 帧解析 / 清空），下半部分为端口配置区（6 个下拉框：端口 / 波特率 / 数据位 / 停止位 / 校验位 / 握手协议）、复选框（编码 / 时间戳 / 十六进制发送 / 十六进制显示 / 追加换行 / 自动滚动 / 暂停显示 / 本地回显 / 文件保存）、连接开关按钮（绿色=未连接，红色=已连接）、发送区（含定时发送间隔与 DTR/RTS 开关、快捷指令入口）以及状态栏（左侧动态信息，右侧统计区与检查更新入口）。它持有唯一的 `SerialPortService` 实例，在构造函数中订阅其事件，并通过私有解析器（`ParseStopBits`、`ParseParity`、`ParseHandshake`、`HexStringToBytes`）将界面字符串转换为串口配置。接收数据走**行管线**：`ReceiveLineAssembler` 跨块分行（\r\n / \r / \n，\r\n 算一个换行）→ 每行经 `FormatLine` 套上"时间戳 + [RX]/[TX] 前缀"（前缀仅当勾选对应复选框时输出；**勾选"本地回显"时接收行加 `[RX]`、发送回显加 `[TX]`，位于时间戳之后；空行不加任何前缀**；**`[TX]` 回显行走独立追加通道，不进入接收批次、不参与未完成行合并**）→ 批次（`_batchLines`）在块尾一次性入 `ReceiveLineCollection`（整批只抛一个 CollectionChanged 事件）；未完成行在集合末尾**原位更新**（`SetText` 抛 Replace），数据续到时"长"在同一行。FIFO 截头：显示集合 / 筛选缓冲 / 暂停缓冲共用 **20 万字符上限 + 5 万余量**，超限后从头部**整行批量移除**（`RemoveFromHead` 单次通知），虚拟化下只重建受影响行，不再有旧版 TextBox 截头的全文重建 + `TextWrapping` 全文重排冻结问题。勾选自动滚动时用 `ScrollIntoView` 跟随。接收区支持**自由文本选择**（`ReceiveSelection`）：鼠标左键按住拖动即可逐字选中（跨行、含空行），Ctrl+C 复制选区、Ctrl+A 全选、Esc 清除；左下角「清空」按钮右键另有「复制 / 全选 / 清空接收区」菜单。文本模式用状态保持的 `Decoder` 跨块解码（避免中文被拆块时出现乱码）。搜索为**行级**（不支持跨行匹配——行为微变可接受）：一次扫描统计总匹配数并按方向（含环绕）定位，搜索窗口状态栏显示"第 x / 共 n 处匹配"；高亮通过 `SearchHighlight`（挂在主窗口上的**可继承附加属性**：词 / 大小写 / 全词 / 画刷）传播到每个行容器的 `HighlightTextBlock`，按行内 `Run` 背景色分段着色（不依赖选中态），定位用 `ScrollIntoView`；搜索高亮画刷为两套主题各自的 `SearchHighlightBrush`，主题切换后须调 `UpdateSearchHighlightBrush()`。发送走统一入口 `SendText`（hex / 文本 / 追加换行 / 编码解析，累计发送字节），供发送按钮、定时发送（后台线程循环，`Dispatcher.Invoke` 回 UI 线程取内容）与快捷指令窗口共用。文件保存走后台写队列（写盘不阻塞 UI），**按行写入**：完成行直接写 `行文本 + \r\n`（不再拼接未完成行片段，避免跨块行前缀重复）；发送回显行独立写盘；关窗兜底 `FlushPendingLineForSave()` 只写一次未完成行。更新相关提示由 `UpdateDialog` 负责。

端口枚举（`SerialPortService.GetAvailablePorts()`）**不在 UI 线程执行**：构造函数启动一个后台扫描线程（`StartPortScan` / `PortScanLoop`，`IsBackground`，**0.2 秒一轮**——与 0.5 秒的 `_timerPortCheck` 相位独立，端口变化到 UI 反映最坏约"扫描间隔 + 0.5 秒"，故间隔取 0.2 秒把最坏延迟压回约 0.7 秒）把结果写入 `_lastPorts` 快照，UI 通过 `GetLastPorts()` 只读副本；`TimerPortCheck_Tick` 的重连逻辑与下拉刷新都消费这份快照。设备描述（WMI）查询完成后经 `ApplyDescriptionsInPlace` **就地替换**发生变化的单个 Item（不清空重建），因此对"下拉处于展开状态"是安全的；`cboPortName_DropDown` 会在集合未变但描述仍缺失时补一次回填，**并以 `_lastBackfillPorts` 记录上次补查时的集合去重**——端口在 WMI 中确实没有描述时 `HasMissingDescription()` 恒为 true，不去重会导致每次展开下拉都重跑一次 WMI 查询且结果全部被丢弃。子窗口均为单实例（`_frameWindow` / `_quickWindow`）——快捷指令窗口多开时各自的命令列表副本会互相覆盖保存，故必须单实例。

- **`SerialPort.Services`** —— `SerialPortService`，一个 `sealed` 类，封装 `System.IO.Ports.SerialPort`（通过 `SerialPortType` 别名引用——根命名空间 `SerialPort` 遮蔽了框架类型），以及 `SerialPortConfig`、`DataBits` 枚举、`DataReceivedEventArgs`、`SerialPortItem` / `PortDeviceInfo`（WMI 端口描述查询）、`FrameParser`（通用协议帧解析：帧头 / 帧尾定界、CRC16-Modbus / Sum8 校验，**单帧收集上限 64 KB**，帧头定界模式用 `_partial` 维护一个"恒为帧头前缀"的**候选窗口**：新字节入队后只要 `IsHeaderPrefix()` 判定窗口不再是前缀，就把队首字节出队并计入帧体（帧尚未开始时丢弃），再对剩余窗口继续判定——既避免帧体中与帧头首字节相同的字节被吞掉，也能识别帧头自重叠时窗口中间的帧头（帧头 `AA AA 55`、帧体出现 `AA AA AA 55`）；窗口凑满 `_header.Length` 即完整帧头；帧尾定界模式的帧头匹配同样使用候选窗口回退（支持帧头自重叠）、提供 `Flush()` 输出残留末帧（仅帧头定界模式生效：帧尾定界模式的半帧按定义不成立，直接丢弃；串口断开时由主窗口调用））、`UpdateService`（自动更新）。`SerialPortService` 实现 `IDisposable`，构造时捕获 `SynchronizationContext.Current`（为空则回退 `DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher)`，避免事件落到线程池）。接收攒批设 **1 MB 硬上限**，溢出即丢弃并上报（避免高频数据下内存无限增长）。服务区分**逻辑连接**（`IsConnected`，由保存的 `_config` 决定，设备拔出等待重插期间仍为 true，UI 按钮以它为据）与**物理连接**（`IsOpen`，底层端口是否真正打开）；设备拔出时**不会自动断开**，UI 定时器检测到端口重现后调用 `TryReconnect()` 按原配置重建端口实例自动重连（无 `PortGone` 事件）。端口实例在每次打开 / 重连时重建（设备拔出后旧实例内部流已损坏，不可复用）。`_port` 字段跨线程访问（后台接收回调 vs UI 线程重建）由 `_portLock` 保护：**所有读写 `_port` 的方法都必须经 `TryGetOpenPort()` 在锁内取一次快照**，不得直接多次读 `_port`（否则 `DisposePort` 置 null 后第二次读会拿到 null 而抛 NRE）；真正的读写在锁外进行，避免持锁阻塞 `DisposePort`，端口若已被释放只会抛 `IOException` / `InvalidOperationException`，正好由 `HandleDeviceError` 兜住。RTS / DTR 引脚通过 `SetRts` / `SetDtr` 控制（仅物理打开时生效，重连后由 UI 的 `ApplyPinStates` 按勾选重写）。设备异常（拔出 / IO 错误 / 读写超时）经 `DeviceError` 事件上报 UI（**按时间全局节流**：2 秒内最多上报一次、**不区分错误文本**——只比对"上一条文本"会被交替出现的 `IOException`（写失败）与 `InvalidOperationException`（端口重建竞态）逐条绕过，节流形同虚设），只写状态栏不弹窗，不再完全静默。

- **`SerialPort.UI`** —— `ThemeManager`（静态类）和 `ThemeMode` 枚举；`UI/ReceiveLine.cs`（接收区行模型 `ReceiveLine`、跨块行组装器 `ReceiveLineAssembler`、批量行集合 `ReceiveLineCollection`、行内匹配工具 `TextMatch`、查找结果 `FindResult`）；`UI/HighlightTextBlock.cs`（可继承附加属性 `SearchHighlight` / `TextSelectionLook` 与分段着色的 `HighlightTextBlock`）；`UI/ReceiveSelection.cs`（接收区自由选区：鼠标拖动逐字选中的模型与绘制，`SelectionSpan` 区间作为行元素的依赖属性值）。按 `Source` 定位 `Application.Current.Resources.MergedDictionaries` 中的主题字典并替换为 `Themes/LightTheme.xaml` 或 `Themes/DarkTheme.xaml`（找不到时才插入最前）来切换浅色 / 深色主题；所有主题颜色都通过 `DynamicResource` 引用，因此替换后会立即重新着色。强调色（`PortOpenBrush` / `PortCloseBrush` / `SendBtnBrush`）是 App.xaml 中的常量，不随主题变化。主题**持久化**到 `Settings.Theme`：切换时立即 `Save()`，`App.OnStartup` 在启动时恢复；由于 XAML 中主题按钮文案恒为"深色模式"，`MainWindow` 构造末尾必须调用 `UpdateThemeButtonText()` 校准（否则深色主题下重启按钮文案与当前主题不符）。`ReceiveLineCollection` 支持整批 `AddRange` / 头部批量 `RemoveFromHead`（各只抛一个 CollectionChanged 通知），`TotalChars` 维护字符合计供容量截头判断；行集合与组装器均**仅 UI 线程**使用（数据经服务层 Post 编组后到达），无锁。**该集合故意不实现非泛型 `IList`**——这是硬性约束，详见下文「WPF 集合视图与范围通知」。

### WPF 集合视图与范围通知（易踩的坑）

WPF 的集合视图按源的类型二选一：

| 源类型 | 选中的视图 | 是否支持范围（多元素）Add/Remove 通知 |
| --- | --- | --- |
| 同时实现 `IList<T>` **与非泛型 `IList`** | `ListCollectionView` | **不支持**——`ValidateCollectionChangedEventArgs` 直接抛 `NotSupportedException`「不支持范围操作。」 |
| 只实现 `IList<T>`（非泛型 `IList`） | `EnumerableCollectionView`（内部类，公开 API 里没有） | 支持 |

因此 `ReceiveLineCollection` **只实现 `IList<ReceiveLine>`**，不实现非泛型 `IList`：它的 `AddRange` / `RemoveFromHead` 发的正是范围通知，一旦源实现了非泛型 `IList`，WPF 就会改用 `ListCollectionView`，收到范围通知时抛异常——**一收到多行批次、或执行筛选重建（`ClearItems` + `AddRange`）就崩溃**（日志特征：`System.NotSupportedException`「不支持范围操作。」，堆栈含 `ListCollectionView.ValidateCollectionChangedEventArgs`）。

代价：`IList` 视图对源做索引访问更快，本集合走 `EnumerableCollectionView` 的枚举路径；实测 5 万行范围 Add / 范围 Remove / 筛选重建均在数百毫秒内，虚拟化（5 万行仅实现十余个行容器）与 `ScrollIntoView` 均正常，**无需为性能退回逐行通知**。

**教训**：给 WPF 的 `ItemsSource` 换实现时，先确认目标集合视图是否支持你要发的通知类型；范围通知（`AddRange` / `RemoveRange`）是这里性能与崩溃的取舍点。

### 接收区自由选择（逐字选中）

接收区是虚拟化 `ListBox`，原生选中态只能**整行**，无法像文本框那样逐字选中。`UI/ReceiveSelection.cs` 因此自带选区模型：

- **模型**：一条选区 = 首行末段 + 中间整行 + 末行首段（`SelectionSegment`，区间为 `SelectionSpan`：`Start` 含 / `End` 不含 / `Whole` = 整行）。整行选中的段复制时带行尾换行；空行整行选中用占位空格着色，跨行选区才连成一片。
- **视觉**：`HighlightTextBlock` 新增依赖属性 `Selection`，按"选区 / 非选区"切分后与搜索高亮一起分段着色（选区内不叠搜索色）；选区色是可继承附加属性 `TextSelectionLook.Brush`，主题切换后由 `UpdateTextSelectionBrush()` 重设（同 `UpdateSearchHighlightBrush()` 的套路）。
- **只画可见行**：每次拖动只枚举虚拟化面板里**已生成的行容器**（几十个），不遍历全表（可能 5 万行）、不重建容器；滚动时由 `ScrollViewer.ScrollChangedEvent` 触发补画（构造期模板尚未应用，因此用路由事件挂接，而不是直接取内部 ScrollViewer）。
- **命中测试**：鼠标坐标 → 行（取纵向最近的行容器，行间空白也能落到邻近行）+ 行内字符偏移（`TextBlock.GetPositionFromPoint` + `ContentStart.GetOffsetToPosition`）。
- **事件**：左键按下 / 移动 / 松开用 **Preview** 挂接（先于 ListBox 的整行选中拿到事件，因此 `SelectionMode` 退回 `Single`：Extended 的 Ctrl/Shift 余量在自由选择下已无意义，且按住 Ctrl 拖动会变成"追加整行选中"）；命中滚动条时不接管，滚动条照常可拖。**左键按下时必须 `_list.Focus()`**：鼠标按下被 Preview 拦截后 ListBox 不会自动获得键盘焦点，不聚焦则 Ctrl+C / Ctrl+A / Esc 根本到不了 `LstReceive_PreviewKeyDown`（表现为按 Ctrl+C 无任何反应）。按键处理需兼容 `Key.ImeProcessed`（输入法激活时真实键在 `ImeProcessedKey`）。
- **集合变化**：FIFO 截头走 `OnHeadRemoved(count)`（纯算术 O(段数)：下标左移、丢弃被截行的段）；筛选重建等走 `Validate()`（一次性建立"行 → 下标"字典，O(行数 + 段数)）。**不要**在每块数据到达时做逐段全表 `IndexOf`（段数 × 行数是百万级比较，高频截头下会把 UI 线程卡死）。
- **测试**：`tests/SelectionSim/Program.cs` 离屏自检（分段着色、复制文本、截头后校验、虚拟化着色、命中测试），用 Roslyn `csc.exe` 直接编译真实源码运行，不需要起主程序。

### 关键模式：线程编组（thread marshaling）

`SerialPort.DataReceived` 在后台线程上触发。`SerialPortService` 在该线程上读取字节并**攒批**（合并成较大块后一次 `Post`，降低高频数据下的 UI 积压），然后通过 `_syncContext.Post` 在 **UI 线程** 上触发 `DataReceived` —— `MainWindow` 中的事件处理器无需 `Dispatcher.BeginInvoke` 即可直接操作控件。这之所以可行，是因为服务在 UI 线程上构造（WPF 会在那里安装 `DispatcherSynchronizationContext`）。`DeviceError` 事件同样走 `Post`（并按文本节流 2 秒）。**例外**：`ConnectionChanged` 是在调用线程（`Open` / `Close` 的调用方，即 UI 线程）**同步**触发的，不经过 `Post`。任何新增的事件或异步工作都必须遵循此模式；在 UI 线程之外读取界面状态会抛出 `InvalidOperationException`（跨线程访问控件）。

### 发送

`SendBytes`（字节入队后由后台写线程串行写出，不再在 UI 线程同步写）是服务层唯一发送入口，**返回 bool 表示是否被接受**（物理未打开、或队列已达 **1 MB 字节上限**时丢弃并返回 false 并经 `DeviceError` 上报——接收方向有攒批上限，发送方向若无上限，定时发送（间隔可低至 1 ms）叠加设备不读会让内存无界增长）。文本由 UI 层 `MainWindow.SendText`（hex / 文本 / 追加换行 / 编码解析）先按当前编码转为字节后调用，同时把回显文本随数据入队；**本地回显由 `SendCompleted` 在数据真正写出后回调产生**，因此被丢弃 / 写超时的数据不会留下 `[TX]` 行。累计发送字节由服务层 `SentBytes` 维护，`ResetSentBytes()` 复位（"清空接收区"同步复位收 / 发统计）。逻辑未连接时抛出 `InvalidOperationException`；逻辑已连接但物理断开（设备拔出、等待重插）时丢弃并返回 false（**并非静默**：会经 `DeviceError` 上报一次"设备未打开"提示，受全局节流保护）。`Close()` 先给写线程最多 300 ms 排空窗口（含正在写出的那一项），排不空的剩余条数丢弃后上报；且**先复位 `_config` 再释放端口**，使关闭竞态下的写失败被 `HandleDeviceError` 静默忽略，不会覆盖状态栏的"已断开"。`DiscardInBuffer` 调用框架 `SerialPort.DiscardInBuffer()` 真正丢弃输入缓冲区中尚未读取的数据（UI 暂未使用）。

### 发布 Release

`SerialPort.csproj` 的 `AfterBuild` 目标在每次构建后用 `GetFileHash` 计算 exe 的 SHA256，并写入输出目录的 `SerialPort.exe.sha256`（ASCII，64 位哈希 + 空格 + 文件名）。**该文件是发布附件之一，不要手工生成**——构建非确定性（MVID 变化），每次编译 exe 哈希都不同，手工算好哈希后再编译就会得到一对不匹配的 exe 与校验文件，客户端校验失败会直接中止更新。

发布到 GitHub Release 的附件按名字精确匹配（`exeName` 取运行中的 exe 文件名）：

| 附件名 | 必需 | 说明 |
| --- | --- | --- |
| `SerialPort.exe` | 是 | 主程序 |
| `SerialPort.exe.sha256` | 是 | 缺失即拒绝更新 |
| `SerialPort.exe.config` | 否 | 缺失时跳过，进度条把剩余区间让给校验文件 |

版本号只改 `SerialPort.csproj` 的 `<Version>`，tag 用 `v` 前缀与之对应；附件更新时先删同名旧附件再上传（GitHub 不允许同名）。

### 自动更新

`UpdateService` 通过 GitHub Releases 检查新版本：网页端 `/releases/latest` 302 跳转解析 tag（不消耗 API 配额），确认有新版本才调 API 补全发布说明与附件地址；结果缓存 12 小时，`_checking` 用 `Interlocked` 管理并发；检查类请求 15 秒超时，下载类 10 分钟超时（HttpClient 默认 100 秒对大文件偏短）。`UpdateDialog` 确认后下载 → SHA256 校验（**校验文件缺失即拒绝更新**）→ 替换 exe → 启动新版本退出。下载任务接受 `CancellationToken`（`GetAsync` 也要传，否则响应头阶段无法取消）：**更新窗口关闭即取消**，替换程序前做最后一次取消检查。三个附件（exe 0-90% / sha256 90-95% / config 95-100%）共用一条进度条，按区间映射保证进度单调上升；下载响应无 `Content-Length` 时进度上报 -1（不确定进度）。更新工作目录按进程 ID 隔离（多实例互不干扰）；tag 支持预发布后缀，版本比较前补齐 4 段。取消与超时以 `token.IsCancellationRequested` 区分（`HttpClient` 超时抛的 `TaskCanceledException` 也派生自 `OperationCanceledException`）；`Process.Start` 失败单独提示"新版本已安装，但启动失败，请手动启动程序"，因为此时 exe 已被替换。检查区分手动/自动：手动检查失败才弹窗，启动时自动检查仅在状态栏提示。

### 日志系统

`Services/LogService.cs`（静态类）把程序运行事件与异常写入文本日志，是本项目**唯一的诊断出口**——状态栏只有一句中文提示且带 2 秒节流，无法据此定位问题，异常的类型、消息与堆栈必须靠日志留存。

- **存放位置**：`AppDomain.CurrentDomain.BaseDirectory`（exe 同级）下的 `logs\` 目录；exe 所在目录不可写时（如装到 `Program Files`）退回 `%LOCALAPPDATA%\SerialPort\logs\`。
- **文件命名**：启动时刻的"年月日时分秒"，格式 `yyyy-MM-dd_HH-mm-ss.txt`；**每次启动新建一个文件**，同一程序可同时存在多个会话日志。
- **保留策略**：每次启动时删除 **7 天（一个星期）以前**的日志文件；只删文件名符合本程序格式且能解析出时间戳的文件，目录里其他文件不受影响。
- **写入方式**：日志在独立后台线程（`LogWriter`，`IsBackground`）上写出，`Enqueue` 只入队即返回，**绝不阻塞调用方**——串口收发是高频路径，日志不能成为延迟源。文件用 UTF-8 带 BOM（记事本双击不乱码）+ `AutoFlush`（崩溃时也能留下现场）。
- **异常处理**：日志自身的任何异常都被吞掉（写失败会尝试重开文件，仍失败则静默丢弃），**日志出问题绝不影响主程序**。
- **级别**：`Debug` / `Info` / `Warn` / `Error`；带异常的条目额外输出类型、内部异常与堆栈。
- **崩溃兜底**：`App.OnStartup` 订阅 `DispatcherUnhandledException` 与 `AppDomain.UnhandledException`，两者都调用 `LogService.Fatal`（**同步直写 + Flush**，不能走异步队列——进程随时被杀，排队日志会丢）；`App.OnExit` 调 `LogService.Shutdown()` 排空队列后关闭文件。
- **初始化时机**：必须最先调用（`App.OnStartup` 开头），否则启动阶段发生的异常无处可记。
- **接入原则**：新增后台线程 / 异步任务时，原本被静默吞掉的异常（`catch { }`）应改为 `catch (Exception ex)` 并写日志——**静默 catch 是排查问题的最大黑洞**。

## 端口命名冲突说明

根命名空间 `SerialPort` 与 `System.IO.Ports.SerialPort` 冲突。在 `SerialPort.Services` 内部，C# 会将简单名称 `SerialPort` 解析为外层命名空间，因此框架类型在 `SerialPortService.cs` 顶部以别名 `SerialPortType` 引用。不要在本代码库中声明名为 `SerialPort` 的类，也不要在 `namespace SerialPort` 内部用简单名称引用框架类型。
