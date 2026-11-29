using PlcSimulator.Core.ByteOrder;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Devices.Stations;

namespace PlcSimulator.Devices.Tests;

public class CustomProtocolMachineTests
{
    [Fact]
    public void CustomConveyor_WithInvertedPolaritiesBitFlagsDiscreteU32AndMissingOptionals_TransfersCargo()
    {
        var protocol = new ProtocolDefinition
        {
            Name = "CustomCvU32",
            DeviceKind = ProtocolDeviceKind.Conveyor,
            Areas = new()
            {
                ["read"] = new() { MinLengthBytes = 12 },
                ["write"] = new() { MinLengthBytes = 12, SharedWith = "read" },
            },
            Fields =
            [
                // auto 在 U16 小端第 0 字节 bit8 -> 物理偏移 byte 1, bit 0
                new() { Area = "read", Name = "auto", ByteOffset = 0, DataType = FieldKind.Bit, BitContainer = BitContainerKind.U16, BitIndex = 8, ByteOrder = FieldByteOrder.LittleEndian, TrueValue = 1, FalseValue = 0 },
                // tasknum 跨越离散字节 [5,4,3,2] (U32 LittleEndian)
                new() { Area = "read", Name = "tasknum", DataType = FieldKind.U32, ByteIndices = [5, 4, 3, 2], ByteOrder = FieldByteOrder.LittleEndian },
                new() { Area = "read", Name = "to", ByteOffset = 6, DataType = FieldKind.U16 },
                new() { Area = "read", Name = "loaded", ByteOffset = 10, DataType = FieldKind.Bit, BitContainer = BitContainerKind.Byte, BitIndex = 0, TrueValue = 1, FalseValue = 0 },
                new() { Area = "read", Name = "fault", ByteOffset = 10, DataType = FieldKind.Bit, BitContainer = BitContainerKind.Byte, BitIndex = 2, TrueValue = 1, FalseValue = 0 },
            ],
            // 省略 goodstype / from / barcode / handshake
            ConveyorSemantics = new ConveyorSemanticsConfig
            {
                HandshakeField = null,
                LoadedField = "loaded",
                AutoField = "auto",
                FaultField = "fault",
                TaskNumField = "tasknum",
                ToField = "to",
                GoodsTypeField = null,
                FromField = null,
                BarcodeField = null,
            },
        };

        var deviceConfig = new DeviceConfig
        {
            Id = "cv-custom",
            Ip = "127.0.0.1",
            Protocol = "Modbus",
            ProtocolType = "CustomCvU32",
            Blocks = [new() { BaseByteOffset = 0, LengthBytes = 32 }],
            Stations =
            [
                new() { StationNo = "1001", ByteOffset = 0, LengthBytes = 12, Simulation = new() { ActionDelayMs = 100, TransferDelayMs = 0, JitterMs = 0 } },
                new() { StationNo = "1002", ByteOffset = 12, LengthBytes = 12, Simulation = new() { ActionDelayMs = 100, TransferDelayMs = 0, JitterMs = 0 } },
            ],
        };

        var runtime = new DeviceRuntime(deviceConfig, protocol, ByteOrderPolicy.Identity, ByteOrderPolicy.Identity);
        StationInitializer.Apply(runtime);

        // 验证初始位（TrueValue=1 无货时 loaded bit=0，auto bit=1）
        Assert.Equal("0", runtime.Stations[0].ReadOutgoingText("loaded"));
        Assert.Equal("1", runtime.Stations[0].ReadOutgoingText("auto"));

        var engine = new SimulationEngine();
        engine.RegisterDevice(runtime);
        ConveyorStationMachine m1 = engine.Find("1001")!;
        ConveyorStationMachine m2 = engine.Find("1002")!;

        m1.SetLoaded(true);
        Assert.Equal(StationState.Loaded, m1.State);
        Assert.Equal("1", runtime.Stations[0].ReadOutgoingText("loaded"));

        // 通过 WriteSpace 写入 U32 大于 65535 的任务号 100001 及目标 1002
        Assert.True(runtime.Stations[0].TryWriteInt64("write", "tasknum", 100001, allowFallback: true));
        Assert.True(runtime.Stations[0].TryWriteInt64("write", "to", 1002, allowFallback: true));

        for (int i = 0; i < 10; i++)
        {
            engine.AdvanceOneTick();
        }

        Assert.Equal(StationState.Idle, m1.State);
        Assert.Equal(StationState.Loaded, m2.State);
        Assert.Equal("100001", m2.Snapshot().TaskDisplay);
        Assert.Equal("100001", runtime.Stations[1].ReadOutgoingText("tasknum"));
    }

    [Fact]
    public void CustomConveyor_WithAsciiTaskAndStationCodes_SupportsDeliveryAndWcsClear()
    {
        var protocol = new ProtocolDefinition
        {
            Name = "AsciiCv",
            DeviceKind = ProtocolDeviceKind.Conveyor,
            Areas = new()
            {
                ["read"] = new() { MinLengthBytes = 24 },
                ["write"] = new() { MinLengthBytes = 24, SharedWith = "read" },
            },
            Fields =
            [
                new() { Area = "read", Name = "loaded", ByteOffset = 0, DataType = FieldKind.Bit, BitIndex = 0, TrueValue = 1, FalseValue = 0 },
                new() { Area = "read", Name = "auto", ByteOffset = 0, DataType = FieldKind.Bit, BitIndex = 1, TrueValue = 1, FalseValue = 0 },
                new() { Area = "read", Name = "fault", ByteOffset = 0, DataType = FieldKind.Bit, BitIndex = 2, TrueValue = 1, FalseValue = 0 },
                new() { Area = "read", Name = "ack", ByteOffset = 1, DataType = FieldKind.U8 },
                new() { Area = "read", Name = "tasknum", ByteOffset = 2, DataType = FieldKind.Ascii, Length = 10 },
                new() { Area = "read", Name = "from", ByteOffset = 12, DataType = FieldKind.Ascii, Length = 6 },
                new() { Area = "read", Name = "to", ByteOffset = 18, DataType = FieldKind.Ascii, Length = 6 },
            ],
            ConveyorSemantics = new ConveyorSemanticsConfig
            {
                HandshakeField = "ack",
                DefaultSetValue = 9,
                DefaultClearValue = 0,
            },
        };

        var config = new DeviceConfig
        {
            Id = "cv-ascii",
            Ip = "127.0.0.1",
            Protocol = "Modbus",
            ProtocolType = "AsciiCv",
            Blocks = [new() { BaseByteOffset = 0, LengthBytes = 48 }],
            Stations =
            [
                new() { StationNo = "ST-A", ByteOffset = 0, LengthBytes = 24, Simulation = new() { ActionDelayMs = 100, TransferDelayMs = 0, JitterMs = 0 } },
                new() { StationNo = "ST-B", ByteOffset = 24, LengthBytes = 24, Simulation = new() { ActionDelayMs = 100, TransferDelayMs = 0, JitterMs = 0 } },
            ],
        };

        var runtime = new DeviceRuntime(config, protocol, ByteOrderPolicy.Identity, ByteOrderPolicy.Identity);
        StationInitializer.Apply(runtime);

        var engine = new SimulationEngine();
        engine.RegisterDevice(runtime);
        ConveyorStationMachine ma = engine.Find("ST-A")!;
        ConveyorStationMachine mb = engine.Find("ST-B")!;

        ma.SetLoaded(true);
        Assert.True(runtime.Stations[0].TryWriteFieldText("write", protocol.Fields.First(f => f.Name == "tasknum"), "TASK-901", out _));
        Assert.True(runtime.Stations[0].TryWriteFieldText("write", protocol.Fields.First(f => f.Name == "from"), "ST-A", out _));
        Assert.True(runtime.Stations[0].TryWriteFieldText("write", protocol.Fields.First(f => f.Name == "to"), "ST-B", out _));

        for (int i = 0; i < 10; i++)
        {
            engine.AdvanceOneTick();
        }

        Assert.Equal(StationState.Done, ma.State);
        Assert.Equal(9, runtime.Stations[0].ReadOutgoingU8("ack"));
        Assert.Equal(StationState.Loaded, mb.State);
        Assert.Equal("TASK-901", mb.Snapshot().TaskDisplay);

        ma.ClearFromWcs();
        Assert.Equal(StationState.Idle, ma.State);
        Assert.Equal(0, runtime.Stations[0].ReadOutgoingU8("ack"));

        mb.ClearFromWcs();
        Assert.Equal(StationState.Idle, mb.State);
    }

    [Fact]
    public void CustomSrm_WithCustomCodesOnFieldWriteAndDiscreteU32Task_ExecutesPickAndPut()
    {
        var protocol = new ProtocolDefinition
        {
            Name = "CustomSrmV2",
            DeviceKind = ProtocolDeviceKind.Srm,
            Areas = new()
            {
                ["command"] = new()
                {
                    MinLengthBytes = 16,
                    PayloadOffset = 0,
                    TriggerMode = CommandTriggerMode.OnFieldWrite,
                    TriggerField = "commandtype",
                },
                ["status"] = new() { MinLengthBytes = 16, PayloadOffset = 0 },
                ["alarm"] = new() { MinLengthBytes = 4, PayloadOffset = 0 },
            },
            Fields =
            [
                // 指令区（注意离散字节与 U32 任务号）
                new() { Area = "command", Name = "fork1tasknum", DataType = FieldKind.U32, ByteIndices = [3, 2, 1, 0], ByteOrder = FieldByteOrder.LittleEndian },
                new() { Area = "command", Name = "commandtype", ByteOffset = 4, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "forkno", ByteOffset = 5, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "actionpoint", ByteOffset = 6, DataType = FieldKind.U16 },
                new() { Area = "command", Name = "aisle", ByteOffset = 8, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "row", ByteOffset = 9, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "column", ByteOffset = 10, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "cell", ByteOffset = 11, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "level", ByteOffset = 12, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "depth", ByteOffset = 13, DataType = FieldKind.U8 },

                // 状态区（独立模式位 & 独立货叉载货位）
                new() { Area = "status", Name = "fork1tasknum", DataType = FieldKind.U32, ByteIndices = [3, 2, 1, 0], ByteOrder = FieldByteOrder.LittleEndian },
                new() { Area = "status", Name = "report", ByteOffset = 4, DataType = FieldKind.U16 },
                new() { Area = "status", Name = "mode_auto", ByteOffset = 6, DataType = FieldKind.Bit, BitIndex = 0 },
                new() { Area = "status", Name = "mode_manual", ByteOffset = 6, DataType = FieldKind.Bit, BitIndex = 1 },
                new() { Area = "status", Name = "mode_ready", ByteOffset = 6, DataType = FieldKind.Bit, BitIndex = 2 },
                new() { Area = "status", Name = "fork1_loaded", ByteOffset = 7, DataType = FieldKind.Bit, BitIndex = 0 },
                new() { Area = "status", Name = "actionpoint", ByteOffset = 8, DataType = FieldKind.U16 },
            ],
            SrmSemantics = new SrmSemanticsConfig
            {
                NoFunc = 0,
                PosGet = 20,
                GetC = 30,
                PutC = 40,
                Idle = 100,
                PosGetRunning = 120,
                PosGetDone = 121,
                GetPosRunning = 130,
                GetDone = 131,
                PutPosRunning = 140,
                PutDone = 141,
                StatusModeAutoField = "mode_auto",
                StatusModeManualField = "mode_manual",
                StatusModeReadyField = "mode_ready",
                StatusFork1LoadedField = "fork1_loaded",
            },
        };

        var config = new DeviceConfig
        {
            Id = "srm-custom",
            Ip = "127.0.0.1",
            Port = 502,
            SlaveId = 1,
            Protocol = "Modbus",
            DeviceType = "Srm",
            ProtocolType = "CustomSrmV2",
            ModbusSrm = new() { CommandByteOffset = 0, StatusByteOffset = 32, AlarmByteOffset = 64 },
            Srm = new() { ForkCount = 1, TravelDelayMs = 50, ActionDelayMs = 50, JitterMs = 0, StationPoints = { ["1271"] = 2, ["1273"] = 3 } },
        };

        var runtime = SrmDeviceRuntime.Create(config, protocol);
        var machine = new SrmMachine(runtime, randomSeed: 1);

        Assert.Equal("100", runtime.ReadFieldText("status", protocol.Fields.First(f => f.Area == "status" && f.Name == "report")));
        Assert.Equal("1", runtime.ReadFieldText("status", protocol.Fields.First(f => f.Name == "mode_auto")));
        Assert.Equal("1", runtime.ReadFieldText("status", protocol.Fields.First(f => f.Name == "mode_ready")));

        // 模拟在线点位修改 + 一键下发（OnFieldWrite 对 Modbus 也按字段写入触发）
        ProtocolFieldConfig cmdTask = protocol.Fields.First(f => f.Area == "command" && f.Name == "fork1tasknum");
        ProtocolFieldConfig cmdPoint = protocol.Fields.First(f => f.Area == "command" && f.Name == "actionpoint");
        ProtocolFieldConfig cmdFork = protocol.Fields.First(f => f.Area == "command" && f.Name == "forkno");
        ProtocolFieldConfig cmdType = protocol.Fields.First(f => f.Area == "command" && f.Name == "commandtype");

        Assert.True(runtime.TryWriteFieldText("command", cmdTask, "880001", out _));
        Assert.True(runtime.TryWriteFieldText("command", cmdFork, "1", out _));
        Assert.True(runtime.TryWriteFieldText("command", cmdPoint, "2", out _));
        Assert.True(runtime.TryWriteFieldText("command", cmdType, "30", out _));
        Assert.True(runtime.SubmitCurrentCommandArea());

        for (int i = 0; i < 8; i++)
        {
            machine.Tick(TimeSpan.FromMilliseconds(50));
        }

        SrmSnapshot pickDone = machine.Snapshot();
        Assert.Equal(131, pickDone.FunctionReport);
        Assert.Equal("880001", pickDone.Forks[0].TaskDisplay);
        Assert.Equal("1", runtime.ReadFieldText("status", protocol.Fields.First(f => f.Name == "fork1_loaded")));
        Assert.Equal("880001", runtime.ReadFieldText("status", protocol.Fields.First(f => f.Area == "status" && f.Name == "fork1tasknum")));

        // 通过 Modbus 写入模拟（先写任务号，再写触发字段 commandtype=40）
        byte[] cmdTaskPayload = new byte[4];
        Assert.True(FieldCodec.TryWriteInt64(cmdTaskPayload, new ProtocolFieldConfig { ByteIndices = [3, 2, 1, 0], DataType = FieldKind.U32, ByteOrder = FieldByteOrder.LittleEndian }, null, 880001));
        runtime.Space.TryWriteBytes(0, cmdTaskPayload);
        runtime.OnModbusRegistersWritten(0, cmdTaskPayload); // 写非触发字段不触发
        Assert.Equal(0, runtime.PendingCommandCount);

        byte[] triggerReg = [40, 1]; // commandtype=40 (byte 4), forkno=1 (byte 5)
        runtime.Space.TryWriteBytes(4, triggerReg);
        runtime.OnModbusRegistersWritten(2, triggerReg);
        Assert.Equal(1, runtime.PendingCommandCount);

        for (int i = 0; i < 8; i++)
        {
            machine.Tick(TimeSpan.FromMilliseconds(50));
        }

        Assert.Equal(141, machine.Snapshot().FunctionReport);
        Assert.Equal("0", runtime.ReadFieldText("status", protocol.Fields.First(f => f.Name == "fork1_loaded")));
    }
}
