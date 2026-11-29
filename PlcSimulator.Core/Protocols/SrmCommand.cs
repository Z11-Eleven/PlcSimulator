namespace PlcSimulator.Core.Protocols;

/// <summary>
/// WCS 下发的一条指令（26 字节指令帧里的 23 字节负载）。
/// 各字段偏移见 <see cref="SrmLayout.CommandFields"/>。
/// </summary>
public readonly record struct SrmCommand(
    ushort Fork1TaskNum,
    ushort Fork2TaskNum,
    byte CommandType,
    byte ForkNo,
    byte Fork1GoodsType,
    byte Fork2GoodsType,
    byte ActionPoint,
    byte Aisle,
    byte Row,
    byte Column,
    byte Cell,
    byte Level,
    byte Depth,
    byte FireFlag,
    byte Face1,
    byte Face2)
{
    /// <summary>是否为清除指令。</summary>
    public bool IsClear => CommandType == SrmCommandType.NoFunc;

    /// <summary>是否为火警避让移动：移动指令且任务号为 1199。</summary>
    public bool IsAvoidance =>
        CommandType == SrmCommandType.PosGet
        && (Fork1TaskNum == SrmCommandType.AvoidanceTaskNum
            || Fork2TaskNum == SrmCommandType.AvoidanceTaskNum);

    /// <summary>
    /// 本条指令针对哪个货叉：1 / 2，或 3（两个货叉一起）。
    /// <para>
    /// 以指令里的「货叉号」为主判据；它为 0 时按非零的工位任务号反推
    /// （工位1 对应货叉1、工位2 对应货叉2）。两者都无法判定时返回 0，
    /// 由调用方决定是当作「两个货叉一起」还是忽略。
    /// </para>
    /// </summary>
    public byte ResolveForkNo()
    {
        if (ForkNo is 1 or 2 or 3)
        {
            return ForkNo;
        }

        bool fork1HasTask = Fork1TaskNum != 0;
        bool fork2HasTask = Fork2TaskNum != 0;

        return (fork1HasTask, fork2HasTask) switch
        {
            (true, false) => 1,
            (false, true) => 2,
            (true, true) => 3,
            _ => 0,
        };
    }
}

/// <summary>
/// 状态区的一整套字段值。由状态机算好后一次性写入数据区，
/// 再由 <see cref="SrmFrames.WriteStatus"/> 编码成线路字节。
/// </summary>
public readonly record struct SrmStatusValues(
    ushort Fork1TaskNum,
    ushort Fork2TaskNum,
    byte FunctionReport,
    byte FunctionMode,
    byte ForkStatus,
    byte ActiveFork,
    byte ActionPoint,
    byte Aisle,
    byte Row,
    byte Column,
    byte Cell,
    byte Level,
    byte Depth,
    byte PhotoSensor,
    byte Face1,
    byte Face2,
    byte FireAlarm);

/// <summary>协议无关的宽口径堆垛机指令（支持任意整数位宽与 ASCII 任务号）。</summary>
public readonly record struct SrmRuntimeCommand(
    string Fork1TaskNum,
    string Fork2TaskNum,
    int CommandType,
    int ForkNo,
    int Fork1GoodsType,
    int Fork2GoodsType,
    int ActionPoint,
    int Aisle,
    int Row,
    int Column,
    int Cell,
    int Level,
    int Depth,
    int FireFlag,
    int Face1,
    int Face2)
{
    public bool IsClear(SrmSemanticsConfig semantics) => CommandType == semantics.NoFunc;

    public bool IsAvoidance(SrmSemanticsConfig semantics)
        => CommandType == semantics.PosGet
            && (string.Equals(Fork1TaskNum, semantics.AvoidanceTaskNum, StringComparison.Ordinal)
                || string.Equals(Fork2TaskNum, semantics.AvoidanceTaskNum, StringComparison.Ordinal));

    public int ResolveForkNo()
    {
        if (ForkNo is 1 or 2 or 3)
        {
            return ForkNo;
        }

        bool fork1HasTask = HasTask(Fork1TaskNum);
        bool fork2HasTask = HasTask(Fork2TaskNum);

        return (fork1HasTask, fork2HasTask) switch
        {
            (true, false) => 1,
            (false, true) => 2,
            (true, true) => 3,
            _ => 0,
        };
    }

    public static bool HasTask(string? taskCode)
        => !string.IsNullOrWhiteSpace(taskCode) && taskCode != "0";

    public static SrmRuntimeCommand FromLegacy(in SrmCommand command) => new(
        Fork1TaskNum: command.Fork1TaskNum == 0 ? string.Empty : command.Fork1TaskNum.ToString(),
        Fork2TaskNum: command.Fork2TaskNum == 0 ? string.Empty : command.Fork2TaskNum.ToString(),
        CommandType: command.CommandType,
        ForkNo: command.ForkNo,
        Fork1GoodsType: command.Fork1GoodsType,
        Fork2GoodsType: command.Fork2GoodsType,
        ActionPoint: command.ActionPoint,
        Aisle: command.Aisle,
        Row: command.Row,
        Column: command.Column,
        Cell: command.Cell,
        Level: command.Level,
        Depth: command.Depth,
        FireFlag: command.FireFlag,
        Face1: command.Face1,
        Face2: command.Face2);
}

/// <summary>协议无关的宽口径堆垛机状态值集合。</summary>
public readonly record struct SrmRuntimeStatus(
    string Fork1TaskNum,
    string Fork2TaskNum,
    int FunctionReport,
    int FunctionMode,
    int ForkStatus,
    int ActiveFork,
    int ActionPoint,
    int Aisle,
    int Row,
    int Column,
    int Cell,
    int Level,
    int Depth,
    int PhotoSensor,
    int Face1,
    int Face2,
    int FireAlarm,
    bool Auto = true,
    bool Manual = false,
    bool Ready = true,
    bool Fault = false,
    bool Fork1Loaded = false,
    bool Fork2Loaded = false)
{
    public static SrmRuntimeStatus FromLegacy(in SrmStatusValues values) => new(
        Fork1TaskNum: values.Fork1TaskNum == 0 ? string.Empty : values.Fork1TaskNum.ToString(),
        Fork2TaskNum: values.Fork2TaskNum == 0 ? string.Empty : values.Fork2TaskNum.ToString(),
        FunctionReport: values.FunctionReport,
        FunctionMode: values.FunctionMode,
        ForkStatus: values.ForkStatus,
        ActiveFork: values.ActiveFork,
        ActionPoint: values.ActionPoint,
        Aisle: values.Aisle,
        Row: values.Row,
        Column: values.Column,
        Cell: values.Cell,
        Level: values.Level,
        Depth: values.Depth,
        PhotoSensor: values.PhotoSensor,
        Face1: values.Face1,
        Face2: values.Face2,
        FireAlarm: values.FireAlarm,
        Auto: (values.FunctionMode & SrmFunctionMode.Auto) != 0,
        Manual: (values.FunctionMode & SrmFunctionMode.Manual) != 0,
        Ready: (values.FunctionMode & SrmFunctionMode.Ready) != 0,
        Fault: (values.FunctionMode & SrmFunctionMode.Fault) != 0,
        Fork1Loaded: (values.ForkStatus & SrmForkStatusBits.Fork1) != 0,
        Fork2Loaded: (values.ForkStatus & SrmForkStatusBits.Fork2) != 0);
}
