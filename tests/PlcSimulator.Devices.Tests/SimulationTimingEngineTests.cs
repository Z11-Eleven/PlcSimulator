using PlcSimulator.Core.ByteOrder;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Core.Timing;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Devices.Stations;

namespace PlcSimulator.Devices.Tests;

public class SimulationTimingEngineTests
{
    private static DeviceRuntime CreateConveyor(int actionDelayMs = 200, int transferDelayMs = 200, int jitterMs = 0)
    {
        var config = new DeviceConfig
        {
            Id = "cv-timing",
            Name = "时序测试输送机",
            Ip = "127.0.0.1",
            Protocol = "Modbus",
            ProtocolType = "NTI",
            Blocks = [new RegisterBlockConfig { BaseByteOffset = 0, LengthBytes = 128 }],
            Stations =
            [
                new StationConfig
                {
                    StationNo = "9001",
                    ByteOffset = 0,
                    LengthBytes = 30,
                    Simulation = new SimulationConfig
                    {
                        ActionDelayMs = actionDelayMs,
                        TransferDelayMs = transferDelayMs,
                        JitterMs = jitterMs,
                    },
                },
                new StationConfig
                {
                    StationNo = "9002",
                    ByteOffset = 30,
                    LengthBytes = 30,
                    Simulation = new SimulationConfig
                    {
                        ActionDelayMs = actionDelayMs,
                        TransferDelayMs = transferDelayMs,
                        JitterMs = jitterMs,
                    },
                },
            ],
        };

        var runtime = new DeviceRuntime(config, BuiltInProtocols.Nti, ByteOrderPolicy.Identity, ByteOrderPolicy.Identity);
        StationInitializer.Apply(runtime);
        return runtime;
    }

    [Fact]
    public void Engine_PauseFreezesMachines_SingleStepAdvancesOnce_AndTimeScaleAccelerates()
    {
        var timing = new SimulationTimingController();
        var engine = new SimulationEngine(tick: TimeSpan.FromMilliseconds(50), timing: timing);
        DeviceRuntime device = CreateConveyor(actionDelayMs: 200, transferDelayMs: 100, jitterMs: 0);
        engine.RegisterDevice(device, randomSeed: 42);

        ConveyorStationMachine station = engine.Find("9001")!;
        station.Station.TryWriteOutgoingCode("tasknum", "101");
        station.Station.TryWriteOutgoingCode("to", "9001");

        // 1 拍受理任务进入 Executing
        engine.AdvanceOneTick();
        Assert.Equal(StationState.Executing, station.State);

        // 暂停后连续调用 10 次 AdvanceOneTick，状态机应完全冻结，但入队命令仍可执行
        timing.SetPaused(true);
        bool manualQueueRan = false;
        engine.Enqueue(() => manualQueueRan = true);
        for (int i = 0; i < 10; i++)
        {
            engine.AdvanceOneTick();
        }

        Assert.True(manualQueueRan);
        Assert.Equal(StationState.Executing, station.State);
        Assert.Equal(TimeSpan.Zero, station.Snapshot().TimeInState);

        // 单步 Tick 推进精确一拍（50ms）
        Assert.True(timing.RequestSingleStep());
        engine.AdvanceOneTick();
        Assert.Equal(TimeSpan.FromMilliseconds(50), station.Snapshot().TimeInState);

        // 再次推进不请求单步 -> 保持冻结
        engine.AdvanceOneTick();
        Assert.Equal(TimeSpan.FromMilliseconds(50), station.Snapshot().TimeInState);

        // 切换 2x 倍率并恢复运行：剩余 150ms 在 2x 下只需 2 拍（2 * 100ms = 200ms）即完成进入 Done
        timing.SetTimeScale(SimulationTimeScaleMode.Double);
        timing.SetPaused(false);
        engine.AdvanceOneTick();
        Assert.Equal(StationState.Executing, station.State);
        engine.AdvanceOneTick();
        Assert.Equal(StationState.Done, station.State);
    }

    [Fact]
    public void Conveyor_DelayOverridesAndReset_TakeEffectHotWithoutChangingConfig()
    {
        var timing = new SimulationTimingController();
        var engine = new SimulationEngine(tick: TimeSpan.FromMilliseconds(50), timing: timing);
        DeviceRuntime device = CreateConveyor(actionDelayMs: 5000, transferDelayMs: 3000, jitterMs: 400);
        engine.RegisterDevice(device, randomSeed: 7);

        ConveyorStationMachine station = engine.Find("9001")!;

        // 热覆盖动作延时为 100ms、抖动为 0（确定性无抖动）
        timing.SetDelayOverrides(new SimulationDelayOverrides(ActionDelayMs: 100, JitterMs: 0));
        station.Station.TryWriteOutgoingCode("tasknum", "201");
        station.Station.TryWriteOutgoingCode("to", "9001");

        engine.AdvanceOneTick(); // 受理进入 Executing
        Assert.Equal(StationState.Executing, station.State);

        engine.AdvanceOneTick(); // 50ms
        Assert.Equal(StationState.Executing, station.State);

        engine.AdvanceOneTick(); // 100ms -> 确定性完成
        Assert.Equal(StationState.Done, station.State);

        // 原始配置值未被修改
        Assert.Equal(5000, device.Config.Stations[0].Simulation.ActionDelayMs);
        Assert.Equal(400, device.Config.Stations[0].Simulation.JitterMs);

        // 恢复配置默认后，重新执行任务在 200ms 内不会提前完成
        timing.ResetDelayOverrides();
        station.Reset();
        station.Station.TryWriteOutgoingCode("tasknum", "202");
        station.Station.TryWriteOutgoingCode("to", "9001");
        engine.AdvanceOneTick(); // 受理
        for (int i = 0; i < 4; i++)
        {
            engine.AdvanceOneTick();
        }

        Assert.Equal(StationState.Executing, station.State);
    }

    [Fact]
    public void SrmMachine_RespectsTimingOverridesAndTimeScale()
    {
        var timing = new SimulationTimingController();
        SrmDeviceRuntime runtime = SrmFixtures.CreateRuntime(travelDelayMs: 3000, actionDelayMs: 2000, jitterMs: 500);
        var machine = new SrmMachine(runtime, randomSeed: 1, timing: timing);
        var engine = new SimulationEngine(tick: TimeSpan.FromMilliseconds(50), timing: timing);
        engine.AddDeviceMachine(machine);

        timing.SetDelayOverrides(new SimulationDelayOverrides(TravelDelayMs: 100, ActionDelayMs: 50, JitterMs: 0));
        machine.SubmitCommand(new SrmCommand(
            Fork1TaskNum: 8001,
            Fork2TaskNum: 0,
            CommandType: SrmCommandType.GetC,
            ForkNo: 1,
            Fork1GoodsType: 1,
            Fork2GoodsType: 0,
            ActionPoint: 1,
            Aisle: 1,
            Row: 1,
            Column: 2,
            Cell: 1,
            Level: 1,
            Depth: 1,
            FireFlag: 0,
            Face1: 0,
            Face2: 0));

        // 覆盖后总耗时 = 100 + 50 = 150ms -> 3 拍确定性完成
        engine.AdvanceOneTick(); // 50ms
        Assert.Equal(SrmFunctionReport.GetPosRunning, machine.Snapshot().FunctionReport);
        engine.AdvanceOneTick(); // 100ms
        Assert.Equal(SrmFunctionReport.GetPosRunning, machine.Snapshot().FunctionReport);
        engine.AdvanceOneTick(); // 150ms
        Assert.Equal(SrmFunctionReport.GetDone, machine.Snapshot().FunctionReport);

        // 原始配置未被改动
        Assert.Equal(3000, runtime.Options.TravelDelayMs);
        Assert.Equal(2000, runtime.Options.ActionDelayMs);
    }
}
