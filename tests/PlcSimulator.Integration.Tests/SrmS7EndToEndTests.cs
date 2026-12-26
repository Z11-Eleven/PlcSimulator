using Client = PlcSimulator.Integration.Tests.MiniWcsS7Client;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Hosting;
using PlcSimulator.Protocol.S7;
using PlcSimulator.Core.Frames;
using System.Collections.Concurrent;

namespace PlcSimulator.Integration.Tests;

public class SrmS7EndToEndTests
{
    [Fact]
    public async Task RackCycle_ActionPoint1_InteractionEnabled_CompletesWithoutConveyor()
    {
        var config = Config(0);
        config.Devices[0].Srm!.Interaction.Enabled = true;
        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();
        using var client = await Client.ConnectAsync(config.Devices[0].S7!.Port);
        Assert.Equal(0xFF, await client.WriteAsync(60, 0, Command(0, SrmCommandType.GetC, 12345, 1)));
        byte[] pick = await WaitAsync(client, SrmFunctionReport.GetDone);
        Assert.Equal(SrmForkStatusBits.Fork1, pick[8]);
        Assert.Equal(1, pick[10]);
        Assert.Equal(0xFF, await client.WriteAsync(60, 0, Command(0, SrmCommandType.PutC, 12345, 1)));
        byte[] put = await WaitAsync(client, SrmFunctionReport.PutDone);
        Assert.Equal(0, put[8]);
        Assert.Equal(1, put[10]);
    }

    [Fact]
    public async Task LinkedCycle_S7Commands_ConveyorClearsThenReports1000()
    {
        var coordinator = new DeviceInteractionCoordinator();
        var srmConfig = Config(0);
        var options = srmConfig.Devices[0].Srm!;
        options.Interaction.Enabled = true;
        options.StationPoints = new() { ["1271"] = 2, ["1273"] = 3 };
        options.PickStations = ["1271"];
        options.PutStations = ["1273"];
        int conveyorPort = TestPorts.Next();
        var conveyorConfig = TestConfigFactory.BuildConveyor(conveyorPort, "1271", "1273");
        conveyorConfig.Devices[0].Stations[0].Simulation.Initial.Loaded = true;
        conveyorConfig.Devices[0].Stations[0].Simulation.Initial.Barcode = "PICK";
        conveyorConfig.Devices[0].Stations[1].Simulation.Initial.Barcode = "WCS-PUT";
        await using var srm = SimulatorHost.Create(srmConfig, coordinator: coordinator);
        await using var conveyor = SimulatorHost.Create(conveyorConfig, coordinator: coordinator);
        await conveyor.StartAsync(); await srm.StartAsync();
        using var client = await Client.ConnectAsync(srmConfig.Devices[0].S7!.Port);
        Assert.Equal(0xFF, await client.WriteAsync(60, 0, Command(0, SrmCommandType.GetC, 12345, 2)));
        await WaitAsync(client, SrmFunctionReport.GetDone);
        Assert.False(conveyor.Engine.Find("1271")!.Snapshot().Loaded);
        Assert.Equal(string.Empty, conveyor.Devices[0].Stations[0].ReadOutgoingAscii("barcode"));
        Assert.Equal(0xFF, await client.WriteAsync(60, 0, Command(0, SrmCommandType.PutC, 12345, 3)));
        await WaitAsync(client, SrmFunctionReport.PutDone);
        using var modbus = new MiniWcsClient("127.0.0.1", conveyorPort);
        byte[] bytes = modbus.ReadBytes(15, 30);
        Assert.Equal(1000, BinaryPrimitives.ReadUInt16BigEndian(bytes));
        Assert.True(conveyor.Engine.Find("1273")!.Snapshot().Loaded);
        Assert.Equal("WCS-PUT", conveyor.Devices[0].Stations[1].ReadOutgoingAscii("barcode"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Move_MatchingWriteLayout_ReportsRunningThenDone(int payloadOffset)
    {
        var config = Config(payloadOffset);
        config.Devices[0].Srm!.TravelDelayMs = 300;
        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();
        using var client = await Client.ConnectAsync(config.Devices[0].S7!.Port);
        Assert.Equal(0xFF, await client.WriteAsync(60, 0, Command(payloadOffset, SrmCommandType.PosGet, 1199, 5)));
        await WaitAsync(client, SrmFunctionReport.PosGetRunning);
        byte[] done = await WaitAsync(client, SrmFunctionReport.PosGetDone);
        Assert.Equal(5, done[10]);
    }

    [Fact]
    public async Task Move_23ByteWriteWithOffset2_DoesNotSubmitIncompletePayload()
    {
        var config = Config(2);
        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();
        using var client = await Client.ConnectAsync(config.Devices[0].S7!.Port);
        Assert.Equal(0xFF, await client.WriteAsync(60, 0, Command(0, SrmCommandType.PosGet, 1199, 5)));
        await Task.Delay(200);
        Assert.Equal(SrmFunctionReport.Idle, (await client.ReadAsync(61, 0, 74))[6]);
        Assert.Equal(0, host.SrmDevices[0].PendingCommandCount);
    }

    [Fact]
    public async Task WriteLog_ContainsDbAddressAndItemReturnCode()
    {
        var config = Config(0);
        var log = new RingBufferFrameLog();
        var entries = new ConcurrentQueue<FrameLogEntry>();
        log.EntryAdded += (_, entry) => entries.Enqueue(entry);
        await using var host = SimulatorHost.Create(config, log);
        await host.StartAsync();
        using var client = await Client.ConnectAsync(config.Devices[0].S7!.Port);
        await client.WriteAsync(60, 0, Command(0, SrmCommandType.PosGet, 1199, 5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!entries.Any(e => e.Direction == FrameDirection.Sent && e.Summary.Contains("项返回码 FF")))
        {
            await Task.Delay(10, timeout.Token);
        }
        Assert.Contains(entries, e => e.Direction == FrameDirection.Received
            && e.Summary.StartsWith("[S7] 写入 DB60.0") && e.Summary.Contains("数量 23"));
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(0, 2)]
    public async Task DbReadWrite_PickPutClear_PreservesSocketFields(int payloadOffset, byte forkNo)
    {
        var config = Config(payloadOffset);
        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();
        using var client = await Client.ConnectAsync(config.Devices[0].S7!.Port);
        byte[] idle = await client.ReadAsync(61, 0, 74);
        Assert.Equal(SrmFunctionMode.Standby, idle[7]);
        byte[] command = Command(payloadOffset, SrmCommandType.GetC, 0x1234, 2, forkNo);
        Assert.Equal(0xFF, await client.WriteAsync(60, 0, command));
        Assert.Equal(command, await client.ReadAsync(60, 0, command.Length));
        byte[] pick = await WaitAsync(client, SrmFunctionReport.GetDone);
        int taskOffset = forkNo == 1 ? 4 : 2;
        Assert.Equal(0x1234, BinaryPrimitives.ReadUInt16BigEndian(pick.AsSpan(taskOffset)));
        Assert.Equal(forkNo == 1 ? SrmForkStatusBits.Fork1 : SrmForkStatusBits.Fork2, pick[8]);
        Assert.Equal(0xFF, await client.WriteAsync(60, 0, Command(payloadOffset, SrmCommandType.PutC, 0x1234, 3, forkNo)));
        byte[] put = await WaitAsync(client, SrmFunctionReport.PutDone);
        Assert.Equal(0, put[8]);
        Assert.Equal(3, put[10]);
        Assert.Equal(0xFF, await client.WriteAsync(60, 0, Command(payloadOffset, SrmCommandType.NoFunc, 0, 1)));
        byte[] cleared = await WaitAsync(client, SrmFunctionReport.Idle);
        Assert.All(cleared[2..6], b => Assert.Equal(0, b));
        Assert.Equal(0, cleared[9]);
        Assert.All(await client.ReadAsync(70, 0, 100), b => Assert.Equal(0, b));
        Assert.Equal(3, await client.WriteAsync(61, 0, new byte[23]));
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(host.IsRunning);
    }

    [Fact]
    public async Task SplitWrites_UnfinishedPayload_DoesNotExecuteUntilComplete()
    {
        var config = Config(2);
        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();
        using var client = await Client.ConnectAsync(config.Devices[0].S7!.Port);
        byte[] command = Command(2, SrmCommandType.GetC, 1001, 2);
        Assert.Equal(0xFF, await client.WriteAsync(60, 0, command[..15]));
        await Task.Delay(200);
        Assert.Equal(SrmFunctionReport.Idle, (await client.ReadAsync(61, 0, 74))[6]);
        Assert.Equal(0xFF, await client.WriteAsync(60, 15, command[15..]));
        await WaitAsync(client, SrmFunctionReport.GetDone);
        Assert.Equal(5, await client.WriteAsync(60, 25, new byte[2]));
    }

    [Fact]
    public async Task Start_PortOccupied_ReleasesEarlierListener()
    {
        int free = TestPorts.Next();
        var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        try
        {
            var runtime = PlcSimulator.Devices.Srm.SrmDeviceRuntime.Create(Config(2).Devices[0]);
            await using var server = new S7TcpServer([
                new(IPAddress.Loopback, free, runtime),
                new(IPAddress.Loopback, ((IPEndPoint)occupied.LocalEndpoint).Port, runtime)]);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync());
            Assert.IsType<SocketException>(ex.InnerException);
            Assert.False(server.IsRunning);
            var probe = new TcpListener(IPAddress.Loopback, free);
            probe.Start();
            probe.Stop();
        }
        finally
        {
            occupied.Stop();
        }
    }

    private static SimulatorConfig Config(int offset) => new()
    {
        Server = new() { Listen = [] },
        Devices = [new()
        {
            Id = "s7-test", Ip = "127.0.0.1", Protocol = "S7", ProtocolType = "SRM", DeviceType = "Srm",
            S7 = new() { Port = TestPorts.Next(), CommandPayloadOffset = offset },
            Srm = new() { TravelDelayMs = 50, ActionDelayMs = 50, JitterMs = 0, ForkCount = 2 }
        }]
    };

    private static byte[] Command(int offset, byte type, ushort task, byte point, byte forkNo = 1)
    {
        byte[] bytes = new byte[offset == 2 ? 26 : 23];
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset + (forkNo == 1 ? 2 : 0)), task);
        bytes[offset + 4] = type;
        bytes[offset + 5] = 1;
        bytes[offset + 7] = forkNo;
        bytes[offset + 8] = point;
        return bytes;
    }

    private static async Task<byte[]> WaitAsync(Client client, byte report)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            byte[] status = await client.ReadAsync(61, 0, 74);
            if (status[6] == report)
            {
                return status;
            }
            await Task.Delay(20, timeout.Token);
        }
    }

}
