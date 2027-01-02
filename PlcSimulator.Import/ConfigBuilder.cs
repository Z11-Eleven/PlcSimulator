using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;

namespace PlcSimulator.Import;

public enum ImportDeviceKind
{
    Conveyor,
    Srm,
}

public sealed class ImportOptions
{
    public ImportDeviceKind DeviceKind { get; set; }

    public string ConveyorTransport { get; set; } = "Modbus";

    public string SrmTransport { get; set; } = "Socket";

    public bool UseLoopbackIps { get; set; }

    public string LoopbackStartIp { get; set; } = "127.0.0.1";

    public int TravelDelayMs { get; set; } = 1000;

    public bool EnableDeviceInteraction { get; set; }

    public S7OptionsConfig S7 { get; set; } = new();

    /// <summary>堆垛机 S7 指令 DB 显式覆盖；为空时原 S7 从 wdbaddr 提取，非 S7 回退默认值。</summary>
    public int? SrmCommandDbOverride { get; set; }

    /// <summary>堆垛机 S7 状态 DB 显式覆盖；为空时原 S7 从 rdbaddr 提取，非 S7 回退默认值。</summary>
    public int? SrmStatusDbOverride { get; set; }

    public S7ConveyorOptionsConfig S7Conveyor { get; set; } = new();

    public ModbusSrmOptionsConfig ModbusSrm { get; set; } = new();

    public string SrmProtocolType { get; set; } = "SRM";

    public bool EmbedCustomProtocol { get; set; } = true;

    public string? ProtocolDirectory { get; set; }

    public string InputPath { get; set; } = string.Empty;

    public string OutputPath { get; set; } = string.Empty;

    /// <summary>覆盖设备 IP；为空则用数据库 userid 字段。</summary>
    public string? IpOverride { get; set; }

    public int Port { get; set; } = 502;

    /// <summary>
    /// value / signaltype 的单位：true = 寄存器（Modbus 标准语义，命令行默认）。
    /// 此时站台的字节偏移 = value × 2。
    /// </summary>
    public bool ValueIsRegister { get; set; } = true;

    public string ProtocolType { get; set; } = "NTI";

    public int ActionDelayMs { get; set; } = 3000;

    public int JitterMs { get; set; } = 200;
}

/// <summary>
/// 由 wcs_opcitem 的数据行生成模拟器配置。
/// 分组规则与 WCS 一致（`ConveryPLC.ConveryInit`）：IP + DBAddress + belong + field1 四项相同即同一组。
/// </summary>
public static class ConfigBuilder
{
    private sealed record Row(
        string StationNo,
        string Name,
        string Ip,
        string DbAddress,
        string Belong,
        string Group,
        string ProtocolType,
        int Value,
        int SignalType,
        int StationType,
        int X,
        int Y,
        int Width,
        int Height,
        string ArrowDirection,
        string ZoneCode,
        string Remark,
        string Field5,
        ConveyorS7StationConfig? S7);

    public static SimulatorConfig Build(ImportTable table, ImportOptions options, out List<string> notes)
        => BuildInternal(table, options, out notes, out _, out _);

    public static SimulatorConfig Build(
        ImportTable table,
        ImportOptions options,
        out List<string> notes,
        out IReadOnlyList<PlcIpRewriteEntry> initialIpRewrites)
        => BuildInternal(table, options, out notes, out _, out initialIpRewrites);

    internal static SimulatorConfig BuildInternal(
        ImportTable table,
        ImportOptions options,
        out List<string> notes,
        out ImportSkippedSummary skipped)
        => BuildInternal(table, options, out notes, out skipped, out _);

    internal static SimulatorConfig BuildInternal(
        ImportTable table,
        ImportOptions options,
        out List<string> notes,
        out ImportSkippedSummary skipped,
        out IReadOnlyList<PlcIpRewriteEntry> initialIpRewrites)
    {
        if (options.DeviceKind == ImportDeviceKind.Srm)
        {
            return SrmConfigBuilder.BuildInternal(table, options, out notes, out skipped, out initialIpRewrites);
        }
        initialIpRewrites = [];
        if (options.ConveyorTransport is not ("Modbus" or "S7"))
        { throw new InvalidDataException("输送机通讯方式只能为 Modbus 或 S7。"); }
        bool s7 = options.ConveyorTransport == "S7";
        notes = [];
        List<string> skippedReasons = [];
        int skippedCount = 0;

        int iStationNo = table.IndexOf("stationno");
        int iName = table.IndexOf("itemname");
        int iUser = table.IndexOf("userid");
        int iObjects = table.IndexOf("objects");
        int iSignal = table.IndexOf("signaltype");
        int iValue = table.IndexOf("value");
        int iGroup = table.IndexOf("field1");
        int iBelong = table.IndexOf("belong");
        int iType = table.IndexOf("stationtype");
        int iX = table.IndexOf("locationx");
        int iY = table.IndexOf("locationy");
        int iW = table.IndexOf("width");
        int iH = table.IndexOf("height");
        int iProtocol = table.IndexOf("protocolType");
        int iEquipmentType = table.IndexOf("equipmentType");
        int iGroupName = table.IndexOf("groupname");
        int iArrow = table.IndexOf("arrowdirection");
        int iZone = table.IndexOf("zonecode");
        int iRemark = table.IndexOf("remark");
        int iField5 = table.IndexOf("field5");

        if (iStationNo < 0 || iUser < 0 || iValue < 0 || iSignal < 0)
        {
            throw new InvalidDataException(
                "点位表缺少必需列。至少需要 stationno、userid、value、signaltype 四列。");
        }

        List<Row> rows = [];
        int skippedBlank = 0;
        int skippedBelongZero = 0;
        int skippedNoStationNo = 0;
        Dictionary<string, int> skippedNonConveyor = new(StringComparer.OrdinalIgnoreCase);

        // 预扫描全表是否存在任一有效 S7 输送机行包含逗号多段 DB（站台级四段 DB 特征）：
        // 若存在，所有有效 S7 输送机行一律按站台级四段 DB 严格校验，严禁将缺段/单段行静默降级为设备级 DB。
        bool tableHasStationMultiSegmentDb = s7 && table.Rows.Any(raw =>
        {
            if (raw.Length == 0 || raw.All(string.IsNullOrWhiteSpace))
            {
                return false;
            }

            if (TryGetNonConveyorKind(Normalize(ImportTable.Cell(raw, iEquipmentType)), Normalize(ImportTable.Cell(raw, iGroupName)), out _))
            {
                return false;
            }

            if (ImportTable.Cell(raw, iBelong) == "0" || string.IsNullOrWhiteSpace(ImportTable.Cell(raw, iStationNo)))
            {
                return false;
            }

            return ImportTable.Cell(raw, iObjects).Contains(',')
                || ImportTable.Cell(raw, iValue).Contains(',')
                || ImportTable.Cell(raw, iSignal).Contains(',');
        });

        foreach (string[] raw in table.Rows)
        {
            if (raw.Length == 0 || raw.All(string.IsNullOrWhiteSpace))
            {
                skippedBlank++;
                continue;
            }

            string equipmentType = Normalize(ImportTable.Cell(raw, iEquipmentType));
            string groupName = Normalize(ImportTable.Cell(raw, iGroupName));
            if (TryGetNonConveyorKind(equipmentType, groupName, out string skippedKind))
            {
                skippedNonConveyor[skippedKind] = skippedNonConveyor.GetValueOrDefault(skippedKind) + 1;
                continue;
            }

            if (ImportTable.Cell(raw, iBelong) == "0")
            {
                skippedBelongZero++;
                continue;
            }

            string stationNo = ImportTable.Cell(raw, iStationNo);
            if (string.IsNullOrWhiteSpace(stationNo))
            {
                skippedNoStationNo++;
                continue;
            }

            string objectsRaw = ImportTable.Cell(raw, iObjects);
            string valueRaw = ImportTable.Cell(raw, iValue);
            string signalRaw = ImportTable.Cell(raw, iSignal);
            bool hasMultiSegmentDb = s7 && (tableHasStationMultiSegmentDb || objectsRaw.Contains(',') || valueRaw.Contains(',') || signalRaw.Contains(','));
            bool hasStationS7Mapping = s7 && HasStationS7Tuple(objectsRaw) && HasStationS7Tuple(valueRaw) && HasStationS7Tuple(signalRaw);
            bool usesDefaultS7Conveyor = options.S7Conveyor.ReadDbNumber == 100
                && options.S7Conveyor.WriteDbNumber is null
                && options.S7Conveyor.ReadDbByteOffset == 0
                && options.S7Conveyor.WriteDbByteOffset == 0;
            bool parseAsStationS7 = hasStationS7Mapping
                || hasMultiSegmentDb
                || (s7 && usesDefaultS7Conveyor && iObjects >= 0 && int.TryParse(FirstDbItem(objectsRaw), out _));

            rows.Add(new Row(
                stationNo,
                ImportTable.Cell(raw, iName),
                string.IsNullOrWhiteSpace(options.IpOverride) ? ImportTable.Cell(raw, iUser) : options.IpOverride.Trim(),
                FirstDbItem(objectsRaw),
                ImportTable.Cell(raw, iBelong),
                ImportTable.Cell(raw, iGroup),
                ImportTable.Cell(raw, iProtocol),
                ToInt(FirstDbItem(valueRaw)),
                ToInt(FirstDbItem(signalRaw)),
                ToInt(ImportTable.Cell(raw, iType)),
                ToInt(ImportTable.Cell(raw, iX)),
                ToInt(ImportTable.Cell(raw, iY)),
                Math.Max(1, ToInt(ImportTable.Cell(raw, iW))),
                Math.Max(1, ToInt(ImportTable.Cell(raw, iH))),
                ImportTable.Cell(raw, iArrow),
                Normalize(ImportTable.Cell(raw, iZone)),
                Normalize(ImportTable.Cell(raw, iRemark)),
                Normalize(ImportTable.Cell(raw, iField5)),
                parseAsStationS7 ? ParseS7(stationNo, objectsRaw, valueRaw, signalRaw) : null));
        }

        if (skippedBlank > 0)
        {
            skippedCount += skippedBlank;
            skippedReasons.Add($"空白行 {skippedBlank} 条");
        }

        if (skippedNonConveyor.Count > 0)
        {
            int totalSkipped = skippedNonConveyor.Values.Sum();
            string breakdown = string.Join(
                "、",
                skippedNonConveyor
                    .OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(static kv => $"{kv.Key} {kv.Value} 条"));
            string reason = $"跳过非输送机设备行 {totalSkipped} 条（{breakdown}；输送机配置仅导入 Convery/Conveyor）。";
            notes.Add(reason);
            skippedCount += totalSkipped;
            skippedReasons.Add(reason);
        }

        if (skippedBelongZero > 0)
        {
            string reason = $"跳过 belong=0 的行 {skippedBelongZero} 条（WCS 不仿真这些站台）。";
            notes.Add(reason);
            skippedCount += skippedBelongZero;
            skippedReasons.Add(reason);
        }

        if (skippedNoStationNo > 0)
        {
            string reason = $"跳过 stationno 为空的行 {skippedNoStationNo} 条。";
            notes.Add(reason);
            skippedCount += skippedNoStationNo;
            skippedReasons.Add(reason);
        }

        skipped = new ImportSkippedSummary(skippedCount, skippedReasons);

        if (rows.Count == 0 && skippedNonConveyor.Count > 0)
        {
            throw new InvalidDataException("点位表中没有可生成的输送机站台（所有有效行均属于非输送机设备）。");
        }

        bool isS7 = string.Equals(options.ConveyorTransport, "S7", StringComparison.OrdinalIgnoreCase);
        if (!isS7 && !string.Equals(options.ConveyorTransport, "Modbus", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("输送机通讯方式只能选择 Modbus 或 S7。");
        }

        bool useStationS7 = isS7 && rows.Count > 0 && rows.All(static r => r.S7 is not null);
        int unit = !useStationS7 && options.ValueIsRegister ? 2 : 1;

        ProtocolDefinition protocol = ProtocolCatalog.Resolve(
            options.ProtocolType,
            config: string.IsNullOrWhiteSpace(options.ProtocolDirectory)
                ? null
                : new SimulatorConfig { ProtocolDirectory = options.ProtocolDirectory },
            configBaseDir: options.ProtocolDirectory);
        if (protocol.DeviceKind == ProtocolDeviceKind.Srm)
        {
            throw new InvalidDataException($"协议 \"{protocol.Name}\" 属于堆垛机，不能用于生成输送机配置。");
        }

        bool isBuiltInNti = string.Equals(protocol.Name, NtiProtocol.ProtocolName, StringComparison.OrdinalIgnoreCase) && protocol.IsBuiltIn;

        List<DeviceConfig> devices = [];

        foreach (IGrouping<(string Ip, string Db, string Belong, string Group), Row> group in
            rows.GroupBy(r => useStationS7 ? (r.Ip, DbAddress: "", Belong: "", Group: "") : (r.Ip, r.DbAddress, r.Belong, r.Group)))
        {
            List<Row> members = [.. group.OrderBy(static r => r.Value).ThenBy(static r => r.StationNo, StringComparer.Ordinal)];

            List<StationConfig> stations = [];
            int maxEnd = 0;
            var aliases = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (Row row in members)
            {
                int byteOffset = row.Value * unit;
                if (useStationS7)
                {
                    var m = row.S7!;
                    string key = $"{m.Read.DbNumber}:{m.Read.ByteOffset}:{row.SignalType}:{m.Write.DbNumber}:{m.Write.ByteOffset}:{m.WriteLength}:{m.Alarm?.DbNumber}:{m.Alarm?.ByteOffset}:{m.AlarmLength}";
                    if (!aliases.TryGetValue(key, out byteOffset))
                    {
                        byteOffset = (maxEnd + 1) / 2 * 2;
                        aliases[key] = byteOffset;
                    }
                }
                int lengthBytes = row.SignalType * unit;

                var sim = new SimulationConfig
                {
                    ActionDelayMs = options.ActionDelayMs,
                    JitterMs = options.JitterMs,
                };
                if (protocol.ConveyorSemantics is { } sem)
                {
                    sim.Heartbeat.SetValue = sem.DefaultSetValue;
                    sim.Heartbeat.ClearOnValue = sem.DefaultClearValue;
                }

                stations.Add(new StationConfig
                {
                    StationNo = row.StationNo,
                    Name = string.IsNullOrWhiteSpace(row.Name) ? row.StationNo : row.Name,
                    Group = row.Group,
                    ByteOffset = byteOffset,
                    LengthBytes = lengthBytes,
                    S7 = useStationS7 ? row.S7 : null,
                    StationType = row.StationType,
                    LocationX = row.X,
                    LocationY = row.Y,
                    Width = row.Width,
                    Height = row.Height,
                    ArrowDirection = Normalize(row.ArrowDirection),
                    ZoneCode = row.ZoneCode,
                    Remark = row.Remark,
                    Field5 = row.Field5,
                    Simulation = sim,
                });

                maxEnd = Math.Max(maxEnd, byteOffset + Math.Max(lengthBytes, useStationS7 ? (row.S7?.WriteLength ?? 0) : 0));
            }

            string ip = group.Key.Ip;
            string belong = group.Key.Belong;

            var device = new DeviceConfig
            {
                Id = useStationS7 ? $"CV-S7-{ip.Replace('.', '_')}" : $"CV-{belong}-{ip.Replace('.', '_')}",
                Name = $"{belong}线输送机（由 wcs_opcitem 生成）",
                Ip = ip,
                Port = useStationS7 ? options.S7.Port : (isS7 ? options.S7Conveyor.Port : options.Port),
                SlaveId = 1,
                Protocol = isS7 ? "S7" : "Modbus",
                S7 = useStationS7 ? new S7OptionsConfig { Port = options.S7.Port, MaxPduLength = options.S7.MaxPduLength } : null,
                ProtocolTypeRaw = members[0].ProtocolType,
                DeviceType = "Conveyor",
                ProtocolType = protocol.Name,
                ReadByteOrderPolicy = isBuiltInNti && !useStationS7 ? "NTI-ConveyorRead" : null,
                SingleFieldWriteByteOrderPolicy = isBuiltInNti ? "SingleFieldWrite" : null,
                PollHintMs = 1000,
                Belong = belong,
                Blocks = [new RegisterBlockConfig
                {
                    Group = group.Key.Group,
                    BaseByteOffset = 0,
                    LengthBytes = maxEnd + 1024,
                }],
                Stations = stations,
            };

            if (isS7 && !useStationS7)
            {
                device.S7Conveyor = new S7ConveyorOptionsConfig
                {
                    Port = options.S7Conveyor.Port,
                    MaxPduLength = options.S7Conveyor.MaxPduLength,
                    ReadDbNumber = options.S7Conveyor.ReadDbNumber,
                    ReadDbByteOffset = options.S7Conveyor.ReadDbByteOffset,
                    WriteDbNumber = options.S7Conveyor.WriteDbNumber,
                    WriteDbByteOffset = options.S7Conveyor.WriteDbByteOffset,
                };
            }

            devices.Add(device);
        }

        notes.Add($"生成 {devices.Count} 台设备、{rows.Count} 个站台（协议 {protocol.Name} · {(isS7 ? "S7" : "Modbus")}）。");
        if (useStationS7)
        {
            notes.Add("S7 按字节使用导出的读/写 DB、偏移和长度；报警区默认零位图，条码不交换字节。");
        }

        foreach (IGrouping<string, Row> duplicated in
            rows.GroupBy(static r => r.StationNo).Where(static g => g.Count() > 1))
        {
            string where = string.Join(
                "、",
                duplicated.Select(r => $"字节 {r.Value * unit}"));

            notes.Add(
                $"警告：stationNo \"{duplicated.Key}\" 重复 {duplicated.Count()} 次（{where}）。"
                + "WCS 按站台号查找只认第一个，重复项的寄存器段不会被解析，请核对数据。");
        }

        var byteOrder = new ByteOrderConfig();
        if (isBuiltInNti)
        {
            byteOrder.Policies["NTI-ConveyorRead"] = new ByteOrderPolicyConfig
            {
                ExtraPairUnswapRanges = [[12, 28]],
            };
            byteOrder.Policies["SingleFieldWrite"] = new ByteOrderPolicyConfig();
        }

        var config = new SimulatorConfig
        {
            Server = new ServerConfig
            {
                Listen = isS7
                    ? []
                    : [.. devices
                        .Select(static d => d.Ip)
                        .Distinct(StringComparer.Ordinal)
                        .Select(ip => new ListenEndpointConfig { Ip = ip, Port = options.Port })],
                AcceptAnySlaveId = true,
            },
            ByteOrder = byteOrder,
            FaultInjection = new FaultInjectionConfig { Enabled = false },
            Devices = devices,
        };

        if (!protocol.IsBuiltIn && options.EmbedCustomProtocol)
        {
            config.Protocols[protocol.Name] = protocol.Clone();
        }
        else if (!protocol.IsBuiltIn && !string.IsNullOrWhiteSpace(options.ProtocolDirectory))
        {
            config.ProtocolDirectory = options.ProtocolDirectory;
        }

        return config;
    }

    private static bool HasStationS7Tuple(string raw)
    {
        string[] parts = raw.Split(',');
        return parts.Length >= 4 && parts.Take(4).All(static p => int.TryParse(p.Trim(), out _));
    }

    private static ConveyorS7StationConfig ParseS7(string station, string objects, string values, string lengths)
    {
        int[] Parse(string raw, string name)
        {
            string[] parts = raw.Split(',');
            if (parts.Length < 4 || parts.Take(4).Any(p => !int.TryParse(p.Trim(), out _)))
            { throw new InvalidDataException($"S7 站台 {station} 的 {name} 需要至少包含读、写、扫码、报警四个逗号分隔整数。"); }
            return parts.Take(4).Select(p => int.Parse(p.Trim())).ToArray();
        }
        int[] db = Parse(objects, "objects"), offset = Parse(values, "value"), length = Parse(lengths, "signaltype");
        return new ConveyorS7StationConfig
        {
            Read = new() { DbNumber = db[0], ByteOffset = offset[0] },
            Write = new() { DbNumber = db[1], ByteOffset = offset[1] }, WriteLength = length[1],
            Alarm = length[3] == 0 ? null : new() { DbNumber = db[3], ByteOffset = offset[3] }, AlarmLength = length[3],
        };
    }

    private static bool TryGetNonConveyorKind(string equipmentType, string groupName, out string kind)
    {
        if (equipmentType.Length > 0)
        {
            if (equipmentType.Equals("Convery", StringComparison.OrdinalIgnoreCase)
                || equipmentType.Equals("Conveyor", StringComparison.OrdinalIgnoreCase))
            {
                kind = string.Empty;
                return false;
            }

            kind = equipmentType;
            return true;
        }

        if (groupName.Equals("Robot", StringComparison.OrdinalIgnoreCase))
        {
            kind = groupName;
            return true;
        }

        kind = string.Empty;
        return false;
    }

    // 输送机模拟只使用首项 DB 的编号、偏移和长度。兼容四项和五项导出，后续项不参与生成或校验。
    private static string FirstDbItem(string value)
    {
        int separator = value.IndexOf(',');
        return (separator < 0 ? value : value[..separator]).Trim();
    }

    /// <summary>数据库导出里空值写成 "null"，这里归一成空串。</summary>
    private static string Normalize(string value)
        => string.Equals(value, "null", StringComparison.OrdinalIgnoreCase) ? string.Empty : value.Trim();

    private static int ToInt(string value)
        => int.TryParse(value, out int result) ? result : 0;
}
