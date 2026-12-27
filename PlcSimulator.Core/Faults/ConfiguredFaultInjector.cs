using PlcSimulator.Core.Configuration;

namespace PlcSimulator.Core.Faults;

/// <summary>
/// 由配置驱动的热生效故障注入引擎。
/// <para>
/// 读路径（<see cref="Decide"/>、<see cref="SuppressHeartbeat"/>）完全零锁：
/// 通过 <see cref="Volatile.Read{T}(ref readonly T)"/> 读取不可变编译快照 <see cref="CompiledSnapshot"/>；
/// 写路径（增删改规则、切换总开关与单条规则开关）在锁内生成新快照并通过 <see cref="Volatile.Write{T}(ref T, T)"/> 原子发布，
/// 运行时立即生效且不断开现有连接。
/// </para>
/// <para>
/// 故障只作用于请求/响应路径或语义握手门控，**从不写入寄存器数据区**，
/// 因此开着故障也不会把现场数据改坏。
/// </para>
/// </summary>
public sealed class ConfiguredFaultInjector : IFaultInjector
{
    private readonly Lock _writeGate = new();
    private CompiledSnapshot _snapshot;

    public ConfiguredFaultInjector(FaultInjectionConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _snapshot = BuildSnapshot(config);
    }

    public bool Enabled => GlobalEnabled;

    public bool GlobalEnabled => Volatile.Read(ref _snapshot).GlobalEnabled;

    public event Action<FaultHitInfo>? FaultHit;

    public IReadOnlyList<FaultRuleStatus> Rules
    {
        get
        {
            CompiledSnapshot snapshot = Volatile.Read(ref _snapshot);
            if (snapshot.AllRules.Length == 0)
            {
                return [];
            }

            FaultRuleStatus[] statuses = new FaultRuleStatus[snapshot.AllRules.Length];
            for (int i = 0; i < snapshot.AllRules.Length; i++)
            {
                statuses[i] = snapshot.AllRules[i].Status();
            }

            return statuses;
        }
    }

    public FaultDecision Decide(in FaultRequestContext context)
    {
        CompiledSnapshot snapshot = Volatile.Read(ref _snapshot);
        if (!snapshot.GlobalEnabled || snapshot.FrameRules.Length == 0)
        {
            return FaultDecision.Pass;
        }

        foreach (CompiledRule rule in snapshot.FrameRules)
        {
            if (rule.TryMatch(in context, out FaultDecision decision))
            {
                NotifyFaultHit(
                    decision.RuleName ?? rule.Name,
                    rule.EffectText,
                    context.DeviceId,
                    string.Empty,
                    context.ConnectionId,
                    context.RemoteAddress,
                    FormatFrameHitDetail(in context, in decision));
                return decision;
            }
        }

        return FaultDecision.Pass;
    }

    public bool SuppressHeartbeat(string deviceId, string stationNo)
    {
        CompiledSnapshot snapshot = Volatile.Read(ref _snapshot);
        if (!snapshot.GlobalEnabled || snapshot.HeartbeatRules.Length == 0)
        {
            return false;
        }

        foreach (CompiledRule rule in snapshot.HeartbeatRules)
        {
            if (rule.TryMatchHeartbeat(deviceId, stationNo))
            {
                NotifyFaultHit(
                    rule.Name,
                    rule.EffectText,
                    deviceId,
                    stationNo,
                    string.Empty,
                    string.Empty,
                    $"设备 {deviceId} 站台 {stationNo} 完成心跳被故障规则「{rule.Name}」抑制");
                return true;
            }
        }

        return false;
    }

    private void NotifyFaultHit(
        string ruleName,
        string effect,
        string deviceId,
        string stationNo,
        string connectionId,
        string remoteAddress,
        string detail)
    {
        Action<FaultHitInfo>? handler = FaultHit;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(new FaultHitInfo(ruleName, effect, deviceId, stationNo, connectionId, remoteAddress, detail));
        }
        catch
        {
            // 协议热路径保护：事件订阅方异常不得影响请求处理。
        }
    }

    private static string FormatFrameHitDetail(in FaultRequestContext context, in FaultDecision decision)
    {
        string role = context.Role switch
        {
            ConnectionRole.Read => "读",
            ConnectionRole.Write => "写",
            _ => "未知",
        };
        string actionDesc = decision.Action switch
        {
            FaultAction.SilentDrop => "静默不响应",
            FaultAction.CloseConnection => "断开连接",
            FaultAction.ExceptionResponse => $"异常响应 0x{decision.ExceptionCode:X2}",
            FaultAction.DelayThenPass => $"延迟 {decision.DelayMs}ms 后放行",
            FaultAction.DelayThenException => $"延迟 {decision.DelayMs}ms 后异常 0x{decision.ExceptionCode:X2}",
            _ => decision.Action.ToString(),
        };
        return $"规则「{decision.RuleName}」命中：设备={context.DeviceId}，连接={context.ConnectionId}，"
            + $"来源={context.RemoteAddress}，角色={role}，FC=0x{context.FunctionCode:X2}，"
            + $"地址={context.Address}，数量={context.Quantity} → {actionDesc}";
    }

    public void SetGlobalEnabled(bool enabled)
    {
        lock (_writeGate)
        {
            CompiledSnapshot current = _snapshot;
            if (current.GlobalEnabled == enabled)
            {
                return;
            }

            Volatile.Write(ref _snapshot, CompiledSnapshot.Create(enabled, current.AllRules));
        }
    }

    /// <summary>
    /// 按序号切换规则。不能按名字切：规则名可以重复、也可以为空，
    /// 按名字只会命中第一条，界面上勾第二条结果动的是第一条。
    /// </summary>
    public bool SetRuleEnabledAt(int index, bool enabled)
    {
        lock (_writeGate)
        {
            CompiledSnapshot current = _snapshot;
            if (index < 0 || index >= current.AllRules.Length)
            {
                return false;
            }

            if (current.AllRules[index].RuntimeEnabled == enabled)
            {
                return true;
            }

            CompiledRule[] nextRules = (CompiledRule[])current.AllRules.Clone();
            nextRules[index] = current.AllRules[index].WithEnabled(enabled);
            Volatile.Write(ref _snapshot, CompiledSnapshot.Create(current.GlobalEnabled, nextRules));
            return true;
        }
    }

    public void ResetHitCounts()
    {
        lock (_writeGate)
        {
            foreach (CompiledRule rule in _snapshot.AllRules)
            {
                rule.ResetHitCount();
            }
        }
    }

    public FaultInjectionConfig GetConfigSnapshot()
    {
        CompiledSnapshot snapshot = Volatile.Read(ref _snapshot);
        List<FaultRuleConfig> rules = new(snapshot.AllRules.Length);
        foreach (CompiledRule rule in snapshot.AllRules)
        {
            rules.Add(rule.CloneConfig());
        }

        return new FaultInjectionConfig
        {
            Enabled = snapshot.GlobalEnabled,
            Rules = rules,
        };
    }

    public void ReplaceRules(FaultInjectionConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        lock (_writeGate)
        {
            Volatile.Write(ref _snapshot, BuildSnapshot(config));
        }
    }

    public int AddRule(FaultRuleConfig rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        lock (_writeGate)
        {
            CompiledSnapshot current = _snapshot;
            CompiledRule[] nextRules = new CompiledRule[current.AllRules.Length + 1];
            Array.Copy(current.AllRules, nextRules, current.AllRules.Length);
            nextRules[^1] = new CompiledRule(CloneRule(rule));

            Volatile.Write(ref _snapshot, CompiledSnapshot.Create(current.GlobalEnabled, nextRules));
            return nextRules.Length - 1;
        }
    }

    public bool UpdateRuleAt(int index, FaultRuleConfig rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        lock (_writeGate)
        {
            CompiledSnapshot current = _snapshot;
            if (index < 0 || index >= current.AllRules.Length)
            {
                return false;
            }

            CompiledRule[] nextRules = (CompiledRule[])current.AllRules.Clone();
            nextRules[index] = new CompiledRule(CloneRule(rule));
            Volatile.Write(ref _snapshot, CompiledSnapshot.Create(current.GlobalEnabled, nextRules));
            return true;
        }
    }

    public bool RemoveRuleAt(int index)
    {
        lock (_writeGate)
        {
            CompiledSnapshot current = _snapshot;
            if (index < 0 || index >= current.AllRules.Length)
            {
                return false;
            }

            CompiledRule[] nextRules = new CompiledRule[current.AllRules.Length - 1];
            if (index > 0)
            {
                Array.Copy(current.AllRules, 0, nextRules, 0, index);
            }

            if (index < current.AllRules.Length - 1)
            {
                Array.Copy(current.AllRules, index + 1, nextRules, index, current.AllRules.Length - index - 1);
            }

            Volatile.Write(ref _snapshot, CompiledSnapshot.Create(current.GlobalEnabled, nextRules));
            return true;
        }
    }

    public int DuplicateRuleAt(int index)
    {
        lock (_writeGate)
        {
            CompiledSnapshot current = _snapshot;
            if (index < 0 || index >= current.AllRules.Length)
            {
                return -1;
            }

            FaultRuleConfig copy = current.AllRules[index].CloneConfig();
            copy.Name = string.IsNullOrWhiteSpace(copy.Name) ? "规则副本" : $"{copy.Name} (副本)";

            int insertAt = index + 1;
            CompiledRule[] nextRules = new CompiledRule[current.AllRules.Length + 1];
            Array.Copy(current.AllRules, 0, nextRules, 0, insertAt);
            nextRules[insertAt] = new CompiledRule(copy);
            if (insertAt < current.AllRules.Length)
            {
                Array.Copy(current.AllRules, insertAt, nextRules, insertAt + 1, current.AllRules.Length - insertAt);
            }

            Volatile.Write(ref _snapshot, CompiledSnapshot.Create(current.GlobalEnabled, nextRules));
            return insertAt;
        }
    }

    internal static FaultRuleConfig CloneRule(FaultRuleConfig source)
    {
        FaultMatchConfig match = source.Match ?? new FaultMatchConfig();
        return new FaultRuleConfig
        {
            Name = source.Name ?? string.Empty,
            Enabled = source.Enabled,
            Effect = string.IsNullOrWhiteSpace(source.Effect) ? "ExceptionResponse" : source.Effect.Trim(),
            DelayMs = Math.Max(0, source.DelayMs),
            ExceptionCode = Math.Clamp(source.ExceptionCode, 1, 255),
            Probability = Math.Clamp(source.Probability, 0, 100),
            MaxTimes = Math.Max(0, source.MaxTimes),
            StationNo = NormalizeOptional(source.StationNo),
            Match = new FaultMatchConfig
            {
                DeviceId = NormalizeOptional(match.DeviceId),
                RemoteAddress = NormalizeOptional(match.RemoteAddress),
                Role = NormalizeOptional(match.Role),
                FunctionCodes = match.FunctionCodes is null ? [] : [.. match.FunctionCodes],
                AddressFrom = match.AddressFrom,
                AddressTo = match.AddressTo,
            },
        };
    }

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static CompiledSnapshot BuildSnapshot(FaultInjectionConfig config)
    {
        IReadOnlyList<FaultRuleConfig> sourceRules = config.Rules ?? [];
        CompiledRule[] compiled = new CompiledRule[sourceRules.Count];
        for (int i = 0; i < sourceRules.Count; i++)
        {
            compiled[i] = new CompiledRule(CloneRule(sourceRules[i]));
        }

        return CompiledSnapshot.Create(config.Enabled, compiled);
    }

    private static bool IsHeartbeatStopEffect(string effect)
        => effect.Equals("HeartbeatStop", StringComparison.OrdinalIgnoreCase);

    private static FaultAction ParseEffect(string effect)
        => Enum.TryParse(effect, ignoreCase: true, out FaultAction action)
            ? action
            : FaultAction.ExceptionResponse;

    private static (Func<FaultRequestContext, bool> Matcher, string Summary) BuildMatcher(
        FaultMatchConfig match,
        bool isHeartbeatStop,
        string? stationNo)
    {
        List<Func<FaultRequestContext, bool>> predicates = [];
        List<string> parts = [];

        if (!string.IsNullOrWhiteSpace(match.DeviceId))
        {
            string deviceId = match.DeviceId.Trim();
            predicates.Add(c => string.Equals(c.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            parts.Add($"设备={deviceId}");
        }

        if (isHeartbeatStop)
        {
            if (!string.IsNullOrWhiteSpace(stationNo))
            {
                parts.Add($"站台={stationNo.Trim()}");
            }
            else
            {
                parts.Add("全部站台");
            }

            return (static _ => false, string.Join("，", parts));
        }

        if (!string.IsNullOrWhiteSpace(match.RemoteAddress))
        {
            string address = match.RemoteAddress.Trim();
            predicates.Add(c => string.Equals(c.RemoteAddress, address, StringComparison.Ordinal));
            parts.Add($"来源={address}");
        }

        if (!string.IsNullOrWhiteSpace(match.Role))
        {
            string roleText = match.Role.Trim();
            if (roleText.Equals("W", StringComparison.OrdinalIgnoreCase)
                || roleText.Equals("Write", StringComparison.OrdinalIgnoreCase))
            {
                predicates.Add(static c => c.Role == ConnectionRole.Write);
                parts.Add("角色=写");
            }
            else if (roleText.Equals("R", StringComparison.OrdinalIgnoreCase)
                || roleText.Equals("Read", StringComparison.OrdinalIgnoreCase))
            {
                predicates.Add(static c => c.Role == ConnectionRole.Read);
                parts.Add("角色=读");
            }
            else
            {
                // 非法角色值不静默归为 Read，显式标记为永不匹配避免误伤读链路。
                predicates.Add(static _ => false);
                parts.Add($"角色=无效({roleText})");
            }
        }

        if (match.FunctionCodes.Count > 0)
        {
            HashSet<byte> codes = [.. match.FunctionCodes.Select(static v => (byte)v)];
            predicates.Add(c => codes.Contains(c.FunctionCode));
            parts.Add($"功能码={string.Join("/", codes.Select(static c => $"0x{c:X2}"))}");
        }

        if (match.AddressFrom is int from)
        {
            predicates.Add(c => c.Address >= from);
            parts.Add($"地址≥{from}");
        }

        if (match.AddressTo is int to)
        {
            predicates.Add(c => c.Address <= to);
            parts.Add($"地址≤{to}");
        }

        if (predicates.Count == 0)
        {
            return (static _ => true, "全部请求");
        }

        return (
            context =>
            {
                foreach (Func<FaultRequestContext, bool> predicate in predicates)
                {
                    if (!predicate(context))
                    {
                        return false;
                    }
                }

                return true;
            },
            string.Join("，", parts));
    }

    private sealed class CompiledSnapshot
    {
        private CompiledSnapshot(
            bool globalEnabled,
            CompiledRule[] allRules,
            CompiledRule[] frameRules,
            CompiledRule[] heartbeatRules)
        {
            GlobalEnabled = globalEnabled;
            AllRules = allRules;
            FrameRules = frameRules;
            HeartbeatRules = heartbeatRules;
        }

        public bool GlobalEnabled { get; }

        public CompiledRule[] AllRules { get; }

        public CompiledRule[] FrameRules { get; }

        public CompiledRule[] HeartbeatRules { get; }

        public static CompiledSnapshot Create(bool globalEnabled, CompiledRule[] allRules)
        {
            if (allRules.Length == 0)
            {
                return new CompiledSnapshot(globalEnabled, allRules, [], []);
            }

            List<CompiledRule> frameRules = [];
            List<CompiledRule> heartbeatRules = [];

            foreach (CompiledRule rule in allRules)
            {
                if (!rule.RuntimeEnabled)
                {
                    continue;
                }

                if (rule.IsHeartbeatStop)
                {
                    heartbeatRules.Add(rule);
                }
                else if (rule.Action != FaultAction.Pass)
                {
                    frameRules.Add(rule);
                }
            }

            return new CompiledSnapshot(
                globalEnabled,
                allRules,
                frameRules.Count == 0 ? [] : [.. frameRules],
                heartbeatRules.Count == 0 ? [] : [.. heartbeatRules]);
        }
    }

    private sealed class CompiledRule
    {
        private readonly FaultRuleConfig _source;
        private readonly int _delayMs;
        private readonly byte _exceptionCode;
        private readonly int _probability;
        private readonly int _maxTimes;
        private readonly Func<FaultRequestContext, bool> _match;
        private readonly string _matchSummary;
        private readonly string _effectText;
        private readonly string? _heartbeatDeviceId;
        private readonly string? _heartbeatStationNo;
        private int _hitCount;

        public CompiledRule(FaultRuleConfig normalizedConfig, int initialHitCount = 0)
        {
            _source = normalizedConfig;
            Name = string.IsNullOrWhiteSpace(normalizedConfig.Name) ? "(未命名规则)" : normalizedConfig.Name;
            RuntimeEnabled = normalizedConfig.Enabled;
            _effectText = normalizedConfig.Effect;
            IsHeartbeatStop = IsHeartbeatStopEffect(normalizedConfig.Effect);

            // HeartbeatStop 是语义级故障，不参与帧级匹配。
            Action = IsHeartbeatStop ? FaultAction.Pass : ParseEffect(normalizedConfig.Effect);
            _delayMs = Math.Max(0, normalizedConfig.DelayMs);
            _exceptionCode = (byte)Math.Clamp(normalizedConfig.ExceptionCode, 1, 255);
            _probability = Math.Clamp(normalizedConfig.Probability, 0, 100);
            _maxTimes = Math.Max(0, normalizedConfig.MaxTimes);
            _heartbeatDeviceId = normalizedConfig.Match.DeviceId;
            _heartbeatStationNo = normalizedConfig.StationNo;
            _hitCount = initialHitCount;

            (_match, _matchSummary) = BuildMatcher(normalizedConfig.Match, IsHeartbeatStop, normalizedConfig.StationNo);
        }

        public string Name { get; }

        public string EffectText => _effectText;

        public bool RuntimeEnabled { get; }

        public bool IsHeartbeatStop { get; }

        public FaultAction Action { get; }

        public CompiledRule WithEnabled(bool enabled)
        {
            FaultRuleConfig next = CloneRule(_source);
            next.Enabled = enabled;
            return new CompiledRule(next, Volatile.Read(ref _hitCount));
        }

        public FaultRuleConfig CloneConfig() => CloneRule(_source);

        public void ResetHitCount() => Interlocked.Exchange(ref _hitCount, 0);

        public bool TryMatch(in FaultRequestContext context, out FaultDecision decision)
        {
            decision = FaultDecision.Pass;

            if (!RuntimeEnabled || Action == FaultAction.Pass || !_match(context))
            {
                return false;
            }

            if (!TryConsumeHit())
            {
                return false;
            }

            decision = new FaultDecision(Action, _delayMs, _exceptionCode, Name);
            return true;
        }

        public bool TryMatchHeartbeat(string deviceId, string stationNo)
        {
            if (!RuntimeEnabled || !IsHeartbeatStop)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(_heartbeatDeviceId)
                && !string.Equals(deviceId, _heartbeatDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(_heartbeatStationNo)
                && !string.Equals(stationNo, _heartbeatStationNo, StringComparison.Ordinal))
            {
                return false;
            }

            return TryConsumeHit();
        }

        private bool TryConsumeHit()
        {
            if (_maxTimes > 0 && Volatile.Read(ref _hitCount) >= _maxTimes)
            {
                return false;
            }

            if (_probability < 100 && Random.Shared.Next(100) >= _probability)
            {
                return false;
            }

            if (_maxTimes <= 0)
            {
                Interlocked.Increment(ref _hitCount);
                return true;
            }

            while (true)
            {
                int current = Volatile.Read(ref _hitCount);
                if (current >= _maxTimes)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _hitCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public FaultRuleStatus Status()
            => new(Name, _effectText, _matchSummary, Volatile.Read(ref _hitCount), RuntimeEnabled);
    }
}
