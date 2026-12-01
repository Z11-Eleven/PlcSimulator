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
        string Field5);

    public static SimulatorConfig Build(ImportTable table, ImportOptions options, out List<string> notes)
    {
        if (options.DeviceKind == ImportDeviceKind.Srm)
        {
            return SrmConfigBuilder.Build(table, options, out notes);
        }
        notes = [];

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
        int skippedBelongZero = 0;
        int skippedNoStationNo = 0;

        foreach (string[] raw in table.Rows)
        {
            if (raw.Length == 0 || raw.All(string.IsNullOrWhiteSpace))
            {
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

            rows.Add(new Row(
                stationNo,
                ImportTable.Cell(raw, iName),
                options.IpOverride ?? ImportTable.Cell(raw, iUser),
                FirstDbItem(ImportTable.Cell(raw, iObjects)),
                ImportTable.Cell(raw, iBelong),
                ImportTable.Cell(raw, iGroup),
                ImportTable.Cell(raw, iProtocol),
                ToInt(FirstDbItem(ImportTable.Cell(raw, iValue))),
                ToInt(FirstDbItem(ImportTable.Cell(raw, iSignal))),
                ToInt(ImportTable.Cell(raw, iType)),
                ToInt(ImportTable.Cell(raw, iX)),
                ToInt(ImportTable.Cell(raw, iY)),
                Math.Max(1, ToInt(ImportTable.Cell(raw, iW))),
                Math.Max(1, ToInt(ImportTable.Cell(raw, iH))),
                ImportTable.Cell(raw, iArrow),
                Normalize(ImportTable.Cell(raw, iZone)),
                Normalize(ImportTable.Cell(raw, iRemark)),
                Normalize(ImportTable.Cell(raw, iField5))));
        }

        if (skippedBelongZero > 0)
        {
            notes.Add($"跳过 belong=0 的行 {skippedBelongZero} 条（WCS 不仿真这些站台）。");
        }

        if (skippedNoStationNo > 0)
        {
            notes.Add($"跳过 stationno 为空的行 {skippedNoStationNo} 条。");
        }

        int unit = options.ValueIsRegister ? 2 : 1;
        bool isS7 = string.Equals(options.ConveyorTransport, "S7", StringComparison.OrdinalIgnoreCase);
        if (!isS7 && !string.Equals(options.ConveyorTransport, "Modbus", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("输送机通讯方式只能选择 Modbus 或 S7。");
        }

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
            rows.GroupBy(static r => (r.Ip, r.DbAddress, r.Belong, r.Group)))
        {
            List<Row> members = [.. group.OrderBy(static r => r.Value).ThenBy(static r => r.StationNo, StringComparer.Ordinal)];

            List<StationConfig> stations = [];
            int maxEnd = 0;

            foreach (Row row in members)
            {
                int byteOffset = row.Value * unit;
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

                maxEnd = Math.Max(maxEnd, byteOffset + lengthBytes);
            }

            string ip = group.Key.Ip;
            string belong = group.Key.Belong;

            var device = new DeviceConfig
            {
                Id = $"CV-{belong}-{ip.Replace('.', '_')}",
                Name = $"{belong}线输送机（由 wcs_opcitem 生成）",
                Ip = ip,
                Port = isS7 ? options.S7Conveyor.Port : options.Port,
                SlaveId = 1,
                Protocol = isS7 ? "S7" : "Modbus",
                ProtocolTypeRaw = members[0].ProtocolType,
                DeviceType = "Conveyor",
                ProtocolType = protocol.Name,
                ReadByteOrderPolicy = isBuiltInNti ? "NTI-ConveyorRead" : null,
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

            if (isS7)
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

        foreach (IGrouping<string, Row> duplicated in
            rows.GroupBy(static r => r.StationNo).Where(static g => g.Count() > 1))
        {
            string where = string.Join(
                "、",
                duplicated.Select(static r => $"字节 {r.Value * 2}"));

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
