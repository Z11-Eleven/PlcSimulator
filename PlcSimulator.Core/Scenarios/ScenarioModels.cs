using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PlcSimulator.Core.Scenarios;

/// <summary>轻量自动化测试剧本定义（可序列化为 JSON 保存与复用）。</summary>
public sealed class ScenarioDefinition
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string Name { get; set; } = "未命名剧本";

    public string Description { get; set; } = string.Empty;

    public List<ScenarioStep> Steps { get; set; } = [];

    public string ToJson() => JsonSerializer.Serialize(this, SerializerOptions);

    public static ScenarioDefinition ParseJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<ScenarioDefinition>(json, SerializerOptions)
            ?? throw new JsonException("剧本 JSON 内容为空或格式无效。");
    }

    /// <summary>生成内置示例剧本（上货 → 打手动制造堵塞 → 恢复自动 → 断言终点收到条码）。</summary>
    public static ScenarioDefinition CreateSample(
        string loadStationNo = "1001",
        string manualStationNo = "1004",
        string assertStationNo = "1017",
        string barcode = "PLT-DEMO-001",
        string taskCode = "9001")
    {
        return new ScenarioDefinition
        {
            Name = "输送线堵塞与恢复示例剧本",
            Description = $"T+0s {loadStationNo} 上货并派单至 {assertStationNo} → T+2s {manualStationNo} 打手动 → T+8s 恢复自动 → 断言 {assertStationNo} 收到条码",
            Steps =
            [
                new ScenarioStep
                {
                    AtMs = 0,
                    Action = ScenarioAction.Load,
                    StationNo = loadStationNo,
                    Barcode = barcode,
                    GoodsType = 1,
                    TaskCode = taskCode,
                    ToStationNo = assertStationNo,
                    Note = "起点上货并触发搬运",
                },
                new ScenarioStep
                {
                    AtMs = 2000,
                    Action = ScenarioAction.Manual,
                    StationNo = manualStationNo,
                    Note = "中段站台打手动模拟堵塞",
                },
                new ScenarioStep
                {
                    AtMs = 8000,
                    Action = ScenarioAction.Auto,
                    StationNo = manualStationNo,
                    Note = "恢复自动放行下游",
                },
                new ScenarioStep
                {
                    Action = ScenarioAction.AssertStation,
                    StationNo = assertStationNo,
                    ExpectLoaded = true,
                    ExpectBarcode = barcode,
                    TimeoutMs = 15000,
                    Note = "断言终点站台收到目标条码",
                },
            ],
        };
    }
}

/// <summary>剧本步骤支持的动作常量。</summary>
public static class ScenarioAction
{
    public const string Load = "load";
    public const string Clear = "clear";
    public const string Manual = "manual";
    public const string Auto = "auto";
    public const string Reset = "reset";
    public const string FaultToggle = "faultToggle";
    public const string Wait = "wait";
    public const string AssertStation = "assertStation";

    public static readonly IReadOnlyList<string> All =
    [
        Load,
        Clear,
        Manual,
        Auto,
        Reset,
        FaultToggle,
        Wait,
        AssertStation,
    ];
}

/// <summary>单条剧本步骤。</summary>
public sealed class ScenarioStep
{
    /// <summary>动作名称：load / clear / manual / auto / reset / faultToggle / wait / assertStation。</summary>
    public string Action { get; set; } = ScenarioAction.Load;

    /// <summary>可选相对启动时间偏移（毫秒）；未指定时紧接上一步顺序执行。</summary>
    public int? AtMs { get; set; }

    /// <summary>wait 动作等待毫秒数。</summary>
    public int? DelayMs { get; set; }

    /// <summary>可选限定设备 ID（多设备场景）。</summary>
    public string? DeviceId { get; set; }

    /// <summary>目标站台号。</summary>
    public string? StationNo { get; set; }

    /// <summary>load 动作可选条码。</summary>
    public string? Barcode { get; set; }

    /// <summary>load 动作可选货物类型。</summary>
    public long? GoodsType { get; set; }

    /// <summary>load 动作可选任务号。</summary>
    public string? TaskCode { get; set; }

    /// <summary>load 动作可选目标站台号。</summary>
    public string? ToStationNo { get; set; }

    /// <summary>faultToggle 动作可选规则名（为空时控制全局总开关）。</summary>
    public string? RuleName { get; set; }

    /// <summary>faultToggle 动作目标开关态（为空时自动翻转当前值）。</summary>
    public bool? Enabled { get; set; }

    /// <summary>assertStation 断言：是否有货。</summary>
    public bool? ExpectLoaded { get; set; }

    /// <summary>assertStation 断言：预期状态名（枚举名或中文显示名，如 Loaded / 有货）。</summary>
    public string? ExpectState { get; set; }

    /// <summary>assertStation 断言：预期条码。</summary>
    public string? ExpectBarcode { get; set; }

    /// <summary>assertStation 断言：预期任务号。</summary>
    public string? ExpectTaskCode { get; set; }

    /// <summary>assertStation 断言：预期是否手动。</summary>
    public bool? ExpectManual { get; set; }

    /// <summary>assertStation 轮询超时时间（毫秒）；0 或空表示立即断言一次。</summary>
    public int? TimeoutMs { get; set; }

    /// <summary>步骤说明。</summary>
    public string? Note { get; set; }

    public string FormatParameterSummary()
    {
        List<string> parts = [];
        if (!string.IsNullOrWhiteSpace(DeviceId)) parts.Add($"设备={DeviceId}");
        if (!string.IsNullOrWhiteSpace(Barcode)) parts.Add($"条码={Barcode}");
        if (GoodsType is > 0) parts.Add($"货型={GoodsType}");
        if (!string.IsNullOrWhiteSpace(TaskCode)) parts.Add($"任务={TaskCode}");
        if (!string.IsNullOrWhiteSpace(ToStationNo)) parts.Add($"目标={ToStationNo}");
        if (DelayMs is > 0) parts.Add($"等待={DelayMs}ms");
        if (!string.IsNullOrWhiteSpace(RuleName)) parts.Add($"规则={RuleName}");
        if (Enabled.HasValue) parts.Add(Enabled.Value ? "开启" : "关闭");
        if (ExpectLoaded.HasValue) parts.Add($"有货={ExpectLoaded.Value}");
        if (!string.IsNullOrWhiteSpace(ExpectState)) parts.Add($"状态={ExpectState}");
        if (!string.IsNullOrWhiteSpace(ExpectBarcode)) parts.Add($"条码={ExpectBarcode}");
        if (!string.IsNullOrWhiteSpace(ExpectTaskCode)) parts.Add($"任务={ExpectTaskCode}");
        if (ExpectManual.HasValue) parts.Add($"手动={ExpectManual.Value}");
        if (TimeoutMs is > 0) parts.Add($"超时={TimeoutMs}ms");
        if (!string.IsNullOrWhiteSpace(Note)) parts.Add(Note);
        return parts.Count > 0 ? string.Join(" · ", parts) : "—";
    }
}

public enum ScenarioStepOutcome
{
    Passed = 0,
    Failed = 1,
    Cancelled = 2,
    Skipped = 3,
}

public sealed record ScenarioStepResult(
    int Index,
    string Action,
    string Target,
    int? ScheduledAtMs,
    long ElapsedMs,
    ScenarioStepOutcome Outcome,
    string Message)
{
    public bool Passed => Outcome == ScenarioStepOutcome.Passed;
}

public sealed record ScenarioRunReport(
    string ScenarioName,
    DateTime StartedAtUtc,
    DateTime FinishedAtUtc,
    long TotalElapsedMs,
    IReadOnlyList<ScenarioStepResult> StepResults)
{
    public int TotalSteps => StepResults.Count;

    public int PassedCount => StepResults.Count(static s => s.Outcome == ScenarioStepOutcome.Passed);

    public int FailedCount => StepResults.Count(static s => s.Outcome == ScenarioStepOutcome.Failed);

    public int CancelledCount => StepResults.Count(static s => s.Outcome == ScenarioStepOutcome.Cancelled);

    public int SkippedCount => StepResults.Count(static s => s.Outcome == ScenarioStepOutcome.Skipped);

    public bool AllPassed => TotalSteps > 0 && FailedCount == 0 && CancelledCount == 0 && PassedCount == TotalSteps;

    public string ToJson() => JsonSerializer.Serialize(this, ScenarioDefinition.SerializerOptions);

    public string ToTextReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"剧本名称：{ScenarioName}");
        sb.AppendLine($"执行结果：{(AllPassed ? "全部通过" : "存在失败或中止")}（通过 {PassedCount}/{TotalSteps}，失败 {FailedCount}，中止 {CancelledCount}，跳过 {SkippedCount}）");
        sb.AppendLine($"总耗时：{TotalElapsedMs} ms（{StartedAtUtc.ToLocalTime():HH:mm:ss.fff} → {FinishedAtUtc.ToLocalTime():HH:mm:ss.fff}）");
        sb.AppendLine(new string('-', 72));

        foreach (ScenarioStepResult step in StepResults)
        {
            string tag = step.Outcome switch
            {
                ScenarioStepOutcome.Passed => "PASS",
                ScenarioStepOutcome.Failed => "FAIL",
                ScenarioStepOutcome.Cancelled => "STOP",
                _ => "SKIP",
            };
            string atText = step.ScheduledAtMs.HasValue ? $"T+{step.ScheduledAtMs.Value}ms " : string.Empty;
            sb.AppendLine($"#{step.Index + 1:00} [{tag}] {atText}{step.Action} {step.Target} ({step.ElapsedMs}ms) — {step.Message}");
        }

        return sb.ToString();
    }
}
