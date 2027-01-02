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

    [Fact]
    public async Task ScenarioRunner_EmptyStepsAndNullStepEntries_FailGracefullyWithoutThrowing()
    {
        // NEW-B-04：空 steps 或含 null 步骤均在入口安全校验并返回明确失败报告，不抛 NullReferenceException 也不误报 AllPassed=true
        await using SimulatorHost host = CreateConveyorHost();
        var runner = new ScenarioRunner();

        // 1. 空 steps
        ScenarioDefinition emptyScenario = ScenarioDefinition.ParseJson("""{"name":"空剧本","steps":[]}""");
        ScenarioRunReport emptyReport = await runner.RunAsync(host, emptyScenario);
        Assert.False(emptyReport.AllPassed);
        Assert.Equal(1, emptyReport.FailedCount);
        Assert.Contains("为空", emptyReport.StepResults[0].Message, StringComparison.Ordinal);

        // 2. 仅含 null 步骤
        ScenarioDefinition nullOnlyScenario = ScenarioDefinition.ParseJson("""{"name":"空步骤","steps":[null]}""");
        ScenarioRunReport nullOnlyReport = await runner.RunAsync(host, nullOnlyScenario);
        Assert.False(nullOnlyReport.AllPassed);
        Assert.Equal(1, nullOnlyReport.FailedCount);
        Assert.Contains("null", nullOnlyReport.StepResults[0].Message, StringComparison.OrdinalIgnoreCase);

        // 3. 混合有效步骤与 null 步骤：入口拦截，不执行任何副作用
        ScenarioDefinition mixedScenario = ScenarioDefinition.ParseJson("""{"name":"混合空步骤","steps":[{"action":"load","stationNo":"1001"},null]}""");
        ScenarioRunReport mixedReport = await runner.RunAsync(host, mixedScenario);
        Assert.False(mixedReport.AllPassed);
        Assert.Equal(1, mixedReport.FailedCount);
        Assert.Equal(1, mixedReport.SkippedCount);
        Assert.Equal(ScenarioStepOutcome.Skipped, mixedReport.StepResults[0].Outcome);
        Assert.Equal(ScenarioStepOutcome.Failed, mixedReport.StepResults[1].Outcome);
        Assert.False(host.Engine.Find("1001")!.Snapshot().Loaded);

        // 4. 空报告模型本身亦不允许 AllPassed == true
        var bareEmptyReport = new ScenarioRunReport("empty", DateTime.UtcNow, DateTime.UtcNow, 0, []);
        Assert.False(bareEmptyReport.AllPassed);
    }

    [Fact]
    public async Task ScenarioRunner_AssertLoadedUnloadedManualAutoAndFaultToggleModes_WorkAsExpected()
    {
        await using SimulatorHost host = CreateConveyorHost();
        var runner = new ScenarioRunner();

        // 覆盖：显式开启 / 显式关闭 / 翻转（全局与指定规则），以及有货 / 无货 / 手动 / 自动断言
        var scenario = new ScenarioDefinition
        {
            Name = "断言与故障开关模式验证",
            Steps =
            [
                // 初始状态：1001 无货且自动
                new ScenarioStep { Action = ScenarioAction.AssertStation, StationNo = "1001", ExpectLoaded = false, ExpectManual = false },
                // 切手动并上货
                new ScenarioStep { Action = ScenarioAction.Manual, StationNo = "1001" },
                new ScenarioStep { Action = ScenarioAction.Load, StationNo = "1001" },
                new ScenarioStep { Action = ScenarioAction.AssertStation, StationNo = "1001", ExpectLoaded = true, ExpectManual = true },
                // 恢复自动并清空
                new ScenarioStep { Action = ScenarioAction.Auto, StationNo = "1001" },
                new ScenarioStep { Action = ScenarioAction.Clear, StationNo = "1001" },
                new ScenarioStep { Action = ScenarioAction.AssertStation, StationNo = "1001", ExpectLoaded = false, ExpectManual = false },
                // 全局故障开关：初始 false → 翻转 true → 显式 false → 显式 true
                new ScenarioStep { Action = ScenarioAction.FaultToggle, Enabled = null },
                new ScenarioStep { Action = ScenarioAction.FaultToggle, Enabled = false },
                new ScenarioStep { Action = ScenarioAction.FaultToggle, Enabled = true },
                // 指定规则开关：初始 true → 显式 false → 翻转 true
                new ScenarioStep { Action = ScenarioAction.FaultToggle, RuleName = "rule-delay", Enabled = false },
                new ScenarioStep { Action = ScenarioAction.FaultToggle, RuleName = "rule-delay", Enabled = null },
            ],
        };

        ScenarioRunReport report = await runner.RunAsync(host, scenario);
        Assert.True(report.AllPassed, report.ToTextReport());
        Assert.Equal(12, report.PassedCount);
        Assert.True(host.FaultInjector.GlobalEnabled);
        Assert.True(host.FaultInjector.Rules[0].RuntimeEnabled);

        // 验证旧 JSON 省略 expectLoaded/expectManual/enabled 字段仍兼容反序列化
        ScenarioDefinition legacy = ScenarioDefinition.ParseJson("""
            {
              "name": "旧版剧本",
              "steps": [
                { "action": "faultToggle", "ruleName": "rule-delay" },
                { "action": "assertStation", "stationNo": "1001" }
              ]
            }
            """);
        Assert.Null(legacy.Steps[0].Enabled);
        Assert.Null(legacy.Steps[1].ExpectLoaded);
        Assert.Null(legacy.Steps[1].ExpectManual);
    }
}
