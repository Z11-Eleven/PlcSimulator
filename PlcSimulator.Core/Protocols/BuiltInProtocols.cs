namespace PlcSimulator.Core.Protocols;

/// <summary>
/// 内置协议预设：NTI 输送机、CATL 输送机与 SRM（NTI 堆垛机）。
/// 所有字节偏移、数据类型与极性码值均与既有协议完全对齐。
/// </summary>
public static class BuiltInProtocols
{
    public static ProtocolDefinition Nti { get; } = BuildNti();

    public static ProtocolDefinition Catl { get; } = BuildCatl();

    public static ProtocolDefinition Srm { get; } = BuildSrm();

    public static IReadOnlyList<ProtocolDefinition> All { get; } = [Nti, Catl, Srm];

    private static ProtocolDefinition BuildNti()
    {
        return new ProtocolDefinition
        {
            Name = NtiProtocol.ProtocolName,
            DisplayName = "NTI 输送机（内置）",
            Description = "NTI 输送线标准字段布局，条码支持设备级 ByteOrderPolicy 兼容。",
            DeviceKind = ProtocolDeviceKind.Conveyor,
            IsBuiltIn = true,
            Areas = new Dictionary<string, ProtocolAreaConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["read"] = new() { MinLengthBytes = 30, DefaultLengthBytes = 30 },
                ["write"] = new() { MinLengthBytes = 28, DefaultLengthBytes = 28, SharedWith = "read" },
            },
            Fields =
            [
                new() { Area = "read", Name = "tasknum", DisplayName = "任务号", ByteOffset = 0, DataType = FieldKind.U16 },
                new() { Area = "read", Name = "goodstype", DisplayName = "货物类型", ByteOffset = 2, DataType = FieldKind.U16 },
                new() { Area = "read", Name = "from", DisplayName = "起始站台", ByteOffset = 4, DataType = FieldKind.U16 },
                new() { Area = "read", Name = "to", DisplayName = "目标站台", ByteOffset = 6, DataType = FieldKind.U16 },
                new() { Area = "read", Name = "heartbeat", DisplayName = "心跳", ByteOffset = NtiProtocol.HeartbeatByteOffset, DataType = FieldKind.U16 },
                new() { Area = "read", Name = "barcode", DisplayName = "条码", ByteOffset = 12, DataType = FieldKind.Ascii, Length = 16 },
                new() { Area = "read", Name = "status", DisplayName = "设备状态", ByteOffset = 28, DataType = FieldKind.U16, IsViewOnly = true },
                new() { Area = "read", Name = "loaded", DisplayName = "有货(X8)", ByteOffset = 28, DataType = FieldKind.Bit, BitContainer = BitContainerKind.U16, BitIndex = 8, TrueValue = 0, FalseValue = 1 },
                new() { Area = "read", Name = "auto", DisplayName = "自动(X9)", ByteOffset = 28, DataType = FieldKind.Bit, BitContainer = BitContainerKind.U16, BitIndex = 9, TrueValue = 1, FalseValue = 0 },
                new() { Area = "read", Name = "fault", DisplayName = "故障(X10)", ByteOffset = 28, DataType = FieldKind.Bit, BitContainer = BitContainerKind.U16, BitIndex = 10, TrueValue = 1, FalseValue = 0 },

                new() { Area = "write", Name = "tasknum", DisplayName = "任务号", ByteOffset = 0, DataType = FieldKind.U16 },
                new() { Area = "write", Name = "goodstype", DisplayName = "货物类型", ByteOffset = 2, DataType = FieldKind.U16 },
                new() { Area = "write", Name = "from", DisplayName = "起始站台", ByteOffset = 4, DataType = FieldKind.U16 },
                new() { Area = "write", Name = "to", DisplayName = "目标站台", ByteOffset = 6, DataType = FieldKind.U16 },
                new() { Area = "write", Name = "heartbeat", DisplayName = "心跳", ByteOffset = NtiProtocol.HeartbeatByteOffset, DataType = FieldKind.U16 },
                new() { Area = "write", Name = "barcode", DisplayName = "条码", ByteOffset = 12, DataType = FieldKind.Ascii, Length = 16 },
            ],
            ConveyorSemantics = new ConveyorSemanticsConfig
            {
                HandshakeField = "heartbeat",
                DefaultSetValue = 1,
                DefaultClearValue = 2,
                LoadedField = "loaded",
                AutoField = "auto",
                FaultField = "fault",
            },
        };
    }

    private static ProtocolDefinition BuildCatl()
    {
        return new ProtocolDefinition
        {
            Name = CatlProtocol.ProtocolName,
            DisplayName = "CATL 输送机（内置）",
            Description = "CATL 输送线读写不对称字段布局，使用单字节回执 ack 与枚举状态字。",
            DeviceKind = ProtocolDeviceKind.Conveyor,
            IsBuiltIn = true,
            Areas = new Dictionary<string, ProtocolAreaConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["read"] = new() { MinLengthBytes = 38, DefaultLengthBytes = 38 },
                ["write"] = new() { MinLengthBytes = 34, DefaultLengthBytes = 34, SharedWith = "read" },
            },
            Fields =
            [
                new() { Area = "read", Name = "autoManual", DisplayName = "手自动", ByteOffset = 2, DataType = FieldKind.U8, TrueValue = 2, FalseValue = 1 },
                new() { Area = "read", Name = "status", DisplayName = "有货状态", ByteOffset = 3, DataType = FieldKind.U8, TrueValue = 0, FalseValue = 1 },
                new() { Area = "read", Name = "fault", DisplayName = "故障", ByteOffset = 5, DataType = FieldKind.U8, TrueValue = 0, FalseValue = 1 },
                new() { Area = "read", Name = "goodstype", DisplayName = "货物类型", ByteOffset = 7, DataType = FieldKind.U8 },
                new() { Area = "read", Name = "tasknum", DisplayName = "任务号", ByteOffset = 10, DataType = FieldKind.U16 },
                new() { Area = "read", Name = "barcode", DisplayName = "条码", ByteOffset = 12, DataType = FieldKind.Ascii, Length = 16 },
                new() { Area = "read", Name = "ack", DisplayName = "回执", ByteOffset = CatlProtocol.AckByteOffset, DataType = FieldKind.U8 },
                new() { Area = "read", Name = "from", DisplayName = "起始站台", ByteOffset = 34, DataType = FieldKind.U16 },
                new() { Area = "read", Name = "to", DisplayName = "目标站台", ByteOffset = 36, DataType = FieldKind.U16 },

                new() { Area = "write", Name = "to", DisplayName = "目标站台", ByteOffset = 4, DataType = FieldKind.U16 },
                new() { Area = "write", Name = "goodstype", DisplayName = "货物类型", ByteOffset = 6, DataType = FieldKind.U16 },
                new() { Area = "write", Name = "tasknum", DisplayName = "任务号", ByteOffset = 10, DataType = FieldKind.U16 },
                new() { Area = "write", Name = "barcode", DisplayName = "条码", ByteOffset = 12, DataType = FieldKind.Ascii, Length = 16 },
                new() { Area = "write", Name = "from", DisplayName = "起始站台", ByteOffset = 32, DataType = FieldKind.U16 },
            ],
            ConveyorSemantics = new ConveyorSemanticsConfig
            {
                HandshakeField = "ack",
                DefaultSetValue = 1,
                DefaultClearValue = 0,
                LoadedField = "status",
                AutoField = "autoManual",
                FaultField = "fault",
            },
        };
    }

    private static ProtocolDefinition BuildSrm()
    {
        return new ProtocolDefinition
        {
            Name = "SRM",
            DisplayName = "NTI 堆垛机（内置）",
            Description = "NTI 堆垛机（Socket / S7 / Modbus 共用业务字段布局）。",
            DeviceKind = ProtocolDeviceKind.Srm,
            Aliases = ["Socket_NTI", "NTI_Socket", "S7_NTI", "NTI_S7"],
            IsBuiltIn = true,
            Areas = new Dictionary<string, ProtocolAreaConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["command"] = new()
                {
                    MinLengthBytes = SrmLayout.CommandAreaLength,
                    DefaultLengthBytes = SrmLayout.CommandAreaLength,
                    PayloadOffset = SrmLayout.CommandPayloadOffset,
                    TriggerMode = CommandTriggerMode.FullPayload,
                    TriggerField = "commandtype",
                },
                ["status"] = new()
                {
                    MinLengthBytes = SrmLayout.MinStatusFrameLength,
                    DefaultLengthBytes = SrmLayout.DefaultStatusFrameLength,
                    MaxLengthBytes = SrmLayout.StatusAreaLength,
                },
                ["alarm"] = new()
                {
                    MinLengthBytes = 1,
                    DefaultLengthBytes = SrmLayout.DefaultAlarmFrameLength,
                    MaxLengthBytes = SrmLayout.AlarmAreaLength,
                },
            },
            Fields =
            [
                // command (23 bytes payload)
                new() { Area = "command", Name = "fork2tasknum", DisplayName = "货叉2任务号", ByteOffset = 0, DataType = FieldKind.U16 },
                new() { Area = "command", Name = "fork1tasknum", DisplayName = "货叉1任务号", ByteOffset = 2, DataType = FieldKind.U16 },
                new() { Area = "command", Name = "commandtype", DisplayName = "指令类型", ByteOffset = 4, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "fork1goodstype", DisplayName = "货叉1货型", ByteOffset = 5, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "fork2goodstype", DisplayName = "货叉2货型", ByteOffset = 6, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "forkno", DisplayName = "货叉号", ByteOffset = 7, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "actionpoint", DisplayName = "动作点", ByteOffset = 8, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "aisle", DisplayName = "巷道", ByteOffset = 9, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "row", DisplayName = "排", ByteOffset = 10, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "column", DisplayName = "列", ByteOffset = 11, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "cell", DisplayName = "货格", ByteOffset = 12, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "level", DisplayName = "层", ByteOffset = 13, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "depth", DisplayName = "深", ByteOffset = 14, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "fireflag", DisplayName = "火警标志", ByteOffset = 19, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "face1", DisplayName = "面1", ByteOffset = 21, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "face2", DisplayName = "面2", ByteOffset = 22, DataType = FieldKind.U8 },

                // status (23..171 bytes)
                new() { Area = "status", Name = "reserved", DisplayName = "保留字节", ByteOffset = 0, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "fork2tasknum", DisplayName = "货叉2任务号", ByteOffset = 2, DataType = FieldKind.U16 },
                new() { Area = "status", Name = "fork1tasknum", DisplayName = "货叉1任务号", ByteOffset = 4, DataType = FieldKind.U16 },
                new() { Area = "status", Name = "report", DisplayName = "作业状态", ByteOffset = 6, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "mode", DisplayName = "工作模式", ByteOffset = 7, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "forkstatus", DisplayName = "货叉状态", ByteOffset = 8, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "activefork", DisplayName = "当前货叉", ByteOffset = 9, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "actionpoint", DisplayName = "动作点", ByteOffset = 10, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "aisle", DisplayName = "巷道", ByteOffset = 11, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "row", DisplayName = "排", ByteOffset = 12, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "column", DisplayName = "列", ByteOffset = 13, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "cell", DisplayName = "货格", ByteOffset = 14, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "level", DisplayName = "层", ByteOffset = 15, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "depth", DisplayName = "深", ByteOffset = 16, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "photo", DisplayName = "载货光电", ByteOffset = 18, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "face1", DisplayName = "面1", ByteOffset = 20, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "face2", DisplayName = "面2", ByteOffset = 21, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "fire", DisplayName = "火警状态", ByteOffset = 22, DataType = FieldKind.U8 },

                // alarm (100 bytes default)
                new() { Area = "alarm", Name = "alarms", DisplayName = "报警位图", ByteOffset = 0, DataType = FieldKind.Hex, Length = 100 },
            ],
            SrmSemantics = new SrmSemanticsConfig(),
        };
    }
}
