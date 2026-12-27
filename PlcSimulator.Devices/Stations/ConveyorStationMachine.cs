using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Faults;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Core.Interactions;
using PlcSimulator.Core.Timing;
using PlcSimulator.Devices.Topology;

namespace PlcSimulator.Devices.Stations;

/// <summary>
/// 输送线站台的状态机，模拟货物在站台之间的流转。
/// 所有字段位置、数据类型与状态位/枚举极性均由 <see cref="ProtocolDefinition"/> 驱动。
/// </summary>
public sealed class ConveyorStationMachine
{
    private readonly StationRuntime _station;
    private readonly SimulationConfig _simulation;
    private readonly ConveyorSemanticsConfig _semantics;
    private readonly Random _random;
    private readonly string? _handshakeField;
    private readonly IFaultInjector _faultInjector;
    private readonly Func<string, ConveyorStationMachine?>? _stationLookup;
    private readonly StationTopology? _topology;
    private readonly SimulationTimingController _timing;

    private StationState _state;
    private TimeSpan _stateElapsed;
    private int _actionDelayMs;
    private int _actionJitterMs;
    private int _clearWaitMs;
    private string _activeTaskCode = string.Empty;
    private string _acceptedTargetNo = string.Empty;
    private long _tickCount;

    /// <summary>货物来自上游站台：本站只负责把它继续往下传，不置心跳。</summary>
    private bool _autoForward;

    /// <summary>
    /// 手动/自动。手动时本站冻结：上游的托盘进不来、站上的托盘也不动，用来人为制造堵塞。
    /// 初值取自配置的 <c>simulation.initial.auto</c>。
    /// </summary>
    private bool _manual;

    /// <summary>手动冻结的累计时长，推进判定时要扣掉，否则解冻瞬间就会跳完剩下的动作。</summary>
    private long _frozenMs;

    /// <summary>
    /// 本次任务结束后货物仍留在本站（任务目标即本站）。清零后站上还留着这票货，
    /// 标志保持为真——此时它表示「站上是别人送来的、等 WCS 处置的货」。
    /// </summary>
    private bool _cargoStays;
    private bool _heartbeatSuppressed;
    private bool _awaitingSrmDispatch;
    private string _srmIncomingTask = string.Empty;
    private string _srmIncomingTarget = string.Empty;

    /// <summary>只能在本站引擎线程执行，不自动转发交接货物。</summary>
    public HandoffResult TryHandoff(DeviceHandoffRequest request)
    {
        if (_manual || _state == StationState.Fault || _simulation.Initial.Fault)
        {
            return HandoffResult.Wait("站台手动或故障");
        }
        if (request.Operation == HandoffOperation.Pick)
        {
            if (_state != StationState.Loaded) { return HandoffResult.Wait("取货站台尚未有货待命"); }
            SetLoaded(false);
            RaiseChanged($"堆垛机 {request.DeviceId} 货叉{request.ForkNo} 取货交接完成，站台已清空");
        }
        else
        {
            if (_state != StationState.Idle) { return HandoffResult.Wait("放货站台被占用或正在作业"); }
            const string handoffTask = "1000";
            if (_semantics.TaskNumField is not string taskFieldName
                || !_station.Device.ProtocolDefinition.TryGetField("read", taskFieldName, out ProtocolFieldConfig taskField)
                || (taskField.DataType == FieldKind.Ascii && taskField.EffectiveSizeInBytes < handoffTask.Length)
                || !_station.TryWriteOutgoingCode(taskFieldName, handoffTask))
            {
                return HandoffResult.Wait("站台读取区任务号字段无法写入 1000");
            }

            ClearCargo();
            _autoForward = false;
            _cargoStays = true;
            _activeTaskCode = handoffTask;
            WriteHandshake(0);
            _clearWaitMs = 0;
            _srmIncomingTask = NormalizeCode(_station.ReadIncomingCode(_semantics.TaskNumField));
            _srmIncomingTarget = NormalizeCode(_station.ReadIncomingCode(_semantics.ToField));
            _awaitingSrmDispatch = true;
            Transition(StationState.Loaded, $"堆垛机 {request.DeviceId} 货叉{request.ForkNo} 放货交接完成，任务号 1000，等待 WCS");
        }
        return HandoffResult.Done;
    }

    // 在途货物的内容，进入 Transferring 时记录，送达时写入目标站台
    private string _cargoTaskCode = string.Empty;
    private long _cargoGoodsType;
    private string _cargoBarcode = string.Empty;
    private string _cargoFromStationNo = string.Empty;

    /// <summary>本次投送的**实际下一站**（有拓扑时是相邻站台，否则等于最终目标）。</summary>
    private string _cargoTargetStationNo = string.Empty;

    /// <summary>任务里的**最终目标站台**，随货一路往下传，供后续站台继续寻路。</summary>
    private string _cargoFinalTargetNo = string.Empty;

    public ConveyorStationMachine(
        StationRuntime station,
        int? randomSeed = null,
        IFaultInjector? faultInjector = null,
        Func<string, ConveyorStationMachine?>? stationLookup = null,
        StationTopology? topology = null,
        SimulationTimingController? timing = null)
    {
        _station = station;
        _simulation = station.Simulation;
        _semantics = station.Device.ProtocolDefinition.ConveyorSemantics ?? new ConveyorSemanticsConfig();
        _random = randomSeed is int seed ? new Random(seed) : new Random();
        _faultInjector = faultInjector ?? PassThroughFaultInjector.Instance;
        _stationLookup = stationLookup;
        _topology = topology;
        _timing = timing ?? new SimulationTimingController();

        _handshakeField = StationInitializer.ResolveHandshakeFieldName(station.Device.ProtocolDefinition);
        _manual = !_simulation.Initial.Auto;
        _state = _simulation.Initial.Loaded ? StationState.Loaded : StationState.Idle;
        _actionDelayMs = _timing.ResolveActionDelayMs(_simulation.ActionDelayMs);
        LastEvent = "初始化";
    }

    public event EventHandler<StationSnapshot>? StateChanged;

    /// <summary>等待 WCS 清零超过 clearTimeoutMs 时触发，用于验证 WCS 是否还在轮询。</summary>
    public event EventHandler<StationSnapshot>? ClearTimedOut;

    public StationRuntime Station => _station;

    public StationState State => _state;

    public string LastEvent { get; private set; }

    /// <summary>该站台是否正在作业（有任务在处理或货物在途）。</summary>
    public bool IsBusy => StationStateRules.IsBusy(_state);

    /// <summary>本站是否处于手动。</summary>
    public bool IsManual => _manual;

    /// <summary>
    /// 本站能否再接收上游送来的托盘：站上有货（含停在站上等 WCS 处置的）、正在作业、
    /// 或处于手动时都收不下。
    /// </summary>
    public bool CanAcceptCargo => StationStateRules.CanAccept(_state, _manual);

    /// <summary>扣掉手动冻结时长后的有效停留时间（毫秒），只有它才用于推进动作。</summary>
    private double EffectiveElapsedMs => _stateElapsed.TotalMilliseconds - _frozenMs;

    private int HandshakeSetValue => _simulation.Heartbeat.HasExplicitSetValue
        ? _simulation.Heartbeat.SetValue
        : _semantics.DefaultSetValue;

    private int HandshakeClearValue => _simulation.Heartbeat.HasExplicitClearValue
        ? _simulation.Heartbeat.ClearOnValue
        : _semantics.DefaultClearValue;

    /// <summary>推进一帧。delta 由引擎按固定 tick 提供，便于确定性测试。</summary>
    public void Tick(TimeSpan delta)
    {
        _stateElapsed += delta;
        _tickCount++;

        if (_manual)
        {
            _frozenMs += (long)delta.TotalMilliseconds;

            // 「待清零」不冻结：WCS 的清零写与心跳回执属于通信，手动挡的是机械动作。
            if (_state == StationState.Done)
            {
                WaitForWcsClear(delta);
            }

            return;
        }

        switch (_state)
        {
            case StationState.Idle:
            case StationState.Loaded:
                if (_autoForward)
                {
                    TryAutoForward();
                }
                else
                {
                    TryAcceptTask();
                }

                break;

            case StationState.Executing:
                if (EffectiveElapsedMs >= CurrentActionThresholdMs())
                {
                    FinishAction();
                }

                break;

            case StationState.WaitingDownstream:
                if (TargetCanAccept())
                {
                    DepartToTarget();
                }

                break;

            case StationState.Transferring:
                TryDeliver();
                break;

            case StationState.Done:
                WaitForWcsClear(delta);
                break;

            case StationState.Fault:
            default:
                break;
        }
    }

    // ---- 手动注入（GUI 上的按钮） ----

    public void SetLoaded(bool loaded)
    {
        if (loaded && (_state is StationState.Executing
            or StationState.WaitingDownstream
            or StationState.Transferring
            or StationState.Done))
        {
            return;
        }

        _awaitingSrmDispatch = false;
        _heartbeatSuppressed = false;
        _autoForward = false;
        _cargoStays = false;
        ClearCargo();
        _activeTaskCode = string.Empty;
        _clearWaitMs = 0;

        if (!loaded)
        {
            _station.ClearTaskFields();
            WriteHandshake(0);
            if (_handshakeField is not null)
            {
                _station.ClearIncoming(_handshakeField);
            }

            if (UsesStationS7AckHandshake)
            {
                _station.WriteS7Command(0);
            }
        }

        Transition(loaded ? StationState.Loaded : StationState.Idle, loaded ? "手动注入：站台有货" : "手动注入：站台清空");
    }

    /// <summary>
    /// 富信息上货：按当前协议字段原子写入条码、货物类型、任务号与目标站台并置为有货待命。
    /// 当任务号与目标站台均非空时同步写入指令侧（兼容 CATL 读写不对称与 S7 分离 DB），使仿真可推进至目标站台。
    /// 某协议未配置的可选字段安全跳过，不抛出异常。
    /// </summary>
    public void InjectCargo(string? barcode, long goodsType, string? taskCode, string? toStationNo)
        => _ = TryInjectCargo(barcode, goodsType, taskCode, toStationNo, out _);

    public bool TryInjectCargo(
        string? barcode,
        long goodsType,
        string? taskCode,
        string? toStationNo,
        out string error)
    {
        error = string.Empty;

        if (_state is StationState.Executing
            or StationState.WaitingDownstream
            or StationState.Transferring
            or StationState.Done)
        {
            error = $"站台 {_station.StationNo} 正在作业中（{Snapshot().StateText}），无法注入新货物。";
            return false;
        }

        string cleanBarcode = (barcode ?? string.Empty).Trim();
        string cleanTask = NormalizeCode(taskCode);
        string cleanTo = NormalizeCode(toStationNo);

        // 先校验协议定义的任务号写入格式（如 U16 协议下非数字任务号），避免 UI 与协议读区不一致。
        bool hasReadTaskField = !string.IsNullOrWhiteSpace(_semantics.TaskNumField)
            && _station.Device.ProtocolDefinition.TryGetField("read", _semantics.TaskNumField, out _);
        bool hasReadToField = !string.IsNullOrWhiteSpace(_semantics.ToField)
            && _station.Device.ProtocolDefinition.TryGetField("read", _semantics.ToField, out _);

        _awaitingSrmDispatch = false;
        _heartbeatSuppressed = false;
        _autoForward = false;
        _cargoStays = false;
        ClearCargo();
        _activeTaskCode = string.Empty;
        _clearWaitMs = 0;

        if (!string.IsNullOrWhiteSpace(_semantics.BarcodeField))
        {
            if (cleanBarcode.Length > 0)
            {
                _station.TryWriteOutgoingText(_semantics.BarcodeField, cleanBarcode);
            }
            else
            {
                _station.ClearFieldInArea("read", _semantics.BarcodeField);
            }
        }

        if (!string.IsNullOrWhiteSpace(_semantics.GoodsTypeField))
        {
            _station.TryWriteOutgoingInt64(_semantics.GoodsTypeField, Math.Max(0, goodsType));
        }

        bool taskWritten = false;
        if (hasReadTaskField)
        {
            if (cleanTask.Length > 0)
            {
                taskWritten = _station.TryWriteOutgoingCode(_semantics.TaskNumField, cleanTask);
                if (taskWritten)
                {
                    _activeTaskCode = cleanTask;
                }
                else
                {
                    _station.ClearFieldInArea("read", _semantics.TaskNumField);
                    error = $"任务号 \"{cleanTask}\" 不符合协议字段 {_semantics.TaskNumField} 的格式要求。";
                }
            }
            else
            {
                _station.ClearFieldInArea("read", _semantics.TaskNumField);
            }
        }

        bool toWritten = false;
        if (hasReadToField)
        {
            if (cleanTo.Length > 0)
            {
                toWritten = _station.TryWriteOutgoingCode(_semantics.ToField, cleanTo);
                if (!toWritten)
                {
                    _station.ClearFieldInArea("read", _semantics.ToField);
                    if (error.Length == 0)
                    {
                        error = $"目标站台 \"{cleanTo}\" 不符合协议字段 {_semantics.ToField} 的格式要求。";
                    }
                }
            }
            else
            {
                _station.ClearFieldInArea("read", _semantics.ToField);
            }
        }

        if (!string.IsNullOrWhiteSpace(_semantics.FromField))
        {
            _station.TryWriteOutgoingCode(_semantics.FromField, _station.StationNo);
        }

        bool dispatchRequested = cleanTask.Length > 0 && cleanTo.Length > 0
            && (!hasReadTaskField || taskWritten)
            && (!hasReadToField || toWritten);

        List<string> details = [];
        if (cleanBarcode.Length > 0) details.Add($"条码={cleanBarcode}");
        if (goodsType > 0) details.Add($"货型={goodsType}");
        if (!string.IsNullOrEmpty(_activeTaskCode)) details.Add($"任务={_activeTaskCode}");
        if (cleanTo.Length > 0 && (!hasReadToField || toWritten)) details.Add($"目标={cleanTo}");

        string reason = details.Count > 0
            ? $"手动上货：{string.Join("，", details)}"
            : "手动上货：站台有货";

        Transition(StationState.Loaded, reason);

        // 在 Transition（含 UpdateStatusBits）之后写入指令侧（write 区），避免读写不对称且共享空间的协议
        // （如 CATL 中 read.fault@5 与 write.to@4..5 重叠）被状态位刷新覆写目标站台字节。
        if (dispatchRequested)
        {
            if (!string.IsNullOrWhiteSpace(_semantics.TaskNumField))
            {
                bool writeTaskOk = _station.TryWriteIncomingCode(_semantics.TaskNumField, cleanTask);
                if (!writeTaskOk && !hasReadTaskField)
                {
                    error = $"任务号 \"{cleanTask}\" 无法写入指令侧字段 {_semantics.TaskNumField}。";
                }
            }

            if (!string.IsNullOrWhiteSpace(_semantics.ToField))
            {
                _station.TryWriteIncomingCode(_semantics.ToField, cleanTo);
            }

            if (!string.IsNullOrWhiteSpace(_semantics.FromField))
            {
                _station.TryWriteIncomingCode(_semantics.FromField, _station.StationNo);
            }

            if (!string.IsNullOrWhiteSpace(_semantics.GoodsTypeField))
            {
                _station.TryWriteIncomingInt64(_semantics.GoodsTypeField, Math.Max(0, goodsType));
            }

            if (!string.IsNullOrWhiteSpace(_semantics.BarcodeField) && cleanBarcode.Length > 0)
            {
                _station.TryWriteIncomingText(_semantics.BarcodeField, cleanBarcode);
            }

            if (UsesStationS7AckHandshake)
            {
                _station.WriteS7Command(1);
            }
        }
        else if (!ReferenceEquals(_station.Device.WriteSpace, _station.Device.Space)
            || HasAsymmetricWriteFields())
        {
            _station.ClearFieldInArea("write", _semantics.TaskNumField);
            if (!ReferenceEquals(_station.Device.WriteSpace, _station.Device.Space))
            {
                _station.ClearFieldInArea("write", _semantics.ToField);
            }

            if (UsesStationS7AckHandshake)
            {
                _station.WriteS7Command(0);
            }
        }

        return error.Length == 0;
    }

    private bool HasAsymmetricWriteFields()
    {
        if (!string.IsNullOrWhiteSpace(_semantics.TaskNumField)
            && _station.Device.ProtocolDefinition.TryGetField("read", _semantics.TaskNumField, out ProtocolFieldConfig rTask)
            && _station.Device.ProtocolDefinition.TryGetField("write", _semantics.TaskNumField, out ProtocolFieldConfig wTask)
            && rTask.ByteOffset != wTask.ByteOffset)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(_semantics.ToField)
            && _station.Device.ProtocolDefinition.TryGetField("read", _semantics.ToField, out ProtocolFieldConfig rTo)
            && _station.Device.ProtocolDefinition.TryGetField("write", _semantics.ToField, out ProtocolFieldConfig wTo)
            && rTo.ByteOffset != wTo.ByteOffset)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// 检测协议中 write.to 是否与 read 状态位（loaded/auto/fault）在同一内存区发生字节重叠
    /// （如 CATL 的 write.to@4..5 与 read.fault@5）。重叠时 Transition(Executing) 的 UpdateStatusBits
    /// 会覆写 write.to 的低字节，因此 FinishAction 须沿用受理瞬间捕获的 _acceptedTargetNo。
    /// </summary>
    private bool HasStatusOverlappingWriteTo()
    {
        if (!ReferenceEquals(_station.Device.WriteSpace, _station.Device.Space)
            || string.IsNullOrWhiteSpace(_semantics.ToField)
            || !_station.Device.ProtocolDefinition.TryGetField("write", _semantics.ToField, out ProtocolFieldConfig wTo))
        {
            return false;
        }

        HashSet<int> writeOffsets = [.. wTo.ResolvePhysicalByteOffsets()];
        if (writeOffsets.Count == 0)
        {
            return false;
        }

        string?[] statusFields = [_semantics.LoadedField, _semantics.AutoField, _semantics.FaultField];
        foreach (string? statusName in statusFields)
        {
            if (string.IsNullOrWhiteSpace(statusName)
                || !_station.Device.ProtocolDefinition.TryGetField("read", statusName, out ProtocolFieldConfig rStatus))
            {
                continue;
            }

            foreach (int offset in rStatus.ResolvePhysicalByteOffsets())
            {
                if (writeOffsets.Contains(offset))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>WCS 写零任务号后，由引擎线程清除本站任务和在途货物，保留手/自动设置。</summary>
    public void ClearFromWcs()
    {
        SetLoaded(false);
        RaiseChanged("WCS 清空站台：任务与在途货物已取消");
    }

    public void SetManual(bool manual)
    {
        if (_manual == manual)
        {
            return;
        }

        _manual = manual;
        UpdateStatusBits();
        RaiseChanged(manual ? "打为手动：本站冻结，托盘不进也不动" : "恢复自动：本站继续运行");
    }

    public void InjectBarcode(string barcode)
    {
        _station.TryWriteOutgoingText(_semantics.BarcodeField, barcode);
        RaiseChanged("手动注入条码");
    }

    public void MarkFaulted(string reason) => Transition(StationState.Fault, reason);

    /// <summary>把站台复位成配置初值（含手/自动，手动状态不会保留）。</summary>
    public void Reset()
    {
        _awaitingSrmDispatch = false;
        _heartbeatSuppressed = false;
        StationInitializer.Apply(_station.Device, _station);
        _activeTaskCode = string.Empty;
        _acceptedTargetNo = string.Empty;
        _clearWaitMs = 0;
        _autoForward = false;
        _cargoStays = false;
        _manual = !_simulation.Initial.Auto;
        ClearCargo();
        Transition(_simulation.Initial.Loaded ? StationState.Loaded : StationState.Idle, "复位");
    }

    public void ReceiveCargo(
        ushort taskNum,
        string barcode,
        ushort goodsType,
        string fromStationNo,
        string toStationNo)
        => ReceiveCargo(taskNum == 0 ? string.Empty : taskNum.ToString(), barcode, goodsType, fromStationNo, toStationNo);

    public void ReceiveCargo(
        string taskCode,
        string barcode,
        long goodsType,
        string fromStationNo,
        string toStationNo)
    {
        _awaitingSrmDispatch = false;
        _heartbeatSuppressed = false;
        _station.AcceptCargo(taskCode, barcode, goodsType, fromStationNo, toStationNo);

        _cargoTaskCode = NormalizeCode(taskCode);
        _cargoGoodsType = goodsType;
        _cargoBarcode = barcode;
        _cargoFinalTargetNo = NormalizeCode(toStationNo);

        _activeTaskCode = _cargoTaskCode;
        _autoForward = true;
        _cargoStays = false;

        string taskLabel = string.IsNullOrEmpty(_cargoTaskCode) ? "0" : _cargoTaskCode;
        Transition(StationState.Loaded, $"收到来自 {fromStationNo} 的货物（任务号 {taskLabel}，目标 {toStationNo}）");
    }

    public StationSnapshot Snapshot()
    {
        ushort legacyTaskNum = ushort.TryParse(_activeTaskCode, out ushort num) ? num : (ushort)0;
        return new(
            _station.Device.Config.Id,
            _station.StationNo,
            _station.Name,
            _state,
            LastEvent,
            legacyTaskNum,
            _station.ReadOutgoingText(_semantics.BarcodeField),
            _state is StationState.Loaded
                or StationState.Executing
                or StationState.WaitingDownstream
                or StationState.Transferring
                or StationState.Done,
            !_manual,
            _state == StationState.Fault,
            _stateElapsed,
            _tickCount,
            _manual,
            _activeTaskCode);
    }

    private bool UsesStationS7AckHandshake
        => _station.Config.S7 is not null
            && _station.Device.Config.S7Conveyor is null
            && string.Equals(_handshakeField, "ack", StringComparison.OrdinalIgnoreCase);

    private void TryAcceptTask()
    {
        string taskCode = NormalizeCode(_station.ReadIncomingCode(_semantics.TaskNumField));
        if (UsesStationS7AckHandshake && _station.ReadS7Command() != 1)
        {
            return;
        }

        if (IsEmptyTask(taskCode))
        {
            return;
        }

        string incomingTo = NormalizeCode(_station.ReadIncomingCode(_semantics.ToField));
        if (_awaitingSrmDispatch)
        {
            if (incomingTo.Length == 0 || incomingTo == _station.StationNo
                || _stationLookup?.Invoke(incomingTo) == this
                || (taskCode == _srmIncomingTask && incomingTo == _srmIncomingTarget))
            {
                return;
            }

            _awaitingSrmDispatch = false;
        }

        if (_cargoStays
            && string.Equals(taskCode, _cargoTaskCode, StringComparison.Ordinal)
            && (string.Equals(_cargoFinalTargetNo, incomingTo, StringComparison.Ordinal)
                || IsStaticStatusOverlapTarget(incomingTo)))
        {
            return;
        }

        // CATL 等 write.to 与 read.fault 字节重叠协议：终点留盘后 read.fault 常态值 1 会让 write.to 读出 "1"，
        // 严禁把未下发的静态状态字当成新目标触发幽灵二次执行。
        if (_cargoStays && IsStaticStatusOverlapTarget(incomingTo) && _stationLookup?.Invoke(incomingTo) is null)
        {
            return;
        }

        _activeTaskCode = taskCode;
        _acceptedTargetNo = incomingTo;
        _actionJitterMs = NextJitter();
        _actionDelayMs = CurrentActionThresholdMs();
        _clearWaitMs = 0;
        _cargoStays = false;

        Transition(StationState.Executing, $"收到任务号 {taskCode}，动作中（{_actionDelayMs} ms）");
    }

    private void TryAutoForward()
    {
        string destination = ResolveDestination(_cargoFinalTargetNo);

        if (destination == _station.StationNo)
        {
            _autoForward = false;
            _cargoStays = true;
            RaiseChanged($"货物已到达目标站台 {destination}，留在此处等待 WCS");
            return;
        }

        _activeTaskCode = NormalizeCode(_station.ReadIncomingCode(_semantics.TaskNumField));
        if (IsEmptyTask(_activeTaskCode))
        {
            _activeTaskCode = _cargoTaskCode;
        }

        _actionJitterMs = NextJitter();
        _actionDelayMs = CurrentActionThresholdMs();
        _cargoStays = false;

        Transition(StationState.Executing, $"中转货物，继续送往站台 {destination}（动作中）");
    }

    private void FinishAction()
    {
        if (!_autoForward)
        {
            _cargoTaskCode = _activeTaskCode;
            _cargoGoodsType = _station.ReadIncomingInt64(_semantics.GoodsTypeField);
            _cargoBarcode = _station.ReadOutgoingText(_semantics.BarcodeField);
            _cargoFinalTargetNo = HasStatusOverlappingWriteTo() && !string.IsNullOrEmpty(_acceptedTargetNo)
                ? _acceptedTargetNo
                : NormalizeCode(_station.ReadIncomingCode(_semantics.ToField));
        }

        _cargoFromStationNo = _station.StationNo;
        _cargoTargetStationNo = ResolveDestination(_cargoFinalTargetNo);

        if (_cargoTargetStationNo == _station.StationNo)
        {
            _cargoStays = true;
            CompleteWithoutDelivery($"目标即本站 {_cargoTargetStationNo}，货物留在本站");
            return;
        }

        if (!HasTarget())
        {
            _cargoStays = true;
            _autoForward = false;

            Transition(StationState.Loaded, $"目标站台 {_cargoTargetStationNo} 不在仿真范围，托盘留在本站等待");
            return;
        }

        if (!TargetCanAccept())
        {
            _cargoStays = false;
            Transition(StationState.WaitingDownstream, BlockedReason());
            return;
        }

        DepartToTarget();
    }

    private bool TargetCanAccept()
    {
        if (_stationLookup?.Invoke(_cargoTargetStationNo) is not ConveyorStationMachine target
            || !target.CanAcceptCargo)
        {
            return false;
        }

        return target.CanPassThrough(_cargoFinalTargetNo);
    }

    private bool CanPassThrough(string finalTarget)
    {
        if (!IsLifter)
        {
            return true;
        }

        string next = ResolveDestination(finalTarget);
        if (next == _station.StationNo)
        {
            return true;
        }

        return _stationLookup?.Invoke(next)?.CanAcceptCargo ?? true;
    }

    private bool IsLifter
        => string.Equals(_station.Config.Remark, "提升机", StringComparison.Ordinal);

    private string BlockedReason()
    {
        ConveyorStationMachine? target = _stationLookup?.Invoke(_cargoTargetStationNo);

        if (target?.IsManual == true)
        {
            return $"下游站台 {_cargoTargetStationNo} 处于手动，托盘留在本站等待";
        }

        string state = target is null ? "不可用" : target.Snapshot().StateText;
        return $"下游站台 {_cargoTargetStationNo} 收不下（{state}），托盘留在本站等待";
    }

    private void DepartToTarget()
    {
        _station.ClearTaskFields();
        Transition(StationState.Transferring, $"货物已离开本站，前往站台 {_cargoTargetStationNo}（在途）");
    }

    private string ResolveDestination(string finalTarget)
    {
        if (_topology is not null
            && _topology.TryGetNextHop(_station.StationNo, finalTarget, out string nextHop))
        {
            return nextHop;
        }

        return finalTarget;
    }

    private void TryDeliver()
    {
        ConveyorStationMachine target = _stationLookup!(_cargoTargetStationNo)!;
        int transferDelayMs = _timing.ResolveTransferDelayMs(_simulation.TransferDelayMs);

        if (EffectiveElapsedMs < transferDelayMs)
        {
            return;
        }

        if (!target.CanAcceptCargo)
        {
            string reason = target.IsManual
                ? $"目标站台 {_cargoTargetStationNo} 处于手动，货物在线上等待（堵塞）"
                : $"目标站台 {_cargoTargetStationNo} 收不下，货物在线上等待（堵塞）";

            if (!string.Equals(LastEvent, reason, StringComparison.Ordinal))
            {
                RaiseChanged(reason);
            }

            return;
        }

        target.ReceiveCargo(
            _cargoTaskCode, _cargoBarcode, _cargoGoodsType, _cargoFromStationNo, _cargoFinalTargetNo);

        CompleteWithoutDelivery($"货物已送达站台 {_cargoTargetStationNo}");
    }

    private void CompleteWithoutDelivery(string reason)
    {
        _activeTaskCode = string.Empty;

        bool relayed = _autoForward;
        _autoForward = false;
        ClearCargo();

        if (relayed)
        {
            Transition(StationState.Idle, $"{reason}（中转，无需握手）");
            return;
        }

        if (_handshakeField is null)
        {
            Transition(_cargoStays ? StationState.Loaded : StationState.Idle, $"{reason}（无握手字段，直接复位）");
            return;
        }

        if (_faultInjector.SuppressHeartbeat(_station.Device.Config.Id, _station.StationNo))
        {
            _heartbeatSuppressed = true;
            WriteHandshake(0);
            Transition(StationState.Done, $"{reason}；心跳被故障注入抑制");
            return;
        }

        _heartbeatSuppressed = false;
        long setValue = HandshakeSetValue;
        WriteHandshake(setValue);
        Transition(StationState.Done, $"{reason}；心跳已置 {setValue}，等待 WCS 清零");
    }

    private bool HasTarget()
        => _stationLookup is not null
            && !string.IsNullOrWhiteSpace(_cargoTargetStationNo)
            && _cargoTargetStationNo != "0"
            && _cargoTargetStationNo != _station.StationNo
            && _stationLookup(_cargoTargetStationNo) is not null;

    private void ClearCargo()
    {
        _cargoGoodsType = 0;
        _cargoBarcode = string.Empty;
        _cargoFromStationNo = string.Empty;
        _cargoTargetStationNo = string.Empty;

        if (_cargoStays)
        {
            return;
        }

        _cargoTaskCode = string.Empty;
        _cargoFinalTargetNo = string.Empty;
    }

    private void WaitForWcsClear(TimeSpan delta)
    {
        // 心跳被故障注入抑制时，协议中初始清零值（如 CATL 的 0）不是 WCS 写入的应答，
        // 必须停留在 Done 态直到超时或人工复位。
        if (!_heartbeatSuppressed)
        {
            long heartbeat = ReadHandshake();

            if (heartbeat == (UsesStationS7AckHandshake ? 0 : HandshakeClearValue))
            {
                WriteHandshake(0);
                _clearWaitMs = 0;

                if (_cargoStays)
                {
                    Transition(StationState.Loaded, "WCS 已清零，货物留在本站");
                }
                else
                {
                    Transition(StationState.Idle, "WCS 已清零，站台复位");
                }

                return;
            }
        }

        _clearWaitMs += (int)delta.TotalMilliseconds;
        if (_simulation.ClearTimeoutMs > 0 && _clearWaitMs >= _simulation.ClearTimeoutMs)
        {
            _clearWaitMs = 0;
            RaiseChanged("等待 WCS 清零超时");
            ClearTimedOut?.Invoke(this, Snapshot());
        }
    }

    private void WriteHandshake(long value)
    {
        if (_handshakeField is not null)
        {
            _station.TryWriteOutgoingInt64(_handshakeField, value);

            // 设备级分离 DB / 独立写偏移模式下同步写区握手位（站台级 S7 ack 使用独立命令字，不触碰写区），
            // 确保 WaitForWcsClear 读取写区时与刚置位的握手值一致，直到外部 WCS 真正写清零值。
            if (!UsesStationS7AckHandshake
                && (!ReferenceEquals(_station.Device.WriteSpace, _station.Device.Space)
                    || _station.WriteByteOffset != _station.ByteOffset))
            {
                _station.TryWriteInt64("write", _handshakeField, value, allowFallback: true);
            }
        }
    }

    private long ReadHandshake()
    {
        if (UsesStationS7AckHandshake)
        {
            return _station.ReadS7Command();
        }

        return _handshakeField is not null && _station.TryReadInt64("write", _handshakeField, out long val, allowFallback: true)
            ? val
            : 0;
    }

    private int CurrentActionThresholdMs()
    {
        int baseMs = _timing.ResolveActionDelayMs(_simulation.ActionDelayMs);
        int jitterLimit = _timing.ResolveJitterMs(_simulation.JitterMs);
        int jitter = jitterLimit <= 0 ? 0 : Math.Clamp(_actionJitterMs, -jitterLimit, jitterLimit);
        long total = (long)baseMs + jitter;
        return (int)Math.Clamp(total, 0L, SimulationTimingController.MaxDelayMs);
    }

    private bool IsStaticStatusOverlapTarget(string incomingTo)
    {
        if (!HasStatusOverlappingWriteTo())
        {
            return false;
        }

        if (string.IsNullOrEmpty(incomingTo))
        {
            return true;
        }

        if (_station.Device.ProtocolDefinition.TryGetField("read", _semantics.FaultField ?? string.Empty, out ProtocolFieldConfig faultField))
        {
            long normalFaultVal = faultField.FalseValue ?? 0;
            if (normalFaultVal > 0 && string.Equals(incomingTo, normalFaultVal.ToString(), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private int NextJitter()
    {
        int jitterMs = Math.Clamp(_timing.ResolveJitterMs(_simulation.JitterMs), 0, SimulationTimingController.MaxDelayMs);
        return jitterMs <= 0 ? 0 : _random.Next(-jitterMs, jitterMs + 1);
    }

    private void Transition(StationState next, string reason)
    {
        _state = next;
        _stateElapsed = TimeSpan.Zero;
        _frozenMs = 0;
        UpdateStatusBits();
        RaiseChanged(reason);
    }

    private void UpdateStatusBits()
    {
        bool loaded = _state is StationState.Loaded or StationState.Executing or StationState.WaitingDownstream;
        bool fault = _state == StationState.Fault || _simulation.Initial.Fault;
        bool auto = !_manual;

        _station.WriteOutgoingFlag(_semantics.LoadedField, loaded);
        _station.WriteOutgoingFlag(_semantics.AutoField, auto);
        _station.WriteOutgoingFlag(_semantics.FaultField, fault);
    }

    private static bool IsEmptyTask(string? code)
        => string.IsNullOrWhiteSpace(code) || code == "0";

    private static string NormalizeCode(string? code)
        => string.IsNullOrWhiteSpace(code) || code == "0" ? string.Empty : code.Trim();

    private void RaiseChanged(string reason)
    {
        LastEvent = reason;
        StateChanged?.Invoke(this, Snapshot());
    }
}
