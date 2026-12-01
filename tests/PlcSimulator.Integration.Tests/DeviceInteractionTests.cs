using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Devices.Stations;
using PlcSimulator.Hosting;

namespace PlcSimulator.Integration.Tests;

public class DeviceInteractionTests
{
    private static SimulatorConfig SrmConfig(bool enabled = true)
    {
        var config = TestConfigFactory.BuildSrm(TestPorts.Next(), TestPorts.Next(), TestPorts.Next(), 0, 0, 0);
        config.Devices[0].Srm!.Interaction.Enabled = enabled;
        return config;
    }

    private static SrmCommand Command(byte type, byte point = 2, byte fork = 1)
        => new(12345, fork == 1 ? (ushort)0 : (ushort)12346, type, fork, 1, 1, point, 1, 0, 0, 0, 0, 1, 0, 0, 0);

    private static SrmMachine Machine(SimulatorHost host) => (SrmMachine)host.Engine.DeviceMachines[0];

    private static async Task InEngine(SimulatorHost host, Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Enqueue(() =>
        {
            try { action(); done.SetResult(); }
            catch (Exception ex) { done.SetException(ex); }
        });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(4));
    }

    private static async Task Wait(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!condition()) { await Task.Delay(10, timeout.Token); }
    }

    [Fact]
    public async Task RackCycle_ActionPoint1_CompletesWithoutConveyor()
    {
        await using var srm = SimulatorHost.Create(SrmConfig());
        await srm.StartAsync();
        using var client = new MiniWcsSrmClient(srm.SrmDevices[0].Ports);
        client.SendCommand(Command(SrmCommandType.GetC, 1));
        await client.WaitForReportAsync(SrmFunctionReport.GetDone);
        Assert.True(Machine(srm).Snapshot().Forks[0].Loaded);
        client.SendCommand(Command(SrmCommandType.PutC, 1));
        await client.WaitForReportAsync(SrmFunctionReport.PutDone);
        Assert.False(Machine(srm).Snapshot().Forks[0].Loaded);
    }

    [Fact]
    public async Task RackCycle_ActionPoint1_EvenIfMapped_DoesNotChangeConveyor()
    {
        var coordinator = new DeviceInteractionCoordinator();
        var config = SrmConfig();
        config.Devices[0].Srm!.StationPoints["1271"] = 1;
        config.Devices[0].Srm!.StationPoints["1273"] = 1;
        await using var srm = SimulatorHost.Create(config, coordinator: coordinator);
        await using var conveyor = SimulatorHost.Create(TestConfigFactory.BuildConveyor(TestPorts.Next(), "1271", "1273"), coordinator: coordinator);
        await srm.StartAsync();
        await conveyor.StartAsync();
        var pick = conveyor.Engine.Find("1271")!;
        var put = conveyor.Engine.Find("1273")!;
        await InEngine(conveyor, () => { pick.SetLoaded(true); pick.InjectBarcode("KEEP"); });
        using var client = new MiniWcsSrmClient(srm.SrmDevices[0].Ports);
        client.SendCommand(Command(SrmCommandType.GetC, 1));
        await client.WaitForReportAsync(SrmFunctionReport.GetDone);
        client.SendCommand(Command(SrmCommandType.PutC, 1));
        await client.WaitForReportAsync(SrmFunctionReport.PutDone);
        Assert.Equal(StationState.Loaded, pick.State);
        Assert.Equal("KEEP", pick.Station.ReadOutgoingAscii("barcode"));
        Assert.Equal(StationState.Idle, put.State);
        Assert.Equal(0, put.Station.ReadOutgoingU16("tasknum"));
    }

    [Fact]
    public async Task SocketCycle_CrossConfiguration_ClearsPickAndLeaves1000UntilWcsDispatch()
    {
        var coordinator = new DeviceInteractionCoordinator();
        await using var srm = SimulatorHost.Create(SrmConfig(), coordinator: coordinator);
        await using var conveyor = SimulatorHost.Create(TestConfigFactory.BuildConveyor(TestPorts.Next(), "1271", "1273"), coordinator: coordinator);
        await srm.StartAsync();
        await conveyor.StartAsync();
        var pick = conveyor.Engine.Find("1271")!;
        var put = conveyor.Engine.Find("1273")!;
        await InEngine(conveyor, () =>
        {
            pick.SetLoaded(true);
            pick.InjectBarcode("PICK-PALLET");
            put.InjectBarcode("WCS-PALLET");
            put.Station.WriteOutgoingU16("goodstype", 7);
        });
        using var client = new MiniWcsSrmClient(srm.SrmDevices[0].Ports);
        client.SendCommand(Command(SrmCommandType.GetC));
        await client.WaitForReportAsync(SrmFunctionReport.GetDone);
        Assert.Equal(StationState.Idle, pick.State);
        Assert.Equal(0, pick.Station.ReadOutgoingU16("tasknum"));
        Assert.Equal(string.Empty, pick.Station.ReadOutgoingAscii("barcode"));
        client.SendCommand(Command(SrmCommandType.PutC, 3));
        await client.WaitForReportAsync(SrmFunctionReport.PutDone);
        Assert.Equal(1000, put.Station.ReadOutgoingU16("tasknum"));
        Assert.Equal(1000, put.Snapshot().TaskNum);
        Assert.Equal("WCS-PALLET", put.Station.ReadOutgoingAscii("barcode"));
        Assert.Equal(7, put.Station.ReadOutgoingU16("goodstype"));
        await InEngine(conveyor, () => put.InjectBarcode("UPDATED-PALLET"));
        await InEngine(conveyor, () => put.Station.WriteOutgoingU16("to", 1273));
        await Task.Delay(300);
        Assert.Equal(StationState.Loaded, put.State);
        client.SendCommand(Command(SrmCommandType.PutC, 3));
        await Task.Delay(150);
        Assert.Equal(StationState.Loaded, put.State);
        // NTI 读写任务字段重叠：后续只改目标也可以启动同一个 1000 任务。
        await InEngine(conveyor, () => put.Station.WriteOutgoingU16("to", 1271));
        await Wait(() => put.State == StationState.Executing);
    }

    [Fact]
    public async Task Put_Writes1000ToMappedAsciiFieldAndWaitsForNewDispatch()
    {
        const string protocolName = "AsciiHandoff";
        int port = TestPorts.Next();
        var config = TestConfigFactory.BuildConveyor(port, "CV-A", "CV-B");
        config.Devices[0].ProtocolType = protocolName;
        config.Protocols[protocolName] = new ProtocolDefinition
        {
            Name = protocolName,
            DeviceKind = ProtocolDeviceKind.Conveyor,
            Areas = new()
            {
                ["read"] = new() { MinLengthBytes = 10 },
                ["write"] = new() { MinLengthBytes = 10, SharedWith = "read" },
            },
            Fields =
            [
                new() { Area = "read", Name = "loaded", ByteOffset = 0, DataType = FieldKind.Bit, BitIndex = 0, TrueValue = 1 },
                new() { Area = "read", Name = "order", ByteOffset = 2, DataType = FieldKind.Ascii, Length = 4 },
                new() { Area = "read", Name = "destination", ByteOffset = 6, DataType = FieldKind.Ascii, Length = 4 },
            ],
            ConveyorSemantics = new()
            {
                HandshakeField = null, AutoField = null, FaultField = null,
                TaskNumField = "order", ToField = "destination", FromField = null,
                GoodsTypeField = null, BarcodeField = null,
            },
        };
        var srmConfig = SrmConfig();
        var options = srmConfig.Devices[0].Srm!;
        options.StationPoints = new() { ["CV-A"] = 2 };
        options.PutStations = ["CV-A"];

        var coordinator = new DeviceInteractionCoordinator();
        await using var srm = SimulatorHost.Create(srmConfig, coordinator: coordinator);
        await using var conveyor = SimulatorHost.Create(config, coordinator: coordinator);
        await srm.StartAsync();
        await conveyor.StartAsync();

        using var srmClient = new MiniWcsSrmClient(srm.SrmDevices[0].Ports);
        srmClient.SendCommand(Command(SrmCommandType.GetC, 1));
        await srmClient.WaitForReportAsync(SrmFunctionReport.GetDone);
        srmClient.SendCommand(Command(SrmCommandType.PutC));
        await srmClient.WaitForReportAsync(SrmFunctionReport.PutDone);

        var station = conveyor.Engine.Find("CV-A")!;
        using var wcs = new MiniWcsClient("127.0.0.1", port);
        Assert.Equal("1000"u8.ToArray(), wcs.ReadBytes(1, 4));
        wcs.WriteBytes(3, "CV-A"u8.ToArray());
        await Task.Delay(250);
        Assert.Equal(StationState.Loaded, station.State);
        Assert.Equal("1000", station.Snapshot().TaskDisplay);

        wcs.WriteBytes(1, "A017CV-B"u8.ToArray());
        await Wait(() => station.State == StationState.Executing);
        Assert.Equal("A017", station.Snapshot().TaskDisplay);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Standalone_InteractionSwitch_SelectsCompleteOrWait(bool enabled)
    {
        await using var host = SimulatorHost.Create(SrmConfig(enabled));
        await host.StartAsync();
        await InEngine(host, () => Machine(host).SubmitCommand(Command(SrmCommandType.GetC)));
        await Task.Delay(300);
        Assert.Equal(enabled ? SrmFunctionReport.GetPosRunning : SrmFunctionReport.GetDone,
            Machine(host).Snapshot().FunctionReport);
        if (enabled) { Assert.Contains("未运行或不存在", Machine(host).LastEvent); }
    }

    [Fact]
    public async Task Pick_PeerStartsLater_CompletesWithoutReissuingCommand()
    {
        var coordinator = new DeviceInteractionCoordinator();
        await using var srm = SimulatorHost.Create(SrmConfig(), coordinator: coordinator);
        await using var conveyor = SimulatorHost.Create(TestConfigFactory.BuildConveyor(TestPorts.Next(), "1271"), coordinator: coordinator);
        await srm.StartAsync();
        await InEngine(srm, () => Machine(srm).SubmitCommand(Command(SrmCommandType.GetC)));
        await Wait(() => Machine(srm).LastEvent.Contains("未运行或不存在"));
        await conveyor.StartAsync();
        await InEngine(conveyor, () => conveyor.Engine.Find("1271")!.SetLoaded(true));
        await Wait(() => Machine(srm).Snapshot().FunctionReport == SrmFunctionReport.GetDone);
        Assert.Equal(StationState.Idle, conveyor.Engine.Find("1271")!.State);
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("fault")]
    [InlineData("empty")]
    public async Task Pick_StationNotReady_WaitsAndResumes(string condition)
    {
        var coordinator = new DeviceInteractionCoordinator();
        await using var srm = SimulatorHost.Create(SrmConfig(), coordinator: coordinator);
        await using var conveyor = SimulatorHost.Create(TestConfigFactory.BuildConveyor(TestPorts.Next(), "1271"), coordinator: coordinator);
        await srm.StartAsync();
        await conveyor.StartAsync();
        var station = conveyor.Engine.Find("1271")!;
        await InEngine(conveyor, () =>
        {
            if (condition != "empty") { station.SetLoaded(true); }
            if (condition == "manual") { station.SetManual(true); }
            if (condition == "fault") { station.MarkFaulted("test"); }
        });
        await InEngine(srm, () => Machine(srm).SubmitCommand(Command(SrmCommandType.GetC)));
        await Task.Delay(300);
        Assert.Equal(SrmFunctionReport.GetPosRunning, Machine(srm).Snapshot().FunctionReport);
        await InEngine(conveyor, () => { station.Reset(); station.SetLoaded(true); });
        await Wait(() => Machine(srm).Snapshot().FunctionReport == SrmFunctionReport.GetDone);
    }

    [Fact]
    public async Task Put_OccupiedStation_WaitsWithoutOverwritingExistingCargo()
    {
        var coordinator = new DeviceInteractionCoordinator();
        await using var srm = SimulatorHost.Create(SrmConfig(), coordinator: coordinator);
        await using var conveyor = SimulatorHost.Create(TestConfigFactory.BuildConveyor(TestPorts.Next(), "1273"), coordinator: coordinator);
        await srm.StartAsync();
        await conveyor.StartAsync();
        var station = conveyor.Engine.Find("1273")!;
        await InEngine(conveyor, () => { station.SetLoaded(true); station.InjectBarcode("OLD"); });
        await InEngine(srm, () => Machine(srm).SubmitCommand(Command(SrmCommandType.GetC, 1)));
        await Wait(() => Machine(srm).Snapshot().FunctionReport == SrmFunctionReport.GetDone);
        await InEngine(srm, () => Machine(srm).SubmitCommand(Command(SrmCommandType.PutC, 3)));
        await Task.Delay(300);
        Assert.Equal(SrmFunctionReport.PutPosRunning, Machine(srm).Snapshot().FunctionReport);
        Assert.Equal("OLD", station.Station.ReadOutgoingAscii("barcode"));
        await InEngine(conveyor, () => station.SetLoaded(false));
        await Wait(() => Machine(srm).Snapshot().FunctionReport == SrmFunctionReport.PutDone);
        Assert.Equal(1000, station.Station.ReadOutgoingU16("tasknum"));
    }

    [Fact]
    public async Task Reset_WaitingRequest_DoesNotClearNewCargo()
    {
        var coordinator = new DeviceInteractionCoordinator();
        await using var srm = SimulatorHost.Create(SrmConfig(), coordinator: coordinator);
        await using var conveyor = SimulatorHost.Create(TestConfigFactory.BuildConveyor(TestPorts.Next(), "1271"), coordinator: coordinator);
        await srm.StartAsync();
        await conveyor.StartAsync();
        await InEngine(srm, () => Machine(srm).SubmitCommand(Command(SrmCommandType.GetC)));
        await Wait(() => Machine(srm).LastEvent.Contains("尚未有货"));
        await InEngine(srm, () => Machine(srm).Reset());
        await InEngine(conveyor, () => conveyor.Engine.Find("1271")!.SetLoaded(true));
        await Task.Delay(350);
        Assert.Equal(StationState.Loaded, conveyor.Engine.Find("1271")!.State);
        Assert.Equal(SrmFunctionReport.Idle, Machine(srm).Snapshot().FunctionReport);
    }

    [Fact]
    public async Task DuplicateStation_RoutesOnlyAfterConflictHostStops()
    {
        var coordinator = new DeviceInteractionCoordinator();
        await using var srm = SimulatorHost.Create(SrmConfig(), coordinator: coordinator);
        await using var a = SimulatorHost.Create(TestConfigFactory.BuildConveyor(TestPorts.Next(), "1271"), coordinator: coordinator);
        await using var b = SimulatorHost.Create(TestConfigFactory.BuildConveyor(TestPorts.Next(), "1271"), coordinator: coordinator);
        await srm.StartAsync(); await a.StartAsync(); await b.StartAsync();
        await InEngine(a, () => a.Engine.Find("1271")!.SetLoaded(true));
        await InEngine(b, () => b.Engine.Find("1271")!.SetLoaded(true));
        await InEngine(srm, () => Machine(srm).SubmitCommand(Command(SrmCommandType.GetC)));
        await Wait(() => Machine(srm).LastEvent.Contains("重复"));
        Assert.Equal(StationState.Loaded, a.Engine.Find("1271")!.State);
        await b.StopAsync();
        await Wait(() => Machine(srm).Snapshot().FunctionReport == SrmFunctionReport.GetDone);
        Assert.Equal(StationState.Loaded, b.Engine.Find("1271")!.State);
    }

    [Fact]
    public async Task DoubleFork_SinglePallet_IsTakenOnlyOnce()
    {
        var coordinator = new DeviceInteractionCoordinator();
        await using var srm = SimulatorHost.Create(SrmConfig(), coordinator: coordinator);
        await using var conveyor = SimulatorHost.Create(TestConfigFactory.BuildConveyor(TestPorts.Next(), "1271"), coordinator: coordinator);
        await srm.StartAsync(); await conveyor.StartAsync();
        await InEngine(conveyor, () => conveyor.Engine.Find("1271")!.SetLoaded(true));
        await InEngine(srm, () => Machine(srm).SubmitCommand(Command(SrmCommandType.GetC, 2, 3)));
        await Wait(() => Machine(srm).Snapshot().Forks.Any(f => f.Loaded));
        await Task.Delay(300);
        Assert.Single(Machine(srm).Snapshot().Forks, f => f.Loaded);
        Assert.Single(Machine(srm).Snapshot().Forks, f => f.State == SrmForkState.PickLocating);
    }

    [Fact]
    public async Task Mapping_AmbiguousActionPoint_WaitsRatherThanChoosingAStation()
    {
        var config = SrmConfig();
        config.Devices[0].Srm!.StationPoints["1272"] = 2;
        config.Devices[0].Srm!.PickStations.Add("1272");
        await using var srm = SimulatorHost.Create(config);
        await srm.StartAsync();
        await InEngine(srm, () => Machine(srm).SubmitCommand(Command(SrmCommandType.GetC)));
        await Wait(() => Machine(srm).LastEvent.Contains("映射缺失或不唯一"));
        Assert.Equal(SrmFunctionReport.GetPosRunning, Machine(srm).Snapshot().FunctionReport);
    }

    [Fact]
    public async Task SourceStop_WaitingRequest_CancelsUntilSourceRestarts()
    {
        var coordinator = new DeviceInteractionCoordinator();
        await using var srm = SimulatorHost.Create(SrmConfig(), coordinator: coordinator);
        await using var conveyor = SimulatorHost.Create(TestConfigFactory.BuildConveyor(TestPorts.Next(), "1271"), coordinator: coordinator);
        await srm.StartAsync(); await conveyor.StartAsync();
        await InEngine(srm, () => Machine(srm).SubmitCommand(Command(SrmCommandType.GetC)));
        await Wait(() => Machine(srm).LastEvent.Contains("尚未有货"));
        await srm.StopAsync();
        await InEngine(conveyor, () => conveyor.Engine.Find("1271")!.SetLoaded(true));
        await Task.Delay(300);
        Assert.Equal(StationState.Loaded, conveyor.Engine.Find("1271")!.State);
        await srm.StartAsync();
        await Wait(() => Machine(srm).Snapshot().FunctionReport == SrmFunctionReport.GetDone);
    }

    [Fact]
    public async Task TargetReload_NewHostIsUsedAndOldHostIsNotModified()
    {
        var coordinator = new DeviceInteractionCoordinator();
        var config = TestConfigFactory.BuildConveyor(TestPorts.Next(), "1271");
        await using var srm = SimulatorHost.Create(SrmConfig(), coordinator: coordinator);
        await using var old = SimulatorHost.Create(config, coordinator: coordinator);
        await srm.StartAsync(); await old.StartAsync();
        await InEngine(srm, () => Machine(srm).SubmitCommand(Command(SrmCommandType.GetC)));
        await Wait(() => Machine(srm).LastEvent.Contains("尚未有货"));
        await old.DisposeAsync();
        old.Engine.Find("1271")!.SetLoaded(true);
        await using var replacement = SimulatorHost.Create(config, coordinator: coordinator);
        await replacement.StartAsync();
        await InEngine(replacement, () => replacement.Engine.Find("1271")!.SetLoaded(true));
        await Wait(() => Machine(srm).Snapshot().FunctionReport == SrmFunctionReport.GetDone);
        Assert.Equal(StationState.Loaded, old.Engine.Find("1271")!.State);
        Assert.Equal(StationState.Idle, replacement.Engine.Find("1271")!.State);
    }

    [Fact]
    public async Task EngineRestart_OldQueuedHandoff_CannotExecuteInNewGeneration()
    {
        await using var engine = new PlcSimulator.Devices.SimulationEngine();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int count = 0;
        engine.Start();
        engine.Enqueue(() => { entered.Set(); release.Wait(TimeSpan.FromSeconds(3)); });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(engine.TryEnqueueWhileRunning(engine.Generation, () => Interlocked.Increment(ref count)));
        Task stopping = engine.StopAsync();
        release.Set();
        await stopping;
        engine.Start();
        await Task.Delay(150);
        Assert.Equal(0, Volatile.Read(ref count));
    }
}
