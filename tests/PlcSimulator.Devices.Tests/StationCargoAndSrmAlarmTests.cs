using PlcSimulator.Core.ByteOrder;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;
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
}
