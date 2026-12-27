using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Scenarios;
using PlcSimulator.Hosting;
using PlcSimulator.Hosting.Scenarios;

namespace PlcSimulator.Integration.Tests;

public class ScenarioRunnerTests
{
    private static SimulatorHost CreateConveyorHost()
    {
        var config = new SimulatorConfig
        {
            Server = new ServerConfig
            {
                Listen = [new ListenEndpointConfig { Ip = "127.0.0.1", Port = 0, Enabled = true }],
            },
            FaultInjection = new FaultInjectionConfig
            {
                Enabled = false,
                Rules =
                [
                    new FaultRuleConfig
                    {
                        Name = "rule-delay",
                        Enabled = true,
                        Effect = "DelayThenPass",
                        DelayMs = 200,
                    },
                ],
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "CV-SC",
                    Name = "剧本测试线",
                    Ip = "127.0.0.1",
                    Port = 0,
                    Protocol = "Modbus",
                    ProtocolType = "NTI",
                    Blocks = [new RegisterBlockConfig { BaseByteOffset = 0, LengthBytes = 128 }],
                    Stations =
                    [
                        new StationConfig
                        {
                            StationNo = "1001",
                            Name = "1001",
                            ByteOffset = 0,
                            LengthBytes = 30,
                            LocationX = 0,
                            LocationY = 0,
                            Width = 1,
                            Height = 1,
                            ArrowDirection = "4",
                            ZoneCode = "Z1",
                            Simulation = new SimulationConfig { ActionDelayMs = 40, TransferDelayMs = 40, JitterMs = 0 },
                        },
                        new StationConfig
                        {
                            StationNo = "1002",
                            Name = "1002",
                            ByteOffset = 30,
                            LengthBytes = 30,
                            LocationX = 1,
                            LocationY = 0,
                            Width = 1,
                            Height = 1,
                            ArrowDirection = "4",
                            ZoneCode = "Z1",
                            Simulation = new SimulationConfig { ActionDelayMs = 40, TransferDelayMs = 40, JitterMs = 0 },
                        },
                        new StationConfig
                        {
                            StationNo = "1003",
                            Name = "1003",
                            ByteOffset = 60,
                            LengthBytes = 30,
                            LocationX = 2,
                            LocationY = 0,
                            Width = 1,
                            Height = 1,
                            ArrowDirection = "4",
                            ZoneCode = "Z1",
                            Simulation = new SimulationConfig { ActionDelayMs = 40, TransferDelayMs = 40, JitterMs = 0 },
                        },
                    ],
                },
            ],
        };

        return SimulatorHost.Create(config);
    }

    [Fact]
    public void ScenarioDefinition_JsonRoundTrip_PreservesStepsAndFields()
    {
        ScenarioDefinition sample = ScenarioDefinition.CreateSample("1001", "1002", "1003", "BC-998", "777");
        string json = sample.ToJson();
        ScenarioDefinition parsed = ScenarioDefinition.ParseJson(json);

        Assert.Equal(sample.Name, parsed.Name);
        Assert.Equal(4, parsed.Steps.Count);
        Assert.Equal(0, parsed.Steps[0].AtMs);
        Assert.Equal("BC-998", parsed.Steps[0].Barcode);
        Assert.Equal(2000, parsed.Steps[1].AtMs);
        Assert.Equal(ScenarioAction.Manual, parsed.Steps[1].Action);
        Assert.Equal(8000, parsed.Steps[2].AtMs);
        Assert.Equal(ScenarioAction.Auto, parsed.Steps[2].Action);
        Assert.Equal(ScenarioAction.AssertStation, parsed.Steps[3].Action);
        Assert.Equal("BC-998", parsed.Steps[3].ExpectBarcode);
    }

    [Fact]
    public async Task ScenarioRunner_LoadManualAutoAndAssertWithAtMs_PassesEndToEnd()
    {
        await using SimulatorHost host = CreateConveyorHost();
        host.Engine.Start();
        try
        {
            var scenario = new ScenarioDefinition
            {
                Name = "堵塞恢复全流程",
                Steps =
                [
                    new ScenarioStep { AtMs = 0, Action = ScenarioAction.Manual, StationNo = "1002" },
                    new ScenarioStep
                    {
                        AtMs = 30,
                        Action = ScenarioAction.Load,
                        StationNo = "1001",
                        Barcode = "PLT-SC-01",
                        GoodsType = 2,
                        TaskCode = "3001",
                        ToStationNo = "1003",
                    },
                    new ScenarioStep
                    {
                        AtMs = 180,
                        Action = ScenarioAction.AssertStation,
                        StationNo = "1002",
                        ExpectManual = true,
                        ExpectLoaded = false,
                        TimeoutMs = 500,
                    },
                    new ScenarioStep { AtMs = 240, Action = ScenarioAction.Auto, StationNo = "1002" },
                    new ScenarioStep
                    {
                        Action = ScenarioAction.AssertStation,
                        StationNo = "1003",
                        ExpectLoaded = true,
                        ExpectBarcode = "PLT-SC-01",
                        ExpectTaskCode = "3001",
                        TimeoutMs = 3000,
                    },
                    new ScenarioStep { Action = ScenarioAction.FaultToggle, Enabled = true },
                    new ScenarioStep { Action = ScenarioAction.FaultToggle, RuleName = "rule-delay", Enabled = false },
                ],
            };

            var runner = new ScenarioRunner();
            ScenarioRunReport report = await runner.RunAsync(host, scenario);

            Assert.True(report.AllPassed, report.ToTextReport());
            Assert.Equal(7, report.PassedCount);
            Assert.Equal(0, report.FailedCount);
            Assert.True(host.FaultInjector.GlobalEnabled);
            Assert.False(host.FaultInjector.Rules[0].RuntimeEnabled);
            Assert.Contains("全部通过", report.ToTextReport(), StringComparison.Ordinal);
        }
        finally
        {
            await host.Engine.StopAsync();
        }
    }

    [Fact]
    public async Task ScenarioRunner_AssertTimeout_FailsWithClearMismatchReason()
    {
        await using SimulatorHost host = CreateConveyorHost();
        var scenario = new ScenarioDefinition
        {
            Name = "断言超时用例",
            Steps =
            [
                new ScenarioStep
                {
                    Action = ScenarioAction.AssertStation,
                    StationNo = "1003",
                    ExpectLoaded = true,
                    ExpectBarcode = "NEVER-ARRIVES",
                    TimeoutMs = 120,
                },
            ],
        };

        var runner = new ScenarioRunner();
        ScenarioRunReport report = await runner.RunAsync(host, scenario);

        Assert.False(report.AllPassed);
        Assert.Equal(1, report.FailedCount);
        Assert.Contains("超时", report.StepResults[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScenarioRunner_Cancellation_AbortsWaitAndSkipsRemainingSteps()
    {
        await using SimulatorHost host = CreateConveyorHost();
        var scenario = new ScenarioDefinition
        {
            Name = "取消中止用例",
            Steps =
            [
                new ScenarioStep { Action = ScenarioAction.Load, StationNo = "1001" },
                new ScenarioStep { Action = ScenarioAction.Wait, DelayMs = 10_000 },
                new ScenarioStep { Action = ScenarioAction.Clear, StationNo = "1001" },
            ],
        };

        using var cts = new CancellationTokenSource(120);
        var runner = new ScenarioRunner();
        ScenarioRunReport report = await runner.RunAsync(host, scenario, cancellationToken: cts.Token);

        Assert.False(report.AllPassed);
        Assert.Equal(ScenarioStepOutcome.Passed, report.StepResults[0].Outcome);
        Assert.Equal(ScenarioStepOutcome.Cancelled, report.StepResults[1].Outcome);
        Assert.Equal(ScenarioStepOutcome.Skipped, report.StepResults[2].Outcome);
    }
}
