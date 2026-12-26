using PlcSimulator.Core.Configuration;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Hosting;

namespace PlcSimulator.Integration.Tests;

public class SrmAlarmBitmapEndToEndTests
{
    [Fact]
    public async Task S7Db70_ReflectsInjectedAndClearedAlarmBitsImmediately()
    {
        int port = TestPorts.Next();
        var config = new SimulatorConfig
        {
            Server = new ServerConfig { Listen = [] },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "SC-S7-ALM",
                    Name = "S7 报警测试堆垛机",
                    Ip = "127.0.0.1",
                    Protocol = "S7",
                    ProtocolType = "SRM",
                    DeviceType = "Srm",
                    S7 = new S7OptionsConfig
                    {
                        Port = port,
                        Command = new S7DbRegionConfig { DbNumber = 60 },
                        Status = new S7DbRegionConfig { DbNumber = 61 },
                        Alarm = new S7DbRegionConfig { DbNumber = 70 },
                        AlarmLength = 100,
                    },
                    Srm = new SrmOptionsConfig
                    {
                        StationPoints = { ["1271"] = 2 },
                        PickStations = ["1271"],
                    },
                },
            ],
        };

        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();

        SrmDeviceRuntime runtime = host.SrmDevices[0];
        Assert.True(runtime.SetAlarmBit(0, 0, true));
        Assert.True(runtime.SetAlarmBit(3, 2, true));
        Assert.True(runtime.SetAlarmBit(99, 7, true));

        using MiniWcsS7Client client = await MiniWcsS7Client.ConnectAsync(port);
        byte[] db70 = await client.ReadAsync(70, 0, 100);
        Assert.Equal(0x01, db70[0]);
        Assert.Equal(0x04, db70[3]);
        Assert.Equal(0x80, db70[99]);

        Assert.True(runtime.SetAlarmBit(3, 2, false));
        db70 = await client.ReadAsync(70, 0, 100);
        Assert.Equal(0x00, db70[3]);
        Assert.Equal(0x80, db70[99]);

        runtime.ClearAlarmBitmap();
        db70 = await client.ReadAsync(70, 0, 100);
        Assert.All(db70, static b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task SocketPort6000_ReflectsInjectedAndClearedAlarmBitsImmediately()
    {
        int cmdPort = TestPorts.Next();
        int statusPort = TestPorts.Next();
        int alarmPort = TestPorts.Next();
        SimulatorConfig config = TestConfigFactory.BuildSrm(cmdPort, statusPort, alarmPort);

        await using var host = SimulatorHost.Create(config);
        await host.StartAsync();

        SrmDeviceRuntime runtime = host.SrmDevices[0];
        Assert.True(runtime.SetAlarmBit(1, 3, true));
        Assert.True(runtime.SetAlarmBit(42, 6, true));

        using var client = new MiniWcsSrmClient(runtime.Ports);
        byte[] frame = await client.PollAlarmAsync();
        Assert.Equal(100, frame.Length);
        Assert.Equal(1 << 3, frame[1]);
        Assert.Equal(1 << 6, frame[42]);

        runtime.ClearAlarmBitmap();
        byte[] cleared = await client.PollAlarmAsync();
        Assert.All(cleared, static b => Assert.Equal(0, b));
    }
}
