using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;

namespace PlcSimulator.Devices.Srm;

/// <summary>
/// 单个货叉的作业状态。括号里是默认 NTI 协议对应的作业状态字（状态区偏移 6）。
/// </summary>
public enum SrmForkState
{
    /// <summary>空闲（0）。</summary>
    Idle,

    /// <summary>取货定位中（113）。</summary>
    PickLocating,

    /// <summary>取货完成（121），等 WCS 下发放货指令。</summary>
    PickDone,

    /// <summary>放货定位中（129）。</summary>
    PutLocating,

    /// <summary>放货完成（137），等 WCS 下发清除指令。</summary>
    PutDone,

    /// <summary>移动/避让中（17）。</summary>
    MoveLocating,

    /// <summary>移动完成（25）。</summary>
    MoveDone,

    /// <summary>盘点/探货中（48）。</summary>
    StockLocating,

    /// <summary>探货完成（57）。</summary>
    StockDone,
}

public static class SrmForkStateExtensions
{
    /// <summary>货叉状态对应的作业状态字（默认 NTI 口径）。</summary>
    public static byte ToFunctionReport(this SrmForkState state) => state switch
    {
        SrmForkState.Idle => SrmFunctionReport.Idle,
        SrmForkState.PickLocating => SrmFunctionReport.GetPosRunning,
        SrmForkState.PickDone => SrmFunctionReport.GetDone,
        SrmForkState.PutLocating => SrmFunctionReport.PutPosRunning,
        SrmForkState.PutDone => SrmFunctionReport.PutDone,
        SrmForkState.MoveLocating => SrmFunctionReport.PosGetRunning,
        SrmForkState.MoveDone => SrmFunctionReport.PosGetDone,
        SrmForkState.StockLocating => SrmFunctionReport.StockRunning,
        SrmForkState.StockDone => SrmFunctionReport.StockDone,
        _ => SrmFunctionReport.Idle,
    };

    /// <summary>按自定义协议的语义码表映射到作业状态字。</summary>
    public static int ToFunctionReport(this SrmForkState state, SrmSemanticsConfig semantics) => state switch
    {
        SrmForkState.Idle => semantics.Idle,
        SrmForkState.PickLocating => semantics.GetPosRunning,
        SrmForkState.PickDone => semantics.GetDone,
        SrmForkState.PutLocating => semantics.PutPosRunning,
        SrmForkState.PutDone => semantics.PutDone,
        SrmForkState.MoveLocating => semantics.PosGetRunning,
        SrmForkState.MoveDone => semantics.PosGetDone,
        SrmForkState.StockLocating => semantics.StockRunning,
        SrmForkState.StockDone => semantics.StockDone,
        _ => semantics.Idle,
    };

    public static bool IsInMotion(this SrmForkState state)
        => state is SrmForkState.PickLocating
            or SrmForkState.PutLocating
            or SrmForkState.MoveLocating
            or SrmForkState.StockLocating;

    public static string ToChineseText(this SrmForkState state) => state switch
    {
        SrmForkState.Idle => "空闲",
        SrmForkState.PickLocating => "取货定位中",
        SrmForkState.PickDone => "取货完成",
        SrmForkState.PutLocating => "放货定位中",
        SrmForkState.PutDone => "放货完成",
        SrmForkState.MoveLocating => "移动中",
        SrmForkState.MoveDone => "移动完成",
        SrmForkState.StockLocating => "盘点中",
        SrmForkState.StockDone => "盘点完成",
        _ => state.ToString(),
    };
}

/// <summary>堆垛机的一个位置。</summary>
public readonly record struct SrmPoint(
    int ActionPoint,
    int Aisle,
    int Row,
    int Column,
    int Cell,
    int Level,
    int Depth)
{
    public static SrmPoint FromConfig(SrmPointConfig config) => new(
        config.ActionPoint,
        config.Aisle,
        config.Row,
        config.Column,
        config.Cell,
        config.Level,
        config.Depth);

    public static SrmPoint FromCommand(in SrmCommand command) => new(
        command.ActionPoint,
        command.Aisle,
        command.Row,
        command.Column,
        command.Cell,
        command.Level,
        command.Depth);

    public static SrmPoint FromCommand(in SrmRuntimeCommand command) => new(
        command.ActionPoint,
        command.Aisle,
        command.Row,
        command.Column,
        command.Cell,
        command.Level,
        command.Depth);

    public string ToChineseText()
        => $"动作点{ActionPoint} 排{Row} 列{Column} 层{Level} 深{Depth}";
}

/// <summary>一个货叉的对外快照。</summary>
public readonly record struct SrmForkSnapshot(
    byte ForkNo,
    SrmForkState State,
    ushort TaskNum,
    bool Loaded,
    string TaskCode = "")
{
    public string TaskDisplay => !string.IsNullOrEmpty(TaskCode)
        ? TaskCode
        : (TaskNum == 0 ? "-" : TaskNum.ToString());

    public string StateText => State.ToChineseText() + (Loaded ? "·载货" : string.Empty);
}

/// <summary>整台堆垛机的对外快照，供界面与日志展示。</summary>
public readonly record struct SrmSnapshot(
    string DeviceId,
    int FunctionReport,
    int FunctionMode,
    bool Fault,
    SrmPoint Position,
    IReadOnlyList<SrmForkSnapshot> Forks,
    string LastEvent);
