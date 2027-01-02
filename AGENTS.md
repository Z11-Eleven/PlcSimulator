# PLC 模拟器维护与联调记录

## 硬约束：文档边界与 Git 跟踪

以下为用户明确要求，后续修改、Git 提交和推送必须遵守：

1. `README.md` 只能记录模拟器自身的代码说明和使用方法。禁止写入 WCS 侧项目数据、源码排查记录、历史修复记录及联调记录；需要保留时写入 `AGENTS.md`。
2. `docs/` 全部内容只保留在本地，不纳入提交或推送。`AGENTS.md` 是受版本控制的维护文件，应随明确的维护变更纳入 Git。
3. 必须使用 `.gitignore` 排除 `docs/`，不得使用 `git add -f`、临时取消忽略或其他方式绕过。提交时按明确文件路径暂存，禁止无检查地执行 `git add .`。
4. 对已经跟踪的 `docs/` 文件，使用 `git rm --cached` 停止跟踪并保留本地文件；停止跟踪的删除记录可纳入后续提交，使远程最新版本不再包含这些文件。不要删除本地文档。
5. 提交前检查 `git diff --cached --name-status`，确保 `docs/` 没有新增、修改或重命名内容；用 `git ls-files -- docs AGENTS.md` 确认 docs 未跟踪且 `AGENTS.md` 已跟踪。
6. 推送前检查待推送提交的文件变更；若包含 `docs/` 的新增或修改内容，先处理再推送，不能只凭工作区已忽略就认为远程不会收到。
7. 此规则不清除既有提交历史中的文件；未经用户另行明确要求，不改写历史或强制推送。后续维护须保留本文件中的文档和 Git 规则。

## 文档职责与修改范围

- 本文件作用于 `PlcSimulator` 目录，补充工作区根目录的仓库指南。
- `README.md` 只说明模拟器的代码结构、构建、配置和使用方法。WCS 侧数据、源码引用、故障排查、修订记录和联调注意事项集中放在本文件，不再写回 README。
- 模拟器是通用工具。标题、通用默认值和使用说明不要加入单一项目标识。
- 修改模拟器不代表授权修改 WCS/MES 代码、数据库或真实设备配置；按用户当前任务的明确范围执行。
- 不记录生产口令、令牌、连接字符串、生产设备 IP 或数据库导出内容。示例仅使用回环地址和必要的字段名。
- 保留已有工作区改动，避免无关格式化；不要手工改生成的 Designer、资源或服务引用文件。

## 构建、测试与架构约束

模拟器使用 .NET 10，WinForms 调试台目标为 `net10.0-windows`，不要套用旧 WCS 的 .NET Framework 构建命令。

### 强制架构与入口约定

1. **项目组成与零第三方依赖**：`PlcSimulator.slnx` 共 17 个项目（12 个产品项目 + 5 个测试项目）。**12 个产品 `.csproj` 必须保持 0 条第三方 NuGet `PackageReference`**（仅测试项目可使用测试框架包）。
2. **跨层依赖隔离**：`PlcSimulator.App.Shared` 不得引用 `PlcSimulator.Devices`；`PlcSimulator.App.Conveyor` 与 `PlcSimulator.App.Srm` 之间保持零互引。
3. **WinForms `[STAThread]` 入口**：`PlcSimulator.App/Program.cs` 必须使用显式 `internal static class Program` + `[STAThread] private static void Main(string[] args)`，不得退回 C# 顶级语句（默认 MTA 会在启动 `AllowDrop` 注册时崩溃报 `DragDrop 注册失败。`）。`tests/PlcSimulator.Integration.Tests/AppEntryPointTests.cs` 会直接检查编译产物的 `EntryPoint` 元数据。
4. **本地控制 API 安全边界**：`LocalControlApiServer` 默认关闭，仅绑定 `IPAddress.Loopback`（`127.0.0.1`），并严格校验 `Host` 头（拒绝缺失/空/空白、非回环与 `[::1].evil.com` 等前缀绕过）；禁止改成绑定 `0.0.0.0`。
5. **工作区本地文件提示**：工作区 `config/` 下的本地测试配置增删改以及未跟踪的 `PlcSimulator.App.Conveyor/*.resx` 属于本地现场/环境文件，**提交时不得误暂存或覆盖**。

### 常用命令与当前基线

从 `PlcSimulator` 目录执行：

```powershell
dotnet build PlcSimulator.slnx -c Release --no-incremental
dotnet test PlcSimulator.slnx -c Release --no-build
```

（若从工作区根目录执行，路径加上 `PlcSimulator/` 前缀。）

当前主线基线（21e6037 美术二轮视觉复验精修后）：**17 个项目 0 警告 0 错误，全套单元测试 481/481 通过**（`Core: 140` / `Protocol.Modbus: 32` / `Import: 59` / `Devices: 139` / `Integration: 111`）。

按改动选择配置校验、状态机测试、真实 TCP 冒烟和界面检查。仅修改文档时验证内容、链接和 `git diff --check` 即可。
界面变更需检查输送机、堆垛机 Socket/S7 模式，并保留截图供审阅。

用户实际使用过 `PlcSimulator.App/bin/Release/net10.0-windows/PlcSimulator.App.exe`。
交付前核对运行进程路径及输出版本；只编译 Debug 不会更新 Release。
程序开着导致文件锁定时可以先构建到独立目录；原程序关闭后再更新完整运行文件集合。
不要只替换 EXE 而漏掉 Core、Hosting、协议 DLL、deps 或 runtimeconfig 文件。

2026-09-30 曾因用户打开 9 月 27 日的旧 Release 版本，加载 S7 配置报“未知对接协议 SRM，可用 NTI、CATL”。
原因是运行文件过旧，不能通过把 `SRM` 改成输送机协议绕过。随后更新 Release 并通过配置校验。

## WCS 代码核对入口

WCS 路径：`../WCS_6.6_20260911/WCS_6.6/WCS/WCS 6.6`。
修改设备流程前阅读该目录的 README，核对现有实现；下列位置只作检索入口，历史行号可能变化。

| 模块 | 检索入口 |
|---|---|
| 输送机分组、字段读写、状态解析 | `CWCS.Core.Library/PLCManager/ConveryPLC.cs` |
| 堆垛机指令与状态 | `CWCS.BLL/NTIScBLL.cs` 的 `SendCodeNTI`、`BindScInfoNTI` |
| 堆垛机 S7 读写 | `CWCS.Core.Library/PLCManager/ScPLC.cs`、`PLCHelper.cs` |
| 堆垛机 Socket 三端口 | `CWCS.Core.Library/PLCManager/ScSocket.cs` |
| Web 载货状态映射 | `CWCS.WebBridge/Common/BridgeWebSocketClient.cs` |

现场协议参考：工作区根目录 `NTI堆垛机通讯协议v1.2(1).pdf`。
协议表与项目扩展字段不完全一致，先明确用户要求保持哪一份布局，不要仅凭文档覆盖已有语义。

## 输送机输入与地址约定

- 输入来源曾使用 `wcs_opcitem` 导出。生成器按设备 IP、`objects` 中 DB 标识、`belong`、`field1` 分组；`belong=0` 跳过。
- `userid` 对应设备 IP，`stationno` 对应站台号，`itemname` 对应名称。
- `value/signaltype` 默认按寄存器解释，转换成字节时乘以 2；不要把寄存器下标直接用作字节下标。
- `zonecode`、`arrowdirection`、布局坐标与宽高影响拓扑；`remark` 的提升机标识及 `field5` 影响衔接。
- 完全相同地址区间的成对站台可以共享一个物理状态机；部分重叠必须校验报错。
- 站台号必须唯一，同一台提升机各层的站台号前四位应一致。不要猜测修复导出数据。

### 历史数据修订记录

以下迁自原 README，反映当时的数据快照和已报告结果，不表示最新导出文件一定相同。

2026-09-25 记录：

| 重复站台号 | 原字节偏移 | 当时发现的问题 |
|---|---|---|
| `10022` | 120、1140 | 一行属于 `1002-1`，另一行属于独立设备 `1019-1`；编号冲突导致错误归组 |
| `10531` | 3180、3480 | 一行属于 `1053-1`，另一行属于 `1058-1`；与 `10582` 的层归组被拆开 |

WCS 按 `StationNo` 使用 `Find` 查找时只返回第一个匹配项，后续同号数据不会正确参与解析。
模拟器按站台号建图时也会出现虚假近路或断路。
历史上 `1001 → 1017` 被错误推成三跳，`1056 → 1017` 走不通。
当时重新导出后使用 `10021/10022`、`10531/10532`、`10581/10582`，报告前一路径恢复五跳、后一路径恢复通行。
涉及文件曾包括 `expdata_202609251702.csv`、`config/simulator.production.json`；应重新检查当前文件，不沿用旧快照结论。

## 输送机握手与清空

### 原流程说明中的项目例子与差异

`docs/输送机移动过程-逻辑说明.md` 的通用流程与诊断说明已合并到 README；原入口仅保留跳转。
其中下列项目数据与对外部系统的解释迁入本文件，作为历史参考，不作为通用默认值：

| 原路线站台 | x | 显示名称 | 备注 |
|---|---|---|---|
| `1001` | 30 | `1001` | 异常口、任务起点 |
| `10021` | 29 | `1002-1` | 提升机、过路站 |
| `1004` | 28 | `1004` | 过路站 |
| `1010` | 27 | `1010` | 过路站 |
| `1015` | 26 | `1015` | 过路站 |
| `1017` | 25 | `1017` | 扫码、任务终点 |

原例同属一个 `zonecode`，方向为 3，逐跳路线为 `1001→10021→1004→1010→1015→1017`。
按每跳动作 3000 ms、在途 1000 ms 计，五跳理想预算约 20 秒；这是旧配置例子，不是实时验证结果。
原文把全程预算再加一次 WCS 轮询作为完成时间，这不能证明全程业务闭环：源码中起点送达下一站就置完成握手，中间货物仍会继续推进。
向提升机发车前会检查其下一站能否接收；终点随货 `from` 表示上一跳 `1015`，不是初始站 `1001`。

原文还记录 WCS 使用 `itemname` 作节点键、模拟器使用 `stationno`，旧数据有 33 行提升机名称与站台编号不一致。
该数量和外部行为是历史快照，未经本次重新验证；再次分析直达或缺路问题时应分别核对当前两侧建图及输入数据。
模拟器的方向对照建议只作用于配置或配置生成输入，不表示已修改 WCS 数据库。

- 载货位和任务字段是不同的概念，不能仅凭“任务号为零”推断货物已清除。
- 客户端显式写零任务号才触发对应清空操作；站台自行离站清零不能误判为外部清空。
- 清空需要同步取消状态机任务、在途缓存、完成握手，不能只写零寄存器。
- 通信线程向引擎投递清空；若后续已有新任务，排队的旧清空不能删除新任务。
- 人工清空支持移动中与作业中；已送达下游的货物不应被源站台清空连带删除。
- 路径诊断证明的是模拟器拓扑及可达性，不证明 WCS 已生成任务、MES 已应答或真实设备已完成业务。

## WCS 侧历史问题记录

以下四项原 README 标注为 2026-09-23 已由用户修复。迁移时没有重新验证当前 WCS 的每个分支，不能把它们当作仍存在的缺陷。
再次出现相同症状时先核对当前代码、配置和报文，再决定修改位置。

### 1. WebSocket 载货语义反向

2026-09-22 定位记录：

- `ConveryPLC` 将状态解析为 `checkinfo=1` 无货、`checkinfo=2` 有货。
- 桌面显示以 `1` 为空闲、`2` 为载货。
- 当时 WebSocket 推送把 `checkinfo == 2` 映射成 `unloaded`，其余映射成 `cargo`，与前两者相反。
- 影响是桌面正常而 Web 显示载货反向。模拟器载货位不应为迁就此缺陷而反向编码。

### 2. Fault 位判定反向

站台字节 28～29 是状态位域，历史核对定义如下：

| 位 | 含义 |
|---|---|
| X8 | 0 有货、1 无货 |
| X9 | 1 自动、0 手动 |
| X10 | 1 有故障、0 无故障 |
| X11～X14 | 正转、反转、上升、下降；模拟器当前不产生这些方向位 |

无货、自动、无故障对应状态字 `0x0300`。
当时 WCS 以 X10=0 判为有故障，造成正常与故障反向。
原文个别段落把正常待机状态写成 0，和无货自动位定义不一致；迁移后以明确位定义为准，不保留该错误作为维护规则。

### 3. 单字段写与整块写字节序不一致

2026-09-21 定位记录：目标站台 `5555`（`0x15B3`）写入后读成 `45845`（`0xB315`）。
当时整块写对偏移不小于 6 的字段做字节交换，单字段写直接输出大端字节，两条路径口径不同。
涉及目标站台 @6、心跳 @8、条码 @12～27；任务号 @0、货物类型 @2、来源站台 @4 未受该区间规则影响。
心跳写入 2 若错成 `0x0200` 会破坏握手。

2026-09-23 的原记录称用户修正交换规则，模拟器写入策略按单字段口径恢复恒等。
但条码、整块写与不同协议可能各有处理，不应把该历史结论扩大为“所有字段与所有协议永久不交换”。
2026-09-29 的源码核对显示 Modbus 条码写对 16 个 ASCII 字节两两交换，如 `31 32 33 34 → 32 31 34 33`；S7 原样。
改动字节序前分开核对读、整块写、单字段写、条码和协议分支，并以实际配置与报文验证。

### 4. 站台数据解析少乘以 2

2026-09-21 的旧代码片段：

```csharp
Array.Copy(byt, si.value - startValue, bytetemp, 0, si.length);
```

寄存器差被用作字节下标，缺少乘以 2，导致站台数据错位并呈现正常/故障交替。
历史报文读取寄存器 `[30,19260)`，输入 `value` 为 30～19230，是当时判断单位的证据；该范围不作为其他配置默认值。
2026-09-23 原记录称用户已按标准寄存器语义修正。重新出现交替状态时核对当前解析、读取起点和地址单位。

## 堆垛机数据与通信约定

输入来源曾使用 `wcs_equipmentinfo`。`NTIScBLL` 初始化映射：

| 输入字段 | 设备语义 |
|---|---|
| `equipmentnum`、`field3` | 设备编号、名称 |
| `RIPADDR`、`rport` | 连接 IP、端口 |
| `field2`、`forktype` | 分组、货叉配置 |
| `rdbaddr/rdblength` | 读取 DB 编号、字节数 |
| `wdbaddr/wdblength` | 写入 DB 编号、字节数 |
| `stationpoint` | `站台,动作点;` 映射 |
| `pickstation/putstation` | 取放站台列表 |
| `field4` | 近远端站台原值 |
| `field5` | 货叉/近远端宽度、近端和远端避让站台原值 |

Socket 版本同一设备曾以 2000/4000/6000 三行表示，应合并为一台设备。
原示例 SC01 的动作点包含 `1271→2`、`1273→3`、`1073→4`、`1075→5`；这些是项目示例，不作为通用默认值。
同一批设备使用相同回环 IP 和相同端口会冲突，模拟器生成器可分配独立回环 IP；WCS 连接地址也需对应。

### Socket 布局

- 指令口 2000 接收 26 字节，不回写；状态口 4000、报警口 6000 每次由 `0xFF` 轮询驱动。
- 指令前两字节为前导，后续为 23 字节业务负载及末尾对齐字节。
- 现有模拟器状态帧默认 74、报警 100 字节。状态解析主要字段到偏移 22；实际需求应由当前协议与客户端读取长度确认。
- 状态帧任务号 @2/@4、功能报告 @6、工作模式 @7、货叉 @8、动作点 @10。
- 取货报告 113→121，放货 129→137，功能码 0 清除；自动就绪位在动作期间保持原状态机约定。

### S7 适配与联调注意事项

2026-09-30 核对并实现：

- 通信采用 ISO-on-TCP / S7comm，默认 102；WCS 的 `SiemensS7Net` 使用 S1500、Slot=1。
- DB 字节读写原样传输，复用 Socket 版本的字段解释和状态机，不新增业务字节交换。
- PDF 第 24～27 页给出 DB60 指令、DB61 状态、DB70 报警，默认以这些编号建立可配置映射。
- PDF 描述四字节指令编号，项目实现拆成两个货叉的两字节任务号；消防和预留字段也有扩展差异。适配保持项目已有语义。
- `commandPayloadOffset=2` 对应完整 26 字节块；直接写 23 字节负载时配置为 0，不能混用。
- 原 WCS NTI 代码准备 23 字节负载，Socket 分支外包两字节前导；S7 读写底层已有支持。
- 当时 `NTIScBLL.SendCodeNTI` 选择分支只有 Modbus/Socket，没有 S7。仅加载 S7 模拟器不会自动让 WCS 改用 S7 下发。联调前重新核对当前分支及配置。
- PDF 完整报警表长于现有模拟器 100 字节，不能宣称支持全文所有报警项。
- 分段写必须收齐 23 字节负载才执行；多客户端不得交错写同一设备指令块。
- 曾用工作区 HslCommunication 的 S1500/Slot=1 客户端验证两种布局的取货→放货→清除与报警读取。此为通信和模拟状态验证，不是实际 WCS 调度或现场设备验证。

## PRD v1.0 主线模块索引（`0b9a1ef`）

| 需求 | 模块/入口 | 说明 |
|---|---|---|
| `REQ-P0-01` | `PlcSimulator.App.Shared/FrameLogView.cs` | 虚拟列表、多维组合过滤、RX/TX 分色、暂停捕获、Hex+ASCII 与协议树状解码、复制与 CSV 导出 |
| `REQ-P0-02` | `PlcSimulator.App.Conveyor/StationStateView.cs` | KPI 胶囊条、筛选芯片、多选右键批量操控、富信息上货、一键全部复位、极矮高度安全滚动 |
| `REQ-P0-03` | `PlcSimulator.App/MainForm.cs`、`Program.cs` | 会话总览运维指标、右键快捷操作、`.json/.csv/.xlsx` 拖拽加载、显式 `[STAThread]` 入口 |
| `REQ-P0-04` | `PlcSimulator.App/Views/ConfigImportView.cs`、`PlcSimulator.Import/ImportPreviewAnalyzer.cs` | 三卡片重构、选文件自动只读预检（总行数/设备站台数/跳过原因/不可绑定 IP） |
| `REQ-P0-05` | `PlcSimulator.App.Shared/FaultInjectionView.cs`、`PlcSimulator.Core/Faults/ConfiguredFaultInjector.cs` | 全协议热生效规则引擎、模板、命中计数与原子写回 JSON `faultInjection` 节点 |
| `REQ-P0-06` | `PlcSimulator.App.Srm/SrmStateView.cs`、`SrmMachine.cs` | 搜索栏与状态芯片筛选、火警拦截指令并取消等待交接、报警位图注入 |
| `REQ-P1-01` | `PlcSimulator.App.Conveyor/Topology/TopologyMapView.cs` | 原生 GDI+ 2D 产线拓扑画布、缩放/分区/邻居定位/右键上货与路径诊断高亮联动 |
| `REQ-P1-02` | `PlcSimulator.Core/Timing/SimulationTiming.cs`、`SimulatorWindowBase.cs` | 运行时 `0.5x~20x` 时间倍率、暂停/单步 Tick、内存延时热调（`MaxDelayMs = 600_000`） |
| `REQ-P1-03` | `ConveyorSelfTestView.cs`、`SrmSelfTestView.cs` | 内置模拟 WCS 发单面板、可选自动上货/握手清零、堆垛机 Pick→Put 循环与活动循环单步锁 |
| `REQ-P1-04` | `ConnectionsView.cs`、`EventTimelineView.cs` | 监听端点与在线客户端监视、单条踢断/全断（区分 `manualKick`）、统一事件时间线与跳转报文 |
| `REQ-P2-01` | `PlcSimulator.App/Workbench/WorkbenchForm.cs`、`WorkbenchDrawerControl.cs` | 轻量单工作台、导航树、左右分屏对照、弹出独立窗口、底部全局抽屉与三主题切换（`Dispose` 幂等解绑 `UiTheme.Changed`） |
| `REQ-P2-02` | `ScenarioRunner.cs`、`ScenarioRunnerForm.cs`、`LocalControlApiServer.cs` | JSON 测试剧本引擎（含空/null 入口校验、双击原地编辑、`assertStation`/`faultToggle` 增强）与默认关闭的 `127.0.0.1` 5 端点 HTTP 控制 API |
| `SQL-SAFE` | `PlcSimulator.Import/PlcIpUpdateSqlGenerator.cs` | 自动生成 `<配置名>.update-plc-ip.sql`（含回滚注释块），支持链式/互换 IP 重叠 `-- [冲突]` 警示、堆垛机 `equipmentnum` 限定与输送机同原 IP 拆分默认注释化 |
| `OUT-PATH` | `PlcSimulator.App/ConfigOutputPaths.cs` | 统一默认配置输出目录（`DefaultConfigDirectory`）及回环 SQL 同目录推导 |
| `UI-ICONS` | `PlcSimulator.App.Shared/UiIcons.cs`、`UiTheme.cs` | 零依赖轻量 GDI+ 品牌图标与 16×16 单色矢量工具栏图标缓存工厂，三套主题禁用态/暗色原生滚动条/`ComboBox`/复选框自绘与 DPI `Scale()` |
| `FRAME-BIZ` | `PlcSimulator.Core/Frames/FrameInspector.cs`、`SimulatorHost.cs`、`FrameLogView.cs` | 基于 `FieldCodec` + `ProtocolDefinition` 的 S7 DB（含输送机读/写 DB 与堆垛机 DB60/61/70）与 Modbus 寄存器业务字段级解码及位语义展开（严格遵守 `App.Shared` 不引用 `Devices`） |

## 证据边界与维护提醒

明确区分配置校验、模拟拓扑、TCP 通信、模拟状态机、外部任务生成与真实业务完成。
不要把单元测试通过、端口可达或模拟器报告完成写成 WCS/MES/现场闭环已经成功。
历史数据和修复记录变化后在本文件更新状态与证据，不在 README 重建项目排查记录。
