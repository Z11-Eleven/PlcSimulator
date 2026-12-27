using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Core.Interactions;
using PlcSimulator.Core.Timing;

namespace PlcSimulator.Devices.Srm;

/// <summary>
/// 堆垛机状态机。设备级一个实例，内部含 1 或 2 个货叉子状态。
/// 所有指令码、状态回报码、模式位/掩码与货叉位均由 <see cref="SrmSemanticsConfig"/> 驱动。
/// </summary>
public sealed class SrmMachine : IDeviceMachine
{
    private const int MaxCommandsPerTick = 8;

    private readonly SrmDeviceRuntime _runtime;
    private readonly SrmOptionsConfig _options;
    private readonly SrmSemanticsConfig _semantics;
    private readonly SrmFork[] _forks;
    private readonly Random _random;
    private readonly IDeviceInteractionGateway? _interactionGateway;
    private readonly SimulationTimingController _timing;
    private string? _lastPublishedEvent;

    private SrmPoint _position;
    private bool _faulted;
    private bool _manual;
    private bool _fireAlarm;
    private int _activeFork;
    private SrmRuntimeStatus _lastWritten;
    private bool _hasWritten;

    public SrmMachine(SrmDeviceRuntime runtime, int? randomSeed = null,
        IDeviceInteractionGateway? interactionGateway = null,
        SimulationTimingController? timing = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        _runtime = runtime;
        _options = runtime.Options;
        _semantics = runtime.ProtocolDefinition.SrmSemantics ?? new SrmSemanticsConfig();
        _interactionGateway = interactionGateway;
        _timing = timing ?? new SimulationTimingController();
        _random = randomSeed is int seed ? new Random(seed) : new Random();

        int forkCount = Math.Clamp(_options.ForkCount, 1, 2);
        byte firstForkNo = _options.FirstEnabledForkNo();
        _forks = new SrmFork[forkCount];
        for (int i = 0; i < forkCount; i++)
        {
            _forks[i] = new SrmFork((byte)(firstForkNo + i));
        }

        Reset();
    }

    public string DeviceId => _runtime.DeviceId;

    public string LastEvent { get; private set; } = string.Empty;

    /// <summary>状态发生变化时触发（值没变不发）。</summary>
    public event EventHandler<SrmSnapshot>? StateChanged;

    public SrmDeviceRuntime Runtime => _runtime;

    public bool Manual
    {
        get => _manual;
        set
        {
            if (_manual == value)
            {
                return;
            }

            _manual = value;
            if (value) { CancelWaitingHandoffs(); }
            LastEvent = value ? "打手动" : "恢复自动";
            Publish();
        }
    }

    public bool FireAlarm
    {
        get => _fireAlarm;
        set
        {
            if (_fireAlarm == value)
            {
                return;
            }

            _fireAlarm = value;
            if (value) { CancelWaitingHandoffs(); }
            LastEvent = value ? "置火警" : "清火警";
            Publish();
        }
    }

    public bool Faulted => _faulted;

    public void Tick(TimeSpan delta)
    {
        ApplyPendingCommands();
        AdvanceForks(delta.TotalMilliseconds);
        Publish();
    }

    public void Reset()
    {
        foreach (SrmFork fork in _forks)
        {
            ReleaseHandoff(fork);
            fork.Reset();
        }

        _position = SrmPoint.FromConfig(_options.InitialPoint);
        _faulted = _options.Fault;
        _manual = !_options.Auto;
        _fireAlarm = _options.FireAlarm;
        _activeFork = 0;
        _hasWritten = false;
        LastEvent = "复位";

        _runtime.ApplyInitialValues();
        Publish();
    }

    public void MarkFaulted(string reason)
    {
        CancelWaitingHandoffs();
        _faulted = true;
        LastEvent = $"故障：{reason}";
        Publish();
    }

    public void SubmitCommand(in SrmCommand command) => _runtime.SubmitCommand(command);

    public void SubmitCommand(in SrmRuntimeCommand command) => _runtime.SubmitCommand(command);

    public SrmSnapshot Snapshot() => new(
        DeviceId,
        ResolveFunctionReport(),
        BuildFunctionMode(),
        _faulted,
        _position,
        [.. _forks.Select(static f => new SrmForkSnapshot(
            f.ForkNo,
            f.State,
            ushort.TryParse(f.TaskCode, out ushort num) ? num : (ushort)0,
            f.Loaded,
            f.TaskCode))],
        LastEvent);

    // ---- 指令处理 ----

    private void ApplyPendingCommands()
    {
        int budget = MaxCommandsPerTick;
        while (budget-- > 0 && _runtime.TryDequeueCommand(out SrmRuntimeCommand command))
        {
            ApplyCommand(command);
        }
    }

    private void ApplyCommand(in SrmRuntimeCommand command)
    {
        if (command.FireFlag != 0)
        {
            _fireAlarm = true;
            LastEvent = "收到火警标志";
        }

        if (command.IsClear(_semantics))
        {
            ClearForks(command);
            return;
        }

        if (_fireAlarm)
        {
            LastEvent = "堆垛机处于火警状态，已拒绝新动作指令";
            return;
        }

        SrmForkState? target = null;
        if (command.CommandType == _semantics.GetC)
        {
            target = SrmForkState.PickLocating;
        }
        else if (command.CommandType == _semantics.PutC)
        {
            target = SrmForkState.PutLocating;
        }
        else if (command.CommandType == _semantics.Stock)
        {
            target = SrmForkState.StockLocating;
        }
        else if (command.CommandType == _semantics.PosGet)
        {
            target = SrmForkState.MoveLocating;
        }

        if (target is null)
        {
            LastEvent = $"未识别的指令类型 {command.CommandType}，已忽略";
            return;
        }

        StartForkAction(command.ResolveForkNo(), target.Value, command);
    }

    private bool Accepts(SrmForkState state, int commandType)
    {
        if (commandType == _semantics.GetC || commandType == _semantics.Stock || commandType == _semantics.PosGet)
        {
            return state == SrmForkState.Idle;
        }

        if (commandType == _semantics.PutC)
        {
            return state == SrmForkState.PickDone;
        }

        return false;
    }

    private void StartForkAction(int forkNo, SrmForkState target, in SrmRuntimeCommand command)
    {
        int startedForks = 0;

        foreach (SrmFork fork in SelectForks(forkNo))
        {
            if (!Accepts(fork.State, command.CommandType))
            {
                LastEvent = $"货叉{fork.ForkNo} 当前为{fork.State.ToChineseText()}，"
                    + $"指令 {command.CommandType} 不被接受，已忽略";
                continue;
            }

            fork.State = target;
            fork.TaskCode = ResolveTaskCode(fork, command);
            fork.GoodsType = fork.ForkNo == 1 ? command.Fork1GoodsType : command.Fork2GoodsType;
            fork.Face = fork.ForkNo == 1 ? command.Face1 : command.Face2;
            fork.Target = SrmPoint.FromCommand(command);
            fork.ElapsedMs = 0;
            fork.JitterMs = NextJitter();
            fork.RequiredMs = RequiredMsFor(target, fork.JitterMs);
            fork.ActionId = Guid.NewGuid();
            fork.RetryElapsedMs = 200;

            startedForks |= fork.ForkNo;
            LastEvent = $"货叉{fork.ForkNo} {target.ToChineseText()}，任务号 {(string.IsNullOrEmpty(fork.TaskCode) ? "0" : fork.TaskCode)}";
        }

        if (startedForks != 0)
        {
            _activeFork = startedForks;
        }
    }

    private static string ResolveTaskCode(SrmFork fork, in SrmRuntimeCommand command)
    {
        string own = fork.ForkNo == 1 ? command.Fork1TaskNum : command.Fork2TaskNum;
        if (SrmRuntimeCommand.HasTask(own))
        {
            return own;
        }

        if (SrmRuntimeCommand.HasTask(command.Fork1TaskNum))
        {
            return command.Fork1TaskNum;
        }

        return SrmRuntimeCommand.HasTask(command.Fork2TaskNum) ? command.Fork2TaskNum : string.Empty;
    }

    private void ClearForks(in SrmRuntimeCommand command)
    {
        // NTI 的 WCS 自动收尾将两个任务号都置零，货叉号沿用默认值 1。
        bool clearAll = _runtime.ProtocolDefinition.IsBuiltIn
            && command.ForkNo == 1
            && !SrmRuntimeCommand.HasTask(command.Fork1TaskNum)
            && !SrmRuntimeCommand.HasTask(command.Fork2TaskNum);
        int forkNo = clearAll ? 0 : command.ResolveForkNo();

        foreach (SrmFork fork in SelectForks(forkNo))
        {
            ReleaseHandoff(fork);
            fork.Reset();
        }

        if (forkNo is 0 or 3 || (_activeFork & forkNo) != 0)
        {
            _activeFork = _forks.FirstOrDefault(f => f.State != SrmForkState.Idle)?.ForkNo ?? 0;
        }

        LastEvent = forkNo switch
        {
            0 or 3 => "清除指令：两个货叉归零",
            _ => $"清除指令：货叉{forkNo} 归零",
        };
    }

    private IEnumerable<SrmFork> SelectForks(int forkNo)
        => forkNo is 0 or 3 ? _forks : _forks.Where(fork => fork.ForkNo == forkNo);

    // ---- 动作推进 ----

    private void AdvanceForks(double deltaMs)
    {
        foreach (SrmFork fork in _forks)
        {
            if (!fork.State.IsInMotion())
            {
                continue;
            }

            fork.ElapsedMs += deltaMs;
            fork.RetryElapsedMs += deltaMs;
            if (fork.ElapsedMs >= RequiredMsFor(fork.State, fork.JitterMs))
            {
                if (TryCompleteHandoff(fork)) { CompleteFork(fork); }
            }
        }
    }

    private void ReleaseHandoff(SrmFork fork)
    {
        if (fork.Handoff is not null) { _interactionGateway?.Release(fork.Handoff); }
        fork.Handoff = null;
    }

    private void CancelWaitingHandoffs()
    {
        foreach (SrmFork fork in _forks)
        {
            if (fork.Handoff?.Result.Status == HandoffStatus.Waiting)
            {
                _interactionGateway?.Release(fork.Handoff);
            }
        }
    }

    private bool TryCompleteHandoff(SrmFork fork)
    {
        // 解析后的动作点为 1 时是货架，大于 1 才对应输送机站台；0 保留独立动作行为。
        if (!_options.Interaction.Enabled || fork.Target.ActionPoint <= 1
            || fork.State is not (SrmForkState.PickLocating or SrmForkState.PutLocating)) { return true; }
        if (_manual || _faulted || _fireAlarm)
        {
            LastEvent = $"货叉{fork.ForkNo} 等待交接：堆垛机处于手动、故障或火警状态";
            return false;
        }
        List<string> allowed = fork.State == SrmForkState.PickLocating ? _options.PickStations : _options.PutStations;
        string[] stations = _options.StationPoints.Where(p => p.Value == fork.Target.ActionPoint && allowed.Contains(p.Key))
            .Select(p => p.Key).ToArray();
        if (stations.Length != 1 || _interactionGateway is null)
        {
            LastEvent = $"货叉{fork.ForkNo} 等待交接："
                + (stations.Length != 1 ? $"动作点 {fork.Target.ActionPoint} 的站台映射缺失或不唯一" : "未连接交互协调器");
            return false;
        }
        if (fork.Handoff?.Result.Status == HandoffStatus.Cancelled) { ReleaseHandoff(fork); }
        fork.Handoff ??= _interactionGateway.Request(new(fork.ActionId, DeviceId, fork.ForkNo, stations[0],
            fork.State == SrmForkState.PickLocating ? HandoffOperation.Pick : HandoffOperation.Put));
        if (fork.Handoff.Result.Status == HandoffStatus.Completed)
        {
            ReleaseHandoff(fork);
            return true;
        }
        if (fork.RetryElapsedMs >= 200)
        {
            fork.RetryElapsedMs = 0;
            _interactionGateway.Retry(fork.Handoff);
        }
        LastEvent = $"货叉{fork.ForkNo} 等待站台 {stations[0]} 交接：{fork.Handoff.Result.Reason}";
        return false;
    }

    private void CompleteFork(SrmFork fork)
    {
        fork.State = fork.State switch
        {
            SrmForkState.PickLocating => SrmForkState.PickDone,
            SrmForkState.PutLocating => SrmForkState.PutDone,
            SrmForkState.MoveLocating => SrmForkState.MoveDone,
            SrmForkState.StockLocating => SrmForkState.StockDone,
            _ => fork.State,
        };

        switch (fork.State)
        {
            case SrmForkState.PickDone:
                fork.Loaded = true;
                break;
            case SrmForkState.PutDone:
                fork.Loaded = false;
                break;
        }

        _position = fork.Target;
        LastEvent = $"货叉{fork.ForkNo} 动作完成（{fork.State.ToChineseText()}）";
    }

    private double RequiredMsFor(SrmForkState target, int sampledJitterMs)
    {
        int travelMs = _timing.ResolveTravelDelayMs(_options.TravelDelayMs);
        int actionMs = _timing.ResolveActionDelayMs(_options.ActionDelayMs);
        long baseMs = target == SrmForkState.MoveLocating
            ? travelMs
            : (long)travelMs + actionMs;

        int jitterLimit = _timing.ResolveJitterMs(_options.JitterMs);
        int jitter = jitterLimit <= 0 ? 0 : Math.Clamp(sampledJitterMs, -jitterLimit, jitterLimit);
        return Math.Max(0L, baseMs + jitter);
    }

    private int NextJitter()
    {
        int jitterMs = Math.Clamp(_timing.ResolveJitterMs(_options.JitterMs), 0, SimulationTimingController.MaxDelayMs);
        return jitterMs <= 0 ? 0 : _random.Next(-jitterMs, jitterMs + 1);
    }

    // ---- 状态上报 ----

    /// <summary>
    /// 作业报告与当前动作货叉对应；双叉指令等两叉均完成后才报告完成。
    /// </summary>
    private int ResolveFunctionReport()
    {
        SrmFork? active = _activeFork == 3
            ? Array.Find(_forks, static fork => fork.State.IsInMotion())
            : Array.Find(_forks, fork => fork.ForkNo == _activeFork && fork.State != SrmForkState.Idle);
        if (active is not null)
        {
            return active.State.ToFunctionReport(_semantics);
        }

        foreach (SrmFork fork in _forks)
        {
            if (fork.State != SrmForkState.Idle)
            {
                return fork.State.ToFunctionReport(_semantics);
            }
        }

        return _semantics.Idle;
    }

    private int BuildFunctionMode()
    {
        if (_faulted)
        {
            return _semantics.ModeFault;
        }

        return _manual ? _semantics.ModeManual : _semantics.ModeStandby;
    }

    private int BuildForkStatus()
    {
        int status = 0;

        foreach (SrmFork fork in _forks)
        {
            if (!fork.Loaded)
            {
                continue;
            }

            status |= fork.ForkNo == 1 ? _semantics.Fork1LoadedMask : _semantics.Fork2LoadedMask;
        }

        return status;
    }

    private void Publish()
    {
        SrmRuntimeStatus values = BuildStatusValues();

        if (_hasWritten && values == _lastWritten && _lastPublishedEvent == LastEvent)
        {
            return;
        }

        if (!_hasWritten || values != _lastWritten) { _runtime.WriteStatus(values); }
        _lastWritten = values;
        _hasWritten = true;
        _lastPublishedEvent = LastEvent;

        StateChanged?.Invoke(this, Snapshot());
    }

    private SrmRuntimeStatus BuildStatusValues()
    {
        SrmFork? fork1 = Array.Find(_forks, static fork => fork.ForkNo == 1);
        SrmFork? fork2 = Array.Find(_forks, static fork => fork.ForkNo == 2);
        bool auto = !_manual && !_faulted;

        return new SrmRuntimeStatus(
            Fork1TaskNum: fork1?.TaskCode ?? string.Empty,
            Fork2TaskNum: fork2?.TaskCode ?? string.Empty,
            FunctionReport: ResolveFunctionReport(),
            FunctionMode: BuildFunctionMode(),
            ForkStatus: BuildForkStatus(),
            ActiveFork: _activeFork,
            ActionPoint: _position.ActionPoint,
            Aisle: _position.Aisle,
            Row: _position.Row,
            Column: _position.Column,
            Cell: _position.Cell,
            Level: _position.Level,
            Depth: _position.Depth,
            PhotoSensor: fork1?.Loaded == true || fork2?.Loaded == true ? 1 : 0,
            Face1: fork1?.Face ?? 0,
            Face2: fork2?.Face ?? 0,
            FireAlarm: _fireAlarm ? 1 : 0,
            Auto: auto,
            Manual: _manual && !_faulted,
            Ready: auto,
            Fault: _faulted,
            Fork1Loaded: fork1?.Loaded ?? false,
            Fork2Loaded: fork2?.Loaded ?? false);
    }
}

/// <summary>单个货叉的运行时状态。</summary>
internal sealed class SrmFork(byte forkNo)
{
    public Guid ActionId { get; set; }
    public HandoffTicket? Handoff { get; set; }
    public double RetryElapsedMs { get; set; }
    public byte ForkNo { get; } = forkNo;

    public SrmForkState State { get; set; } = SrmForkState.Idle;

    public string TaskCode { get; set; } = string.Empty;

    public int GoodsType { get; set; }

    public int Face { get; set; }

    public bool Loaded { get; set; }

    public SrmPoint Target { get; set; }

    public double ElapsedMs { get; set; }

    public int JitterMs { get; set; }

    public double RequiredMs { get; set; }

    public void Reset()
    {
        State = SrmForkState.Idle;
        TaskCode = string.Empty;
        GoodsType = 0;
        Face = 0;
        Loaded = false;
        ElapsedMs = 0;
        JitterMs = 0;
        RequiredMs = 0;
    }
}
