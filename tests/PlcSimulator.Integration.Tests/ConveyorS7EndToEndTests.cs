using PlcSimulator.Core.Protocols;
using System.Buffers.Binary;
using System.Text;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Devices.Stations;
using PlcSimulator.Hosting;

namespace PlcSimulator.Integration.Tests;

public class ConveyorS7EndToEndTests
{
    private static SimulatorConfig Config(string protocol = "NTI")
    {
        var config = TestConfigFactory.BuildConveyor(TestPorts.Next(), 100, 0, "1001", "1002");
        config.Server.Listen = [];
        var device = config.Devices[0];
        device.Protocol = "S7";
        device.ProtocolType = protocol;
        device.S7 = new() { Port = device.Port };
        device.ReadByteOrderPolicy = null;
        device.Blocks[0].LengthBytes = 200;
        for (int i = 0; i < 2; i++)
        {
            var station = device.Stations[i];
            station.ByteOffset = i * 50;
            station.LengthBytes = protocol == "CATL" ? 40 : 30;
            station.Simulation.TransferDelayMs = 100;
            station.S7 = new()
            {
                Read = new() { DbNumber = 201, ByteOffset = 11 + i * 50 },
                Write = new() { DbNumber = 202, ByteOffset = 21 + i * 50 }, WriteLength = protocol == "CATL" ? 34 : 30,
                Alarm = new() { DbNumber = 203, ByteOffset = 5 + i * 4 }, AlarmLength = 4,
            };
        }
        device.Stations[0].Simulation.Initial.Loaded = true;
        return config;
    }

    private static async Task Wait(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!condition()) { await Task.Delay(10, timeout.Token); }
    }

    private static byte[] Command(string protocol = "NTI")
    {
        byte[] bytes = new byte[protocol == "CATL" ? 34 : 30];
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(protocol == "CATL" ? 10 : 0), 1234);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(protocol == "CATL" ? 6 : 2), 7);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(protocol == "CATL" ? 32 : 4), 1001);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(protocol == "CATL" ? 4 : 6), 1002);
        Encoding.ASCII.GetBytes("PALLET-123").CopyTo(bytes, 12);
        return bytes;
    }

    [Theory]
    [InlineData("NTI", false)]
    [InlineData("NTI", true)]
    [InlineData("CATL", false)]
    public async Task Transfer_SeparateDbsAndOddOffsets_PreservesStatusAndCompletesHandshake(string protocol, bool sharedDb)
    {
        var config = Config(protocol);
        if (sharedDb)
        {
            foreach (var station in config.Devices[0].Stations)
            {
                station.S7!.Write.DbNumber = station.S7.Read.DbNumber;
                station.S7.Write.ByteOffset = station.S7.Read.ByteOffset;
            }
        }
        int writeDb = config.Devices[0].Stations[0].S7!.Write.DbNumber;
        int writeOffset = config.Devices[0].Stations[0].S7!.Write.ByteOffset;
        Assert.True(ConfigLoader.Validate(config).IsValid);
        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();
        Assert.Single(host.Devices);
        Assert.Empty(host.SrmDevices);
        using var client = await MiniWcsS7Client.ConnectAsync(config.Devices[0].S7!.Port);
        Assert.Equal(255, await client.WriteAsync(writeDb, writeOffset, Command(protocol)));
        byte[] state = await client.ReadAsync(201, 11, protocol == "CATL" ? 40 : 30);
        if (protocol == "NTI") { Assert.Equal(0x0200, BinaryPrimitives.ReadUInt16BigEndian(state.AsSpan(28))); }
        else
        {
            Assert.Equal(2, state[2]); // 写入区 command@2 不能覆盖读取区手自动@2。
            await Task.Delay(200);
            Assert.Equal(StationState.Loaded, host.Engine.Find("1001")!.State);
            Assert.Equal(255, await client.WriteAsync(writeDb, writeOffset + 2, new byte[] { 0, 1 }));
        }
        await Wait(() => host.Engine.Find("1001")!.State == StationState.Done);
        // NEW-A-02：确认进入 Done 后不会因 DepartToTarget 提前清零 S7Command 而在下一拍秒回 Idle
        await Task.Delay(180);
        Assert.Equal(StationState.Done, host.Engine.Find("1001")!.State);
        byte[] target = await client.ReadAsync(201, 61, protocol == "CATL" ? 40 : 30);
        Assert.Equal(1234, BinaryPrimitives.ReadUInt16BigEndian(target.AsSpan(protocol == "CATL" ? 10 : 0)));
        Assert.Equal("PALLET-123", Encoding.ASCII.GetString(target, 12, 16).TrimEnd('\0'));
        Assert.All(await client.ReadAsync(203, 5, 8), b => Assert.Equal(0, b));
        byte[] done = await client.ReadAsync(201, 11, protocol == "CATL" ? 40 : 30);
        if (protocol == "NTI") { Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(done.AsSpan(8))); }
        else { Assert.Equal(1, done[32]); }
        Assert.Equal(255, await client.WriteAsync(writeDb, writeOffset + (protocol == "CATL" ? 2 : 8), new byte[] { 0, (byte)(protocol == "CATL" ? 0 : 2) }));
        await Wait(() => host.Engine.Find("1001")!.State == StationState.Idle);
        Assert.Equal(0, (await client.ReadAsync(201, 11, 40))[protocol == "CATL" ? 32 : 9]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clear_DuringActionOrTransfer_CancelsCargoAndTask(bool transferring)
    {
        var config = Config();
        config.Devices[0].Stations[0].Simulation.ActionDelayMs = 200;
        config.Devices[0].Stations[0].Simulation.TransferDelayMs = 400;
        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();
        using var client = await MiniWcsS7Client.ConnectAsync(config.Devices[0].S7!.Port);
        await client.WriteAsync(202, 21, Command());
        await Wait(() => host.Engine.Find("1001")!.State == (transferring ? StationState.Transferring : StationState.Executing));
        Assert.Equal(255, await client.WriteAsync(202, 21, new byte[2]));
        await Wait(() => host.Engine.Find("1001")!.State == StationState.Idle);
        await Task.Delay(500);
        Assert.Equal(StationState.Idle, host.Engine.Find("1002")!.State);
        Assert.All((await client.ReadAsync(201, 11, 28)), b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task MultipleDevices_OneEndpoint_RoutesDbsAndRejectsInvalidWrites()
    {
        var a = Config();
        var b = Config();
        var device = b.Devices[0];
        device.Id = "second";
        device.S7!.Port = a.Devices[0].S7!.Port;
        foreach (var station in device.Stations)
        {
            station.StationNo = (int.Parse(station.StationNo) + 2).ToString();
            station.S7!.Read.DbNumber += 10;
            station.S7.Write.DbNumber += 10;
            station.S7.Alarm!.DbNumber += 10;
        }
        a.Devices.Add(device);
        Assert.True(ConfigLoader.Validate(a).IsValid);
        await using var host = SimulatorHost.Create(a);
        await host.StartAsync();
        Assert.Single(host.Endpoints);
        using var client = await MiniWcsS7Client.ConnectAsync(device.S7.Port);
        await client.WriteAsync(212, 33, Encoding.ASCII.GetBytes("SECOND"));
        Assert.Equal("SECOND", Encoding.ASCII.GetString(await client.ReadAsync(211, 23, 6)));
        Assert.All(await client.ReadAsync(201, 23, 6), b => Assert.Equal(0, b));
        Assert.Equal(3, await client.WriteAsync(201, 11, new byte[2]));
        Assert.Equal(5, await client.WriteAsync(202, 1000, new byte[2]));
        Assert.Equal(10, await client.WriteAsync(999, 0, new byte[2]));
    }

    [Fact]
    public async Task SrmHandoff_S7Conveyor_ClearsPickAndHolds1000UntilDispatch()
    {
        var coordinator = new DeviceInteractionCoordinator();
        var config = Config();
        var srmConfig = TestConfigFactory.BuildSrm(TestPorts.Next(), TestPorts.Next(), TestPorts.Next(), 0, 0, 0);
        var options = srmConfig.Devices[0].Srm!;
        options.Interaction.Enabled = true;
        options.StationPoints = new() { ["1001"] = 2, ["1002"] = 3 };
        options.PickStations = ["1001"]; options.PutStations = ["1002"];
        await using var conveyor = SimulatorHost.Create(config, coordinator: coordinator);
        await using var srm = SimulatorHost.Create(srmConfig, coordinator: coordinator);
        await conveyor.StartAsync(); await srm.StartAsync();
        using var wcs = new MiniWcsSrmClient(srm.SrmDevices[0].Ports);
        using var client = await MiniWcsS7Client.ConnectAsync(config.Devices[0].S7!.Port);
        wcs.SendCommand(new SrmCommand(12345, 0, SrmCommandType.GetC, 1, 1, 1, 2, 1, 0, 0, 0, 0, 1, 0, 0, 0));
        await wcs.WaitForReportAsync(SrmFunctionReport.GetDone);
        Assert.Equal(StationState.Idle, conveyor.Engine.Find("1001")!.State);
        wcs.SendCommand(new SrmCommand(12345, 0, SrmCommandType.PutC, 1, 1, 1, 3, 1, 0, 0, 0, 0, 1, 0, 0, 0));
        await wcs.WaitForReportAsync(SrmFunctionReport.PutDone);
        Assert.Equal(1000, BinaryPrimitives.ReadUInt16BigEndian(await client.ReadAsync(201, 61, 2)));
        await client.WriteAsync(202, 83, Encoding.ASCII.GetBytes("WCS-PALLET"));
        await Task.Delay(250);
        Assert.Equal(StationState.Loaded, conveyor.Engine.Find("1002")!.State);
        Assert.Equal(255, await client.WriteAsync(202, 77, new byte[] { 3, 233 })); // target 1001
        await Wait(() => conveyor.Engine.Find("1002")!.State == StationState.Done);
        Assert.Equal("WCS-PALLET", Encoding.ASCII.GetString(await client.ReadAsync(201, 23, 16)).TrimEnd('\0'));
    }

    [Fact]
    public void InvalidMappings_AreRejectedBeforeStart()
    {
        var config = Config();
        config.Devices[0].Stations[1].S7!.Write.ByteOffset = 22;
        Assert.False(ConfigLoader.Validate(config).IsValid);
        config = Config();
        config.Devices[0].Stations[0].S7 = null;
        Assert.False(ConfigLoader.Validate(config).IsValid);
        config = Config();
        config.Devices[0].Stations[0].S7!.WriteLength = 2;
        Assert.False(ConfigLoader.Validate(config).IsValid);
    }
}
