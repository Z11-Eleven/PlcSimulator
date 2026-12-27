using PlcSimulator.Core.Configuration;
using PlcSimulator.Hosting;

namespace PlcSimulator.Integration.Tests;

public class HostObservabilityTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        while (!condition())
        {
            await Task.Delay(15, cts.Token);
        }
    }

    [Fact]
    public async Task ModbusServer_ActiveConnectionCount_TracksConnectAndDisconnect()
    {
        int port = TestPorts.Next();
        SimulatorConfig config = TestConfigFactory.BuildConveyor(port, "9001");
        await using var host = SimulatorHost.Create(config);

        Assert.Equal($"127.0.0.1:{port}", host.ConfiguredEndpointSummary);
        Assert.Equal(0, host.ActiveConnectionCount);

        await host.StartAsync();
        Assert.Equal(0, host.ActiveConnectionCount);

        // MiniWcsClient 按 WCS 真实行为建立读/写两条 TCP 连接。
        using (var client1 = new MiniWcsClient("127.0.0.1", port))
        {
            _ = client1.ReadBytes(0, 4);
            await WaitUntilAsync(() => host.ActiveConnectionCount == 2);

            using (var client2 = new MiniWcsClient("127.0.0.1", port))
            {
                _ = client2.ReadBytes(0, 4);
                await WaitUntilAsync(() => host.ActiveConnectionCount == 4);
            }

            await WaitUntilAsync(() => host.ActiveConnectionCount == 2);
        }

        await WaitUntilAsync(() => host.ActiveConnectionCount == 0);
    }

    [Fact]
    public async Task S7Server_ActiveConnectionCount_TracksConnectAndDisconnect()
    {
        int port = TestPorts.Next();
        var config = new SimulatorConfig
        {
            Server = new ServerConfig { Listen = [] },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "SC-S7-OBS",
                    Name = "S7 观测堆垛机",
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
        Assert.Equal($"127.0.0.1:{port}", host.ConfiguredEndpointSummary);
        await host.StartAsync();
        Assert.Equal(0, host.ActiveConnectionCount);

        using (MiniWcsS7Client client = await MiniWcsS7Client.ConnectAsync(port))
        {
            _ = await client.ReadAsync(61, 0, 23);
            await WaitUntilAsync(() => host.ActiveConnectionCount == 1);
        }

        await WaitUntilAsync(() => host.ActiveConnectionCount == 0);
    }

    [Fact]
    public async Task SocketServer_ActiveConnectionCount_TracksThreePortsAndCompactsSummary()
    {
        int cmdPort = TestPorts.Next();
        int statusPort = TestPorts.Next();
        int alarmPort = TestPorts.Next();
        SimulatorConfig config = TestConfigFactory.BuildSrm(cmdPort, statusPort, alarmPort);

        await using var host = SimulatorHost.Create(config);
        Assert.Equal($"127.0.0.1:{cmdPort}/{statusPort}/{alarmPort}", host.ConfiguredEndpointSummary);

        await host.StartAsync();
        Assert.Equal(0, host.ActiveConnectionCount);

        using (var client = new MiniWcsSrmClient(host.SrmDevices[0].Ports))
        {
            _ = await client.PollStatusAsync();
            await WaitUntilAsync(() => host.ActiveConnectionCount == 3);
        }

        await WaitUntilAsync(() => host.ActiveConnectionCount == 0);
    }

    [Fact]
    public async Task InteractionStatusSummary_ReflectsDisabledWaitingLinkedAndConflict()
    {
        var coordinator = new DeviceInteractionCoordinator();

        SimulatorConfig standaloneSrm = TestConfigFactory.BuildSrm(TestPorts.Next(), TestPorts.Next(), TestPorts.Next());
        standaloneSrm.Devices[0].Srm!.Interaction.Enabled = false;
        await using var disabledHost = SimulatorHost.Create(standaloneSrm, coordinator: coordinator);
        Assert.Equal(InteractionLinkState.Disabled, disabledHost.GetInteractionStatus().State);
        Assert.Equal("未启用", disabledHost.GetInteractionStatus().Text);

        SimulatorConfig linkedSrmConfig = TestConfigFactory.BuildSrm(TestPorts.Next(), TestPorts.Next(), TestPorts.Next());
        linkedSrmConfig.Devices[0].Srm!.Interaction.Enabled = true;
        await using var srmHost = SimulatorHost.Create(linkedSrmConfig, coordinator: coordinator);
        await using var conveyorHost = SimulatorHost.Create(
            TestConfigFactory.BuildConveyor(TestPorts.Next(), "1271", "1273"),
            coordinator: coordinator);

        Assert.Equal(InteractionLinkState.WaitingPeer, srmHost.GetInteractionStatus().State);
        Assert.Equal("已启用(待匹配)", srmHost.GetInteractionStatus().Text);
        Assert.Equal(InteractionLinkState.WaitingPeer, conveyorHost.GetInteractionStatus().State);

        await srmHost.StartAsync();
        Assert.Equal(InteractionLinkState.WaitingPeer, srmHost.GetInteractionStatus().State);

        await conveyorHost.StartAsync();
        Assert.Equal(InteractionLinkState.Linked, srmHost.GetInteractionStatus().State);
        Assert.Equal("已联动", srmHost.GetInteractionStatus().Text);
        Assert.Equal(InteractionLinkState.Linked, conveyorHost.GetInteractionStatus().State);
        Assert.Equal("已联动", conveyorHost.GetInteractionStatus().Text);

        // 第二个运行中的输送机也含 1271 时，路由冲突，联动状态退回待匹配。
        await using var conflictConveyor = SimulatorHost.Create(
            TestConfigFactory.BuildConveyor(TestPorts.Next(), "1271"),
            coordinator: coordinator);
        await conflictConveyor.StartAsync();

        Assert.Equal(InteractionLinkState.WaitingPeer, srmHost.GetInteractionStatus().State);
        Assert.Equal(InteractionLinkState.WaitingPeer, conveyorHost.GetInteractionStatus().State);
    }

    [Fact]
    public async Task DisconnectClientsAsync_ManualKickVsFaultInjection_RecordsDistinctEventReasonsAcrossThreeProtocols()
    {
        // NEW-B-02：三协议 DisconnectClientsAsync 区分 manualKick=true（管理员手动踢断）与 manualKick=false（故障注入强制断连）

        // 1. Modbus
        int modbusPort = TestPorts.Next();
        await using (var host = SimulatorHost.Create(TestConfigFactory.BuildConveyor(modbusPort, "9001")))
        {
            await host.StartAsync();
            using (var c1 = new MiniWcsClient("127.0.0.1", modbusPort))
            {
                _ = c1.ReadBytes(0, 4);
                await WaitUntilAsync(() => host.ActiveConnectionCount == 2);
                Assert.Equal(2, await host.DisconnectClientsAsync(manualKick: true));
                await WaitUntilAsync(() => host.EventLog.Snapshot().Any(static e => e.Summary.Contains("管理员手动踢断", StringComparison.Ordinal)));
                Assert.DoesNotContain(host.EventLog.Snapshot(), static e => e.Summary.Contains("故障注入强制断连", StringComparison.Ordinal));
            }

            using (var c2 = new MiniWcsClient("127.0.0.1", modbusPort))
            {
                _ = c2.ReadBytes(0, 4);
                await WaitUntilAsync(() => host.ActiveConnectionCount == 2);
                Assert.Equal(2, await host.DisconnectClientsAsync(manualKick: false));
                await WaitUntilAsync(() => host.EventLog.Snapshot().Any(static e => e.Summary.Contains("故障注入强制断连", StringComparison.Ordinal)));
            }
        }

        // 2. S7
        int s7Port = TestPorts.Next();
        var s7Config = new SimulatorConfig
        {
            Server = new ServerConfig { Listen = [] },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "SC-S7-KICK",
                    Name = "S7 踢断测试堆垛机",
                    Ip = "127.0.0.1",
                    Protocol = "S7",
                    ProtocolType = "SRM",
                    DeviceType = "Srm",
                    S7 = new S7OptionsConfig
                    {
                        Port = s7Port,
                        Command = new S7DbRegionConfig { DbNumber = 60 },
                        Status = new S7DbRegionConfig { DbNumber = 61 },
                        Alarm = new S7DbRegionConfig { DbNumber = 70 },
                    },
                    Srm = new SrmOptionsConfig { StationPoints = { ["1271"] = 2 }, PickStations = ["1271"] },
                },
            ],
        };
        await using (var host = SimulatorHost.Create(s7Config))
        {
            await host.StartAsync();
            using (MiniWcsS7Client c1 = await MiniWcsS7Client.ConnectAsync(s7Port))
            {
                _ = await c1.ReadAsync(61, 0, 23);
                await WaitUntilAsync(() => host.ActiveConnectionCount == 1);
                Assert.Equal(1, await host.DisconnectClientsAsync(manualKick: true));
                await WaitUntilAsync(() => host.EventLog.Snapshot().Any(static e => e.Summary.Contains("管理员手动踢断", StringComparison.Ordinal)));
                Assert.DoesNotContain(host.EventLog.Snapshot(), static e => e.Summary.Contains("故障注入强制断连", StringComparison.Ordinal));
            }

            using (MiniWcsS7Client c2 = await MiniWcsS7Client.ConnectAsync(s7Port))
            {
                _ = await c2.ReadAsync(61, 0, 23);
                await WaitUntilAsync(() => host.ActiveConnectionCount == 1);
                Assert.Equal(1, await host.DisconnectClientsAsync(manualKick: false));
                await WaitUntilAsync(() => host.EventLog.Snapshot().Any(static e => e.Summary.Contains("故障注入强制断连", StringComparison.Ordinal)));
            }
        }

        // 3. Socket
        int cmdPort = TestPorts.Next();
        int statusPort = TestPorts.Next();
        int alarmPort = TestPorts.Next();
        await using (var host = SimulatorHost.Create(TestConfigFactory.BuildSrm(cmdPort, statusPort, alarmPort)))
        {
            await host.StartAsync();
            using (var c1 = new MiniWcsSrmClient(host.SrmDevices[0].Ports))
            {
                _ = await c1.PollStatusAsync();
                await WaitUntilAsync(() => host.ActiveConnectionCount == 3);
                Assert.Equal(3, await host.DisconnectClientsAsync(manualKick: true));
                await WaitUntilAsync(() => host.EventLog.Snapshot().Any(static e => e.Summary.Contains("管理员手动踢断", StringComparison.Ordinal)));
                Assert.DoesNotContain(host.EventLog.Snapshot(), static e => e.Summary.Contains("故障注入强制断连", StringComparison.Ordinal));
            }

            using (var c2 = new MiniWcsSrmClient(host.SrmDevices[0].Ports))
            {
                _ = await c2.PollStatusAsync();
                await WaitUntilAsync(() => host.ActiveConnectionCount == 3);
                Assert.Equal(3, await host.DisconnectClientsAsync(manualKick: false));
                await WaitUntilAsync(() => host.EventLog.Snapshot().Any(static e => e.Summary.Contains("故障注入强制断连", StringComparison.Ordinal)));
            }
        }
    }
}
