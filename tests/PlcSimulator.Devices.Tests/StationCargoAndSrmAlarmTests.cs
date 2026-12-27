using PlcSimulator.Core.ByteOrder;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Faults;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Core.Timing;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Devices.Stations;

namespace PlcSimulator.Devices.Tests;

public class StationCargoAndSrmAlarmTests
{
    private static ConveyorStationMachine CreateNtiMachine(string stationNo = "9001")
    {
        var config = new DeviceConfig
        {
            Id = "cv-1",
            Name = "测试输送机",
            Ip = "127.0.0.1",
            Port = 502,
            Protocol = "Modbus",
            ProtocolType = "NTI",
            Blocks = [new RegisterBlockConfig { BaseByteOffset = 0, LengthBytes = 128 }],
            Stations =
            [
                new StationConfig
                {
                    StationNo = stationNo,
                    Name = stationNo,
                    ByteOffset = 0,
                    LengthBytes = 30,
                },
            ],
        };

        var runtime = new DeviceRuntime(config, BuiltInProtocols.Nti, ByteOrderPolicy.Identity, ByteOrderPolicy.Identity);
        StationInitializer.Apply(runtime);
        return new ConveyorStationMachine(runtime.PhysicalStations[0], randomSeed: 1);
    }

    [Fact]
    public void InjectCargo_WritesAllProtocolFieldsAndTransitionsToLoaded()
    {
        ConveyorStationMachine machine = CreateNtiMachine("9001");

        machine.InjectCargo("PLT-2026-0001", goodsType: 3, taskCode: "1088", toStationNo: "9002");

        StationSnapshot snap = machine.Snapshot();
        Assert.Equal(StationState.Loaded, snap.State);
        Assert.True(snap.Loaded);
        Assert.Equal("PLT-2026-0001", snap.Barcode);
        Assert.Equal("1088", snap.TaskDisplay);
        Assert.Equal(3, machine.Station.ReadOutgoingU16("goodstype"));
        Assert.Equal(9001, machine.Station.ReadOutgoingU16("from"));
        Assert.Equal(9002, machine.Station.ReadOutgoingU16("to"));
    }

    [Fact]
    public void InjectCargo_WithoutTaskCode_RemainsLoadedAcrossTicks()
    {
        ConveyorStationMachine machine = CreateNtiMachine("9001");

        machine.InjectCargo("ONLY-BARCODE", goodsType: 2, taskCode: string.Empty, toStationNo: string.Empty);
        machine.Tick(TimeSpan.FromMilliseconds(500));

        StationSnapshot snap = machine.Snapshot();
        Assert.Equal(StationState.Loaded, snap.State);
        Assert.Equal("ONLY-BARCODE", snap.Barcode);
        Assert.Equal(string.Empty, snap.TaskDisplay);
    }

    [Fact]
    public void InjectCargo_MinimalCustomProtocol_SkipsMissingOptionalFieldsSafely()
    {
        var protocol = new ProtocolDefinition
        {
            Name = "MinimalConveyor",
            DeviceKind = ProtocolDeviceKind.Conveyor,
            Areas = new()
            {
                ["read"] = new() { MinLengthBytes = 4 },
                ["write"] = new() { MinLengthBytes = 4, SharedWith = "read" },
            },
            Fields =
            [
                new() { Area = "read", Name = "loaded", ByteOffset = 0, DataType = FieldKind.Bit, BitIndex = 0, TrueValue = 1 },
                new() { Area = "read", Name = "tasknum", ByteOffset = 2, DataType = FieldKind.U16 },
            ],
            ConveyorSemantics = new()
            {
                LoadedField = "loaded",
                TaskNumField = "tasknum",
                BarcodeField = null,
                GoodsTypeField = null,
                FromField = null,
                ToField = null,
                AutoField = null,
                FaultField = null,
                HandshakeField = null,
            },
        };

        var config = new DeviceConfig
        {
            Id = "cv-min",
            Name = "精简协议",
            Ip = "127.0.0.1",
            Protocol = "Modbus",
            ProtocolType = protocol.Name,
            Blocks = [new RegisterBlockConfig { BaseByteOffset = 0, LengthBytes = 16 }],
            Stations = [new StationConfig { StationNo = "1001", ByteOffset = 0, LengthBytes = 4 }],
        };

        var runtime = new DeviceRuntime(config, protocol, ByteOrderPolicy.Identity, ByteOrderPolicy.Identity);
        var machine = new ConveyorStationMachine(runtime.PhysicalStations[0]);

        machine.InjectCargo("IGNORED", goodsType: 9, taskCode: "55", toStationNo: "1002");

        Assert.Equal(StationState.Loaded, machine.State);
        Assert.Equal("55", machine.Snapshot().TaskDisplay);
    }

    [Fact]
    public void SrmAlarmBitmap_SetClearAndRevision_WorksAndGuardsBounds()
    {
        SrmDeviceRuntime runtime = SrmFixtures.CreateRuntime();
        long initialRev = runtime.AlarmRevision;

        Assert.Empty(runtime.GetActiveAlarmBits());
        Assert.True(runtime.SetAlarmBit(0, 0, true));
        Assert.True(runtime.SetAlarmBit(3, 5, true));
        Assert.True(runtime.SetAlarmBit(99, 7, true));
        Assert.True(runtime.AlarmRevision > initialRev);

        byte[] bytes = runtime.ReadAlarmBytes();
        Assert.Equal(100, bytes.Length);
        Assert.Equal(0x01, bytes[0]);
        Assert.Equal(1 << 5, bytes[3]);
        Assert.Equal(1 << 7, bytes[99]);

        IReadOnlyList<SrmAlarmBit> bits = runtime.GetActiveAlarmBits();
        Assert.Equal(
            [new SrmAlarmBit(0, 0), new SrmAlarmBit(3, 5), new SrmAlarmBit(99, 7)],
            bits);

        // 越界保护：返回 false 且不改变位图
        Assert.False(runtime.SetAlarmBit(-1, 0, true));
        Assert.False(runtime.SetAlarmBit(100, 0, true));
        Assert.False(runtime.SetAlarmBit(0, -1, true));
        Assert.False(runtime.SetAlarmBit(0, 8, true));

        // 清除单个位
        Assert.True(runtime.SetAlarmBit(3, 5, false));
        Assert.Equal(0, runtime.ReadAlarmBytes()[3]);
        Assert.Equal(2, runtime.GetActiveAlarmBits().Count);

        // 一键清零
        long revBeforeClear = runtime.AlarmRevision;
        runtime.ClearAlarmBitmap();
        Assert.True(runtime.AlarmRevision > revBeforeClear);
        Assert.Empty(runtime.GetActiveAlarmBits());

        // ReadAreaBytes 覆盖三区
        Assert.Equal(runtime.CommandAreaLength, runtime.ReadAreaBytes("command").Length);
        Assert.Equal(runtime.StatusAreaLength, runtime.ReadAreaBytes("status").Length);
        Assert.Equal(runtime.AlarmAreaLength, runtime.ReadAreaBytes("alarm").Length);
        Assert.Empty(runtime.ReadAreaBytes("unknown"));
    }

    [Fact]
    public void SrmAlarmBitmap_HasActiveAlarms_TracksBitChangesWithoutAllocations()
    {
        SrmDeviceRuntime runtime = SrmFixtures.CreateRuntime();

        Assert.False(runtime.HasActiveAlarms);
        Assert.True(runtime.SetAlarmBit(5, 2, true));
        Assert.True(runtime.HasActiveAlarms);
        Assert.True(runtime.SetAlarmBit(5, 2, false));
        Assert.False(runtime.HasActiveAlarms);
        Assert.True(runtime.SetAlarmBit(99, 7, true));
        Assert.True(runtime.HasActiveAlarms);
        runtime.ClearAlarmBitmap();
        Assert.False(runtime.HasActiveAlarms);
    }

    [Fact]
    public void InjectCargo_CatlAsymmetricLayout_AdvancesAndDeliversToTargetStation()
    {
        var config = new DeviceConfig
        {
            Id = "cv-catl",
            Name = "CATL测试线",
            Ip = "127.0.0.1",
            Port = 502,
            Protocol = "Modbus",
            ProtocolType = CatlProtocol.ProtocolName,
            Blocks = [new RegisterBlockConfig { BaseByteOffset = 0, LengthBytes = 128 }],
            Stations =
            [
                new StationConfig
                {
                    StationNo = "1001",
                    Name = "1001",
                    ByteOffset = 0,
                    LengthBytes = 38,
                    Simulation = new SimulationConfig { ActionDelayMs = 50, TransferDelayMs = 50, JitterMs = 0 },
                },
                new StationConfig
                {
                    StationNo = "1002",
                    Name = "1002",
                    ByteOffset = 38,
                    LengthBytes = 38,
                    Simulation = new SimulationConfig { ActionDelayMs = 50, TransferDelayMs = 50, JitterMs = 0 },
                },
            ],
        };

        var runtime = new DeviceRuntime(config, BuiltInProtocols.Catl, ByteOrderPolicy.Identity, ByteOrderPolicy.Identity);
        StationInitializer.Apply(runtime);

        var machines = new Dictionary<string, ConveyorStationMachine>(StringComparer.Ordinal);
        foreach (StationRuntime st in runtime.PhysicalStations)
        {
            machines[st.StationNo] = new ConveyorStationMachine(
                st,
                stationLookup: no => machines.GetValueOrDefault(no),
                randomSeed: 1);
        }

        ConveyorStationMachine src = machines["1001"];
        ConveyorStationMachine dst = machines["1002"];

        bool ok = src.TryInjectCargo("CATL-001", goodsType: 2, taskCode: "5001", toStationNo: "1002", out string err);
        Assert.True(ok, err);
        Assert.Equal(StationState.Loaded, src.State);

        // 推进动作、在途与送达：不能因为 CATL read.fault@5 覆盖 write.to@4..5 而丢掉目标站台 1002
        for (int i = 0; i < 8; i++)
        {
            src.Tick(TimeSpan.FromMilliseconds(30));
            dst.Tick(TimeSpan.FromMilliseconds(30));
        }

        Assert.Equal(StationState.Loaded, dst.State);
        Assert.Equal("CATL-001", dst.Snapshot().Barcode);
        Assert.Equal("5001", dst.Snapshot().TaskDisplay);
    }

    [Fact]
    public void InjectCargo_S7SeparateWriteDb_AdvancesAndDeliversToTargetStation()
    {
        var config = new DeviceConfig
        {
            Id = "cv-s7-sep",
            Name = "S7分离DB线",
            Ip = "127.0.0.1",
            Port = 102,
            Protocol = "S7",
            ProtocolType = "NTI",
            S7Conveyor = new S7ConveyorOptionsConfig
            {
                Port = 102,
                ReadDbNumber = 100,
                WriteDbNumber = 101,
            },
            Blocks = [new RegisterBlockConfig { BaseByteOffset = 0, LengthBytes = 128 }],
            Stations =
            [
                new StationConfig
                {
                    StationNo = "2001",
                    Name = "2001",
                    ByteOffset = 0,
                    LengthBytes = 30,
                    Simulation = new SimulationConfig { ActionDelayMs = 50, TransferDelayMs = 50, JitterMs = 0 },
                },
                new StationConfig
                {
                    StationNo = "2002",
                    Name = "2002",
                    ByteOffset = 30,
                    LengthBytes = 30,
                    Simulation = new SimulationConfig { ActionDelayMs = 50, TransferDelayMs = 50, JitterMs = 0 },
                },
            ],
        };

        var runtime = new DeviceRuntime(config, BuiltInProtocols.Nti, ByteOrderPolicy.Identity, ByteOrderPolicy.Identity);
        StationInitializer.Apply(runtime);

        var machines = new Dictionary<string, ConveyorStationMachine>(StringComparer.Ordinal);
        foreach (StationRuntime st in runtime.PhysicalStations)
        {
            machines[st.StationNo] = new ConveyorStationMachine(
                st,
                stationLookup: no => machines.GetValueOrDefault(no),
                randomSeed: 1);
        }

        ConveyorStationMachine src = machines["2001"];
        ConveyorStationMachine dst = machines["2002"];

        bool ok = src.TryInjectCargo("S7-SEP-01", goodsType: 1, taskCode: "7007", toStationNo: "2002", out string err);
        Assert.True(ok, err);

        for (int i = 0; i < 8; i++)
        {
            src.Tick(TimeSpan.FromMilliseconds(30));
            dst.Tick(TimeSpan.FromMilliseconds(30));
        }

        Assert.Equal(StationState.Loaded, dst.State);
        Assert.Equal("S7-SEP-01", dst.Snapshot().Barcode);
        Assert.Equal("7007", dst.Snapshot().TaskDisplay);
    }

    [Fact]
    public void TryInjectCargo_NonNumericTaskCodeOnU16Protocol_FailsAndKeepsUiAndMemoryConsistent()
    {
        ConveyorStationMachine machine = CreateNtiMachine("9001");

        bool ok = machine.TryInjectCargo("PLT-001", goodsType: 1, taskCode: "ABC-NOT-NUM", toStationNo: "9002", out string error);

        Assert.False(ok);
        Assert.NotEmpty(error);
        Assert.Equal(string.Empty, machine.Snapshot().TaskDisplay);
        Assert.Equal(0, machine.Station.ReadOutgoingU16("tasknum"));
    }

    [Fact]
    public void Catl_StaysInDoneUntilAckCleared_AndDestinationDoesNotGhostReExecute()
    {
        // BUG-B-01 & BUG-B-04
        var config = new DeviceConfig
        {
            Id = "cv-catl-done",
            Name = "CATL握手测试线",
            Ip = "127.0.0.1",
            Port = 502,
            Protocol = "Modbus",
            ProtocolType = CatlProtocol.ProtocolName,
            Blocks = [new RegisterBlockConfig { BaseByteOffset = 0, LengthBytes = 128 }],
            Stations =
            [
                new StationConfig
                {
                    StationNo = "1001",
                    Name = "1001",
                    ByteOffset = 0,
                    LengthBytes = 38,
                    Simulation = new SimulationConfig { ActionDelayMs = 40, TransferDelayMs = 40, JitterMs = 0, ClearTimeoutMs = 5000 },
                },
                new StationConfig
                {
                    StationNo = "1002",
                    Name = "1002",
                    ByteOffset = 38,
                    LengthBytes = 38,
                    Simulation = new SimulationConfig { ActionDelayMs = 40, TransferDelayMs = 40, JitterMs = 0, ClearTimeoutMs = 5000 },
                },
            ],
        };

        var runtime = new DeviceRuntime(config, BuiltInProtocols.Catl, ByteOrderPolicy.Identity, ByteOrderPolicy.Identity);
        StationInitializer.Apply(runtime);

        var machines = new Dictionary<string, ConveyorStationMachine>(StringComparer.Ordinal);
        foreach (StationRuntime st in runtime.PhysicalStations)
        {
            machines[st.StationNo] = new ConveyorStationMachine(
                st,
                stationLookup: no => machines.GetValueOrDefault(no),
                randomSeed: 1);
        }

        ConveyorStationMachine src = machines["1001"];
        ConveyorStationMachine dst = machines["1002"];

        Assert.True(src.TryInjectCargo("CATL-ACK-01", 1, "6001", "1002", out string err), err);

        for (int i = 0; i < 12; i++)
        {
            src.Tick(TimeSpan.FromMilliseconds(30));
            dst.Tick(TimeSpan.FromMilliseconds(30));
        }

        // BUG-B-01：未写入 ack=0 前，起点必须稳定停留在 Done 态且 ack==1
        Assert.Equal(StationState.Done, src.State);
        Assert.True(src.Station.TryReadInt64("read", "ack", out long ackVal, allowFallback: false));
        Assert.Equal(1, ackVal);

        // BUG-B-04：终点站台到货后跨多拍保持 Loaded，不因 read.fault@5(=1) 幽灵二次执行
        Assert.Equal(StationState.Loaded, dst.State);
        for (int i = 0; i < 10; i++)
        {
            dst.Tick(TimeSpan.FromMilliseconds(30));
            Assert.Equal(StationState.Loaded, dst.State);
        }

        // 外部 WCS 写 ack=0 后，起点正常回到 Idle
        Assert.True(src.Station.TryWriteOutgoingInt64("ack", 0));
        src.Tick(TimeSpan.FromMilliseconds(30));
        Assert.Equal(StationState.Idle, src.State);
    }

    [Fact]
    public void Catl_HeartbeatStopFault_StaysInDoneAndTriggersTimeout()
    {
        // BUG-B-02
        var faultConfig = new FaultInjectionConfig
        {
            Enabled = true,
            Rules =
            [
                new FaultRuleConfig
                {
                    Name = "suppress-catl-ack",
                    Enabled = true,
                    Effect = "HeartbeatStop",
                    StationNo = "1001",
                },
            ],
        };
        var injector = new ConfiguredFaultInjector(faultConfig);

        var config = new DeviceConfig
        {
            Id = "cv-catl-hs",
            Name = "CATL心跳抑制线",
            Ip = "127.0.0.1",
            Port = 502,
            Protocol = "Modbus",
            ProtocolType = CatlProtocol.ProtocolName,
            Blocks = [new RegisterBlockConfig { BaseByteOffset = 0, LengthBytes = 128 }],
            Stations =
            [
                new StationConfig
                {
                    StationNo = "1001",
                    Name = "1001",
                    ByteOffset = 0,
                    LengthBytes = 38,
                    Simulation = new SimulationConfig { ActionDelayMs = 40, TransferDelayMs = 40, JitterMs = 0, ClearTimeoutMs = 150 },
                },
                new StationConfig
                {
                    StationNo = "1002",
                    Name = "1002",
                    ByteOffset = 38,
                    LengthBytes = 38,
                    Simulation = new SimulationConfig { ActionDelayMs = 40, TransferDelayMs = 40, JitterMs = 0 },
                },
            ],
        };

        var runtime = new DeviceRuntime(config, BuiltInProtocols.Catl, ByteOrderPolicy.Identity, ByteOrderPolicy.Identity);
        StationInitializer.Apply(runtime);

        var machines = new Dictionary<string, ConveyorStationMachine>(StringComparer.Ordinal);
        foreach (StationRuntime st in runtime.PhysicalStations)
        {
            machines[st.StationNo] = new ConveyorStationMachine(
                st,
                randomSeed: 1,
                faultInjector: injector,
                stationLookup: no => machines.GetValueOrDefault(no));
        }

        ConveyorStationMachine src = machines["1001"];
        ConveyorStationMachine dst = machines["1002"];
        bool timedOut = false;
        src.ClearTimedOut += (_, _) => timedOut = true;

        Assert.True(src.TryInjectCargo("CATL-HS-01", 1, "6002", "1002", out string err), err);

        for (int i = 0; i < 15; i++)
        {
            src.Tick(TimeSpan.FromMilliseconds(30));
            dst.Tick(TimeSpan.FromMilliseconds(30));
        }

        Assert.Equal(StationState.Done, src.State);
        Assert.True(timedOut);
    }

    [Fact]
    public void SrmMachine_FireAlarmRejectsCommands_AndHugeDelayOverrideDoesNotOverflow()
    {
        // BUG-B-03 & BUG-B-05
        var timing = new SimulationTimingController();
        timing.SetDelayOverrides(new SimulationDelayOverrides(
            ActionDelayMs: int.MaxValue,
            TransferDelayMs: int.MaxValue,
            TravelDelayMs: int.MaxValue,
            JitterMs: int.MaxValue));

        SimulationDelayOverrides normalized = timing.Snapshot().DelayOverrides;
        Assert.Equal(SimulationTimingController.MaxDelayMs, normalized.ActionDelayMs);
        Assert.Equal(SimulationTimingController.MaxDelayMs, normalized.TravelDelayMs);

        SrmDeviceRuntime runtime = SrmFixtures.CreateRuntime();
        var machine = new SrmMachine(runtime, randomSeed: 1, timing: timing);

        // 火警下拒绝动作指令
        machine.FireAlarm = true;
        machine.SubmitCommand(SrmFixtures.Command(SrmCommandType.GetC, taskNum: 101));
        machine.Tick(TimeSpan.FromMilliseconds(50));
        Assert.Equal(SrmForkState.Idle, machine.Snapshot().Forks[0].State);

        // 清除火警后下发指令：极大延时覆写不会整型溢出导致 1 tick 瞬完
        machine.FireAlarm = false;
        machine.SubmitCommand(SrmFixtures.Command(SrmCommandType.GetC, taskNum: 102));
        machine.Tick(TimeSpan.FromMilliseconds(100));
        Assert.Equal(SrmForkState.PickLocating, machine.Snapshot().Forks[0].State);
    }

    [Fact]
    public void StationLevelS7_Reset_ClearsWriteSpaceTaskNumAndPreventsAutoRerun()
    {
        // BUG-B-06
        var config = new DeviceConfig
        {
            Id = "cv-s7-station",
            Name = "站台级S7线",
            Ip = "127.0.0.1",
            Port = 102,
            Protocol = "S7",
            ProtocolType = CatlProtocol.ProtocolName,
            S7 = new S7OptionsConfig { Port = 102 },
            Blocks = [new RegisterBlockConfig { BaseByteOffset = 0, LengthBytes = 128 }],
            Stations =
            [
                new StationConfig
                {
                    StationNo = "1001",
                    Name = "1001",
                    ByteOffset = 0,
                    WriteByteOffset = 0,
                    LengthBytes = 38,
                    S7 = new ConveyorS7StationConfig
                    {
                        Read = new S7DbRegionConfig { DbNumber = 50, ByteOffset = 0 },
                        Write = new S7DbRegionConfig { DbNumber = 51, ByteOffset = 0 },
                        WriteLength = 34,
                        Alarm = new S7DbRegionConfig { DbNumber = 71, ByteOffset = 0 },
                        AlarmLength = 4,
                    },
                    Simulation = new SimulationConfig { ActionDelayMs = 40, TransferDelayMs = 40, JitterMs = 0 },
                },
                new StationConfig
                {
                    StationNo = "1002",
                    Name = "1002",
                    ByteOffset = 38,
                    WriteByteOffset = 34,
                    LengthBytes = 38,
                    S7 = new ConveyorS7StationConfig
                    {
                        Read = new S7DbRegionConfig { DbNumber = 50, ByteOffset = 38 },
                        Write = new S7DbRegionConfig { DbNumber = 51, ByteOffset = 34 },
                        WriteLength = 34,
                        Alarm = new S7DbRegionConfig { DbNumber = 71, ByteOffset = 4 },
                        AlarmLength = 4,
                    },
                    Simulation = new SimulationConfig { ActionDelayMs = 40, TransferDelayMs = 40, JitterMs = 0 },
                },
            ],
        };

        var runtime = new DeviceRuntime(config, BuiltInProtocols.Catl, ByteOrderPolicy.Identity, ByteOrderPolicy.Identity);
        StationInitializer.Apply(runtime);

        var machines = new Dictionary<string, ConveyorStationMachine>(StringComparer.Ordinal);
        foreach (StationRuntime st in runtime.PhysicalStations)
        {
            machines[st.StationNo] = new ConveyorStationMachine(st, stationLookup: no => machines.GetValueOrDefault(no), randomSeed: 1);
        }

        ConveyorStationMachine src = machines["1001"];
        Assert.True(src.TryInjectCargo("S7-RST-01", 1, "8888", "1002", out string err), err);
        Assert.Equal(1, src.Station.ReadS7Command());

        // 复位后，WriteSpace 中 tasknum 与 S7Command 必须归零，再置有货不会自动重跑旧任务
        src.Reset();
        Assert.Equal(0, src.Station.ReadS7Command());
        Assert.Equal(string.Empty, src.Station.ReadIncomingCode("tasknum") == "0" ? string.Empty : src.Station.ReadIncomingCode("tasknum"));

        src.SetLoaded(true);
        for (int i = 0; i < 6; i++)
        {
            src.Tick(TimeSpan.FromMilliseconds(30));
        }

        Assert.Equal(StationState.Loaded, src.State);
    }
}
