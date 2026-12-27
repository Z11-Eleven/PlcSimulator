namespace PlcSimulator.Core.Events;

/// <summary>统一仿真事件分类。</summary>
public enum SimulatorEventCategory
{
    /// <summary>状态机状态流转。</summary>
    StateTransition,

    /// <summary>堆垛机与输送机交接等待或完成。</summary>
    Handover,

    /// <summary>握手清零或作业超时告警。</summary>
    Timeout,

    /// <summary>故障注入规则命中。</summary>
    FaultHit,

    /// <summary>客户端连入、断开或被踢断。</summary>
    Connection,

    /// <summary>宿主启停、重载、倍率与系统操作。</summary>
    System,
}

/// <summary>事件严重级别。</summary>
public enum SimulatorEventLevel
{
    Info,
    Warning,
    Error,
}

/// <summary>单条结构化仿真事件记录。</summary>
public sealed record SimulatorEvent(
    long Sequence,
    DateTimeOffset Timestamp,
    SimulatorEventCategory Category,
    SimulatorEventLevel Level,
    string DeviceId,
    string StationNo,
    string Summary,
    string Detail);

public static class SimulatorEventLabels
{
    public static string ToChineseText(this SimulatorEventCategory category) => category switch
    {
        SimulatorEventCategory.StateTransition => "状态流转",
        SimulatorEventCategory.Handover => "交接",
        SimulatorEventCategory.Timeout => "超时",
        SimulatorEventCategory.FaultHit => "故障命中",
        SimulatorEventCategory.Connection => "连接",
        SimulatorEventCategory.System => "系统",
        _ => category.ToString(),
    };

    public static string ToChineseText(this SimulatorEventLevel level) => level switch
    {
        SimulatorEventLevel.Info => "信息",
        SimulatorEventLevel.Warning => "警告",
        SimulatorEventLevel.Error => "错误",
        _ => level.ToString(),
    };
}
