using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Hosting;

namespace PlcSimulator.Integration.Tests;

public sealed class TransportDecouplingEndToEndTests
{
    [Fact]
    public async Task CustomConveyor_OverModbusTcp_TransfersU32TaskAndSupportsWcsClear()
    {
        int port = TestPorts.Next();
        var customProtocol = new ProtocolDefinition
        {
            Name = "E2ECustomCv",
            DeviceKind = ProtocolDeviceKind.Conveyor,
            Areas = new()
            {
                ["read"] = new() { MinLengthBytes = 12 },
                ["write"] = new() { MinLengthBytes = 12, SharedWith = "read" },
            },
            Fields =
            [
                new() { Area = "read", Name = "loaded", ByteOffset = 0, DataType = FieldKind.Bit, BitIndex = 0, TrueValue = 1, FalseValue = 0 },
                new() { Area = "read", Name = "auto", ByteOffset = 0, DataType = FieldKind.Bit, BitIndex = 1, TrueValue = 1, FalseValue = 0 },
                new() { Area = "read", Name = "fault", ByteOffset = 0, DataType = FieldKind.Bit, BitIndex = 2, TrueValue = 1, FalseValue = 0 },
                new() { Area = "read", Name = "ack", ByteOffset = 1, DataType = FieldKind.U8 },
                new() { Area = "read", Name = "tasknum", ByteOffset = 2, DataType = FieldKind.U32, ByteOrder = FieldByteOrder.LittleEndian },
                new() { Area = "read", Name = "to", DataType = FieldKind.U16, ByteIndices = [7, 6], ByteOrder = FieldByteOrder.BigEndian },
            ],
            ConveyorSemantics = new ConveyorSemanticsConfig
            {
                HandshakeField = "ack",
                DefaultSetValue = 5,
                DefaultClearValue = 0,
                GoodsTypeField = null,
                FromField = null,
                BarcodeField = null,
            },
        };

        var config = new SimulatorConfig
        {
            Server = new() { Listen = [new() { Ip = "127.0.0.1", Port = port }], AcceptAnySlaveId = true },
            Protocols = { ["E2ECustomCv"] = customProtocol },
            Devices =
            [
                new()
                {
                    Id = "cv-e2e",
                    Ip = "127.0.0.1",
                    Port = port,
                    SlaveId = 1,
                    Protocol = "Modbus",
                    ProtocolType = "E2ECustomCv",
                    Blocks = [new() { BaseByteOffset = 0, LengthBytes = 32 }],
                    Stations =
                    [
                        new() { StationNo = "1001", ByteOffset = 0, LengthBytes = 12, Simulation = new() { ActionDelayMs = 150, TransferDelayMs = 0, JitterMs = 0 } },
                        new() { StationNo = "1002", ByteOffset = 12, LengthBytes = 12, Simulation = new() { ActionDelayMs = 150, TransferDelayMs = 0, JitterMs = 0 } },
                    ],
                },
            ],
        };

        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();

        using var client = new MiniWcsClient("127.0.0.1", port);
        byte[] initial = client.ReadBytes(0, 24);
        // bit1 (auto)=1, bit0 (loaded)=0 -> 0x02
        Assert.Equal(0x02, initial[0]);

        // 触发站台 1001 进货，再通过 Modbus FC16 写 U32 任务号 + 离散字节目标 1002
        host.Engine.Enqueue(() => host.Engine.Find("1001")!.SetLoaded(true));
        await WaitUntilAsync(() => (client.ReadBytes(0, 2)[0] & 0x01) != 0);

        byte[] taskAndTarget = new byte[6]; // bytes 2..7
        BinaryPrimitives.WriteUInt32LittleEndian(taskAndTarget.AsSpan(0, 4), 123456);
        taskAndTarget[5] = 0x03; // to -> byteIndices [7,6], 所以 byte 7 = high byte 0x03, byte 6 = low byte 0xEA (= 1002)
        taskAndTarget[4] = 0xEA;
        client.WriteBytes(1, taskAndTarget);

        await WaitUntilAsync(() => (client.ReadBytes(6, 2)[0] & 0x01) != 0);
        byte[] sourceArrived = client.ReadBytes(0, 12);
        Assert.Equal(5, sourceArrived[1]); // 源站台置握手 ack = DefaultSetValue (5)

        byte[] destArrived = client.ReadBytes(6, 12);
        Assert.Equal(123456u, BinaryPrimitives.ReadUInt32LittleEndian(destArrived.AsSpan(2, 4)));

        // 清零 1002 任务号触发 WCS 清空
        client.WriteBytes(7, [0, 0, 0, 0]); // station 1002 byte 14..17 (word 7..8)
        await WaitUntilAsync(() => (client.ReadBytes(6, 2)[0] & 0x01) == 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conveyor_OverS7Tcp_SupportsSharedAndSplitDbs(bool sharedDb)
    {
        int port = TestPorts.Next();
        var config = new SimulatorConfig
        {
            Devices =
            [
                new()
                {
                    Id = "cv-s7",
                    Ip = "127.0.0.1",
                    Protocol = "S7",
                    ProtocolType = "NTI",
                    S7Conveyor = new S7ConveyorOptionsConfig
                    {
                        Port = port,
                        ReadDbNumber = 10,
                        ReadDbByteOffset = 0,
                        WriteDbNumber = sharedDb ? null : 11,
                        WriteDbByteOffset = 0,
                    },
                    Blocks = [new() { BaseByteOffset = 0, LengthBytes = 64 }],
                    Stations =
                    [
                        new() { StationNo = "1001", ByteOffset = 0, LengthBytes = 30, Simulation = new() { ActionDelayMs = 150, TransferDelayMs = 0, JitterMs = 0 } },
                        new() { StationNo = "1002", ByteOffset = 30, LengthBytes = 30, Simulation = new() { ActionDelayMs = 150, TransferDelayMs = 0, JitterMs = 0 } },
                    ],
                },
            ],
        };

        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();

        using var s7 = await S7TestClient.ConnectAsync(port);
        byte[] readArea = await s7.ReadAsync(10, 0, 60);
        // NTI 初始无货+自动 = 0x0300
        Assert.Equal(0x0300, BinaryPrimitives.ReadUInt16BigEndian(readArea.AsSpan(28, 2)));

        if (!sharedDb)
        {
            // 分离 DB 模式下，写只读 DB 10 返回 ObjectNotFound/AccessDenied（非 0xFF）。
            Assert.NotEqual(0xFF, await s7.WriteAsync(10, 0, [0, 1]));
        }

        host.Engine.Enqueue(() => host.Engine.Find("1001")!.SetLoaded(true));
        await WaitUntilAsync(async () =>
        {
            byte[] buf = await s7.ReadAsync(10, 0, 30);
            return (BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(28, 2)) & 0x0100) == 0;
        });

        int writeDb = sharedDb ? 10 : 11;
        byte[] writeCmd = new byte[8];
        BinaryPrimitives.WriteUInt16BigEndian(writeCmd.AsSpan(0, 2), 9001); // tasknum
        BinaryPrimitives.WriteUInt16BigEndian(writeCmd.AsSpan(2, 2), 1);    // goodstype
        BinaryPrimitives.WriteUInt16BigEndian(writeCmd.AsSpan(4, 2), 1001); // from
        BinaryPrimitives.WriteUInt16BigEndian(writeCmd.AsSpan(6, 2), 1002); // to
        Assert.Equal(0xFF, await s7.WriteAsync(writeDb, 0, writeCmd));

        await WaitUntilAsync(async () =>
        {
            byte[] buf = await s7.ReadAsync(10, 30, 30);
            return BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(0, 2)) == 9001
                && (BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(28, 2)) & 0x0100) == 0;
        });

        // 写零清任务号。
        Assert.Equal(0xFF, await s7.WriteAsync(writeDb, 30, [0, 0]));
        await WaitUntilAsync(async () =>
        {
            byte[] buf = await s7.ReadAsync(10, 30, 30);
            return (BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(28, 2)) & 0x0100) != 0;
        });
    }

    [Fact]
    public async Task Conveyor_OverS7Tcp_SplitDbCatl_StaysInDoneUntilWcsClearsWriteAck()
    {
        // NEW-A-01 端到端 S7 TCP 回归：设备级 S7 分离 DB + CATL 协议
        int port = TestPorts.Next();
        var config = new SimulatorConfig
        {
            Devices =
            [
                new()
                {
                    Id = "cv-s7-catl-split",
                    Ip = "127.0.0.1",
                    Protocol = "S7",
                    ProtocolType = CatlProtocol.ProtocolName,
                    S7Conveyor = new S7ConveyorOptionsConfig
                    {
                        Port = port,
                        ReadDbNumber = 100,
                        ReadDbByteOffset = 0,
                        WriteDbNumber = 101,
                        WriteDbByteOffset = 0,
                    },
                    Blocks = [new() { BaseByteOffset = 0, LengthBytes = 128 }],
                    Stations =
                    [
                        new() { StationNo = "1001", ByteOffset = 0, LengthBytes = 38, Simulation = new() { ActionDelayMs = 60, TransferDelayMs = 60, JitterMs = 0, ClearTimeoutMs = 5000 } },
                        new() { StationNo = "1002", ByteOffset = 38, LengthBytes = 38, Simulation = new() { ActionDelayMs = 60, TransferDelayMs = 60, JitterMs = 0, ClearTimeoutMs = 5000 } },
                    ],
                },
            ],
        };

        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();

        using var s7 = await S7TestClient.ConnectAsync(port);

        host.Engine.Enqueue(() => host.Engine.Find("1001")!.SetLoaded(true));
        await WaitUntilAsync(() => host.Engine.Find("1001")!.State == Devices.Stations.StationState.Loaded);

        byte[] writeCmd = new byte[34];
        BinaryPrimitives.WriteUInt16BigEndian(writeCmd.AsSpan(4, 2), 1002); // to
        BinaryPrimitives.WriteUInt16BigEndian(writeCmd.AsSpan(6, 2), 1);    // goodstype
        BinaryPrimitives.WriteUInt16BigEndian(writeCmd.AsSpan(10, 2), 6201); // tasknum
        BinaryPrimitives.WriteUInt16BigEndian(writeCmd.AsSpan(32, 2), 1001); // from
        Assert.Equal(0xFF, await s7.WriteAsync(101, 0, writeCmd));

        await WaitUntilAsync(() => host.Engine.Find("1001")!.State == Devices.Stations.StationState.Done);
        await Task.Delay(200);
        Assert.Equal(Devices.Stations.StationState.Done, host.Engine.Find("1001")!.State);

        byte[] readArea = await s7.ReadAsync(100, 0, 38);
        Assert.Equal(1, readArea[32]); // read.ack == 1

        // 外部 WCS 向写 DB101 偏移 32 写入 0 应答清零后，站台复位至 Idle 且读 DB100[32] 归零
        Assert.Equal(0xFF, await s7.WriteAsync(101, 32, [0]));
        await WaitUntilAsync(() => host.Engine.Find("1001")!.State == Devices.Stations.StationState.Idle);
        byte[] clearedArea = await s7.ReadAsync(100, 0, 38);
        Assert.Equal(0, clearedArea[32]);
    }

    [Theory]
    [InlineData(CommandTriggerMode.FullPayload)]
    [InlineData(CommandTriggerMode.OnFieldWrite)]
    public async Task Srm_OverModbusTcp_SupportsFullPayloadAndOnFieldWrite(CommandTriggerMode triggerMode)
    {
        int port = TestPorts.Next();
        ProtocolDefinition srmProto = BuiltInProtocols.Srm.Clone($"SrmMb_{triggerMode}");
        srmProto.Areas["command"].PayloadOffset = 0;
        srmProto.Areas["command"].TriggerMode = triggerMode;
        srmProto.Areas["command"].TriggerField = "commandtype";

        var config = new SimulatorConfig
        {
            Server = new() { Listen = [new() { Ip = "127.0.0.1", Port = port }], AcceptAnySlaveId = true },
            Protocols = { [srmProto.Name] = srmProto },
            Devices =
            [
                new()
                {
                    Id = "srm-mb",
                    Ip = "127.0.0.1",
                    Port = port,
                    SlaveId = 1,
                    Protocol = "Modbus",
                    DeviceType = "Srm",
                    ProtocolType = srmProto.Name,
                    ModbusSrm = new() { CommandByteOffset = 0, StatusByteOffset = 40, AlarmByteOffset = 80, CommandPayloadOffset = 0 },
                    Srm = new() { ForkCount = 1, TravelDelayMs = 80, ActionDelayMs = 80, JitterMs = 0, StationPoints = { ["P1"] = 2, ["P2"] = 3 } },
                },
            ],
        };

        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();

        using var client = new MiniWcsClient("127.0.0.1", port);
        Assert.Equal(SrmFunctionReport.Idle, client.ReadBytes(20, 24)[6]);

        byte[] cmd = new byte[24]; // 23 bytes payload padded to 24 for FC16
        BinaryPrimitives.WriteUInt16BigEndian(cmd.AsSpan(2, 2), 555);
        cmd[4] = SrmCommandType.GetC;
        cmd[5] = 1;
        cmd[8] = 2; // P1

        if (triggerMode == CommandTriggerMode.FullPayload)
        {
            client.WriteBytes(0, cmd);
        }
        else
        {
            // 先写任务号 (byte 2..3)，再单独写 commandtype+forkno (byte 4..5, 寄存器 2) 立即触发！
            client.WriteSingleRegister(1, 555);
            client.WriteSingleRegister(4, 0x0200);
            await Task.Delay(120);
            Assert.Equal(0, host.SrmDevices[0].PendingCommandCount);

            client.WriteSingleRegister(2, (ushort)((SrmCommandType.GetC << 8) | 1));
        }

        await WaitUntilAsync(() => client.ReadBytes(20, 24)[6] == SrmFunctionReport.GetDone);
        byte[] done = client.ReadBytes(20, 24);
        Assert.Equal(555, BinaryPrimitives.ReadUInt16BigEndian(done.AsSpan(4, 2)));
        Assert.Equal(SrmForkStatusBits.Fork1, done[8]);
    }

    [Fact]
    public async Task CustomSrm_OverS7Tcp_UsesCustomCodesAndDiscreteByteIndices()
    {
        int port = TestPorts.Next();
        var customSrm = new ProtocolDefinition
        {
            Name = "E2ECustomSrm",
            DeviceKind = ProtocolDeviceKind.Srm,
            Areas = new()
            {
                ["command"] = new() { MinLengthBytes = 12, PayloadOffset = 0 },
                ["status"] = new() { MinLengthBytes = 12, PayloadOffset = 0 },
                ["alarm"] = new() { MinLengthBytes = 4, PayloadOffset = 0 },
            },
            Fields =
            [
                new() { Area = "command", Name = "fork1tasknum", DataType = FieldKind.U32, ByteIndices = [3, 2, 1, 0], ByteOrder = FieldByteOrder.LittleEndian },
                new() { Area = "command", Name = "commandtype", ByteOffset = 4, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "forkno", ByteOffset = 5, DataType = FieldKind.U8 },
                new() { Area = "command", Name = "actionpoint", ByteOffset = 6, DataType = FieldKind.U16 },

                new() { Area = "status", Name = "fork1tasknum", DataType = FieldKind.U32, ByteIndices = [3, 2, 1, 0], ByteOrder = FieldByteOrder.LittleEndian },
                new() { Area = "status", Name = "report", ByteOffset = 4, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "mode", ByteOffset = 5, DataType = FieldKind.U8 },
                new() { Area = "status", Name = "fork1_loaded", ByteOffset = 6, DataType = FieldKind.Bit, BitIndex = 4 },
            ],
            SrmSemantics = new SrmSemanticsConfig
            {
                NoFunc = 0,
                GetC = 50,
                PutC = 60,
                Idle = 9,
                GetPosRunning = 51,
                GetDone = 59,
                PutPosRunning = 61,
                PutDone = 69,
                StatusFork1LoadedField = "fork1_loaded",
            },
        };

        var config = new SimulatorConfig
        {
            Protocols = { ["E2ECustomSrm"] = customSrm },
            Devices =
            [
                new()
                {
                    Id = "srm-custom-s7",
                    Ip = "127.0.0.1",
                    Protocol = "S7",
                    DeviceType = "Srm",
                    ProtocolType = "E2ECustomSrm",
                    Srm = new() { ForkCount = 1, TravelDelayMs = 80, ActionDelayMs = 80, JitterMs = 0, StationPoints = { ["P1"] = 2 } },
                    S7 = new()
                    {
                        Port = port,
                        CommandPayloadOffset = 0,
                        Command = new() { DbNumber = 60, ByteOffset = 0 },
                        Status = new() { DbNumber = 61, ByteOffset = 0 },
                        Alarm = new() { DbNumber = 70, ByteOffset = 0 },
                        StatusLength = 12,
                        AlarmLength = 4,
                    },
                },
            ],
        };

        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();

        using var s7 = await S7TestClient.ConnectAsync(port);
        byte[] idle = await s7.ReadAsync(61, 0, 12);
        Assert.Equal(9, idle[4]);

        byte[] cmd = new byte[12];
        Assert.True(FieldCodec.TryWriteInt64(cmd, customSrm.Fields[0], null, 770001));
        cmd[4] = 50; // GetC
        cmd[5] = 1;  // Fork 1
        BinaryPrimitives.WriteUInt16BigEndian(cmd.AsSpan(6, 2), 2); // P1

        Assert.Equal(0xFF, await s7.WriteAsync(60, 0, cmd));
        await WaitUntilAsync(async () => (await s7.ReadAsync(61, 0, 12))[4] == 59);

        byte[] done = await s7.ReadAsync(61, 0, 12);
        Assert.Equal(59, done[4]);
        Assert.NotEqual(0, done[6] & (1 << 4));
        Assert.True(FieldCodec.TryReadInt64(done, customSrm.Fields[4], null, out long statusTask));
        Assert.Equal(770001, statusTask);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate())
        {
            await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!await predicate())
        {
            await Task.Delay(25, timeout.Token);
        }
    }

    private sealed class S7TestClient : IDisposable
    {
        private readonly TcpClient _tcp = new();
        private ushort _reference;

        public static async Task<S7TestClient> ConnectAsync(int port)
        {
            var client = new S7TestClient();
            await client._tcp.ConnectAsync(IPAddress.Loopback, port);
            byte[] cc = await client.ExchangeAsync(Convert.FromHexString("0300001611E00000000100C1020100C2020101C0010A"));
            Assert.Equal(0xD0, cc[5]);
            byte[] setup = await client.JobAsync([0xF0, 0, 0, 1, 0, 1, 3, 0xC0], []);
            Assert.Equal(0, setup[17]);
            Assert.Equal(0, setup[18]);
            return client;
        }

        public async Task<byte[]> ReadAsync(int db, int offset, int length)
        {
            byte[] response = await JobAsync(Parameters(4, db, offset, length), []);
            Assert.Equal(0xFF, response[21]);
            return response[25..];
        }

        public async Task<byte> WriteAsync(int db, int offset, byte[] bytes)
        {
            byte[] data = new byte[4 + bytes.Length];
            data[1] = 4;
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), (ushort)(bytes.Length * 8));
            bytes.CopyTo(data, 4);
            return (await JobAsync(Parameters(5, db, offset, bytes.Length), data))[21];
        }

        private static byte[] Parameters(byte function, int db, int offset, int length)
        {
            byte[] p = [function, 1, 0x12, 0x0A, 0x10, 2, 0, 0, 0, 0, 0x84, 0, 0, 0];
            BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(6), (ushort)length);
            BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(8), (ushort)db);
            int bits = offset * 8;
            p[11] = (byte)(bits >> 16);
            p[12] = (byte)(bits >> 8);
            p[13] = (byte)bits;
            return p;
        }

        private Task<byte[]> JobAsync(byte[] parameters, byte[] data)
        {
            byte[] frame = new byte[17 + parameters.Length + data.Length];
            frame[0] = 3;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)frame.Length);
            frame[4] = 2; frame[5] = 0xF0; frame[6] = 0x80; frame[7] = 0x32; frame[8] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(11), ++_reference);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(13), (ushort)parameters.Length);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(15), (ushort)data.Length);
            parameters.CopyTo(frame, 17);
            data.CopyTo(frame, 17 + parameters.Length);
            return ExchangeAsync(frame);
        }

        private async Task<byte[]> ExchangeAsync(byte[] request)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            NetworkStream stream = _tcp.GetStream();
            await stream.WriteAsync(request, timeout.Token);
            byte[] header = new byte[4];
            await stream.ReadExactlyAsync(header, timeout.Token);
            byte[] response = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2))];
            header.CopyTo(response, 0);
            await stream.ReadExactlyAsync(response.AsMemory(4), timeout.Token);
            return response;
        }

        public void Dispose() => _tcp.Dispose();
    }
}
