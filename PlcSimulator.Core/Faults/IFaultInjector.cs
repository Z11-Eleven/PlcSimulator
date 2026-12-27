using PlcSimulator.Core.Configuration;

namespace PlcSimulator.Core.Faults;

public enum FaultAction
{
    /// <summary>正常放行。</summary>
    Pass = 0,

    /// <summary>直接回协议异常响应（Modbus 异常帧 / S7 错误应答 / Socket 静默拒绝）。</summary>
    ExceptionResponse,

    /// <summary>不回帧，让客户端自己超时（用于验证 WCS 的读失败与降速重连）。</summary>
    SilentDrop,

    /// <summary>延迟一段时间后正常处理。</summary>
    DelayThenPass,

    /// <summary>延迟一段时间后回异常响应。</summary>
    DelayThenException,

    /// <summary>直接断开连接（用于验证 WCS 的重连逻辑）。</summary>
    CloseConnection,
}

public enum ConnectionRole
{
    Unknown = 0,
    Read,
    Write,
}

/// <summary>一次请求的上下文，供故障规则匹配。</summary>
public readonly record struct FaultRequestContext(
    string DeviceId,
    string ConnectionId,
    string RemoteAddress,
    ConnectionRole Role,
    byte FunctionCode,
    ushort Address,
    ushort Quantity);

public readonly record struct FaultDecision(
    FaultAction Action,
    int DelayMs,
    byte ExceptionCode,
    string? RuleName)
{
    public static readonly FaultDecision Pass = new(FaultAction.Pass, 0, 0, null);

    public bool IsPass => Action == FaultAction.Pass;
}

/// <summary>供 GUI 展示的规则状态。</summary>
public sealed record FaultRuleStatus(
    string Name,
    string Effect,
    string MatchSummary,
    int HitCount,
    bool RuntimeEnabled);

/// <summary>故障规则命中时发出的轻量结构化通知。</summary>
public readonly record struct FaultHitInfo(
    string RuleName,
    string Effect,
    string DeviceId,
    string StationNo,
    string ConnectionId,
    string RemoteAddress,
    string Detail);

/// <summary>
/// 故障注入门面。支持运行时无锁热更新规则、全局开关控制、命中统计与配置快照导出。
/// </summary>
public interface IFaultInjector
{
    bool Enabled { get; }

    /// <summary>故障规则命中时触发（无锁调用，订阅方需保持轻量无阻塞）。</summary>
    event Action<FaultHitInfo>? FaultHit
    {
        add { }
        remove { }
    }

    /// <summary>全局总开关状态。关闭时所有故障规则与心跳抑制均不生效。</summary>
    bool GlobalEnabled { get; }

    IReadOnlyList<FaultRuleStatus> Rules { get; }

    FaultDecision Decide(in FaultRequestContext context);

    /// <summary>是否抑制该站台的心跳置位（语义级故障，用于验证 WCS 在设备无响应时是否会卡死）。</summary>
    bool SuppressHeartbeat(string deviceId, string stationNo);

    /// <summary>设置全局总开关（热生效，不断开现有连接）。</summary>
    void SetGlobalEnabled(bool enabled);

    /// <summary>运行时开关某条规则（GUI 用）。按序号，因为规则名可以重复或为空。</summary>
    bool SetRuleEnabledAt(int index, bool enabled);

    /// <summary>将所有规则的命中次数归零。</summary>
    void ResetHitCounts();

    /// <summary>导出当前故障注入配置的深拷贝快照（用于编辑回显或另存回 JSON）。</summary>
    FaultInjectionConfig GetConfigSnapshot();

    /// <summary>整体替换全局开关与规则列表（热生效，不断开现有连接）。</summary>
    void ReplaceRules(FaultInjectionConfig config);

    /// <summary>末尾追加一条规则，返回新规则序号；不支持变更的实现返回 -1。</summary>
    int AddRule(FaultRuleConfig rule);

    /// <summary>按序号替换一条规则。</summary>
    bool UpdateRuleAt(int index, FaultRuleConfig rule);

    /// <summary>按序号删除一条规则。</summary>
    bool RemoveRuleAt(int index);

    /// <summary>按序号复制一条规则并插到其后，返回副本序号；失败返回 -1。</summary>
    int DuplicateRuleAt(int index);
}

public sealed class PassThroughFaultInjector : IFaultInjector
{
    public static readonly PassThroughFaultInjector Instance = new();

    private PassThroughFaultInjector()
    {
    }

    public bool Enabled => false;

    public bool GlobalEnabled => false;

    public IReadOnlyList<FaultRuleStatus> Rules => [];

    public FaultDecision Decide(in FaultRequestContext context) => FaultDecision.Pass;

    public bool SuppressHeartbeat(string deviceId, string stationNo) => false;

    public void SetGlobalEnabled(bool enabled)
    {
    }

    public bool SetRuleEnabledAt(int index, bool enabled) => false;

    public void ResetHitCounts()
    {
    }

    public FaultInjectionConfig GetConfigSnapshot() => new() { Enabled = false, Rules = [] };

    public void ReplaceRules(FaultInjectionConfig config)
    {
    }

    public int AddRule(FaultRuleConfig rule) => -1;

    public bool UpdateRuleAt(int index, FaultRuleConfig rule) => false;

    public bool RemoveRuleAt(int index) => false;

    public int DuplicateRuleAt(int index) => -1;
}
