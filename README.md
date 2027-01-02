# PLC 模拟器

用于在本机模拟输送机与堆垛机的通信和动作流程。支持配置加载、设备状态监视、人工操作、报文日志和自动化测试。

## 环境与构建

需要 .NET 10 SDK；图形调试台需要 Windows。
以下命令从包含 `PlcSimulator` 的工作区根目录执行：

```powershell
dotnet build PlcSimulator/PlcSimulator.slnx -c Release --no-incremental
dotnet test PlcSimulator/PlcSimulator.slnx -c Release --no-build
```

图形程序位于 `PlcSimulator/PlcSimulator.App/bin/Release/net10.0-windows/PlcSimulator.App.exe`。
解决方案共包含 **17 个项目**（12 个产品项目保持 **0 条第三方 NuGet 依赖** + 5 个测试项目）。

## 启动与配置加载

1. 打开图形程序，点击“打开配置…”，或直接将 `.json` / `.csv` / `.xlsx` 拖入主窗口。
2. 主窗口“会话总览”实时展示配置、组成、运行状态、监听端点、活跃连接数、报文速率（msg/s）、设备联动状态与文件路径，支持双击/回车打开独立窗口、右键快捷启停/重载/打开目录/复制监听地址。
3. 点击窗口中的“启动”，或使用主窗口的“全部启动”。
4. 停止服务使用“停止”或“全部停止”。关闭子窗口不会停止该配置的服务；关闭主窗口会停止全部服务。
5. 点击主窗口“工作台模式”可切换至原生 WinForms 轻量单工作台（`WorkbenchForm`），支持左侧可折叠导航树、左右分屏对照、弹出独立窗口、底部可折叠抽屉（“全局实时流水”与“全局事件时间线”）及三套外观主题（经典蓝 / 浅色绿 / 深色值守）。

可以同时加载多份配置，每份配置独立运行。建议输送机与堆垛机使用不同的配置文件，便于分别查看设备与报文。

主窗口右上角的“帮助”可打开离线帮助中心，支持搜索。设备窗口、配置生成、工作台和协议管理中按 `F1`
可直达帮助中心。首次使用可选“帮助 → 加载上手示例”，再按“快速上手”章节手动启动和停止；
该示例只监听 `127.0.0.1:15020`。

### 运行时仿真时钟与延时热调

设备窗口工具栏内置 `SimulationTimingController` 控制，全部热生效且不断开在线 TCP/S7/Socket 连接：

- **时间倍率**：支持 `0.5x`、`1x`、`2x`、`5x`、`极速`（20x）。
- **暂停 / 继续 与 单步 Tick**：暂停状态机推演时协议连接保持在线，仍可执行人工注入操作；暂停后可通过“单步 Tick”精确推进 1 个评估周期。
- **延时热调…**：仅在内存中临时覆写动作、传输、行走与抖动延时（上限 `600000 ms`，不修改原 JSON 配置文件），工具栏会提示当前启用覆写项数。

### 在线连接监视器、事件时间线与报文检视器

所有设备窗口均在末尾固定提供三个公共观测页签：

- **在线连接（`ConnectionsView`）**：上半区展示监听端点与活跃连接数，下半区展示在线客户端连接时长、收发字节/帧数与最近活动时间；支持单条精确踢断（“踢断选中连接”/右键）与“断开全部连接”（记入时间线为「管理员手动踢断」）。
- **事件时间线（`EventTimelineView`）**：汇总状态流转、堆垛机↔输送机交接、握手超时、故障规则命中、客户端连入/断开与系统启停/倍率事件；支持分类芯片、级别、设备与关键词筛选，双击事件行或点击“定位到报文”可跳转至“报文日志”对应时间戳（必要时自动放宽筛选）。
- **报文日志（`FrameLogView`）**：支持按设备、方向（`RX →` / `TX ←` 分色）、全协议“仅看写入”、“仅看异常/故障”与关键词防抖搜索组合筛选；支持“暂停捕获”冻结列表与选中行；下分屏详情区左侧提供完整 Hex + ASCII 转储，右侧提供协议字段树状解码，支持一键复制完整 Hex / Hex+ASCII / 摘要及导出当前筛选结果为 CSV。

命令行也可以校验和运行配置：

```powershell
dotnet run --project PlcSimulator/PlcSimulator.Cli -- check PlcSimulator/config/simulator.json
dotnet run --project PlcSimulator/PlcSimulator.Cli -- serve --config PlcSimulator/config/simulator.json --log-frames
```

`check` 只校验配置，不启动通信。`serve` 启动通信与状态机。
`--log-frames` 显示收发报文，`--log-file <路径>` 保存日志。
同一监听端点不能同时被图形程序与命令行程序占用。

## 配置生成

主窗口点击“配置生成…”（`ConfigImportView`），界面按三张独立卡片组织参数：**1. 数据源与设备类型**、**2. 通信与地址映射**、**3. 仿真时序参数**。
选定 CSV 或 `.xlsx` 输入文件后，会自动调用只读预检服务（`ImportPreviewAnalyzer`）展示总行数、预计设备/站台数、跳过原因、推荐设备类型以及本机不可绑定 IP 警告，与命令行 `PlcSimulator.Import` 共用同一套解析、生成与校验代码。
读取 Excel 时使用第一个工作表；旧版 `.xls` 需先转换为 `.xlsx` 或 CSV。
配置通过校验后才写入输出文件，生成完成后可以立即加载。默认输出路径位于应用程序所在目录下的 `config` 子目录（例如 `PlcSimulator.App\bin\Release\net10.0-windows\config\simulator.generated.json`），目录不存在时会自动创建；如触发回环 IP 更新 SQL，将保存在同一目录下。

### 输送机

选择“输送机”，设置监听 IP、端口、通讯方式、字段协议、动作延时和输入地址单位。
支持内置 `NTI`、`CATL` 以及任意自定义字段协议，通讯方式支持 Modbus TCP（默认端口 502）与西门子 S7（默认端口 102，支持站台级 DB 映射与设备级 `s7Conveyor` 读/写 DB 配置）。

| 输入列 | 用途 |
|---|---|
| `stationno` | 站台编号，必需 |
| `userid` | 设备 IP，必需；可在生成页覆盖 |
| `value` | 站台地址，必需 |
| `signaltype` | 站台数据长度，必需 |
| `itemname` | 显示名称 |
| `objects`、`belong`、`field1` | 设备分组信息 |
| `locationx/locationy/width/height` | 站台布局 |
| `arrowdirection`、`zonecode`、`remark`、`field5` | 方向、分区与拓扑辅助信息 |

`objects`、`value` 和 `signaltype` 支持逗号分隔的四项和五项配置，也兼容单值。
生成时只用首项 DB 编号分组，并取首项偏移和长度。后续项可以留空，不参与校验。
地址单位默认“寄存器”：字节地址和长度均为首项值乘以 2。选择“字节”时直接使用首项值。
`belong=0` 的行和站台编号为空的行会跳过，并在生成日志中说明。

```powershell
dotnet run --project PlcSimulator/PlcSimulator.Import -- conveyor.csv -o PlcSimulator/config/conveyor.generated.json
```

### 堆垛机

选择“堆垛机”，通讯方式可选 `Socket`、`S7` 或 `Modbus`，对接协议可选内置 `SRM` 或自定义堆垛机协议。设备按编号合并，保留货叉数量、站台动作点和取放站台信息。

| 输入列 | 用途 |
|---|---|
| `equipmentnum` | 设备编号，必需 |
| `RIPADDR` | 设备 IP，必需；可覆盖或分配独立回环 IP |
| `protocoltype` | 原通信类型，必需；支持 NTI Socket/S7 与 SRM |
| `stationpoint` | 动作点映射，必需；格式 `P1,2;P2,3;` |
| `rport` | Socket 通信端口 |
| `forktype` | 货叉配置；`3;3` 为双货叉，`1;1`、`2;2` 为单货叉 |
| `pickstation/putstation` | 取货、放货站台，逗号分隔 |
| `field3/field2` | 显示名称、设备分组 |
| `wdbaddr/rdbaddr` | 原 S7 输入的指令、状态 DB 编号 |
| `wdblength/rdblength` | 原 S7 输入的指令、状态字节数 |
| `field4/field5` | 近远端与避让配置原值 |

Socket 输入的同一设备需包含 2000、4000、6000 三个端口的行，生成后合并成一台设备。
同一设备的名称、IP、货叉或动作点等公共字段不一致时，生成会报错。
不支持的协议行会跳过；没有可生成设备时会报错。

选择 S7 时可设置端口、DB 编号、指令布局及状态和报警长度。
原 S7 输入沿用其指令/状态 DB 和状态长度；报警 DB 使用生成页设置值。
指令布局以页面选择为准，不能用导出的 `wdblength`（写入区长度）推断实际报文的前导字节。
本工作区 WCS 的 `SendCodeNTI` 经 S7 写入的是 23 字节裸负载，应选择“23 字节（负载偏移 0）”；
读取 DB 的状态布局、长度与写入 DB 独立，状态字段仍按原布局解析。
从 Socket 输入生成 S7 时使用生成页填写的 DB 映射。

勾选“每台使用独立回环 IP”后，可填写“起始回环 IP”（默认 `127.0.0.1`）。
例如从 `127.0.0.20` 开始，两台设备依次分配 `127.0.0.20`、`127.0.0.21`。
按导出文件中设备首次出现的顺序分配，跨末段边界会自动进位：`127.0.0.255` 的下一个地址为 `127.0.1.0`。
只允许完整的 `127.x.x.x` IPv4 地址，分配结果超出回环范围时会报错。
关闭此选项后使用输入 IP 或填写的 IP 覆盖值。通信客户端需连接生成配置中的地址。

```powershell
dotnet run --project PlcSimulator/PlcSimulator.Import -- stacker.csv --device-kind srm --transport Socket --loopback-ips -o PlcSimulator/config/stacker.socket.json
dotnet run --project PlcSimulator/PlcSimulator.Import -- stacker.csv --device-kind srm --transport S7 --loopback-ips --loopback-start-ip 127.0.0.20 --command-db 60 --status-db 61 --alarm-db 70 -o PlcSimulator/config/stacker.s7.json
```

公共选项：`--ip`、`--port`、`--delay`、`--jitter`、`--protocol-dir`、`--no-embed-protocol`。
输送机选项：`--conveyor-transport Modbus|S7`（或 `--transport Modbus|S7`）、`--protocol-type`、`--read-db`、`--write-db`、`--value-is-byte`、`--value-is-register`（站台级 S7 固定使用字节地址）。
堆垛机选项：`--transport Socket|S7|Modbus`、`--srm-protocol`、`--travel-delay`、`--status-length`、`--alarm-length`、`--command-payload-offset 0|2`。
完整选项使用 `dotnet run --project PlcSimulator/PlcSimulator.Import -- --help` 查看。

### 输送机 S7 配置

生成页选择“输送机 → S7”，地址单位自动切换为字节。独立导入程序使用：

```powershell
PlcSimulator.Import.exe conveyor.csv --device-kind conveyor --transport S7 --port 102 -o conveyor.s7.json
```

输入仍为点位表导出，其中三列均包含四个逗号分隔整数，CSV 中须用双引号包住这些值：

| 列 | 第 1 组 | 第 2 组 | 第 3 组 | 第 4 组 |
|---|---|---|---|---|
| `objects` | 读取 DB | 写入 DB | 扫码 DB | 报警 DB |
| `value` | 读取字节偏移 | 写入字节偏移 | 扫码字节偏移 | 报警字节偏移 |
| `signaltype` | 读取长度 | 写入长度 | 扫码长度 | 报警长度 |

S7 中 `value`、`signaltype` 按字节使用，不乘 2；NTI 条码按原始 ASCII 字节传输。同一 IP 的多个 DB 使用一个 S7 监听端点。
读写 DB 可以不同，也可在同一 DB 中共享对应站台地址。整块写入只更新指令字段，保留自动、故障、载货状态。

示例见 `examples/conveyor.s7.json`。手工配置时，设备设置 `protocol: "S7"` 和 `s7.port`；
每个站台配置 `s7.read`、`s7.write` 的 DB 编号及字节偏移，以及 `s7.writeLength`。
`station.byteOffset` 是内部数据区地址，同一 PLC 不同 DB 的站台应使用不同内部区间；完全相同映射的镜像站台可共用。
点位监视显示读取区的 DB 地址；命令行 `check` 同时列出读取与写入映射。

站台的人工操作、任务搬运、完成握手、WCS 写零清空及堆垛机交接复用原有状态机。
CATL S7 在写入区偏移 2 写入命令字 1 才执行，上报回执后写命令字 0 清除回执。
报警区按配置提供只读零位图；独立扫码 DB 尚未模拟，站台条码通过读写区传输。

## 输送机模拟

输送机窗口提供**点位监视**、**流程状态机**、**产线拓扑**、**路径诊断**、**故障注入**、**模拟 WCS 自测**以及公共的**在线连接**、**事件时间线**、**报文日志**。

- **流程状态机（`StationStateView`）**：顶部提供 KPI 摘要胶囊条（连接数、有货、阻塞、手动、故障；点击故障胶囊直达“故障注入”）与快捷筛选芯片，支持 Ctrl/Shift 多选右键批量操控（批量打手动/恢复自动/清空/复位、富信息上货“上货（带托盘信息）…”）及“一键全部复位”。
- **产线拓扑（`TopologyMapView`）**：原生 GDI+ 双缓冲 2D 画布，支持按设备筛选、“适应全图”/`100%` 缩放、“显示分区背景”、“详情栏”折叠、双击上下游邻居定位、右键快捷操作（快捷有货/富信息上货/清空/打手动/复位），并与“路径诊断”高亮叠加联动。
- **模拟 WCS 自测（`ConveyorSelfTestView`）**：按当前设备协议写入指令区触发逐站搬运，可选“起点无货时自动先上货”与“自动应答完成握手清零”（取消勾选可观察 `Done` 态停留），实时追踪发单记录流转。

### 执行层与状态

| 层 | 职责 |
|---|---|
| 协议服务 | 收发报文、读写数据区，不直接推进搬运 |
| `DeviceRegisterSpace` | 保存通信字节，使用锁保护数据区读写 |
| `SimulationEngine` | 默认以 50 ms tick 在单一执行循环中推进状态机，执行排队的界面操作 |
| `ConveyorStationMachine` | 接单、动作、检查下游、搬运、完成握手及清空 |

通信写入先落到数据区，状态机在后续 tick 读取。界面的手动、清空和复位操作经引擎队列执行，避免与搬运推进并发修改状态。

| 状态 | 含义 | 能否接收上游托盘 |
|---|---|---|
| `Idle` | 空闲 | 自动模式下可以 |
| `Loaded` | 本站有货待命 | 不可以，已有货物不能被覆盖 |
| `Executing` | 本站动作中 | 不可以 |
| `WaitingDownstream` | 发车前等待下游 | 不可以 |
| `Transferring` | 已离站、正在前往下一站 | 不可以，本站仍有正在执行的搬运 |
| `Done` | 本次任务完成，等待清零握手 | 不可以 |
| `Fault` | 故障 | 当前接收判定未将它列为占用，自动模式下仍可接收 |

“正在作业”和“被占用”不是同一概念。`Loaded` 可以受理客户端给本站的新任务，但不能接收上游另一托盘。
当前故障态不作为收货的强制阻断条件；路径诊断会提示这一实现行为，不应假设故障站台一定拦住上游托盘。

### 一次搬运的过程

```mermaid
flowchart TD
    A[空闲或有货待命] -->|接收有效任务| B[本站动作，货物仍在站上]
    B --> C{下一站可接收吗}
    C -->|否| D[留在本站等待下游]
    D --> C
    C -->|是| E[清除本站任务字段，进入在途]
    E --> F{在途时间满足且目标可接收吗}
    F -->|否| E
    F -->|是| G[送达下一站，写入随货信息]
    G --> H[中转货继续寻路；本次任务站进行完成握手]
```

1. **接单**：`Idle/Loaded` 在自动模式下读取非零 `tasknum`。每个任务只采样一次动作抖动，不会每个 tick 改变延时。
   任务号可复用；随货带到终点的任务号会被识别为已有货物信息，避免反复触发搬运。
2. **动作**：进入 `Executing`，货物仍在本站。有效动作时间达到 `actionDelayMs + 抖动` 后解析下一站。
3. **检查目标**：目标就是本站时不搬运，货物留站并进行完成握手。
   目标不在配置范围时，保留任务与货物信息，回到有货待命，不置完成心跳。
   客户端修正目标后可重新执行，不必更换任务号。
4. **检查下游**：下一站收不下时进入 `WaitingDownstream`，托盘和任务字段留在本站，每个 tick 重试。
5. **离站**：真正发车时清除本站的任务号、货物类型、来源、目标、条码，进入 `Transferring`。
   搬运信息保留在状态机缓存中；此时本站与下一站均可显示无货。
6. **送达**：达到 `transferDelayMs` 后再次检查目标是否可接收，再将完整随货信息写入目标站台。
   途中目标变忙时保持在途等待，不丢弃货物，也不覆盖目标已有信息。
7. **收尾**：中转站转发后直接回空闲，不置完成心跳。客户端直接下发任务的站台送达下一站后进入 `Done`，等待清零握手。
   清零完成后，货已离站则回 `Idle`；货仍留在本站则回 `Loaded`。
   `clearTimeoutMs` 触发等待超时事件，但不会自动清除任务或改变状态。

完成握手使用 `simulation.heartbeat` 设置的值；NTI 使用 `heartbeat` 字段，CATL 使用 `ack`。
**起点完成握手表示本次投送到下一站完成，不等于货物已到最终目标。** 中间站台仍可能继续动作或等待下游。

### 逐站寻路与提升机

下一站由 `ResolveDestination` 决定：存在可达拓扑时，使用 BFS 查找最短路径，取路径上的下一站；中间站台继续使用同一个最终目标寻路。
没有拓扑或找不到路径时，当前实现回退为按最终目标直接投送。因此，启动服务前应先校验路线，不能把“最终收到货物”当成中间路线正确的证据。

建图规则：

- 以 `stationno` 作为节点标识，`itemname` 仅用于显示。
- 同 `zonecode` 内，沿配置方向且按坐标、宽高判断为相邻的站台建立有向连接。
- 方向值为 `1=上、2=下、3=左、4=右`；允许配置多个方向，例如 `1,3`。
- `arrowdirection=0` 或 `field5=1` 的站台不参与输送拓扑。
- `remark=提升机` 的站台按站台号前四位归组，整组折叠为一个拓扑节点。
- 建图使用全部站台，包括别名站台；共享数据区的站台在运行时使用同一个物理状态机。

提升机作为中转站时，发车前多检查一站：提升机下一站收不下，托盘留在提升机前的站台等待。
若提升机自身就是最终目标，则允许货物留在该站。

| 等待类型 | 发生时机 | 货物位置 | 任务信息 | 恢复条件 |
|---|---|---|---|---|
| `WaitingDownstream` | 发车前发现下游不可接收 | 本站 | 数据区原样保留 | 下游可接收 |
| 在途等待 | 已离站，途中目标变忙 | 在途缓存，两站显示无货 | 搬运缓存保留 | 目标可接收 |

### 随货信息与时间

任务号、货物类型、条码和最终目标随货逐站传递。来源站台每跳更新为刚交付货物的站台，终点看到的来源是上一跳，不一定是任务起点。
中转货物使用缓存中的搬运信息继续执行，不把读取布局中的数据当成新的写入指令解析。
不同协议的读写字段偏移可能不同，例如 CATL 的目标字段读偏移为 36、写偏移为 4；使用缓存可避免串用布局。
条码按相同的输出编码读出、再写入下一站，不会每转发一站就翻转一次。

| 参数 | 含义 |
|---|---|
| `simulation.actionDelayMs` | 本站动作时间 |
| `simulation.transferDelayMs` | 离站到下一站的在途时间 |
| `simulation.jitterMs` | 每次动作采样的正负抖动范围 |
| `simulation.clearTimeoutMs` | 等待完成握手清零的告警时间，0 表示不启用 |

生成输送机配置时，界面的“动作延时 (ms)”写入各站台的 `simulation.actionDelayMs`，
“抖动 (ms)”写入 `simulation.jitterMs`。单位均为毫秒，1000 ms 等于 1 秒。
动作延时表示托盘在本站执行动作的模拟耗时；动作结束且满足转移条件后，才进入去往下一站的在途阶段。
每次本站动作开始时，从 `[-jitterMs, +jitterMs]` 中随机取一个整数，与动作延时相加，结果最低为 0。
抖动是随机增减范围，不是固定追加的等待时间，也不作用于站间在途时间。

例如动作延时为 3000 ms、抖动为 200 ms，本站动作耗时为 2800～3200 ms。
之后站间在途时间另算，由 `simulation.transferDelayMs` 设置，当前默认 1000 ms；
生成配置界面的“行走延时”仅用于堆垛机，不设置输送机的在途时间。
若希望动作时间固定以便调试，将抖动设为 0。

例如配置一条模拟路线 `9001 → 9002 → 9003 → 9004`，每站动作 3000 ms、在途 1000 ms、抖动为 0：

| 阶段 | 理想累计计时预算 |
|---|---|
| 9001 送达 9002 | 约 4 秒；9001 可进入完成握手 |
| 9002 送达 9003 | 约 8 秒 |
| 9003 送达 9004 | 约 12 秒；9004 留货等待下一任务 |

这是无堵塞、全自动下的参数预算。实际推进受 tick 调度、手动冻结、下游等待等影响，不保证精确到达时刻。
引擎通过 `Tick(delta)` 推进计时，测试可使用 `AdvanceOneTick()`；固定输入、相同 tick 序列与相同随机种子便于重放。
正常启动不会自动固定每个状态机的随机种子。

### 状态显示、手动、清空与复位

NTI 状态位中，X8 为装载状态（0 有货、1 无货），X9 为自动模式，X10 为故障。
`Loaded/Executing/WaitingDownstream` 显示有货；`Transferring/Done` 显示无货，不能只凭载货位判断本站是否仍被任务占用。
CATL 使用对应的单字节状态字段，字段编码由其协议模板决定。

手动模式冻结当前机械动作，也阻止接收上游货物。恢复自动后继续剩余动作时间，暂停时长不计入有效动作时间。
手动不冻结 `Done` 的清零握手，通信仍可正常处理。

人工“有货/清空”与手动模式是两类操作：注入有货只适用于可注入的空闲状态；作业中不能再注入新货。
**清空支持动作中、等下站和移动中**，会取消本站当前搬运并清除任务、握手与在途缓存；已经送达其他站台的托盘不受影响。
通信客户端显式写零任务号也会同步清空本站任务并复位状态机；站台正常离站时自行清零不触发这一外部清空操作。
“复位”按配置初值重建站台状态，和只清除当前货物不同。

### 路线校验与路径诊断

路径诊断与运行使用同一套 `StationTopology` 建图规则，并使用共同的占用、手动和可接收判定。
诊断只读，不下发任务、不修改数据区；可以在启动前反复校验，也可以在运行中查看状态快照。

**图形入口**：在输送机窗口打开“路径诊断”，填写起点与目标站台号，按回车或点击“诊断”。
图形报告包含当前沿途状态，用于查看托盘可能在哪一站等待；快照之后设备状态仍可能变化。
服务未启动时，界面取配置初始状态进行推演，不表示设备已经实际运行。

**命令行入口**：普通 `path` 显示结论，`--detail` 展开过程。命令行读取配置进行离线诊断，不包含运行中的实时状态。

```powershell
dotnet run --project PlcSimulator/PlcSimulator.Cli -- path PlcSimulator/config/conveyor.generated.json 9001 9004
dotnet run --project PlcSimulator/PlcSimulator.Cli -- path PlcSimulator/config/conveyor.generated.json 9001 9004 --detail
```

站台号需替换为实际配置中的编号。详细报告包含以下内容：

| 内容 | 用途 |
|---|---|
| 结论与路线 | 起终点是否存在、是否参与拓扑、是否同属一个节点、是否可达 |
| 时间预算 | 各跳动作与在途时间累计，按 tick 向上取整，并给出抖动区间 |
| 候选邻居 | 每跳选择了哪个邻居，其他候选为什么未选中 |
| 实时推演 | 图形界面中标出忙、占用或手动导致的潜在等待点 |
| 方向对照 | 放开方向约束后寻找参考路径，并列出缺少或可能配置错误的方向 |

方向对照不会自动修改配置。它仍使用相同的建图算法，只将参与建图站台的方向放开为四向可达。
参考路线优先选择需要补方向的断点最少的路线，使用 0-1 BFS：原规则可走的边代价为 0，需要补方向的边为 1。
该路线不一定是跳数最少的路线。

例如 `9002 → 9003` 的几何关系是向左，而 9002 只配置方向 `2`，报告可能指出应补方向 `3`。
同时会对照“配置了却没有邻居的方向”与“存在邻居却没有配置的方向”，帮助排查写反。
应核对并修改模拟器配置或用于生成配置的输入文件，再重新加载并校验。
放开方向后仍走不通时，应检查分区、坐标、宽高、拓扑排除项和提升机归组。

| 现象 | 优先查看 |
|---|---|
| 直接到终点，没经过中间站 | 是否无拓扑或拓扑不可达，导致运行回退为直接投送 |
| 某一跳断开 | 方向对照中的第一处断裂与所需方向 |
| 走出意外近路 | 候选邻居、提升机归组是否错误地合并设备 |
| 到某站后不再移动 | 实时状态中的下游占用、手动及提升机下一站 |
| 站台号查不到 | 站台是否存在，是否因方向 0 或 `field5=1` 被排除 |
| 耗时偏长 | 各站延时、抖动、等待时间和完成握手状态 |

路线校验只证明当前模拟器配置的拓扑和状态推演，不证明外部任务已创建，也不保证真实设备完成搬运。
流程实现参见 [ConveyorStationMachine.cs](PlcSimulator.Devices/Stations/ConveyorStationMachine.cs)、
[SimulationEngine.cs](PlcSimulator.Devices/SimulationEngine.cs)、[StationTopology.cs](PlcSimulator.Devices/Topology/StationTopology.cs)
及 [PathDiagnostics.cs](PlcSimulator.Devices/Topology/PathDiagnostics.cs)。
相关测试包括 `CargoTransferTests`、`HopByHopTransferTests`、`ManualModeTests`、`PathDiagnosticsTests`。

## 堆垛机模拟

堆垛机窗口提供**堆垛机面板**、**点位监视**、**报警注入**、**故障注入**、**模拟 WCS 自测**以及公共的**在线连接**、**事件时间线**、**报文日志**。
- **堆垛机面板（`SrmStateView`）**：显示设备状态、工作模式、当前位置、货叉状态、任务号与最近事件，提供搜索栏与状态筛选芯片（全部/作业中/空闲/手动/火警或故障）以及手动、火警与复位按钮；处于火警状态时拒绝新动作指令并取消等待中的交接。
- **报警注入（`SrmAlarmInjectionView`）**：支持勾选预置报警项或按字节偏移/位索引置位报警位图，同步至 S7 / Socket / Modbus 报警区，双击清除单条或一键清空。
- **模拟 WCS 自测（`SrmSelfTestView`）**：支持单步可视化指令（取货/放货/移动/盘点/清除）与“一键取放循环（Pick → Put）”（可选放货后自动清除归零），活动循环运行期间自动锁定同设备单步按钮。
支持取货、放货、移动、盘点、双货叉及火警避让模拟；行走时间和动作时间分别由 `srm.travelDelayMs`、`srm.actionDelayMs` 设置。

### 生成配置时的延时参数

单位均为毫秒，1000 ms 等于 1 秒。生成器将这些参数写入每台堆垛机的 `srm` 配置。

| 界面参数 | 配置项 | 含义 |
|---|---|---|
| 行走延时 (ms) | `srm.travelDelayMs` | 行走、定位的模拟耗时 |
| 动作延时 (ms) | `srm.actionDelayMs` | 取货、放货、盘点的模拟动作耗时；这些任务还需加上行走延时 |
| 抖动 (ms) | `srm.jitterMs` | 每次动作随机增减的时间范围，作用于移动及取货、放货、盘点任务 |

每次接受动作指令时，从 `[-jitterMs, +jitterMs]` 中随机取一个整数，作为本次动作的抖动值。
纯移动任务耗时为“行走延时 + 抖动值”；取货、放货、盘点任务耗时为“行走延时 + 动作延时 + 抖动值”，
计算结果最低为 0。抖动不是固定追加的等待时间。

例如生成界面设置动作延时 3000 ms、抖动 200 ms、行走延时 1000 ms：

| 流程 | 时间计算 | 执行时间范围 |
|---|---|---|
| 移动中 → 移动完成 | `1000 ± 200` ms | 0.8～1.2 秒 |
| 取货中 → 取货完成 | `1000 + 3000 ± 200` ms | 3.8～4.2 秒 |
| 放货中 → 放货完成 | `1000 + 3000 ± 200` ms | 3.8～4.2 秒 |
| 盘点中 → 盘点完成 | `1000 + 3000 ± 200` ms | 3.8～4.2 秒 |

若希望移动固定耗时 5 秒，取货、放货、盘点各固定耗时 8 秒，可设置：

```json
"travelDelayMs": 5000,
"actionDelayMs": 3000,
"jitterMs": 0
```

当前取货、放货、盘点共用动作延时，不能为每个状态单独设置时间。
完成状态不会计时自动复位，而是等待后续指令。
上述时间是模拟执行时间，实际观察还受 tick 调度和 WCS 轮询周期影响。
各堆垛机可在 JSON 中分别设置参数；修改已加载的配置后，需停止并关闭该配置，再重新打开并启动。

Socket 与 S7 共用业务字段和状态机；任务号按两个货叉分别使用两字节编码。
取货报告为 `113 → 121`，放货报告为 `129 → 137`，功能码 0 清除任务并回到空闲。
内置 NTI 协议下，WCS 自动收尾发送的功能码 0、双任务号为 0、货叉号为 1 表示清除两个货叉的任务。
动作点使用 `srm.stationPoints`；避让点使用 `srm.avoidancePoint`。
生成日志提示避让点未映射时，应先补全该配置再执行火警模拟。

### 设备交互（同一程序内多配置）

主界面加载并启动堆垛机与输送机配置后，可通过独立协调器进行站台交接。关闭子窗口不会停止交互。
每台堆垛机在 `srm` 中配置 `"interaction": { "enabled": true }` 启用；默认关闭，旧配置继续独立模拟。
配置生成界面的“启用设备交互”默认不勾选。修改配置后重新加载；设备列表显示“联动”或“独立”。

映射复用 `stationPoints`，取货按 `pickStations`、放货按 `putStations` 筛选。
按对接协议解码后的动作点判断交互范围（内置堆垛机协议使用指令负载字节偏移 `8`）：值为 `1` 表示货架取放，不查找站台，也不等待输送机；大于 `1` 的取放指令才按配置查找站台并交接。
同一站台动作点必须唯一对应一个候选站台号，且该站台号在运行配置中唯一。动作点 `0` 保留独立动作行为；移动及盘点不参与交互。

取放货计时结束后，堆垛机等待站台交接确认，再上报完成：

| 动作 | 站台条件 | 交接结果 |
|---|---|---|
| 取货 | 已启动、自动、无故障、有货待命 | 清空载货、任务字段、条码、握手和搬运缓存；堆垛机货叉有货 |
| 放货 | 已启动、自动、无故障、空闲无货 | 输送机有货待命，状态读取区任务号 1000；堆垛机货叉无货 |

放货保留已写入的条码、货物类型等信息。1000 是接货完成标记，不能自动触发输送；只补写条码也不会触发。
WCS 后续提供非零任务号、非零目标，且任务号或目标与交接时不同，才开始正常输送流程。
仅将目标补写为本站或本站别名仍保持有货待命，避免站台信息补写被误判为输送任务。
当前不缓存或编造堆垛机货架取货的条码，由客户端补写托盘信息。

站台离线、歧义、手动、故障或占用时持续等待，在“最近事件”与状态日志显示原因，不改变原货物。
只启动堆垛机时，货架取放可正常完成；需要独立模拟站台取放时请关闭交互。启用后站台取放不会自动跳过输送机。清除、复位或卸载取消尚未执行的交接；已完成交接不回滚。
停止和重新加载配置后旧队列不能修改新的运行周期。交接在同一模拟器进程内协调，报文字段沿用各设备配置的对接协议。

### NTI 三端口 Socket

在配置生成页选择“堆垛机 → Socket”；命令行导入使用 `--device-kind srm --transport Socket`。
可以直接打开示例配置 `examples/srm.nti-socket.json`。

| 端口 | 功能 |
|---|---|
| 2000 | 接收 26 字节指令帧，不返回应答 |
| 4000 | 每收到一个 `0xFF` 返回一帧状态 |
| 6000 | 每收到一个 `0xFF` 返回一帧报警位图 |

状态帧默认 74 字节，报警帧默认 100 字节，可通过 `socketPorts` 配置。
Socket 指令块前两字节为前导，业务负载从偏移 2 开始。
指令口在空闲时保持连接；连接上限按监听端口和客户端 IP 分别计算，同一个客户端可轮询多台堆垛机。
状态帧按货叉分别上报任务号、载货位和任务面号；单独启用 2 号货叉时仍使用编号 2。
双叉同时动作时上报动作货叉 3，按两叉的动作进度决定完成状态。Socket 作业收尾的零任务号清除帧可复位全机。

```powershell
dotnet run --project PlcSimulator/PlcSimulator.Cli -- srm cycle --config PlcSimulator/examples/srm.nti-socket.json
```

`srm cycle` 使用 Socket 进行取货、放货和清除闭环验证。

### S7

示例配置：`config/simulator.srm.s7.json`。通信使用 ISO-on-TCP / S7comm，默认端口 102。

| 数据区 | 默认地址 | 默认长度 | 访问 |
|---|---|---|---|
| 指令 | `DB60.0` | 26 字节 | 读写 |
| 状态 | `DB61.0` | 74 字节 | 只读 |
| 报警 | `DB70.0` | 100 字节 | 只读 |

通过 `s7.command/status/alarm` 的 `dbNumber`、`byteOffset` 设置映射地址。
允许在同一 DB 中使用不重叠区段。业务数据不做字节交换。
`commandPayloadOffset=2` 使用 26 字节指令块；设置为 0 使用 23 字节业务负载。
状态区任务号偏移为 2/4，功能报告为 6，工作模式为 7，货叉状态为 8，动作点为 10。

每条指令应完整写入。分段写入需覆盖全部 23 字节业务负载才执行；只写功能码或任务号不会触发新指令。
避免多客户端交错写同一指令块。状态长度可设为 23～171，报警长度可设为 1～100。
最大 PDU 长度可设为 240～960。

支持 COTP 建连、PDU 协商、DB Read Var / Write Var、多项请求和奇数长度对齐。
报文摘要区分读取和写入，显示 DB 地址、数据类型和数量；写入应答显示每项返回码。
报文日志勾选“仅看写入”可隐藏周期读取，保留写入请求及其应答，导出也遵循当前筛选。
越界、未映射 DB 与只读区写入返回协议错误。不提供 BIT 单点访问、S7Plus、CPU 诊断和程序上传下载。

## 故障注入

全协议热生效故障注入引擎（`ConfiguredFaultInjector`）与可视化规则编辑器（`FaultInjectionView`）覆盖 Modbus、S7 与 Socket，支持按设备、角色、功能码、地址范围、概率及次数匹配故障规则。
配置开关为 `faultInjection.enabled`，界面支持全局总开关、规则新建/编辑/复制/删除、一键模板（下一次写入丢包、持续延迟 3s、禁止置完成心跳（输送机）、强制断开当前连接）、重置命中计数及“另存回配置 (JSON)”（仅无损原子替换原文件中的 `faultInjection` 节点）。

| 效果 | 模拟行为 |
|---|---|
| `SilentDrop` | 不返回应答 |
| `CloseConnection` | 断开连接 |
| `ExceptionResponse` | 返回指定异常码 |
| `DelayThenPass` | 延迟后正常应答 |
| `DelayThenException` | 延迟后返回异常 |
| `HeartbeatStop` | 动作完成后不置完成心跳 |

命中规则时在报文日志中标红并记录规则名，同时写入事件时间线。未启用故障注入时正常处理通信。

## 测试剧本与本地控制 API

在主窗口或工作台点击“剧本 / HTTP API…”打开 `ScenarioRunnerForm`：

- **轻量测试剧本引擎（`ScenarioRunner`）**：支持内置示例剧本、导入/导出 JSON 剧本、步骤增删/排序、逐步执行（支持 `atMs` 相对时间偏移与中止）及文本/JSON 报告导出。支持动作：`load`、`clear`、`manual`、`auto`、`reset`、`faultToggle`、`wait`、`assertStation`（含轮询超时）。空 `steps` 或含 `null` 步骤会直接返回失败报告。
- **可选本地 HTTP 控制 API（`LocalControlApiServer`）**：基于内置 `TcpListener` 实现，**默认关闭**（`ControlApiOptions.Enabled = false`，默认端口 `18080`，请求体上限 `64 KB`）。仅在手动勾选启用后监听 `127.0.0.1` 回环地址，并拒绝非回环远端连接及缺失/空白/非回环或前缀绕过（如 `[::1].evil.com`）的 `Host` 头（返回 `403`）。提供 5 个端点：
  - `GET /health`：健康检查与活跃会话数/端口
  - `GET /snapshots`：读取站台、堆垛机与故障注入实时快照（支持可选查询参数 `session`、`deviceId`）
  - `POST /faults/toggle`：切换全局或指定规则故障开关（可选字段 `session`、`ruleName`、`enabled`；省略 `enabled` 时自动翻转）
  - `POST /stations/{no}/load`：对站台置有货或注入富信息货物（可选字段 `session`、`deviceId`、`barcode`、`goodsType`、`taskCode`、`toStationNo`）
  - `POST /stations/{no}/manual`：切换站台手动/自动模式（可选字段 `session`、`deviceId`、`manual`，默认 `true`）

## 自定义协议与传输解耦

模拟器将 **传输通道（Transport）× 协议模板（ProtocolDefinition）× 设备状态机（Conveyor/SRM）** 解耦，支持：

1. **协议模板来源与优先级**：
   - 配置文件内联：`simulator.json` 顶层 `protocols` 字典（最便携、优先级最高）；
   - 外部协议库：`config/protocols/*.json` 或配置中的 `protocolDirectory`；
   - 内置预设：`NTI`、`CATL`、`SRM`。
2. **任意字节与位映射**：
   - `byteOffset` + `dataType`（`U8`/`I8`/`U16`/`I16`/`U32`/`I32`/`Float32`/`Ascii`/`Hex`/`Bit`）连续切片，或用 `byteIndices`（例如 `[5, 4, 3, 2]`）指定离散物理字节；
   - 字段级 `byteOrder`：`Inherit`、`BigEndian`、`LittleEndian`、`SwapPairs`、`WordSwap`（显式指定时不与设备级 `ByteOrderPolicy` 叠加）；
   - 位字段：`bitContainer`（`Byte` `0..7`、`U16` `0..15`、`U32` `0..31`）+ `bitIndex`，支持 `trueValue`/`falseValue` 极性与 `isViewOnly` 组合只读视图；
   - 状态机语义码表：`conveyorSemantics` 与 `srmSemantics`（支持 `FullPayload` 与 `OnFieldWrite` 指令触发模式、U32/ASCII 任务号及可选字段省略）。
3. **传输与协议自由组合**：
   - 输送机支持 `Modbus` 或 `S7`（`s7Conveyor`，可选共享或读写分离 DB）；
   - 堆垛机支持 `Socket`、`S7` 或 `Modbus`（`modbusSrm`，配置 `commandByteOffset`/`statusByteOffset`/`alarmByteOffset`）。
4. **WinForms 协议管理与点位监视**：
   - 主窗口工具栏点击“协议管理…”可浏览/复制内置预设、增删改字段映射、编辑语义码值，并在 16 字节网格视图中实时检测字节/位冲突；
   - 输送机与堆垛机窗口均提供“点位监视”页支持在线读写，堆垛机面板支持按协议语义展示并用“发送当前指令区”下发指令。

## 项目结构与测试

解决方案 `PlcSimulator.slnx` 共包含 **17 个项目**：12 个产品项目（全部 **0 条第三方 NuGet `PackageReference`**）+ 5 个测试项目。

| 项目 | 用途 |
|---|---|
| `PlcSimulator.Core` | 配置、协议字段、寄存器空间、故障注入、剧本模型、时间控制及公共接口 |
| `PlcSimulator.Devices` | 设备状态机、堆垛机报警位图与输送机拓扑/路径诊断 |
| `PlcSimulator.Protocol.Modbus` / `Socket` / `S7` | 三协议通信服务与在线连接跟踪 |
| `PlcSimulator.Hosting` | 组装设备与通信服务、管理启停、`ScenarioRunner` 与 `LocalControlApiServer` |
| `PlcSimulator.Import` | CSV/Excel 读取、`ImportPreviewAnalyzer` 预检与配置生成 |
| `PlcSimulator.Cli` | 命令行运行、校验与路径诊断 |
| `PlcSimulator.App.Shared` | 公共界面（主题、报文检视器、连接监视器、事件时间线、故障注入、协议管理、离线帮助中心）；不引用 `PlcSimulator.Devices` |
| `PlcSimulator.App.Conveyor` | 输送机专属窗口、站台状态、2D 产线拓扑、路径诊断与模拟 WCS 自测（与 `App.Srm` 零互引） |
| `PlcSimulator.App.Srm` | 堆垛机专属窗口、作业面板、点位监视、报警注入与模拟 WCS 自测（与 `App.Conveyor` 零互引） |
| `PlcSimulator.App` | 主窗口、`WorkbenchForm` 单工作台、配置生成、剧本/API 窗口与 `[STAThread]` 入口 |
| `tests`（5 个测试项目） | `Core.Tests`、`Devices.Tests`、`Import.Tests`、`Protocol.Modbus.Tests`、`Integration.Tests`（含端到端 TCP、控制 API、剧本引擎与 `AppEntryPointTests`） |

## 当前限制

模拟器验证通信与设备状态流转，不模拟机械运动、实际生产或外部业务系统。
堆垛机可在配置或协议管理器中选择或定制自定义协议，CSV/XLSX 导入的原始 `protocoltype` 过滤仍以已列出的 NTI 数据为主。
报警区目前以默认零位图或自定义协议字段提供读取。
生成后应核对监听地址、动作点与数据长度，并使用 `check` 校验。
