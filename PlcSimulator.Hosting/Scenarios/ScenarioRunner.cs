using System.Diagnostics;
using PlcSimulator.Core.Faults;
using PlcSimulator.Core.Scenarios;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Devices.Stations;

namespace PlcSimulator.Hosting.Scenarios;

/// <summary>
/// 轻量测试剧本执行器：
/// 按顺序或相对时间 <see cref="ScenarioStep.AtMs"/> 驱动 <see cref="SimulatorHost"/>，
/// 所有状态机变更均通过仿真引擎队列线程安全执行，支持轮询断言与实时中止。
/// </summary>
public sealed class ScenarioRunner
{
    private const int AssertPollIntervalMs = 25;

    public async Task<ScenarioRunReport> RunAsync(
        SimulatorHost host,
        ScenarioDefinition scenario,
        Action<int, ScenarioStep>? onStepStarting = null,
        Action<int, ScenarioStepResult>? onStepCompleted = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(scenario);

        DateTime startedAtUtc = DateTime.UtcNow;
        var totalWatch = Stopwatch.StartNew();
        string scenarioName = string.IsNullOrWhiteSpace(scenario.Name) ? "未命名剧本" : scenario.Name;

        if (scenario.Steps is null || scenario.Steps.Count == 0)
        {
            totalWatch.Stop();
            ScenarioStepResult emptyFailure = new(
                0,
                "validate",
                "-",
                null,
                0,
                ScenarioStepOutcome.Failed,
                "剧本步骤列表为空，至少需要 1 个有效步骤。");
            return new ScenarioRunReport(scenarioName, startedAtUtc, DateTime.UtcNow, totalWatch.ElapsedMilliseconds, [emptyFailure]);
        }

        bool hasNullStep = false;
        for (int i = 0; i < scenario.Steps.Count; i++)
        {
            if (scenario.Steps[i] is null)
            {
                hasNullStep = true;
                break;
            }
        }

        if (hasNullStep)
        {
            List<ScenarioStepResult> invalidResults = new(scenario.Steps.Count);
            for (int i = 0; i < scenario.Steps.Count; i++)
            {
                ScenarioStep? maybeStep = scenario.Steps[i];
                ScenarioStepResult res = maybeStep is null
                    ? new ScenarioStepResult(i, "(null)", "-", null, 0, ScenarioStepOutcome.Failed, $"第 {i + 1} 步为空（null），剧本定义无效。")
                    : new ScenarioStepResult(i, maybeStep.Action ?? string.Empty, BuildTargetLabel(maybeStep), maybeStep.AtMs, 0, ScenarioStepOutcome.Skipped, "剧本包含空步骤，已中止执行。");
                invalidResults.Add(res);
                onStepCompleted?.Invoke(i, res);
            }

            totalWatch.Stop();
            return new ScenarioRunReport(scenarioName, startedAtUtc, DateTime.UtcNow, totalWatch.ElapsedMilliseconds, invalidResults);
        }

        List<ScenarioStepResult> results = new(scenario.Steps.Count);

        bool aborted = false;
        string abortReason = string.Empty;

        for (int i = 0; i < scenario.Steps.Count; i++)
        {
            ScenarioStep step = scenario.Steps[i];
            string target = BuildTargetLabel(step);

            if (aborted)
            {
                var skipped = new ScenarioStepResult(i, step.Action, target, step.AtMs, 0, ScenarioStepOutcome.Skipped, abortReason);
                results.Add(skipped);
                onStepCompleted?.Invoke(i, skipped);
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                aborted = true;
                abortReason = "剧本已中止";
                var cancelled = new ScenarioStepResult(i, step.Action, target, step.AtMs, 0, ScenarioStepOutcome.Cancelled, abortReason);
                results.Add(cancelled);
                onStepCompleted?.Invoke(i, cancelled);
                continue;
            }

            onStepStarting?.Invoke(i, step);
            var stepWatch = Stopwatch.StartNew();

            try
            {
                // 若指定相对启动时间 AtMs，等待至目标时刻。
                if (step.AtMs is int targetAtMs && targetAtMs > 0)
                {
                    long remaining = targetAtMs - totalWatch.ElapsedMilliseconds;
                    if (remaining > 0)
                    {
                        await Task.Delay((int)Math.Min(remaining, int.MaxValue), cancellationToken).ConfigureAwait(false);
                    }
                }

                (bool ok, string detail) = await ExecuteStepAsync(host, step, cancellationToken).ConfigureAwait(false);
                stepWatch.Stop();

                var result = new ScenarioStepResult(
                    i,
                    step.Action,
                    target,
                    step.AtMs,
                    stepWatch.ElapsedMilliseconds,
                    ok ? ScenarioStepOutcome.Passed : ScenarioStepOutcome.Failed,
                    detail);
                results.Add(result);
                onStepCompleted?.Invoke(i, result);
            }
            catch (OperationCanceledException)
            {
                stepWatch.Stop();
                aborted = true;
                abortReason = "用户已中止剧本";
                var cancelled = new ScenarioStepResult(i, step.Action, target, step.AtMs, stepWatch.ElapsedMilliseconds, ScenarioStepOutcome.Cancelled, abortReason);
                results.Add(cancelled);
                onStepCompleted?.Invoke(i, cancelled);
            }
            catch (Exception ex)
            {
                stepWatch.Stop();
                var failed = new ScenarioStepResult(i, step.Action, target, step.AtMs, stepWatch.ElapsedMilliseconds, ScenarioStepOutcome.Failed, ex.Message);
                results.Add(failed);
                onStepCompleted?.Invoke(i, failed);
            }
        }

        totalWatch.Stop();
        return new ScenarioRunReport(
            string.IsNullOrWhiteSpace(scenario.Name) ? "未命名剧本" : scenario.Name,
            startedAtUtc,
            DateTime.UtcNow,
            totalWatch.ElapsedMilliseconds,
            results);
    }

    private static async Task<(bool Ok, string Message)> ExecuteStepAsync(
        SimulatorHost host,
        ScenarioStep step,
        CancellationToken cancellationToken)
    {
        string action = (step.Action ?? string.Empty).Trim();
        if (string.Equals(action, ScenarioAction.Wait, StringComparison.OrdinalIgnoreCase))
        {
            int delayMs = Math.Max(0, step.DelayMs ?? 0);
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }

            return (true, $"已等待 {delayMs} ms");
        }

        if (string.Equals(action, ScenarioAction.Load, StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteLoadAsync(host, step, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(action, ScenarioAction.Clear, StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteStationActionAsync(host, step, static m =>
            {
                m.SetLoaded(false);
                return (true, $"站台 {m.Station.StationNo} 已清空");
            }, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(action, ScenarioAction.Manual, StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteStationActionAsync(host, step, static m =>
            {
                m.SetManual(true);
                return (true, $"站台 {m.Station.StationNo} 已打手动");
            }, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(action, ScenarioAction.Auto, StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteStationActionAsync(host, step, static m =>
            {
                m.SetManual(false);
                return (true, $"站台 {m.Station.StationNo} 已恢复自动");
            }, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(action, ScenarioAction.Reset, StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteResetAsync(host, step, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(action, ScenarioAction.FaultToggle, StringComparison.OrdinalIgnoreCase))
        {
            return ExecuteFaultToggle(host.FaultInjector, step);
        }

        if (string.Equals(action, ScenarioAction.AssertStation, StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteAssertStationAsync(host, step, cancellationToken).ConfigureAwait(false);
        }

        return (false, $"不支持的剧本动作：{action}");
    }

    private static async Task<(bool Ok, string Message)> ExecuteLoadAsync(
        SimulatorHost host,
        ScenarioStep step,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(step.StationNo))
        {
            return (false, "load 步骤缺少 stationNo");
        }

        ConveyorStationMachine? machine = ResolveStation(host, step.StationNo, step.DeviceId);
        if (machine is null)
        {
            return (false, $"找不到站台 {step.StationNo}");
        }

        bool richPayload = !string.IsNullOrWhiteSpace(step.Barcode)
            || step.GoodsType.HasValue
            || !string.IsNullOrWhiteSpace(step.TaskCode)
            || !string.IsNullOrWhiteSpace(step.ToStationNo);

        return await RunOnEngineAsync(host, () =>
        {
            if (richPayload)
            {
                bool ok = machine.TryInjectCargo(
                    step.Barcode,
                    step.GoodsType ?? 0,
                    step.TaskCode,
                    step.ToStationNo,
                    out string error);
                return ok
                    ? (true, $"站台 {machine.Station.StationNo} 上货成功（条码={step.Barcode ?? "-"}，任务={step.TaskCode ?? "-"}，目标={step.ToStationNo ?? "-"}）")
                    : (false, error);
            }

            machine.SetLoaded(true);
            return (true, $"站台 {machine.Station.StationNo} 已置有货");
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(bool Ok, string Message)> ExecuteStationActionAsync(
        SimulatorHost host,
        ScenarioStep step,
        Func<ConveyorStationMachine, (bool Ok, string Message)> operation,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(step.StationNo))
        {
            return (false, $"{step.Action} 步骤缺少 stationNo");
        }

        ConveyorStationMachine? machine = ResolveStation(host, step.StationNo, step.DeviceId);
        if (machine is null)
        {
            return (false, $"找不到站台 {step.StationNo}");
        }

        return await RunOnEngineAsync(host, () => operation(machine), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(bool Ok, string Message)> ExecuteResetAsync(
        SimulatorHost host,
        ScenarioStep step,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(step.StationNo))
        {
            return await ExecuteStationActionAsync(host, step, static m =>
            {
                m.Reset();
                return (true, $"站台 {m.Station.StationNo} 已复位");
            }, cancellationToken).ConfigureAwait(false);
        }

        return await RunOnEngineAsync(host, () =>
        {
            foreach (StationSnapshot snap in host.Engine.Snapshots())
            {
                host.Engine.Find(snap.StationNo)?.Reset();
            }

            foreach (SrmMachine srm in host.Engine.DeviceMachines.OfType<SrmMachine>())
            {
                srm.Reset();
            }

            return (true, "已复位全部站台与堆垛机");
        }, cancellationToken).ConfigureAwait(false);
    }

    private static (bool Ok, string Message) ExecuteFaultToggle(IFaultInjector injector, ScenarioStep step)
    {
        if (string.IsNullOrWhiteSpace(step.RuleName))
        {
            bool next = step.Enabled ?? !injector.GlobalEnabled;
            injector.SetGlobalEnabled(next);
            return (true, next ? "故障注入总开关已开启" : "故障注入总开关已关闭");
        }

        IReadOnlyList<FaultRuleStatus> rules = injector.Rules;
        for (int idx = 0; idx < rules.Count; idx++)
        {
            if (string.Equals(rules[idx].Name, step.RuleName, StringComparison.OrdinalIgnoreCase))
            {
                bool next = step.Enabled ?? !rules[idx].RuntimeEnabled;
                bool updated = injector.SetRuleEnabledAt(idx, next);
                return updated
                    ? (true, $"故障规则「{rules[idx].Name}」已{(next ? "启用" : "停用")}")
                    : (false, $"无法切换故障规则「{rules[idx].Name}」");
            }
        }

        return (false, $"找不到故障规则：{step.RuleName}");
    }

    private static async Task<(bool Ok, string Message)> ExecuteAssertStationAsync(
        SimulatorHost host,
        ScenarioStep step,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(step.StationNo))
        {
            return (false, "assertStation 步骤缺少 stationNo");
        }

        ConveyorStationMachine? machine = ResolveStation(host, step.StationNo, step.DeviceId);
        if (machine is null)
        {
            return (false, $"找不到站台 {step.StationNo}");
        }

        int timeoutMs = Math.Max(0, step.TimeoutMs ?? 0);
        var watch = Stopwatch.StartNew();
        string lastMismatch = string.Empty;

        while (true)
        {
            StationSnapshot snap = machine.Snapshot();
            if (MatchesAssertion(snap, step, out string mismatch))
            {
                return (true, $"断言通过：站台 {snap.StationNo} 状态={snap.StateText}，有货={snap.Loaded}，手动={snap.Manual}，条码={FormatOrDash(snap.Barcode)}，任务={FormatOrDash(snap.TaskDisplay)}");
            }

            lastMismatch = mismatch;
            if (watch.ElapsedMilliseconds >= timeoutMs)
            {
                return (false, timeoutMs > 0
                    ? $"断言超时（{timeoutMs} ms）：{lastMismatch}"
                    : $"断言失败：{lastMismatch}");
            }

            int delay = (int)Math.Min(AssertPollIntervalMs, Math.Max(1, timeoutMs - watch.ElapsedMilliseconds));
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool MatchesAssertion(StationSnapshot snap, ScenarioStep step, out string mismatch)
    {
        List<string> failures = [];

        if (step.ExpectLoaded.HasValue && snap.Loaded != step.ExpectLoaded.Value)
        {
            failures.Add($"期望有货={step.ExpectLoaded.Value}，实际={snap.Loaded}");
        }

        if (step.ExpectManual.HasValue && snap.Manual != step.ExpectManual.Value)
        {
            failures.Add($"期望手动={step.ExpectManual.Value}，实际={snap.Manual}");
        }

        if (!string.IsNullOrWhiteSpace(step.ExpectState))
        {
            string expected = step.ExpectState.Trim();
            bool matched = string.Equals(snap.State.ToString(), expected, StringComparison.OrdinalIgnoreCase)
                || string.Equals(snap.StateText, expected, StringComparison.OrdinalIgnoreCase);
            if (!matched)
            {
                failures.Add($"期望状态={expected}，实际={snap.State}({snap.StateText})");
            }
        }

        if (!string.IsNullOrWhiteSpace(step.ExpectBarcode)
            && !string.Equals(snap.Barcode, step.ExpectBarcode.Trim(), StringComparison.Ordinal))
        {
            failures.Add($"期望条码={step.ExpectBarcode.Trim()}，实际={FormatOrDash(snap.Barcode)}");
        }

        if (!string.IsNullOrWhiteSpace(step.ExpectTaskCode)
            && !string.Equals(snap.TaskDisplay, step.ExpectTaskCode.Trim(), StringComparison.Ordinal))
        {
            failures.Add($"期望任务号={step.ExpectTaskCode.Trim()}，实际={FormatOrDash(snap.TaskDisplay)}");
        }

        mismatch = string.Join("；", failures);
        return failures.Count == 0;
    }

    private static ConveyorStationMachine? ResolveStation(SimulatorHost host, string stationNo, string? deviceId)
    {
        ConveyorStationMachine? machine = host.Engine.Find(stationNo.Trim());
        if (machine is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(deviceId)
            && !string.Equals(machine.Station.Device.Config.Id, deviceId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return machine;
    }

    private static async Task<T> RunOnEngineAsync<T>(
        SimulatorHost host,
        Func<T> func,
        CancellationToken cancellationToken)
    {
        if (!host.Engine.IsRunning)
        {
            return func();
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Enqueue(() =>
        {
            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        using CancellationTokenRegistration reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        return await tcs.Task.ConfigureAwait(false);
    }

    private static string BuildTargetLabel(ScenarioStep step)
    {
        if (!string.IsNullOrWhiteSpace(step.StationNo))
        {
            return string.IsNullOrWhiteSpace(step.DeviceId)
                ? $"站台 {step.StationNo}"
                : $"{step.DeviceId}/{step.StationNo}";
        }

        if (!string.IsNullOrWhiteSpace(step.RuleName))
        {
            return $"规则 {step.RuleName}";
        }

        return string.Equals(step.Action, ScenarioAction.FaultToggle, StringComparison.OrdinalIgnoreCase)
            ? "故障总开关"
            : "全局";
    }

    private static string FormatOrDash(string? value)
        => string.IsNullOrWhiteSpace(value) ? "—" : value;
}
