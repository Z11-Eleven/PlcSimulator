using System.Net;
using System.Text.Json;
using PlcSimulator.Core.Faults;
using PlcSimulator.Core.Protocols;

namespace PlcSimulator.Core.Configuration;

public sealed record ConfigLoadResult(
    SimulatorConfig Config,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings)
{
    public bool IsValid => Errors.Count == 0;
}

public static class ConfigLoader
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    public static ConfigLoadResult LoadFromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        return LoadFromJson(File.ReadAllText(fullPath), Path.GetDirectoryName(fullPath));
    }

    public static ConfigLoadResult LoadFromJson(string json, string? configBaseDir = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        SimulatorConfig config = JsonSerializer.Deserialize<SimulatorConfig>(json, SerializerOptions)
            ?? throw new InvalidDataException("配置文件内容为空或不是有效的 JSON 对象。");

        return Validate(config, configBaseDir);
    }

    public static string Serialize(SimulatorConfig config)
        => JsonSerializer.Serialize(config, SerializerOptions);

    public static ConfigLoadResult Validate(SimulatorConfig config)
        => Validate(config, configBaseDir: null);

    public static ConfigLoadResult Validate(SimulatorConfig config, string? configBaseDir)
    {
        ArgumentNullException.ThrowIfNull(config);

        List<string> errors = [];
        List<string> warnings = [];

        ValidateInlineProtocols(config, errors, warnings);

        HashSet<string> deviceIds = new(StringComparer.OrdinalIgnoreCase);

        // 同一个 ip:port 监听两次，要到 Start() 才炸（SocketException），这里先拦下来。
        HashSet<(string Ip, int Port)> modbusEndpoints = [];
        HashSet<(string Ip, int Port)> dedicatedEndpoints = [];

        foreach (ListenEndpointConfig listen in config.Server.Listen)
        {
            if (listen.Enabled)
            {
                if (!modbusEndpoints.Add((listen.Ip, listen.Port)))
                {
                    errors.Add($"监听端点重复：{listen.Ip}:{listen.Port}。");
                }
                else
                {
                    dedicatedEndpoints.Add((listen.Ip, listen.Port));
                }
            }
        }

        // 同一 Modbus 端点下站号重复时，解析器按站号查只会命中第一台，后面的设备永远不可达。
        foreach (IGrouping<(string Ip, int Port), DeviceConfig> group in config.Devices
            .Where(static d => d.Enabled && IsModbusDevice(d))
            .GroupBy(static d => (d.Ip, d.Port)))
        {
            HashSet<byte> slaveIds = [];

            foreach (DeviceConfig device in group)
            {
                if (!slaveIds.Add(device.SlaveId))
                {
                    errors.Add(
                        $"端点 {group.Key.Ip}:{group.Key.Port} 上有多台设备的站号同为 {device.SlaveId}，"
                        + $"靠后的（{device.Id}）不会被访问到。");
                }
            }
        }

        HashSet<string> validatedExternalProtocols = new(StringComparer.OrdinalIgnoreCase);

        foreach (DeviceConfig device in config.Devices)
        {
            string label = string.IsNullOrWhiteSpace(device.Id) ? "(未命名设备)" : device.Id;

            if (string.IsNullOrWhiteSpace(device.Id))
            {
                errors.Add("存在 id 为空的设备。");
            }
            else if (!deviceIds.Add(device.Id))
            {
                errors.Add($"设备 id 重复：{device.Id}。");
            }

            if (!IPAddress.TryParse(device.Ip, out _))
            {
                errors.Add($"设备 {label} 的 ip \"{device.Ip}\" 不是合法地址。");
            }

            if (!string.IsNullOrWhiteSpace(device.ReadByteOrderPolicy)
                && !config.ByteOrder.Policies.ContainsKey(device.ReadByteOrderPolicy))
            {
                errors.Add($"设备 {label} 引用了未定义的读取字节序策略 \"{device.ReadByteOrderPolicy}\"。");
            }

            if (!string.IsNullOrWhiteSpace(device.SingleFieldWriteByteOrderPolicy)
                && !config.ByteOrder.Policies.ContainsKey(device.SingleFieldWriteByteOrderPolicy))
            {
                errors.Add($"设备 {label} 引用了未定义的单字段写入字节序策略 \"{device.SingleFieldWriteByteOrderPolicy}\"。");
            }

            if (!ProtocolCatalog.TryResolve(device.ProtocolType, config, configBaseDir, out ProtocolDefinition protocol))
            {
                IReadOnlyList<ProtocolDefinition> available = ProtocolCatalog.ListAll(config: config, configBaseDir: configBaseDir);
                errors.Add(
                    $"设备 {label} 引用了未知对接协议 \"{device.ProtocolType}\"，可用：{string.Join(", ", available.Select(static p => p.Name))}。");
                continue;
            }

            // 外部协议库中的非内联协议在首次被引用时做一次完整校验。
            if (!protocol.IsBuiltIn && !config.Protocols.ContainsKey(protocol.Name) && validatedExternalProtocols.Add(protocol.Name))
            {
                ProtocolValidationResult protoValidation = ProtocolValidator.Validate(protocol);
                foreach (string err in protoValidation.Errors)
                {
                    errors.Add($"外部协议 \"{protocol.Name}\"：{err}");
                }

                foreach (string warn in protoValidation.Warnings)
                {
                    warnings.Add($"外部协议 \"{protocol.Name}\"：{warn}");
                }
            }

            ProtocolDeviceKind deviceKind = device.ResolveDeviceKind(protocol);

            if (deviceKind == ProtocolDeviceKind.Srm)
            {
                if (protocol.DeviceKind == ProtocolDeviceKind.Conveyor)
                {
                    errors.Add($"设备 {label} 是堆垛机，不能使用输送机协议 \"{protocol.Name}\"。");
                    continue;
                }

                ValidateSrmDevice(device, protocol, label, errors, warnings, dedicatedEndpoints);
                continue;
            }

            if (protocol.DeviceKind == ProtocolDeviceKind.Srm)
            {
                errors.Add($"设备 {label} 是输送机，不能使用堆垛机协议 \"{protocol.Name}\"。");
                continue;
            }

            ValidateConveyorDevice(device, protocol, label, errors, warnings, dedicatedEndpoints);
        }

        // 一个 PLC 端点可含多组站台级 S7 输送线 DB，监听只建立一次。
        foreach (var group in config.Devices
            .Where(static d => d.Enabled && IsStationMappedS7Conveyor(d))
            .GroupBy(static d => (d.Ip, Port: d.S7?.Port ?? 102)))
        {
            if (!dedicatedEndpoints.Add(group.Key))
            {
                errors.Add($"S7 输送线端点冲突：{group.Key.Ip}:{group.Key.Port}。");
            }

            var mappings = group.SelectMany(d => d.Stations.Select(s => (Device: d, Station: s)))
                .Where(static x => x.Station.S7 is not null)
                .ToArray();
            var regions = mappings.SelectMany(static x => new[]
            {
                (x.Device, x.Station, Region: x.Station.S7!.Read, Length: x.Station.LengthBytes),
                (x.Device, x.Station, Region: x.Station.S7!.Write, Length: x.Station.S7.WriteLength),
                (x.Device, x.Station, Region: x.Station.S7!.Alarm, Length: x.Station.S7.AlarmLength),
            }).Where(static x => x.Region is not null).ToArray();

            for (int i = 0; i < regions.Length; i++)
            {
                for (int j = 0; j < i; j++)
                {
                    var a = regions[i];
                    var b = regions[j];
                    bool samePhysicalStation = a.Device == b.Device && a.Station.ByteOffset == b.Station.ByteOffset;
                    if (a.Region!.DbNumber == b.Region!.DbNumber
                        && a.Region.ByteOffset < (long)b.Region.ByteOffset + b.Length
                        && b.Region.ByteOffset < (long)a.Region.ByteOffset + a.Length
                        && !(samePhysicalStation && a.Region.ByteOffset == b.Region.ByteOffset))
                    {
                        errors.Add($"S7 DB 映射重叠：站台 {a.Station.StationNo} 与 {b.Station.StationNo}，DB{a.Region.DbNumber}。");
                    }
                }
            }
        }

        ValidateFaultRules(config, warnings);

        return new ConfigLoadResult(config, errors, warnings);
    }

    private static void ValidateInlineProtocols(SimulatorConfig config, List<string> errors, List<string> warnings)
    {
        foreach ((string key, ProtocolDefinition proto) in config.Protocols)
        {
            if (string.IsNullOrWhiteSpace(proto.Name))
            {
                proto.Name = key;
            }

            ProtocolValidationResult validation = ProtocolValidator.Validate(proto);
            foreach (string err in validation.Errors)
            {
                errors.Add($"内联协议 \"{key}\"：{err}");
            }

            foreach (string warn in validation.Warnings)
            {
                warnings.Add($"内联协议 \"{key}\"：{warn}");
            }
        }
    }

    private static void ValidateConveyorDevice(
        DeviceConfig device,
        ProtocolDefinition protocol,
        string label,
        List<string> errors,
        List<string> warnings,
        HashSet<(string Ip, int Port)> dedicatedEndpoints)
    {
        if (IsModbusDevice(device))
        {
            if (device.Port is < 1 or > 65535)
            {
                errors.Add($"设备 {label} 的端口 {device.Port} 超出范围。");
            }

            if (device.ProtocolTypeRaw?.Contains("Mobdus", StringComparison.OrdinalIgnoreCase) == true)
            {
                warnings.Add(
                    $"设备 {label} 的 protocolType 含拼写 \"Mobdus\"（疑似 “Modbus” 拼错）。"
                    + "WCS 源码里该拼写走的是另一条分支，请确认数据库中的原值。");
            }
        }
        else if (IsS7Device(device))
        {
            if (device.S7Conveyor is not null)
            {
                ValidateS7ConveyorDevice(device, label, errors, dedicatedEndpoints);
                ValidateStations(device, protocol, label, errors, warnings);
                ValidateBlocks(device, label, errors, allowEmptyBlocks: true);
                return;
            }

            ValidateStations(device, protocol, label, errors, warnings);
            ValidateBlocks(device, label, errors);
            ValidateConveyorS7(device, protocol, errors);
            return;
        }
        else
        {
            errors.Add($"输送机设备 {label} 不支持传输协议 \"{device.Protocol}\"（可用 Modbus 或 S7）。");
            return;
        }

        ValidateStations(device, protocol, label, errors, warnings);
        ValidateBlocks(device, label, errors, allowEmptyBlocks: IsS7Device(device));
    }

    private static void ValidateS7ConveyorDevice(
        DeviceConfig device,
        string label,
        List<string> errors,
        HashSet<(string Ip, int Port)> dedicatedEndpoints)
    {
        S7ConveyorOptionsConfig? s7 = device.S7Conveyor;
        if (s7 is null)
        {
            errors.Add($"设备 {label} 的 protocol 是 S7（输送机），但缺少 s7Conveyor 配置。");
            return;
        }

        if (s7.Port is < 1 or > 65535)
        {
            errors.Add($"设备 {label} 的 s7Conveyor.port 超出端口范围。");
        }

        if (!dedicatedEndpoints.Add((device.Ip, s7.Port)))
        {
            errors.Add($"S7 端点重复：{device.Ip}:{s7.Port}（设备 {label}）。多台设备请使用不同 IP 或端口。");
        }

        if (s7.MaxPduLength is < 240 or > 960)
        {
            errors.Add($"设备 {label} 的 s7Conveyor.maxPduLength 必须为 240～960。");
        }

        if (s7.ReadDbNumber is < 1 or > 65535 || s7.ReadDbByteOffset < 0)
        {
            errors.Add($"设备 {label} 的 s7Conveyor 读 DB 编号或偏移无效。");
        }

        if (s7.WriteDbNumber is int writeDb && writeDb is < 1 or > 65535)
        {
            errors.Add($"设备 {label} 的 s7Conveyor.writeDbNumber 无效。");
        }

        if (s7.WriteDbByteOffset < 0)
        {
            errors.Add($"设备 {label} 的 s7Conveyor.writeDbByteOffset 不能为负。");
        }
    }

    private static void ValidateFaultRules(SimulatorConfig config, List<string> warnings)
    {
        string[] known = [.. Enum.GetNames<FaultAction>(), "HeartbeatStop"];

        foreach (FaultRuleConfig rule in config.FaultInjection.Rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Effect)
                || known.Contains(rule.Effect.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            string label = string.IsNullOrWhiteSpace(rule.Name) ? "(未命名规则)" : rule.Name;
            warnings.Add(
                $"故障规则 {label} 的 effect \"{rule.Effect}\" 无法识别，运行期会按 ExceptionResponse 处理。"
                + $"可用：{string.Join("、", known)}。");
        }
    }

    private static bool IsStationMappedS7Conveyor(DeviceConfig device)
        => IsS7Device(device)
            && device.S7Conveyor is null
            && (device.S7 is not null || device.Stations.Any(static s => s.S7 is not null))
            && device.Srm is null
            && !SrmLayout.ProtocolTypeAliases.Contains(device.ProtocolType, StringComparer.OrdinalIgnoreCase);

    private static void ValidateConveyorS7(DeviceConfig device, ProtocolDefinition protocol, List<string> errors)
    {
        if (device.S7 is not { } options || options.Port is < 1 or > 65535 || options.MaxPduLength is < 240 or > 960)
        {
            errors.Add($"设备 {device.Id} 的输送线 s7 配置、端口或 PDU 长度无效。");
        }

        IReadOnlyList<ProtocolFieldConfig> writeFields = protocol.GetFields("write");
        int minWrite = writeFields.Count > 0 ? writeFields.Max(static f => f.MaxEndByteOffset) : 0;

        foreach (StationConfig station in device.Stations)
        {
            ConveyorS7StationConfig? map = station.S7;
            if (map is null)
            {
                errors.Add($"S7 站台 {station.StationNo} 缺少 DB 映射。");
                continue;
            }

            if (map.WriteLength < minWrite)
            {
                errors.Add($"S7 站台 {station.StationNo} 的 writeLength 小于 {minWrite}。");
            }

            foreach ((S7DbRegionConfig? region, int length) in new[]
            {
                (map.Read, station.LengthBytes),
                (map.Write, map.WriteLength),
                (map.Alarm, map.AlarmLength),
            })
            {
                if (region is null && length == 0)
                {
                    continue;
                }

                if (region is null || region.DbNumber is < 1 or > 65535 || region.ByteOffset < 0
                    || length <= 0 || (long)region.ByteOffset + length > 65536)
                {
                    errors.Add($"S7 站台 {station.StationNo} 的 DB 编号或字节范围无效。");
                }
            }

            if (!device.Blocks.Any(b => station.ByteOffset >= b.BaseByteOffset
                && (long)station.ByteOffset + map.WriteLength <= (long)b.BaseByteOffset + b.LengthBytes))
            {
                errors.Add($"S7 站台 {station.StationNo} 的内部写入范围未被数据块覆盖。");
            }
        }
    }

    private static bool IsModbusDevice(DeviceConfig device)
        => string.Equals(device.Protocol, "Modbus", StringComparison.OrdinalIgnoreCase);

    private static bool IsSocketDevice(DeviceConfig device)
        => string.Equals(device.Protocol, "Socket", StringComparison.OrdinalIgnoreCase);

    private static bool IsS7Device(DeviceConfig device)
        => string.Equals(device.Protocol, "S7", StringComparison.OrdinalIgnoreCase);

    private static void ValidateSrmDevice(
        DeviceConfig device,
        ProtocolDefinition protocol,
        string label,
        List<string> errors,
        List<string> warnings,
        HashSet<(string Ip, int Port)> dedicatedEndpoints)
    {
        if (IsS7Device(device))
        {
            ValidateS7Device(device, protocol, label, errors, dedicatedEndpoints);
            ValidateSrmOptions(device, label, errors, warnings);
            return;
        }

        if (IsModbusDevice(device))
        {
            ValidateModbusSrmDevice(device, protocol, label, errors);
            ValidateSrmOptions(device, label, errors, warnings);
            return;
        }

        if (!IsSocketDevice(device))
        {
            errors.Add($"堆垛机设备 {label} 不支持传输协议 \"{device.Protocol}\"（可用 Socket、S7 或 Modbus）。");
            return;
        }

        SocketPortsConfig? ports = device.SocketPorts;
        if (ports is null)
        {
            errors.Add($"设备 {label} 的 protocol 是 Socket，但缺少 socketPorts 配置（三个端口）。");
            return;
        }

        (string Name, int Port)[] rolePorts =
        [
            ("command", ports.Command),
            ("status", ports.Status),
            ("alarm", ports.Alarm),
        ];

        foreach ((string name, int port) in rolePorts)
        {
            if (port is < 1 or > 65535)
            {
                errors.Add($"设备 {label} 的 socketPorts.{name}={port} 超出端口范围。");
            }
        }

        if (ports.Command == ports.Status || ports.Status == ports.Alarm || ports.Command == ports.Alarm)
        {
            errors.Add(
                $"设备 {label} 的三个 Socket 端口必须互不相同，"
                + $"当前为 {ports.Command}/{ports.Status}/{ports.Alarm}。");
        }

        foreach ((string name, int port) in rolePorts)
        {
            if (!dedicatedEndpoints.Add((device.Ip, port)))
            {
                errors.Add(
                    $"Socket 端点重复：{device.Ip}:{port}（设备 {label} 的 {name} 口）。"
                    + "多台堆垛机请各用一个回环地址（127.0.0.1、127.0.0.2 …），"
                    + "并同步改数据库 wcs_equipmentinfo.RIPADDR。");
            }
        }

        int minStatus = Math.Max(1, protocol.GetAreaRequiredBytes("status"));
        if (ports.StatusFrameLength < minStatus)
        {
            errors.Add(
                $"设备 {label} 的 statusFrameLength={ports.StatusFrameLength} 小于 "
                + $"{minStatus}，装不下协议 {protocol.Name} 的状态字段。");
        }

        int minAlarm = Math.Max(1, protocol.GetAreaRequiredBytes("alarm"));
        if (ports.AlarmFrameLength < minAlarm)
        {
            errors.Add($"设备 {label} 的 alarmFrameLength 必须至少为 {minAlarm}。");
        }

        ValidateSrmOptions(device, label, errors, warnings);
    }

    private static void ValidateS7Device(
        DeviceConfig device,
        ProtocolDefinition protocol,
        string label,
        List<string> errors,
        HashSet<(string Ip, int Port)> dedicatedEndpoints)
    {
        S7OptionsConfig? s7 = device.S7;
        if (s7 is null)
        {
            errors.Add($"设备 {label} 的 protocol 是 S7，但缺少 s7 配置。");
            return;
        }

        if (s7.Port is < 1 or > 65535)
        {
            errors.Add($"设备 {label} 的 s7.port 超出端口范围。");
        }

        if (!dedicatedEndpoints.Add((device.Ip, s7.Port)))
        {
            errors.Add($"S7 端点重复：{device.Ip}:{s7.Port}（设备 {label}）。多台堆垛机请使用不同 IP 或端口。");
        }

        if (s7.MaxPduLength is < 240 or > 960)
        {
            errors.Add($"设备 {label} 的 s7.maxPduLength 必须为 240～960。");
        }

        if (s7.CommandPayloadOffset < 0 || (protocol.IsBuiltIn && s7.CommandPayloadOffset is not (0 or 2)))
        {
            errors.Add($"设备 {label} 的 s7.commandPayloadOffset 只能为 0 或 2。");
        }

        int minStatus = Math.Max(1, protocol.GetAreaRequiredBytes("status"));
        int? maxStatus = protocol.GetArea("status")?.MaxLengthBytes;
        int minAlarm = Math.Max(1, protocol.GetAreaRequiredBytes("alarm"));
        int? maxAlarm = protocol.GetArea("alarm")?.MaxLengthBytes;

        if (s7.StatusLength < minStatus || (maxStatus is int ms && s7.StatusLength > ms)
            || s7.AlarmLength < minAlarm || (maxAlarm is int ma && s7.AlarmLength > ma))
        {
            string statusRange = maxStatus is int sMax ? $"{minStatus}～{sMax}" : $"≥ {minStatus}";
            string alarmRange = maxAlarm is int aMax ? $"{minAlarm}～{aMax}" : $"≥ {minAlarm}";
            errors.Add($"设备 {label} 的 s7.statusLength 必须为 {statusRange}，alarmLength 必须为 {alarmRange}。");
        }

        int commandLength = s7.ResolveCommandLength(protocol);
        (string Name, S7DbRegionConfig? Region, int Length)[] regions =
        [
            ("command", s7.Command, commandLength),
            ("status", s7.Status, s7.StatusLength),
            ("alarm", s7.Alarm, s7.AlarmLength),
        ];

        for (int i = 0; i < regions.Length; i++)
        {
            var current = regions[i];
            if (current.Region is null || current.Region.DbNumber is < 1 or > 65535
                || current.Region.ByteOffset < 0 || current.Region.ByteOffset > 65536 - current.Length)
            {
                errors.Add($"设备 {label} 的 s7.{current.Name} DB 编号或字节范围无效。");
                continue;
            }

            for (int j = 0; j < i; j++)
            {
                var previous = regions[j];
                if (previous.Region is not null && current.Region.DbNumber == previous.Region.DbNumber
                    && current.Region.ByteOffset < (long)previous.Region.ByteOffset + previous.Length
                    && previous.Region.ByteOffset < (long)current.Region.ByteOffset + current.Length)
                {
                    errors.Add($"设备 {label} 的 s7.{previous.Name} 与 s7.{current.Name} 在同一个 DB 中重叠。");
                }
            }
        }
    }

    private static void ValidateModbusSrmDevice(
        DeviceConfig device,
        ProtocolDefinition protocol,
        string label,
        List<string> errors)
    {
        if (device.Port is < 1 or > 65535)
        {
            errors.Add($"设备 {label} 的端口 {device.Port} 超出范围。");
        }

        ModbusSrmOptionsConfig? modbus = device.ModbusSrm;
        if (modbus is null)
        {
            errors.Add($"设备 {label} 的 protocol 是 Modbus（堆垛机），但缺少 modbusSrm 配置。");
            return;
        }

        if (modbus.CommandPayloadOffset < 0)
        {
            errors.Add($"设备 {label} 的 modbusSrm.commandPayloadOffset 不能为负。");
        }

        int commandLen = modbus.CommandPayloadOffset + Math.Max(1, protocol.GetAreaRequiredBytes("command"));
        int statusLen = modbus.StatusLength ?? Math.Max(1, protocol.GetAreaDefaultBytes("status"));
        int alarmLen = modbus.AlarmLength ?? Math.Max(1, protocol.GetAreaDefaultBytes("alarm"));

        int minStatus = Math.Max(1, protocol.GetAreaRequiredBytes("status"));
        int minAlarm = Math.Max(1, protocol.GetAreaRequiredBytes("alarm"));

        if (statusLen < minStatus)
        {
            errors.Add($"设备 {label} 的 modbusSrm.statusLength={statusLen} 小于协议 {protocol.Name} 要求的 {minStatus}。");
        }

        if (alarmLen < minAlarm)
        {
            errors.Add($"设备 {label} 的 modbusSrm.alarmLength={alarmLen} 小于协议 {protocol.Name} 要求的 {minAlarm}。");
        }

        (string Name, int Start, int Length)[] regions =
        [
            ("command", modbus.CommandByteOffset, commandLen),
            ("status", modbus.StatusByteOffset, statusLen),
            ("alarm", modbus.AlarmByteOffset, alarmLen),
        ];

        for (int i = 0; i < regions.Length; i++)
        {
            var current = regions[i];
            if (current.Start < 0 || current.Length <= 0)
            {
                errors.Add($"设备 {label} 的 modbusSrm.{current.Name} 偏移或长度无效。");
                continue;
            }

            for (int j = 0; j < i; j++)
            {
                var previous = regions[j];
                if (current.Start < previous.Start + previous.Length
                    && previous.Start < current.Start + current.Length)
                {
                    errors.Add($"设备 {label} 的 modbusSrm.{previous.Name} 与 modbusSrm.{current.Name} 字节区间重叠。");
                }
            }

            if (device.Blocks.Count > 0)
            {
                bool covered = device.Blocks.Exists(b =>
                    current.Start >= b.BaseByteOffset
                    && current.Start + current.Length <= b.BaseByteOffset + b.LengthBytes);
                if (!covered)
                {
                    errors.Add(
                        $"设备 {label} 的 modbusSrm.{current.Name} 区间 [{current.Start},{current.Start + current.Length}) 没有被任何寄存器块覆盖。");
                }
            }
        }
    }

    private static void ValidateSrmOptions(DeviceConfig device, string label, List<string> errors, List<string> warnings)
    {
        SrmOptionsConfig? srm = device.Srm;
        if (srm is null)
        {
            errors.Add($"设备 {label} 缺少 srm 配置。");
            return;
        }

        if (srm.TravelDelayMs < 0 || srm.ActionDelayMs < 0 || srm.JitterMs < 0)
        {
            errors.Add($"设备 {label} 的 srm 延时参数不能为负。");
        }

        if (srm.Interaction is null)
        {
            errors.Add($"设备 {label} 的 srm.interaction 不能为 null；独立运行请设置 enabled=false。");
        }

        if (srm.ForkCount is < 1 or > 2)
        {
            errors.Add($"设备 {label} 的 srm.forkCount={srm.ForkCount} 只能是 1 或 2。");
        }

        foreach (string station in srm.PickStations.Concat(srm.PutStations))
        {
            if (!srm.StationPoints.ContainsKey(station))
            {
                warnings.Add(
                    $"设备 {label} 的站台 {station} 出现在 pickStations/putStations 中，"
                    + "但 stationPoints 里没有它的动作点，下发指令时会对不上。");
            }
        }
    }

    private static void ValidateStations(
        DeviceConfig device,
        ProtocolDefinition protocol,
        string label,
        List<string> errors,
        List<string> warnings)
    {
        int readMin = protocol.GetAreaRequiredBytes("read");
        int writeMin = protocol.IsWriteSharedWithRead() ? protocol.GetAreaRequiredBytes("write") : 0;
        int minBlockBytes = Math.Max(readMin, writeMin);

        List<(int Start, int End, string StationNo)> ranges = [];

        foreach (StationConfig station in device.Stations)
        {
            string stationLabel = string.IsNullOrWhiteSpace(station.StationNo) ? "(未编号站台)" : station.StationNo;

            if (string.IsNullOrWhiteSpace(station.StationNo))
            {
                errors.Add($"设备 {label} 存在 stationNo 为空的站台。");
            }

            if (station.LengthBytes < minBlockBytes)
            {
                errors.Add(
                    $"设备 {label} 站台 {stationLabel} 的 lengthBytes={station.LengthBytes} 小于 "
                    + $"对接协议 {protocol.Name} 要求的 {minBlockBytes} 字节，WCS 解析时会越界。");
            }

            if (IsModbusDevice(device) && station.ByteOffset % 2 != 0)
            {
                warnings.Add(
                    $"设备 {label} 站台 {stationLabel} 的 byteOffset={station.ByteOffset} 是奇数，"
                    + "换算成寄存器地址会取整丢失，请核对数据库 value 字段。");
            }

            if (station.WriteByteOffset is int writeOffset && writeOffset < 0)
            {
                errors.Add($"设备 {label} 站台 {stationLabel} 的 writeByteOffset={writeOffset} 不能为负。");
            }

            ranges.Add((station.ByteOffset, station.ByteOffset + station.LengthBytes, stationLabel));
        }

        ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        int sharedRangeCount = 0;

        for (int i = 1; i < ranges.Count; i++)
        {
            if (ranges[i].Start >= ranges[i - 1].End)
            {
                continue;
            }

            bool identical = ranges[i].Start == ranges[i - 1].Start && ranges[i].End == ranges[i - 1].End;
            if (identical)
            {
                sharedRangeCount++;
                continue;
            }

            errors.Add(
                $"设备 {label} 的站台 {ranges[i - 1].StationNo} 与 {ranges[i].StationNo} "
                + $"地址区间部分重叠：[{ranges[i - 1].Start},{ranges[i - 1].End}) 与 [{ranges[i].Start},{ranges[i].End})。"
                + "部分重叠会让两个站台的字段互相错位。");
        }

        if (sharedRangeCount > 0)
        {
            warnings.Add(
                $"设备 {label} 有 {sharedRangeCount} 组站台共用同一段地址区间，"
                + "它们会被当作同一个物理站台共用一个状态机（WCS 用多个图标显示同一个站台的正常用法）。"
                + "如果这不符合预期，请核对数据库 value 字段。");
        }
    }

    private static void ValidateBlocks(
        DeviceConfig device,
        string label,
        List<string> errors,
        bool allowEmptyBlocks = false)
    {
        if (allowEmptyBlocks && device.Blocks.Count == 0)
        {
            return;
        }

        foreach (RegisterBlockConfig block in device.Blocks)
        {
            if (block.LengthBytes <= 0)
            {
                errors.Add($"设备 {label} 的寄存器块 {block.Group} 长度必须为正数。");
            }
        }

        foreach (StationConfig station in device.Stations)
        {
            bool covered = device.Blocks.Exists(
                b => station.ByteOffset >= b.BaseByteOffset
                    && station.ByteOffset + station.LengthBytes <= b.BaseByteOffset + b.LengthBytes);

            if (!covered)
            {
                errors.Add(
                    $"设备 {label} 站台 {station.StationNo} 的地址区间 "
                    + $"[{station.ByteOffset},{station.ByteOffset + station.LengthBytes}) 没有被任何寄存器块覆盖。");
            }

            if (station.WriteByteOffset is int writeOffset)
            {
                bool writeCovered = device.Blocks.Exists(
                    b => writeOffset >= b.BaseByteOffset
                        && writeOffset + station.LengthBytes <= b.BaseByteOffset + b.LengthBytes);

                if (!writeCovered)
                {
                    errors.Add(
                        $"设备 {label} 站台 {station.StationNo} 的写入地址区间 "
                        + $"[{writeOffset},{writeOffset + station.LengthBytes}) 没有被任何寄存器块覆盖。");
                }
            }
        }
    }
}
