using System.Text.Json.Serialization;
using PlcSimulator.Core.Protocols;

namespace PlcSimulator.Core.Configuration;

public sealed class DeviceConfig
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public string Ip { get; set; } = string.Empty;

    public int Port { get; set; } = 502;

    public byte SlaveId { get; set; } = 1;

    /// <summary>通信协议：Modbus、Socket 或 S7。</summary>
    public string Protocol { get; set; } = "Modbus";

    /// <summary>数据库 protocolType 原值，仅用于导入核对，例如 "NTI_Modbus"。</summary>
    public string ProtocolTypeRaw { get; set; } = string.Empty;

    public string DeviceType { get; set; } = "Conveyor";

    /// <summary>对接协议名称：内置（NTI / CATL / SRM）或自定义协议名。</summary>
    public string ProtocolType { get; set; } = "NTI";

    public string? ReadByteOrderPolicy { get; set; }

    public string? SingleFieldWriteByteOrderPolicy { get; set; }

    public int PollHintMs { get; set; }

    /// <summary>产线号，对应数据库 belong。</summary>
    public string Belong { get; set; } = string.Empty;

    /// <summary>Socket 传输的三端口与线长；<c>Protocol = "Socket"</c> 时必填。</summary>
    public SocketPortsConfig? SocketPorts { get; set; }

    /// <summary>堆垛机走 S7 时的监听与 DB 映射；堆垛机且 <c>Protocol = "S7"</c> 时必填。</summary>
    public S7OptionsConfig? S7 { get; set; }

    /// <summary>输送机走 S7 时的监听与 DB 映射；输送机且 <c>Protocol = "S7"</c> 时必填。</summary>
    public S7ConveyorOptionsConfig? S7Conveyor { get; set; }

    /// <summary>堆垛机走 Modbus TCP 时的寄存器区间映射。</summary>
    public ModbusSrmOptionsConfig? ModbusSrm { get; set; }

    /// <summary>堆垛机专项参数；设备类型为堆垛机时必填。</summary>
    public SrmOptionsConfig? Srm { get; set; }

    public List<RegisterBlockConfig> Blocks { get; set; } = [];

    public List<StationConfig> Stations { get; set; } = [];

    public ProtocolDeviceKind ResolveDeviceKind(ProtocolDefinition? protocol = null)
    {
        if (DeviceType.Equals("Srm", StringComparison.OrdinalIgnoreCase))
        {
            return ProtocolDeviceKind.Srm;
        }

        if (DeviceType.Equals("Conveyor", StringComparison.OrdinalIgnoreCase) && Stations.Count > 0)
        {
            return ProtocolDeviceKind.Conveyor;
        }

        if (Srm is not null && Stations.Count == 0)
        {
            return ProtocolDeviceKind.Srm;
        }

        if (protocol is not null && protocol.DeviceKind != ProtocolDeviceKind.Custom)
        {
            return protocol.DeviceKind;
        }

        if (DeviceType.Equals("Conveyor", StringComparison.OrdinalIgnoreCase))
        {
            return ProtocolDeviceKind.Conveyor;
        }

        if (Protocol.Equals("Socket", StringComparison.OrdinalIgnoreCase) || Srm is not null)
        {
            return ProtocolDeviceKind.Srm;
        }

        return ProtocolDeviceKind.Conveyor;
    }
}

public sealed class RegisterBlockConfig
{
    public string Group { get; set; } = string.Empty;

    public int BaseByteOffset { get; set; }

    public int LengthBytes { get; set; }
}

public sealed class StationConfig
{
    public string StationNo { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Group { get; set; } = string.Empty;

    /// <summary>站台在块内的起始字节偏移，对应数据库 wcs_opcitem.value。</summary>
    public int ByteOffset { get; set; }

    /// <summary>站台数据块长度（字节），对应数据库 wcs_opcitem.signaltype。</summary>
    public int LengthBytes { get; set; }

    /// <summary>可选写入侧起始字节偏移；为空时与 ByteOffset 共用同一段地址。</summary>
    public int? WriteByteOffset { get; set; }

    public int StationType { get; set; }

    public string Remark { get; set; } = string.Empty;

    public int LocationX { get; set; }

    public int LocationY { get; set; }

    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>
    /// 输送方向，可多值（如 "1,4"）。1 = 上、2 = 下、3 = 左、4 = 右。
    /// "0" 表示该站台不参与输送拓扑。用于推导「下一站是谁」。
    /// </summary>
    public string ArrowDirection { get; set; } = string.Empty;

    /// <summary>区域码。只有同区域的站台才可能相邻。</summary>
    public string ZoneCode { get; set; } = string.Empty;

    /// <summary>数据库 field5。值为 "1" 时该站台不参与输送拓扑。</summary>
    public string Field5 { get; set; } = string.Empty;

    /// <summary>S7 输送线站台的外部 DB 映射；ByteOffset 仍为内部状态机地址。</summary>
    public ConveyorS7StationConfig? S7 { get; set; }

    public SimulationConfig Simulation { get; set; } = new();

    /// <summary>
    /// 浅拷贝。用于「放开箭头约束」这类只读诊断：克隆一份改掉某个字段，
    /// 交给同一套建图算法，避免诊断与运行各写一份判定。
    /// </summary>
    public StationConfig Clone() => (StationConfig)MemberwiseClone();
}

public sealed class SimulationConfig
{
    public InitialValuesConfig Initial { get; set; } = new();

    /// <summary>模拟设备动作耗时（货物在本站移动）。</summary>
    public int ActionDelayMs { get; set; } = 3000;

    /// <summary>
    /// 货物在途时长：离开本站到抵达目标站台的耗时。这段时间两站都是无货，
    /// 便于在界面上观察到中间态。
    /// </summary>
    public int TransferDelayMs { get; set; } = 1000;

    /// <summary>随机抖动，避免所有站台同时动作。</summary>
    public int JitterMs { get; set; } = 200;

    /// <summary>置心跳后等待 WCS 清零的超时，超时记告警。</summary>
    public int ClearTimeoutMs { get; set; } = 10_000;

    public HeartbeatConfig Heartbeat { get; set; } = new();

    public AutoTaskConfig? AutoTask { get; set; }
}

public sealed class InitialValuesConfig
{
    public int TaskNum { get; set; }

    public int GoodsType { get; set; }

    public int FromStation { get; set; }

    public int ToStation { get; set; }

    public string Barcode { get; set; } = string.Empty;

    public int Heartbeat { get; set; }

    /// <summary>
    /// 站台是否有货。对应状态字 X8（0 有货 / 1 无货）。默认无货。
    /// </summary>
    public bool Loaded { get; set; }

    /// <summary>手自动。对应状态字 X9（1 自动 / 0 手动）。默认自动。</summary>
    public bool Auto { get; set; } = true;

    public bool Fault { get; set; }
}

public sealed class HeartbeatConfig
{
    private int _setValue = 1;
    private int _clearOnValue = 2;

    [JsonIgnore]
    public bool HasExplicitSetValue { get; private set; }

    [JsonIgnore]
    public bool HasExplicitClearValue { get; private set; }

    /// <summary>
    /// 模拟器置位值，表示「有事要 WCS 处理」。
    /// </summary>
    public int SetValue
    {
        get => _setValue;
        set
        {
            _setValue = value;
            HasExplicitSetValue = true;
        }
    }

    /// <summary>WCS 清零时写入的值。</summary>
    public int ClearOnValue
    {
        get => _clearOnValue;
        set
        {
            _clearOnValue = value;
            HasExplicitClearValue = true;
        }
    }

    /// <summary>Once = 置位后等 WCS 清零；Toggle = 周期性翻转（仅作连通性探针，会导致心跳风暴）。</summary>
    public string Mode { get; set; } = "Once";
}

public sealed class AutoTaskConfig
{
    public bool Enabled { get; set; }

    public int TaskNum { get; set; } = 1001;

    public int GoodsType { get; set; } = 1;

    public string From { get; set; } = string.Empty;

    public string To { get; set; } = string.Empty;

    public string Barcode { get; set; } = string.Empty;
}
