using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using PlcSimulator.Core.ByteOrder;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Events;
using PlcSimulator.Core.Faults;
using PlcSimulator.Core.Frames;
using PlcSimulator.Core.Protocol;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Core.Timing;
using PlcSimulator.Devices;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Devices.Stations;
using PlcSimulator.Protocol.Modbus;
using PlcSimulator.Protocol.S7;
using PlcSimulator.Protocol.Socket;

namespace PlcSimulator.Hosting;

/// <summary>
/// 把配置、寄存器数据区、自定义协议与协议服务端组装起来并管理生命周期。
/// 命令行宿主与 WinForms 调试台共用它。
/// </summary>
public sealed class SimulatorHost : IAsyncDisposable
{
    private readonly SimulatorConfig _config;
    private readonly IFrameLog _frameLog;
    private readonly string? _configBaseDir;
    private readonly List<DeviceRuntime> _devices = [];
    private readonly List<SrmDeviceRuntime> _srmDevices = [];
    private readonly List<IProtocolServer> _servers = [];
    private readonly Dictionary<string, ByteOrderPolicy> _policies = new(StringComparer.OrdinalIgnoreCase);
    private Action<string>? _log;
    private readonly DeviceInteractionCoordinator.Endpoint _interaction;
    private SimulationTimingSnapshot _lastTimingSnapshot;

    private SimulatorHost(SimulatorConfig config, IFrameLog frameLog, string? configBaseDir,
        DeviceInteractionCoordinator coordinator, RingBufferEventLog eventLog)
    {
        _config = config;
        _frameLog = frameLog;
        _configBaseDir = configBaseDir;
        EventLog = eventLog;
        _interaction = coordinator.Register(this);
        _lastTimingSnapshot = Timing.Snapshot();
        Timing.Changed += OnTimingChanged;
    }

    public Action<string>? Log
    {
        get => _log;
        set
        {
            _log = value;
            Engine.Log = value;
        }
    }

    public IReadOnlyList<DeviceRuntime> Devices => _devices;

    public IReadOnlyList<SrmDeviceRuntime> SrmDevices => _srmDevices;

    public SimulationEngine Engine { get; private set; } = new();

    public SimulationTimingController Timing { get; } = new();

    public IFaultInjector FaultInjector { get; private set; } = PassThroughFaultInjector.Instance;

    /// <summary>统一结构化事件/交接时间线环形缓冲。</summary>
    public RingBufferEventLog EventLog { get; }

    public IReadOnlyList<IPEndPoint> Endpoints => [.. _servers.SelectMany(static s => s.Endpoints)];

    public bool IsRunning => _servers.Count > 0;

    /// <summary>当前所有协议服务端上的活跃客户端连接总数。</summary>
    public int ActiveConnectionCount => _servers.Sum(static s => s.ActiveConnectionCount);

    /// <summary>汇总全部协议服务端当前在线的客户端连接快照。</summary>
    public IReadOnlyList<ClientConnectionSnapshot> GetClientConnections()
    {
        IProtocolServer[] servers = [.. _servers];
        if (servers.Length == 0)
        {
            return [];
        }

        List<ClientConnectionSnapshot> result = [];
        foreach (IProtocolServer server in servers)
        {
            result.AddRange(server.GetClientConnections());
        }

        result.Sort(static (a, b) => a.ConnectedAt.CompareTo(b.ConnectedAt));
        return result;
    }

    /// <summary>按连接 ID 路由到对应协议服务端精确断开单个在线客户端连接。</summary>
    public async Task<bool> DisconnectClientAsync(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return false;
        }

        IProtocolServer[] servers = [.. _servers];
        foreach (IProtocolServer server in servers)
        {
            if (await server.DisconnectClientAsync(connectionId).ConfigureAwait(false))
            {
                Log?.Invoke($"已手动踢断客户端连接 {connectionId}。");
                return true;
            }
        }

        return false;
    }

    /// <summary>获取监听端点汇总清单（运行中含实时活跃连接数，未启动时展示配置端点）。</summary>
    public IReadOnlyList<ListenEndpointSnapshot> GetListenEndpoints()
    {
        IProtocolServer[] servers = [.. _servers];
        if (servers.Length > 0)
        {
            List<ListenEndpointSnapshot> live = [];
            foreach (IProtocolServer server in servers)
            {
                live.AddRange(server.GetListenEndpoints());
            }

            return live;
        }

        return BuildConfiguredListenEndpoints();
    }

    /// <summary>配置推导出的监听地址列表（即使未启动也可查看）。</summary>
    public IReadOnlyList<string> ConfiguredEndpoints => BuildConfiguredEndpoints();

    /// <summary>供主窗口总览显示的简洁监听地址摘要。</summary>
    public string ConfiguredEndpointSummary => FormatEndpointSummary(ConfiguredEndpoints);

    /// <summary>当前宿主与同进程其他宿主的设备联动状态摘要。</summary>
    public InteractionStatusSummary GetInteractionStatus() => _interaction.GetStatus();

    /// <summary>获取当前配置中输送机/堆垛机的典型默认延时（供热调弹窗参考，不修改原配置）。</summary>
    public SimulationDelayDefaults GetDefaultDelays()
    {
        StationConfig? firstStation = _devices
            .SelectMany(static d => d.Config.Stations)
            .FirstOrDefault();
        SrmOptionsConfig? firstSrm = _srmDevices
            .Select(static s => s.Options)
            .FirstOrDefault();

        int? actionDelay = firstStation?.Simulation.ActionDelayMs ?? firstSrm?.ActionDelayMs;
        int? transferDelay = firstStation?.Simulation.TransferDelayMs;
        int? travelDelay = firstSrm?.TravelDelayMs;
        int? jitter = firstStation?.Simulation.JitterMs ?? firstSrm?.JitterMs;

        return new SimulationDelayDefaults(actionDelay, transferDelay, travelDelay, jitter);
    }

    public static SimulatorHost Create(SimulatorConfig config, IFrameLog? frameLog = null, string? configBaseDir = null,
        DeviceInteractionCoordinator? coordinator = null, RingBufferEventLog? eventLog = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var host = new SimulatorHost(config, frameLog ?? NullFrameLog.Instance, configBaseDir,
            coordinator ?? new DeviceInteractionCoordinator(), eventLog ?? new RingBufferEventLog());
        try { host.Build(); }
        catch
        {
            host.Timing.Changed -= host.OnTimingChanged;
            host.FaultInjector.FaultHit -= host.OnFaultHit;
            host._interaction.Dispose();
            throw;
        }
        return host;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_servers.Count > 0)
        {
            return;
        }

        try
        {
            await StartModbusAsync(cancellationToken).ConfigureAwait(false);
            await StartSocketAsync(cancellationToken).ConfigureAwait(false);
            await StartS7Async(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }

        if (_servers.Count == 0)
        {
            throw new InvalidOperationException(
                "没有任何启用的监听端点：请检查 server.listen、Socket 的 socketPorts、S7 的 s7/s7Conveyor 配置。");
        }

        foreach (IProtocolServer server in _servers)
        {
            foreach (IPEndPoint endpoint in server.Endpoints)
            {
                Log?.Invoke($"监听 {endpoint.Address}:{endpoint.Port}（{server.ProtocolName}）");
            }
        }

        foreach (DeviceRuntime device in _devices)
        {
            if (device.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase) && device.Config.S7Conveyor is { } s7)
            {
                string writeDb = s7.IsSharedDb ? $"DB{s7.ReadDbNumber}.{s7.ReadDbByteOffset}（共享）" : $"DB{s7.EffectiveWriteDbNumber}.{s7.WriteDbByteOffset}";
                Log?.Invoke(
                    $"设备 {device.Config.Id}（{device.Config.Name}）对接协议 {device.ProtocolDefinition.Name}（S7），"
                    + $"站台 {device.Stations.Count} 个（物理站台 {device.PhysicalStations.Count} 个），"
                    + $"IP {device.Config.Ip}:{s7.Port} 读 DB{s7.ReadDbNumber}.{s7.ReadDbByteOffset} / 写 {writeDb}");
                continue;
            }

            if (device.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase) && device.Config.S7 is { } stationS7)
            {
                Log?.Invoke(
                    $"设备 {device.Config.Id}（{device.Config.Name}）对接协议 {device.ProtocolDefinition.Name}（S7 站台映射），"
                    + $"站台 {device.Stations.Count} 个（物理站台 {device.PhysicalStations.Count} 个），"
                    + $"IP {device.Config.Ip}:{stationS7.Port}");
                continue;
            }

            Log?.Invoke(
                $"设备 {device.Config.Id}（{device.Config.Name}）对接协议 {device.ProtocolDefinition.Name}，"
                + $"站台 {device.Stations.Count} 个（物理站台 {device.PhysicalStations.Count} 个），"
                + $"寄存器块 {device.Config.Blocks.Count} 个，"
                + $"IP {device.Config.Ip}:{device.Config.Port} 站号 {device.Config.SlaveId}");
        }

        foreach (SrmDeviceRuntime device in _srmDevices)
        {
            if (device.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase) && device.Config.S7 is { } s7)
            {
                Log?.Invoke($"设备 {device.DeviceId}（{device.Name}）对接协议 {device.ProtocolDefinition.Name}（S7 {device.Config.Ip}:{s7.Port}），"
                    + $"指令 DB{s7.Command.DbNumber}.{s7.Command.ByteOffset}，"
                    + $"状态 DB{s7.Status.DbNumber}.{s7.Status.ByteOffset}，报警 DB{s7.Alarm.DbNumber}.{s7.Alarm.ByteOffset}");
                continue;
            }

            if (device.Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase) && device.Config.ModbusSrm is { } modbus)
            {
                Log?.Invoke($"设备 {device.DeviceId}（{device.Name}）对接协议 {device.ProtocolDefinition.Name}（Modbus {device.Config.Ip}:{device.Config.Port} 站号 {device.Config.SlaveId}），"
                    + $"指令字节 {modbus.CommandByteOffset}，状态字节 {modbus.StatusByteOffset}，报警字节 {modbus.AlarmByteOffset}");
                continue;
            }

            Log?.Invoke(
                $"设备 {device.DeviceId}（{device.Name}）对接协议 {device.ProtocolDefinition.Name}，"
                + $"货叉 {device.Options.ForkCount} 个，"
                + $"IP {device.Config.Ip} 端口 指令{device.Ports.Command}"
                + $"/状态{device.Ports.Status}/报警{device.Ports.Alarm}");
        }

        Engine.Start();
        string startMsg = $"状态机引擎已启动（tick {Engine.TickInterval.TotalMilliseconds:F0} ms，"
            + $"{Engine.Machines.Count} 个站台，{Engine.DeviceMachines.Count} 台设备）。";
        Log?.Invoke(startMsg);
        EventLog.Add(
            SimulatorEventCategory.System,
            SimulatorEventLevel.Info,
            string.Empty,
            string.Empty,
            "服务与状态机引擎已启动",
            $"监听端点：{ConfiguredEndpointSummary}；{startMsg}");
    }

    public async Task StopAsync()
    {
        _interaction.CancelPending();
        await Engine.StopAsync().ConfigureAwait(false);

        if (_servers.Count == 0)
        {
            return;
        }

        foreach (IProtocolServer server in _servers)
        {
            server.ConnectionEvent -= OnProtocolConnectionEvent;
            await server.StopAsync().ConfigureAwait(false);
            await server.DisposeAsync().ConfigureAwait(false);
        }

        _servers.Clear();
        Log?.Invoke("服务已停止。");
        EventLog.Add(
            SimulatorEventCategory.System,
            SimulatorEventLevel.Info,
            string.Empty,
            string.Empty,
            "服务与状态机引擎已停止",
            $"监听端点 {ConfiguredEndpointSummary} 已全部停止并关闭活跃连接。");
    }

    private async Task StartModbusAsync(CancellationToken cancellationToken)
    {
        List<ModbusEndpointOptions> endpoints = BuildEndpoints();
        if (endpoints.Count == 0)
        {
            return;
        }

        var server = new ModbusTcpServer(
            endpoints,
            new ModbusServerOptions
            {
                MaxConnectionsPerIp = _config.Server.MaxConnectionsPerIp,
                RecordRawFrames = _config.Server.RecordRawFrames,
            },
            _frameLog,
            FaultInjector);
        server.ConnectionEvent += OnProtocolConnectionEvent;

        try
        {
            await server.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            server.ConnectionEvent -= OnProtocolConnectionEvent;
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _servers.Add(server);
    }

    private async Task StartSocketAsync(CancellationToken cancellationToken)
    {
        List<SocketDeviceEndpoint> endpoints = BuildSocketEndpoints();
        if (endpoints.Count == 0)
        {
            return;
        }

        var server = new SocketTcpServer(
            endpoints,
            new SocketServerOptions
            {
                MaxConnectionsPerIp = _config.Server.MaxConnectionsPerIp,
                RecordRawFrames = _config.Server.RecordRawFrames,
            },
            _frameLog,
            FaultInjector);
        server.ConnectionEvent += OnProtocolConnectionEvent;

        try
        {
            await server.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            server.ConnectionEvent -= OnProtocolConnectionEvent;
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _servers.Add(server);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        finally
        {
            Timing.Changed -= OnTimingChanged;
            FaultInjector.FaultHit -= OnFaultHit;
            _interaction.Dispose();
        }
    }

    private async Task StartS7Async(CancellationToken cancellationToken)
    {
        List<S7DeviceEndpoint> endpoints = [];

        foreach (SrmDeviceRuntime device in _srmDevices)
        {
            if (device.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase) && device.Config.S7 is { } s7)
            {
                endpoints.Add(new S7DeviceEndpoint(
                    IPAddress.Parse(device.Config.Ip),
                    s7.Port,
                    device,
                    s7.MaxPduLength));
            }
        }

        foreach (DeviceRuntime device in _devices)
        {
            if (device.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase) && device.Config.S7Conveyor is { } s7)
            {
                DeviceRuntime captured = device;
                var session = new PlcSimulator.Devices.ConveyorS7Session(
                    device,
                    (byteOffset, payload) => OnConveyorBytesWritten(captured, byteOffset, payload));

                endpoints.Add(new S7DeviceEndpoint(
                    IPAddress.Parse(device.Config.Ip),
                    s7.Port,
                    session,
                    s7.MaxPduLength));
            }
        }

        foreach (var group in _devices
            .Where(static d => d.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase)
                && d.Config.S7Conveyor is null && d.Config.S7 is not null)
            .GroupBy(static d => (d.Config.Ip, d.Config.S7!.Port)))
        {
            var session = new PlcSimulator.Devices.Stations.ConveyorS7Session(group, station => Engine.Enqueue(() =>
            {
                string? taskFieldName = station.Device.ProtocolDefinition.ConveyorSemantics?.TaskNumField;
                if (!string.IsNullOrWhiteSpace(taskFieldName)
                    && string.IsNullOrEmpty(station.ReadIncomingCode(taskFieldName)))
                {
                    Engine.Find(station.StationNo)?.ClearFromWcs();
                }
            }));
            endpoints.Add(new S7DeviceEndpoint(
                IPAddress.Parse(group.Key.Ip),
                group.Key.Port,
                session,
                group.Min(static d => d.Config.S7!.MaxPduLength)));
        }
        if (endpoints.Count == 0)
        {
            return;
        }

        var server = new S7TcpServer(
            endpoints,
            _config.Server.MaxConnectionsPerIp,
            _config.Server.RecordRawFrames,
            _frameLog,
            FaultInjector);
        server.ConnectionEvent += OnProtocolConnectionEvent;

        try
        {
            await server.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            server.ConnectionEvent -= OnProtocolConnectionEvent;
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _servers.Add(server);
    }

    public void ResetAll()
    {
        foreach (ConveyorStationMachine machine in Engine.Machines)
        {
            Engine.Enqueue(machine.Reset);
        }

        foreach (IDeviceMachine machine in Engine.DeviceMachines)
        {
            Engine.Enqueue(machine.Reset);
        }

        EventLog.Add(
            SimulatorEventCategory.System,
            SimulatorEventLevel.Info,
            string.Empty,
            string.Empty,
            "执行全部设备与站台复位",
            $"已排入复位指令：{Engine.Machines.Count} 个站台，{Engine.DeviceMachines.Count} 台设备。");
    }

    /// <summary>主动断开所有协议服务端上匹配的活跃客户端连接，返回实际断开数。</summary>
    public async Task<int> DisconnectClientsAsync(string? deviceId = null, bool manualKick = false)
    {
        IProtocolServer[] servers = [.. _servers];
        int total = 0;

        foreach (IProtocolServer server in servers)
        {
            total += await server.DisconnectClientsAsync(deviceId, manualKick).ConfigureAwait(false);
        }

        if (total > 0)
        {
            string verb = manualKick ? "已手动断开" : "已主动断开";
            Log?.Invoke(string.IsNullOrWhiteSpace(deviceId)
                ? $"{verb} {total} 条活跃客户端连接。"
                : $"{verb}设备 {deviceId} 的 {total} 条活跃客户端连接。");
        }

        return total;
    }

    /// <summary>
    /// 仅替换目标 JSON 配置文件中的 <c>faultInjection</c> 节点（不保留 JSON 注释），保留其余配置字段与结构。
    /// </summary>
    public void SaveFaultConfigToFile(string configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);

        string fullPath = Path.GetFullPath(configPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"找不到配置文件：{fullPath}", fullPath);
        }

        string rawJson = File.ReadAllText(fullPath, Encoding.UTF8);
        JsonNode? rootNode = JsonNode.Parse(
            rawJson,
            new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

        if (rootNode is not JsonObject rootObject)
        {
            throw new InvalidDataException("配置文件根节点不是有效的 JSON 对象，无法写入 faultInjection 节点。");
        }

        FaultInjectionConfig snapshot = FaultInjector.GetConfigSnapshot();
        JsonNode? faultNode = JsonSerializer.SerializeToNode(snapshot, ConfigLoader.SerializerOptions);

        string targetKey = "faultInjection";
        foreach (KeyValuePair<string, JsonNode?> kvp in rootObject)
        {
            if (string.Equals(kvp.Key, "faultInjection", StringComparison.OrdinalIgnoreCase))
            {
                targetKey = kvp.Key;
                break;
            }
        }

        rootObject[targetKey] = faultNode;

        var writeOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        string outputJson = rootObject.ToJsonString(writeOptions) + Environment.NewLine;
        string? directory = Path.GetDirectoryName(fullPath);
        string tempPath = Path.Combine(
            string.IsNullOrEmpty(directory) ? "." : directory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            File.WriteAllText(tempPath, outputJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }

            throw;
        }

        _config.FaultInjection = snapshot;

        Log?.Invoke(
            $"已将故障注入配置保存至 {Path.GetFileName(fullPath)}（总开关：{(snapshot.Enabled ? "开" : "关")}，共 {snapshot.Rules.Count} 条规则）。");
    }

    private List<string> BuildConfiguredEndpoints()
    {
        if (_servers.Count > 0)
        {
            return [.. Endpoints.Select(static ep => $"{ep.Address}:{ep.Port}").Distinct(StringComparer.Ordinal)];
        }

        List<string> endpoints = [];
        HashSet<string> seen = new(StringComparer.Ordinal);

        void Add(string ip, int port)
        {
            string entry = $"{ip}:{port}";
            if (seen.Add(entry))
            {
                endpoints.Add(entry);
            }
        }

        foreach (ListenEndpointConfig listen in _config.Server.Listen)
        {
            if (!listen.Enabled || string.IsNullOrWhiteSpace(listen.Ip))
            {
                continue;
            }

            bool anyAddress = string.Equals(listen.Ip.Trim(), "0.0.0.0", StringComparison.Ordinal);
            bool hasModbusDevice = _devices.Any(d =>
                    d.Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase)
                    && (anyAddress || string.Equals(d.Config.Ip, listen.Ip, StringComparison.OrdinalIgnoreCase)))
                || _srmDevices.Any(d =>
                    d.Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase)
                    && (anyAddress || string.Equals(d.Config.Ip, listen.Ip, StringComparison.OrdinalIgnoreCase)));

            if (hasModbusDevice)
            {
                Add(listen.Ip.Trim(), listen.Port);
            }
        }

        foreach (SrmDeviceRuntime device in _srmDevices)
        {
            if (device.Config.Protocol.Equals("Socket", StringComparison.OrdinalIgnoreCase))
            {
                Add(device.Config.Ip, device.Ports.Command);
                Add(device.Config.Ip, device.Ports.Status);
                Add(device.Config.Ip, device.Ports.Alarm);
            }
            else if (device.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase) && device.Config.S7 is { } s7)
            {
                Add(device.Config.Ip, s7.Port);
            }
        }

        foreach (DeviceRuntime device in _devices)
        {
            if (!device.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (device.Config.S7Conveyor is { } s7Conveyor)
            {
                Add(device.Config.Ip, s7Conveyor.Port);
            }
            else if (device.Config.S7 is { } s7)
            {
                Add(device.Config.Ip, s7.Port);
            }
        }

        return endpoints;
    }

    private static string FormatEndpointSummary(IReadOnlyList<string> endpoints)
    {
        if (endpoints.Count == 0)
        {
            return "—";
        }

        // 同一 IP 下多个端口（如 Socket 2000/4000/6000）紧凑合并为 ip:p1/p2/p3。
        List<string> grouped = [];
        foreach (IGrouping<string, string> group in endpoints.GroupBy(static ep =>
        {
            int idx = ep.LastIndexOf(':');
            return idx > 0 ? ep[..idx] : ep;
        }, StringComparer.Ordinal))
        {
            string[] ports = group
                .Select(static ep =>
                {
                    int idx = ep.LastIndexOf(':');
                    return idx > 0 ? ep[(idx + 1)..] : string.Empty;
                })
                .Where(static p => p.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            grouped.Add(ports.Length > 0 ? $"{group.Key}:{string.Join('/', ports)}" : group.Key);
        }

        if (grouped.Count <= 2)
        {
            return string.Join(", ", grouped);
        }

        return $"{grouped[0]}, {grouped[1]} 等 {grouped.Count} 处";
    }

    private void Build()
    {
        BuildFaultInjector();
        Engine = new SimulationEngine(faultInjector: FaultInjector, timing: Timing);

        Engine.StationChanged += OnStationChanged;

        BuildPolicies();

        foreach (DeviceConfig deviceConfig in _config.Devices)
        {
            if (!deviceConfig.Enabled)
            {
                Log?.Invoke($"设备 {deviceConfig.Id} 已禁用，跳过。");
                continue;
            }

            ProtocolDefinition protocol = ProtocolCatalog.Resolve(deviceConfig.ProtocolType, _config, _configBaseDir);
            ProtocolDeviceKind kind = deviceConfig.ResolveDeviceKind(protocol);

            if (kind == ProtocolDeviceKind.Srm)
            {
                if (!deviceConfig.Protocol.Equals("Socket", StringComparison.OrdinalIgnoreCase)
                    && !deviceConfig.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase)
                    && !deviceConfig.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase))
                {
                    Log?.Invoke($"堆垛机设备 {deviceConfig.Id} 的协议 {deviceConfig.Protocol} 不支持，跳过。");
                    continue;
                }

                SrmDeviceRuntime srmRuntime = SrmDeviceRuntime.Create(
                    deviceConfig,
                    protocol,
                    Resolve(deviceConfig.ReadByteOrderPolicy),
                    Resolve(deviceConfig.SingleFieldWriteByteOrderPolicy));
                var machine = new SrmMachine(srmRuntime, interactionGateway: _interaction, timing: Timing);

                machine.StateChanged += OnSrmStateChanged;

                Engine.AddDeviceMachine(machine);
                _srmDevices.Add(srmRuntime);
                continue;
            }

            if (!string.Equals(deviceConfig.Protocol, "Modbus", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(deviceConfig.Protocol, "S7", StringComparison.OrdinalIgnoreCase))
            {
                Log?.Invoke($"输送机设备 {deviceConfig.Id} 的协议 {deviceConfig.Protocol} 本期未实现，跳过。");
                continue;
            }

            var runtime = new DeviceRuntime(
                deviceConfig,
                protocol,
                Resolve(deviceConfig.ReadByteOrderPolicy),
                Resolve(deviceConfig.SingleFieldWriteByteOrderPolicy));

            StationInitializer.Apply(runtime);
            Engine.RegisterDevice(runtime);
            _devices.Add(runtime);
        }

        foreach (ConveyorStationMachine machine in Engine.Machines)
        {
            machine.ClearTimedOut += OnStationClearTimedOut;
        }
    }

    private void BuildFaultInjector()
    {
        FaultInjectionConfig faultConfig = _config.FaultInjection ?? new FaultInjectionConfig();
        FaultInjector = new ConfiguredFaultInjector(faultConfig);
        FaultInjector.FaultHit += OnFaultHit;

        if (FaultInjector.GlobalEnabled)
        {
            int enabledCount = FaultInjector.Rules.Count(static r => r.RuntimeEnabled);
            Log?.Invoke($"故障注入已启用，共 {FaultInjector.Rules.Count} 条规则（当前启用 {enabledCount} 条）。");
        }
    }

    private void OnProtocolConnectionEvent(ClientConnectionEvent evt)
    {
        SimulatorEventLevel level = evt.Kind switch
        {
            ClientConnectionEventKind.ForceDisconnected => SimulatorEventLevel.Warning,
            ClientConnectionEventKind.Disconnected when IsAbnormalDisconnect(evt.Reason) => SimulatorEventLevel.Warning,
            _ => SimulatorEventLevel.Info,
        };

        string summary = evt.Kind switch
        {
            ClientConnectionEventKind.Connected => $"{evt.Protocol} 客户端连入 {evt.RemoteEndpoint}（{evt.ConnectionId}）",
            ClientConnectionEventKind.ForceDisconnected => $"{evt.Protocol} 连接已断开 {evt.RemoteEndpoint}（{evt.Reason}）",
            _ => $"{evt.Protocol} 客户端断开 {evt.RemoteEndpoint}（{evt.Reason}）",
        };

        string detail = $"连接ID={evt.ConnectionId}，协议={evt.Protocol}，监听端点={evt.ListenEndpoint}，"
            + $"客户端={evt.RemoteEndpoint}"
            + (string.IsNullOrWhiteSpace(evt.DeviceId) ? string.Empty : $"，设备={evt.DeviceId}")
            + $"，原因={evt.Reason}";

        EventLog.Add(
            SimulatorEventCategory.Connection,
            level,
            evt.DeviceId,
            string.Empty,
            summary,
            detail);
    }

    private static bool IsAbnormalDisconnect(string reason)
        => reason.Contains("超时", StringComparison.Ordinal)
            || reason.Contains("异常", StringComparison.Ordinal)
            || reason.Contains("非法", StringComparison.Ordinal)
            || reason.Contains("重置", StringComparison.Ordinal)
            || reason.Contains("故障", StringComparison.Ordinal);

    private void OnFaultHit(FaultHitInfo hit)
    {
        string summary = $"故障命中「{hit.RuleName}」({hit.Effect})";
        EventLog.Add(
            SimulatorEventCategory.FaultHit,
            SimulatorEventLevel.Warning,
            hit.DeviceId,
            hit.StationNo,
            summary,
            hit.Detail);
    }

    private void OnStationChanged(object? sender, StationSnapshot snapshot)
    {
        Log?.Invoke($"[{snapshot.StationNo}] {snapshot.StateText} - {snapshot.LastEvent}");

        // 等待 WCS 清零超时由 ClearTimedOut 事件单独记录为 Timeout，避免同一时刻写双份。
        if (snapshot.LastEvent.Contains("等待 WCS 清零超时", StringComparison.Ordinal))
        {
            return;
        }

        SimulatorEventCategory category = snapshot.LastEvent.Contains("交接完成", StringComparison.Ordinal)
            ? SimulatorEventCategory.Handover
            : SimulatorEventCategory.StateTransition;

        SimulatorEventLevel level = snapshot.State == StationState.Fault
            ? SimulatorEventLevel.Error
            : (snapshot.State == StationState.WaitingDownstream
                || snapshot.LastEvent.Contains("堵塞", StringComparison.Ordinal)
                || snapshot.LastEvent.Contains("抑制", StringComparison.Ordinal)
                ? SimulatorEventLevel.Warning
                : SimulatorEventLevel.Info);

        string summary = $"[{snapshot.StationNo}] {snapshot.StateText} - {snapshot.LastEvent}";
        string detail = $"设备={snapshot.DeviceId}，站台={snapshot.StationNo}（{snapshot.StationName}），"
            + $"状态={snapshot.StateText}，任务号={(string.IsNullOrEmpty(snapshot.TaskDisplay) ? "-" : snapshot.TaskDisplay)}，"
            + $"条码={(string.IsNullOrEmpty(snapshot.Barcode) ? "-" : snapshot.Barcode)}，"
            + $"事件={snapshot.LastEvent}";

        EventLog.Add(category, level, snapshot.DeviceId, snapshot.StationNo, summary, detail);
    }

    private void OnStationClearTimedOut(object? sender, StationSnapshot snapshot)
    {
        string summary = $"[{snapshot.StationNo}] 等待 WCS 清零超时";
        string detail = $"设备={snapshot.DeviceId}，站台={snapshot.StationNo}（{snapshot.StationName}），"
            + $"当前状态={snapshot.StateText}，任务号={(string.IsNullOrEmpty(snapshot.TaskDisplay) ? "-" : snapshot.TaskDisplay)}，"
            + $"停留时长={snapshot.TimeInState.TotalSeconds:F1}s";

        EventLog.Add(
            SimulatorEventCategory.Timeout,
            SimulatorEventLevel.Warning,
            snapshot.DeviceId,
            snapshot.StationNo,
            summary,
            detail);
    }

    private void OnSrmStateChanged(object? sender, SrmSnapshot snapshot)
    {
        Log?.Invoke($"[{snapshot.DeviceId}] {snapshot.LastEvent}");

        // 由 DeviceInteractionCoordinator 写入的跨宿主等待原因已去重入账，此处不重复记录。
        if (snapshot.LastEvent.Contains("等待站台 ", StringComparison.Ordinal)
            && snapshot.LastEvent.Contains("交接：", StringComparison.Ordinal))
        {
            return;
        }

        SimulatorEventCategory category = snapshot.LastEvent.Contains("等待交接", StringComparison.Ordinal)
            ? SimulatorEventCategory.Handover
            : SimulatorEventCategory.StateTransition;

        SimulatorEventLevel level = snapshot.Fault || snapshot.LastEvent.Contains("故障", StringComparison.Ordinal)
            ? SimulatorEventLevel.Error
            : (category == SimulatorEventCategory.Handover
                || snapshot.LastEvent.Contains("火警", StringComparison.Ordinal)
                || snapshot.LastEvent.Contains("不被接受", StringComparison.Ordinal)
                || snapshot.LastEvent.Contains("未识别", StringComparison.Ordinal)
                ? SimulatorEventLevel.Warning
                : SimulatorEventLevel.Info);

        string forkSummary = string.Join("；", snapshot.Forks.Select(static f => $"货叉{f.ForkNo}:{f.StateText}(任务 {f.TaskDisplay})"));
        string detail = $"设备={snapshot.DeviceId}，位置={snapshot.Position.ToChineseText()}，"
            + $"作业状态字={snapshot.FunctionReport}，模式={snapshot.FunctionMode}，"
            + $"{forkSummary}，事件={snapshot.LastEvent}";

        EventLog.Add(
            category,
            level,
            snapshot.DeviceId,
            string.Empty,
            $"[{snapshot.DeviceId}] {snapshot.LastEvent}",
            detail);
    }

    private void OnTimingChanged(object? sender, SimulationTimingSnapshot snapshot)
    {
        SimulationTimingSnapshot prev = _lastTimingSnapshot;
        _lastTimingSnapshot = snapshot;

        if (prev.ScaleMode != snapshot.ScaleMode)
        {
            EventLog.Add(
                SimulatorEventCategory.System,
                SimulatorEventLevel.Info,
                string.Empty,
                string.Empty,
                $"仿真倍率切换为 {snapshot.ScaleLabel}",
                $"倍率变化：{prev.ScaleLabel} → {snapshot.ScaleLabel}（{snapshot.TimeScale:0.##}x）");
        }

        if (prev.Paused != snapshot.Paused)
        {
            EventLog.Add(
                SimulatorEventCategory.System,
                SimulatorEventLevel.Info,
                string.Empty,
                string.Empty,
                snapshot.Paused ? "仿真状态机已暂停" : "仿真状态机已恢复运行",
                snapshot.Paused ? "已暂停状态机自动推演，协议连接保持在线。" : "已恢复状态机连续推演。");
        }

        if (prev.DelayOverrides != snapshot.DelayOverrides)
        {
            EventLog.Add(
                SimulatorEventCategory.System,
                SimulatorEventLevel.Info,
                string.Empty,
                string.Empty,
                snapshot.DelayOverrides.HasAnyOverride ? "已更新内存延时热覆盖" : "已清除内存延时热覆盖",
                $"延时覆盖：动作={snapshot.DelayOverrides.ActionDelayMs?.ToString() ?? "默认"}ms，"
                + $"传输={snapshot.DelayOverrides.TransferDelayMs?.ToString() ?? "默认"}ms，"
                + $"行走={snapshot.DelayOverrides.TravelDelayMs?.ToString() ?? "默认"}ms，"
                + $"抖动={snapshot.DelayOverrides.JitterMs?.ToString() ?? "默认"}ms");
        }
    }

    private List<ListenEndpointSnapshot> BuildConfiguredListenEndpoints()
    {
        List<ListenEndpointSnapshot> endpoints = [];

        foreach (ListenEndpointConfig listen in _config.Server.Listen)
        {
            if (!listen.Enabled || string.IsNullOrWhiteSpace(listen.Ip))
            {
                continue;
            }

            string ip = listen.Ip.Trim();
            bool anyAddress = string.Equals(ip, "0.0.0.0", StringComparison.Ordinal);
            List<string> matchedDevices =
            [
                .. _devices
                    .Where(d => d.Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase)
                        && (anyAddress || string.Equals(d.Config.Ip, ip, StringComparison.OrdinalIgnoreCase)))
                    .Select(static d => d.Config.Id),
                .. _srmDevices
                    .Where(d => d.Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase)
                        && (anyAddress || string.Equals(d.Config.Ip, ip, StringComparison.OrdinalIgnoreCase)))
                    .Select(static d => d.DeviceId),
            ];

            if (matchedDevices.Count > 0)
            {
                endpoints.Add(new ListenEndpointSnapshot(
                    "Modbus",
                    $"{ip}:{listen.Port}",
                    string.Join(", ", matchedDevices),
                    0));
            }
        }

        foreach (SrmDeviceRuntime device in _srmDevices)
        {
            if (device.Config.Protocol.Equals("Socket", StringComparison.OrdinalIgnoreCase))
            {
                endpoints.Add(new ListenEndpointSnapshot("Socket", $"{device.Config.Ip}:{device.Ports.Command}", $"{device.DeviceId} · 指令口", 0));
                endpoints.Add(new ListenEndpointSnapshot("Socket", $"{device.Config.Ip}:{device.Ports.Status}", $"{device.DeviceId} · 状态口", 0));
                endpoints.Add(new ListenEndpointSnapshot("Socket", $"{device.Config.Ip}:{device.Ports.Alarm}", $"{device.DeviceId} · 报警口", 0));
            }
            else if (device.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase) && device.Config.S7 is { } s7)
            {
                endpoints.Add(new ListenEndpointSnapshot("S7", $"{device.Config.Ip}:{s7.Port}", device.DeviceId, 0));
            }
        }

        foreach (DeviceRuntime device in _devices)
        {
            if (!device.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (device.Config.S7Conveyor is { } s7Conveyor)
            {
                endpoints.Add(new ListenEndpointSnapshot("S7", $"{device.Config.Ip}:{s7Conveyor.Port}", device.Config.Id, 0));
            }
            else if (device.Config.S7 is { } s7)
            {
                endpoints.Add(new ListenEndpointSnapshot("S7", $"{device.Config.Ip}:{s7.Port}", device.Config.Id, 0));
            }
        }

        return endpoints;
    }

    private void BuildPolicies()
    {
        foreach ((string name, ByteOrderPolicyConfig policyConfig) in _config.ByteOrder.Policies)
        {
            _policies[name] = new ByteOrderPolicy
            {
                Name = name,
                WordByteOrder = Enum.TryParse(policyConfig.WordByteOrder, ignoreCase: true, out WordByteOrder order)
                    ? order
                    : WordByteOrder.BigEndian,
                SwapFromByteOffset = policyConfig.SwapFromByteOffset,
                ExtraPairUnswapRanges = policyConfig.ExtraPairUnswapRanges,
            };
        }
    }

    private ByteOrderPolicy Resolve(string? policyName)
    {
        if (string.IsNullOrWhiteSpace(policyName))
        {
            return ByteOrderPolicy.Identity;
        }

        if (_policies.TryGetValue(policyName, out ByteOrderPolicy? policy) && policy is not null)
        {
            return policy;
        }

        throw new InvalidDataException($"引用了未定义的字节序策略 \"{policyName}\"。");
    }

    private static AddressHint? DescribeAddress(DeviceRuntime device, ushort registerAddress)
    {
        int byteStart = registerAddress * 2;

        foreach (StationRuntime station in device.Stations)
        {
            int stationEnd = station.ByteOffset + station.Config.LengthBytes;
            if (byteStart >= station.ByteOffset && byteStart < stationEnd)
            {
                int relative = byteStart - station.ByteOffset;
                if (TryDescribeFieldInRegister(device, "read", station.StationNo, relative, station.Config.LengthBytes, out AddressHint? hint))
                {
                    return hint;
                }

                return new AddressHint($"{station.StationNo}@+{relative}", false);
            }

            if (station.Config.WriteByteOffset is int writeOffset
                && byteStart >= writeOffset && byteStart < writeOffset + station.Config.LengthBytes)
            {
                int relative = byteStart - writeOffset;
                if (TryDescribeFieldInRegister(device, "write", station.StationNo, relative, station.Config.LengthBytes, out AddressHint? hint))
                {
                    return hint;
                }

                return new AddressHint($"{station.StationNo}@+{relative}", false);
            }
        }

        return null;
    }

    private static bool TryDescribeFieldInRegister(
        DeviceRuntime device,
        string area,
        string stationNo,
        int relative,
        int stationLength,
        out AddressHint? hint)
    {
        IReadOnlyList<ProtocolFieldConfig> fields = device.ProtocolDefinition.GetFields(area);
        ProtocolFieldConfig? fallbackOddByte = null;

        foreach (ProtocolFieldConfig field in fields)
        {
            IReadOnlyList<int> offsets = field.ResolvePhysicalByteOffsets();
            if (offsets.Contains(relative))
            {
                hint = BuildHint(device, stationNo, field);
                return true;
            }

            if (fallbackOddByte is null && relative + 1 < stationLength && offsets.Contains(relative + 1))
            {
                fallbackOddByte = field;
            }
        }

        if (fallbackOddByte is not null)
        {
            hint = BuildHint(device, stationNo, fallbackOddByte);
            return true;
        }

        hint = null;
        return false;
    }

    private static AddressHint BuildHint(DeviceRuntime device, string stationNo, ProtocolFieldConfig field)
    {
        bool expectsSwap = field.ByteOrder != FieldByteOrder.Inherit
            ? field.ByteOrder is FieldByteOrder.LittleEndian or FieldByteOrder.SwapPairs or FieldByteOrder.WordSwap
            : device.IncomingPolicy.CoversField(field.ToFieldDescriptor());
        return new AddressHint($"{stationNo}.{field.Name}", expectsSwap);
    }

    private static AddressHint? DescribeSrmAddress(SrmDeviceRuntime device, ushort registerAddress)
    {
        string? target = device.DescribeModbusAddress(registerAddress);
        return target is null ? null : new AddressHint(target, false);
    }

    private List<SocketDeviceEndpoint> BuildSocketEndpoints()
    {
        List<SocketDeviceEndpoint> endpoints = [];

        foreach (SrmDeviceRuntime device in _srmDevices)
        {
            if (!device.Config.Protocol.Equals("Socket", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!IPAddress.TryParse(device.Config.Ip, out IPAddress? address) || address is null)
            {
                throw new InvalidDataException($"设备 {device.DeviceId} 的 ip \"{device.Config.Ip}\" 不是合法 IP。");
            }

            endpoints.Add(new SocketDeviceEndpoint(
                address,
                device.Ports.Command,
                device.Ports.Status,
                device.Ports.Alarm,
                device));
        }

        return endpoints;
    }

    /// <summary>WCS 显式写零任务号表示清空站台，不能靠当前寄存器为零判断：离站也会自行清零。</summary>
    private void OnConveyorBytesWritten(DeviceRuntime device, int byteStart, byte[] payload)
    {
        string? taskFieldName = device.ProtocolDefinition.ConveyorSemantics?.TaskNumField;
        if (string.IsNullOrWhiteSpace(taskFieldName)
            || !device.ProtocolDefinition.TryGetFieldWithFallback("write", taskFieldName, out ProtocolFieldConfig taskField, out _))
        {
            return;
        }

        IReadOnlyList<int> relBytes = taskField.ResolvePhysicalByteOffsets();
        if (relBytes.Count == 0)
        {
            return;
        }

        int byteEnd = byteStart + payload.Length;

        foreach (StationRuntime station in device.PhysicalStations)
        {
            int writeBase = station.WriteByteOffset;
            bool touched = false;
            bool allTouchedZero = true;

            foreach (int rel in relBytes)
            {
                int abs = writeBase + rel;
                if (abs >= byteStart && abs < byteEnd)
                {
                    touched = true;
                    byte b = payload[abs - byteStart];
                    if (b != 0 && !(taskField.DataType == FieldKind.Ascii && b == (byte)' '))
                    {
                        allTouchedZero = false;
                        break;
                    }
                }
            }

            if (!touched || !allTouchedZero)
            {
                continue;
            }

            Engine.Enqueue(() =>
            {
                if (string.IsNullOrEmpty(station.ReadIncomingCode(taskFieldName)))
                {
                    Engine.Find(station.StationNo)?.ClearFromWcs();
                }
            });
        }
    }

    private List<ModbusEndpointOptions> BuildEndpoints()
    {
        List<ModbusEndpointOptions> endpoints = [];

        foreach (ListenEndpointConfig listen in _config.Server.Listen)
        {
            if (!listen.Enabled)
            {
                continue;
            }

            if (!IPAddress.TryParse(listen.Ip, out IPAddress? parsedAddress) || parsedAddress is null)
            {
                throw new InvalidDataException($"监听地址 \"{listen.Ip}\" 不是合法 IP。");
            }

            IPAddress address = parsedAddress;
            bool anyAddress = address.Equals(IPAddress.Any);
            List<ModbusDeviceBinding> bindings = [];

            foreach (DeviceRuntime device in _devices)
            {
                if (!device.Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (anyAddress || device.Config.Ip == listen.Ip)
                {
                    DeviceRuntime captured = device;
                    bindings.Add(new ModbusDeviceBinding(
                        device.Config.Id,
                        device.Config.SlaveId,
                        device.Space,
                        addr => DescribeAddress(captured, addr),
                        (addr, payload) => OnConveyorBytesWritten(captured, addr * 2, payload)));
                }
            }

            foreach (SrmDeviceRuntime srm in _srmDevices)
            {
                if (!srm.Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (anyAddress || srm.Config.Ip == listen.Ip)
                {
                    SrmDeviceRuntime captured = srm;
                    bindings.Add(new ModbusDeviceBinding(
                        srm.DeviceId,
                        srm.Config.SlaveId,
                        srm.Space,
                        addr => DescribeSrmAddress(captured, addr),
                        (addr, payload) => captured.OnModbusRegistersWritten(addr, payload)));
                }
            }

            if (bindings.Count == 0)
            {
                Log?.Invoke($"监听 {listen.Ip}:{listen.Port} 没有匹配的设备，跳过。");
                continue;
            }

            endpoints.Add(new ModbusEndpointOptions(
                address,
                listen.Port,
                new StaticDeviceResolver(bindings, _config.Server.AcceptAnySlaveId)));
        }

        return endpoints;
    }

    /// <summary>
    /// 按报文中的 <c>DeviceId</c>（支持逗号分隔的多设备 S7 会话）构建业务字段解码上下文。
    /// </summary>
    public FrameDecodeContext? ResolveFrameDecodeContext(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return null;
        }

        string trimmed = deviceId.Trim();
        string[] tokens = trimmed.Contains(',', StringComparison.Ordinal)
            ? trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [trimmed];

        List<FrameDbRegionMapping> s7Regions = [];
        List<FrameByteRegionMapping> modbusRegions = [];
        ProtocolDefinition? primaryProtocol = null;
        ByteOrderPolicy? primaryReadPolicy = null;
        ByteOrderPolicy? primaryWritePolicy = null;

        foreach (string token in tokens)
        {
            DeviceRuntime? conveyor = _devices.FirstOrDefault(d =>
                string.Equals(d.Config.Id, token, StringComparison.OrdinalIgnoreCase));
            if (conveyor is not null)
            {
                primaryProtocol ??= conveyor.ProtocolDefinition;
                primaryReadPolicy ??= conveyor.ReadPolicy;
                primaryWritePolicy ??= conveyor.IncomingPolicy;
                AppendConveyorDecodeRegions(conveyor, s7Regions, modbusRegions);
                continue;
            }

            SrmDeviceRuntime? srm = _srmDevices.FirstOrDefault(d =>
                string.Equals(d.DeviceId, token, StringComparison.OrdinalIgnoreCase));
            if (srm is not null)
            {
                primaryProtocol ??= srm.ProtocolDefinition;
                primaryReadPolicy ??= srm.ReadPolicy;
                primaryWritePolicy ??= srm.WritePolicy;
                AppendSrmDecodeRegions(srm, s7Regions, modbusRegions);
            }
        }

        if (primaryProtocol is null || (s7Regions.Count == 0 && modbusRegions.Count == 0))
        {
            return null;
        }

        return new FrameDecodeContext(
            trimmed,
            primaryProtocol,
            primaryReadPolicy,
            primaryWritePolicy,
            S7DbRegions: s7Regions.Count > 0 ? s7Regions : null,
            ModbusRegions: modbusRegions.Count > 0 ? modbusRegions : null);
    }

    private static void AppendConveyorDecodeRegions(
        DeviceRuntime device,
        List<FrameDbRegionMapping> s7Regions,
        List<FrameByteRegionMapping> modbusRegions)
    {
        ProtocolDefinition proto = device.ProtocolDefinition;
        ByteOrderPolicy readPolicy = device.ReadPolicy;
        ByteOrderPolicy writePolicy = device.IncomingPolicy;

        if (device.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase))
        {
            if (device.Config.S7Conveyor is { } s7Conv)
            {
                bool sharedDb = s7Conv.WriteDbNumber is null
                    || (s7Conv.WriteDbNumber == s7Conv.ReadDbNumber && s7Conv.WriteDbByteOffset == s7Conv.ReadDbByteOffset);
                foreach (StationRuntime st in device.PhysicalStations)
                {
                    int readOffset = s7Conv.ReadDbByteOffset + st.ByteOffset;
                    int readLen = Math.Max(1, st.Config.LengthBytes);
                    s7Regions.Add(new FrameDbRegionMapping(
                        s7Conv.ReadDbNumber,
                        readOffset,
                        readLen,
                        "read",
                        $"{device.Config.Id} 站台 {st.StationNo}（读区）",
                        StationNo: st.StationNo,
                        Protocol: proto,
                        ReadPolicy: readPolicy,
                        WritePolicy: writePolicy));

                    if (!sharedDb)
                    {
                        int writeOffset = s7Conv.WriteDbByteOffset + (st.Config.WriteByteOffset ?? st.ByteOffset);
                        s7Regions.Add(new FrameDbRegionMapping(
                            s7Conv.EffectiveWriteDbNumber,
                            writeOffset,
                            readLen,
                            "write",
                            $"{device.Config.Id} 站台 {st.StationNo}（写区）",
                            StationNo: st.StationNo,
                            Protocol: proto,
                            ReadPolicy: readPolicy,
                            WritePolicy: writePolicy));
                    }
                }
            }

            foreach (StationRuntime st in device.PhysicalStations)
            {
                if (st.Config.S7 is not { } stS7)
                {
                    continue;
                }

                s7Regions.Add(new FrameDbRegionMapping(
                    stS7.Read.DbNumber,
                    stS7.Read.ByteOffset,
                    Math.Max(1, st.Config.LengthBytes),
                    "read",
                    $"{device.Config.Id} 站台 {st.StationNo}（读区）",
                    StationNo: st.StationNo,
                    Protocol: proto,
                    ReadPolicy: readPolicy,
                    WritePolicy: writePolicy));

                s7Regions.Add(new FrameDbRegionMapping(
                    stS7.Write.DbNumber,
                    stS7.Write.ByteOffset,
                    Math.Max(1, stS7.WriteLength),
                    "write",
                    $"{device.Config.Id} 站台 {st.StationNo}（写区）",
                    StationNo: st.StationNo,
                    Protocol: proto,
                    ReadPolicy: readPolicy,
                    WritePolicy: writePolicy));

                if (stS7.Alarm is { } alarm && stS7.AlarmLength > 0)
                {
                    s7Regions.Add(new FrameDbRegionMapping(
                        alarm.DbNumber,
                        alarm.ByteOffset,
                        stS7.AlarmLength,
                        "alarm",
                        $"{device.Config.Id} 站台 {st.StationNo}（报警位图）",
                        IsAlarmBitmap: true,
                        StationNo: st.StationNo,
                        Protocol: proto,
                        ReadPolicy: readPolicy,
                        WritePolicy: writePolicy));
                }
            }

            return;
        }

        if (device.Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase))
        {
            foreach (StationRuntime st in device.PhysicalStations)
            {
                int len = Math.Max(1, st.Config.LengthBytes);
                modbusRegions.Add(new FrameByteRegionMapping(
                    st.ByteOffset,
                    len,
                    "read",
                    $"{device.Config.Id} 站台 {st.StationNo}",
                    StationNo: st.StationNo,
                    Protocol: proto,
                    ReadPolicy: readPolicy,
                    WritePolicy: writePolicy));

                if (st.Config.WriteByteOffset is int writeByteOffset && writeByteOffset != st.ByteOffset)
                {
                    modbusRegions.Add(new FrameByteRegionMapping(
                        writeByteOffset,
                        len,
                        "write",
                        $"{device.Config.Id} 站台 {st.StationNo}（写区）",
                        StationNo: st.StationNo,
                        Protocol: proto,
                        ReadPolicy: readPolicy,
                        WritePolicy: writePolicy));
                }
            }
        }
    }

    private static void AppendSrmDecodeRegions(
        SrmDeviceRuntime srm,
        List<FrameDbRegionMapping> s7Regions,
        List<FrameByteRegionMapping> modbusRegions)
    {
        ProtocolDefinition proto = srm.ProtocolDefinition;
        ByteOrderPolicy readPolicy = srm.ReadPolicy;
        ByteOrderPolicy writePolicy = srm.WritePolicy;

        if (srm.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase) && srm.Config.S7 is { } s7)
        {
            s7Regions.Add(new FrameDbRegionMapping(
                s7.Command.DbNumber,
                s7.Command.ByteOffset,
                s7.ResolveCommandLength(proto),
                "command",
                $"{srm.DeviceId} 指令区 (DB{s7.Command.DbNumber})",
                PayloadOffset: s7.CommandPayloadOffset,
                Protocol: proto,
                ReadPolicy: readPolicy,
                WritePolicy: writePolicy));

            s7Regions.Add(new FrameDbRegionMapping(
                s7.Status.DbNumber,
                s7.Status.ByteOffset,
                s7.StatusLength,
                "status",
                $"{srm.DeviceId} 状态区 (DB{s7.Status.DbNumber})",
                Protocol: proto,
                ReadPolicy: readPolicy,
                WritePolicy: writePolicy));

            s7Regions.Add(new FrameDbRegionMapping(
                s7.Alarm.DbNumber,
                s7.Alarm.ByteOffset,
                s7.AlarmLength,
                "alarm",
                $"{srm.DeviceId} 报警位图 (DB{s7.Alarm.DbNumber})",
                IsAlarmBitmap: true,
                Protocol: proto,
                ReadPolicy: readPolicy,
                WritePolicy: writePolicy));
            return;
        }

        if (srm.Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase) && srm.Config.ModbusSrm is not null)
        {
            modbusRegions.Add(new FrameByteRegionMapping(
                srm.CommandAreaBase,
                srm.CommandAreaLength,
                "command",
                $"{srm.DeviceId} 指令区",
                Protocol: proto,
                ReadPolicy: readPolicy,
                WritePolicy: writePolicy));

            modbusRegions.Add(new FrameByteRegionMapping(
                srm.StatusAreaBase,
                srm.StatusAreaLength,
                "status",
                $"{srm.DeviceId} 状态区",
                Protocol: proto,
                ReadPolicy: readPolicy,
                WritePolicy: writePolicy));

            modbusRegions.Add(new FrameByteRegionMapping(
                srm.AlarmAreaBase,
                srm.AlarmAreaLength,
                "alarm",
                $"{srm.DeviceId} 报警位图",
                IsAlarmBitmap: true,
                Protocol: proto,
                ReadPolicy: readPolicy,
                WritePolicy: writePolicy));
        }
    }
}
