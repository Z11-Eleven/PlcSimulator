namespace PlcSimulator.Core.Interactions;

public enum HandoffOperation { Pick, Put }
public enum HandoffStatus { Waiting, Completed, Cancelled }

public sealed record DeviceHandoffRequest(Guid ActionId, string DeviceId, byte ForkNo,
    string StationNo, HandoffOperation Operation);

public readonly record struct HandoffResult(HandoffStatus Status, string Reason)
{
    public static HandoffResult Wait(string reason) => new(HandoffStatus.Waiting, reason);
    public static HandoffResult Done => new(HandoffStatus.Completed, "交接成功");
}

/// <summary>请求的线程安全确认；取消和站台交接共用锁，已提交的交接不回滚。</summary>
public sealed class HandoffTicket(DeviceHandoffRequest request)
{
    private readonly Lock _gate = new();
    private HandoffResult _result = HandoffResult.Wait("等待交接");
    private string? _scheduledKey;
    public DeviceHandoffRequest Request { get; } = request;
    public HandoffResult Result { get { lock (_gate) { return _result; } } }

    public bool TrySchedule(string key)
    {
        lock (_gate)
        {
            if (_result.Status != HandoffStatus.Waiting || _scheduledKey == key) { return false; }
            _scheduledKey = key;
            return true;
        }
    }

    public void Wait(string reason)
    {
        lock (_gate)
        {
            if (_result.Status != HandoffStatus.Waiting) { return; }
            _scheduledKey = null;
            _result = HandoffResult.Wait(reason);
        }
    }

    public bool Apply(string key, Func<HandoffResult> operation)
    {
        lock (_gate)
        {
            if (_result.Status != HandoffStatus.Waiting || _scheduledKey != key) { return false; }
            _scheduledKey = null;
            _result = operation();
            return true;
        }
    }

    public void Cancel()
    {
        lock (_gate)
        {
            if (_result.Status != HandoffStatus.Waiting) { return; }
            _scheduledKey = null;
            _result = new(HandoffStatus.Cancelled, "交接已取消");
        }
    }
}

public interface IDeviceInteractionGateway
{
    HandoffTicket Request(DeviceHandoffRequest request);
    void Retry(HandoffTicket ticket);
    void Release(HandoffTicket ticket);
}
