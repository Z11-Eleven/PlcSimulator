namespace PlcSimulator.Core.Timing;

/// <summary>运行时仿真时间倍率模式。</summary>
public enum SimulationTimeScaleMode
{
    Half,
    Normal,
    Double,
    Fast5x,
    Turbo,
}

/// <summary>
/// 运行时延时热覆盖（仅内存态，不写回 JSON 配置文件）。
/// 某项为 null 表示沿用配置原值。
/// </summary>
public readonly record struct SimulationDelayOverrides(
    int? ActionDelayMs = null,
    int? TransferDelayMs = null,
    int? TravelDelayMs = null,
    int? JitterMs = null)
{
    public static readonly SimulationDelayOverrides None = new();

    public bool HasAnyOverride
        => ActionDelayMs.HasValue
            || TransferDelayMs.HasValue
            || TravelDelayMs.HasValue
            || JitterMs.HasValue;

    public int ActiveOverrideCount
        => (ActionDelayMs.HasValue ? 1 : 0)
            + (TransferDelayMs.HasValue ? 1 : 0)
            + (TravelDelayMs.HasValue ? 1 : 0)
            + (JitterMs.HasValue ? 1 : 0);

    public SimulationDelayOverrides Normalize()
        => new(
            ActionDelayMs.HasValue ? Math.Clamp(ActionDelayMs.Value, 0, SimulationTimingController.MaxDelayMs) : null,
            TransferDelayMs.HasValue ? Math.Clamp(TransferDelayMs.Value, 0, SimulationTimingController.MaxDelayMs) : null,
            TravelDelayMs.HasValue ? Math.Clamp(TravelDelayMs.Value, 0, SimulationTimingController.MaxDelayMs) : null,
            JitterMs.HasValue ? Math.Clamp(JitterMs.Value, 0, SimulationTimingController.MaxDelayMs) : null);
}

/// <summary>配置中各延时参数的基准默认值摘要（供延时热调弹窗参考展示）。</summary>
public readonly record struct SimulationDelayDefaults(
    int? ActionDelayMs,
    int? TransferDelayMs,
    int? TravelDelayMs,
    int? JitterMs);

/// <summary>仿真时序控制器的只读快照。</summary>
public readonly record struct SimulationTimingSnapshot(
    SimulationTimeScaleMode ScaleMode,
    double TimeScale,
    string ScaleLabel,
    bool Paused,
    int PendingSteps,
    SimulationDelayOverrides DelayOverrides);

/// <summary>
/// 线程安全的运行时仿真时钟与延时热覆盖控制器。
/// 供 <c>SimulationEngine</c>、输送机站台状态机与堆垛机状态机共享。
/// </summary>
public sealed class SimulationTimingController
{
    /// <summary>极速模式倍率（20x），物理循环仍保持安全周期，避免 0ms 紧循环。</summary>
    public const double TurboTimeScale = 20.0;

    /// <summary>极速模式下非零延时的最小安全等效步长（ms）。</summary>
    public const int MinTurboDelayMs = 10;

    /// <summary>单段延时允许的最大安全上限（ms，与 UI 弹窗一致，防 32 位整型溢出）。</summary>
    public const int MaxDelayMs = 600_000;

    private readonly Lock _sync = new();
    private SimulationTimeScaleMode _scaleMode = SimulationTimeScaleMode.Normal;
    private bool _paused;
    private int _pendingSteps;
    private SimulationDelayOverrides _overrides = SimulationDelayOverrides.None;

    public event EventHandler<SimulationTimingSnapshot>? Changed;

    public SimulationTimeScaleMode ScaleMode
    {
        get
        {
            lock (_sync)
            {
                return _scaleMode;
            }
        }
    }

    public double TimeScale => GetScaleFactor(ScaleMode);

    public bool IsPaused
    {
        get
        {
            lock (_sync)
            {
                return _paused;
            }
        }
    }

    public SimulationDelayOverrides DelayOverrides
    {
        get
        {
            lock (_sync)
            {
                return _overrides;
            }
        }
    }

    public SimulationTimingSnapshot Snapshot()
    {
        lock (_sync)
        {
            return BuildSnapshotLocked();
        }
    }

    public void SetTimeScale(SimulationTimeScaleMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            mode = SimulationTimeScaleMode.Normal;
        }

        SimulationTimingSnapshot snapshot;
        lock (_sync)
        {
            if (_scaleMode == mode)
            {
                return;
            }

            _scaleMode = mode;
            snapshot = BuildSnapshotLocked();
        }

        Changed?.Invoke(this, snapshot);
    }

    public void SetPaused(bool paused)
    {
        SimulationTimingSnapshot snapshot;
        lock (_sync)
        {
            if (_paused == paused)
            {
                return;
            }

            _paused = paused;
            if (!paused)
            {
                _pendingSteps = 0;
            }

            snapshot = BuildSnapshotLocked();
        }

        Changed?.Invoke(this, snapshot);
    }

    /// <summary>
    /// 在暂停状态下请求推进精确步数（默认 1 步）。
    /// 未处于暂停态时返回 false，避免打乱正常连续仿真节拍。
    /// </summary>
    public bool RequestSingleStep(int steps = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(steps);

        SimulationTimingSnapshot snapshot;
        lock (_sync)
        {
            if (!_paused)
            {
                return false;
            }

            _pendingSteps = Math.Min(1000, _pendingSteps + steps);
            snapshot = BuildSnapshotLocked();
        }

        Changed?.Invoke(this, snapshot);
        return true;
    }

    /// <summary>由仿真引擎在每个物理 tick 消费一次待执行的单步推进。</summary>
    public bool TryConsumeStep()
    {
        lock (_sync)
        {
            if (_pendingSteps <= 0)
            {
                return false;
            }

            _pendingSteps--;
            return true;
        }
    }

    public void SetDelayOverrides(SimulationDelayOverrides overrides)
    {
        SimulationDelayOverrides normalized = overrides.Normalize();
        SimulationTimingSnapshot snapshot;

        lock (_sync)
        {
            if (_overrides == normalized)
            {
                return;
            }

            _overrides = normalized;
            snapshot = BuildSnapshotLocked();
        }

        Changed?.Invoke(this, snapshot);
    }

    public void ResetDelayOverrides() => SetDelayOverrides(SimulationDelayOverrides.None);

    /// <summary>复制另一份快照的状态（会话重载宿主时保留用户热调参数）。</summary>
    public void ApplySnapshot(in SimulationTimingSnapshot snapshot)
    {
        SimulationTimingSnapshot updated;
        lock (_sync)
        {
            _scaleMode = Enum.IsDefined(snapshot.ScaleMode) ? snapshot.ScaleMode : SimulationTimeScaleMode.Normal;
            _paused = snapshot.Paused;
            _pendingSteps = 0;
            _overrides = snapshot.DelayOverrides.Normalize();
            updated = BuildSnapshotLocked();
        }

        Changed?.Invoke(this, updated);
    }

    // ---- 延时解析与倍率计算 ----

    public int ResolveActionDelayMs(int configuredMs)
        => Math.Clamp(DelayOverrides.ActionDelayMs ?? configuredMs, 0, MaxDelayMs);

    public int ResolveTransferDelayMs(int configuredMs)
        => Math.Clamp(DelayOverrides.TransferDelayMs ?? configuredMs, 0, MaxDelayMs);

    public int ResolveTravelDelayMs(int configuredMs)
        => Math.Clamp(DelayOverrides.TravelDelayMs ?? configuredMs, 0, MaxDelayMs);

    public int ResolveJitterMs(int configuredMs)
        => Math.Clamp(DelayOverrides.JitterMs ?? configuredMs, 0, MaxDelayMs);

    /// <summary>计算一次物理 tick 在当前倍率下对应的虚拟仿真时间推进步长（安全保底 >= 1ms）。</summary>
    public TimeSpan ComputeEffectiveDelta(TimeSpan baseTick)
        => ComputeEffectiveDelta(baseTick, ScaleMode);

    public static TimeSpan ComputeEffectiveDelta(TimeSpan baseTick, SimulationTimeScaleMode mode)
    {
        double baseMs = Math.Max(1.0, baseTick.TotalMilliseconds);
        double scaledMs = Math.Max(1.0, baseMs * GetScaleFactor(mode));
        return TimeSpan.FromMilliseconds(scaledMs);
    }

    /// <summary>
    /// 计算给定毫秒延时在指定倍率下的等效真实物理耗时（用于 UI 展示与倍率公式校验）。
    /// 0 保持 0；极速模式下非零延时压缩至至少 <see cref="MinTurboDelayMs"/> ms，防止除零或 0ms 紧循环。
    /// </summary>
    public int ScaleDelayMs(int delayMs) => ScaleDelayMs(delayMs, ScaleMode);

    public static int ScaleDelayMs(int delayMs, SimulationTimeScaleMode mode)
    {
        if (delayMs <= 0)
        {
            return 0;
        }

        double factor = GetScaleFactor(mode);
        int scaled = (int)Math.Round(delayMs / factor, MidpointRounding.AwayFromZero);
        int floor = mode == SimulationTimeScaleMode.Turbo ? MinTurboDelayMs : 1;
        return Math.Max(floor, scaled);
    }

    public static double GetScaleFactor(SimulationTimeScaleMode mode) => mode switch
    {
        SimulationTimeScaleMode.Half => 0.5,
        SimulationTimeScaleMode.Normal => 1.0,
        SimulationTimeScaleMode.Double => 2.0,
        SimulationTimeScaleMode.Fast5x => 5.0,
        SimulationTimeScaleMode.Turbo => TurboTimeScale,
        _ => 1.0,
    };

    public static string GetScaleLabel(SimulationTimeScaleMode mode) => mode switch
    {
        SimulationTimeScaleMode.Half => "0.5x",
        SimulationTimeScaleMode.Normal => "1x",
        SimulationTimeScaleMode.Double => "2x",
        SimulationTimeScaleMode.Fast5x => "5x",
        SimulationTimeScaleMode.Turbo => "极速",
        _ => "1x",
    };

    private SimulationTimingSnapshot BuildSnapshotLocked()
        => new(
            _scaleMode,
            GetScaleFactor(_scaleMode),
            GetScaleLabel(_scaleMode),
            _paused,
            _pendingSteps,
            _overrides);
}
