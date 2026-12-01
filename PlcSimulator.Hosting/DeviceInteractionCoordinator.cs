using System.Collections.Concurrent;
using PlcSimulator.Core.Interactions;
using PlcSimulator.Devices.Stations;

namespace PlcSimulator.Hosting;

/// <summary>同一进程内各宿主共享的交接路由，不持有协议或窗口依赖。</summary>
public sealed class DeviceInteractionCoordinator
{
    private readonly ConcurrentDictionary<Guid, Endpoint> _hosts = new();

    internal Endpoint Register(SimulatorHost host)
    {
        var endpoint = new Endpoint(this, host);
        _hosts[endpoint.Id] = endpoint;
        return endpoint;
    }

    internal sealed class Endpoint(DeviceInteractionCoordinator owner, SimulatorHost host)
        : IDeviceInteractionGateway, IDisposable
    {
        private readonly ConcurrentDictionary<Guid, HandoffTicket> _tickets = new();
        public Guid Id { get; } = Guid.NewGuid();
        public SimulatorHost Host { get; } = host;

        public HandoffTicket Request(DeviceHandoffRequest request)
            => _tickets.GetOrAdd(request.ActionId, _ => new HandoffTicket(request));

        public void Retry(HandoffTicket ticket)
        {
            if (ticket.Result.Status != HandoffStatus.Waiting) { return; }
            var matches = owner._hosts.Values
                .Where(e => e.Host.IsRunning && e.Host.Engine.IsRunning)
                .Select(e => (Endpoint: e, Station: e.Host.Engine.Find(ticket.Request.StationNo)))
                .Where(x => x.Station is not null).ToArray();
            if (matches.Length != 1)
            {
                ticket.Wait(matches.Length == 0 ? $"站台 {ticket.Request.StationNo} 未运行或不存在"
                    : $"站台 {ticket.Request.StationNo} 在多个运行配置中重复");
                return;
            }

            var target = matches[0];
            long generation = target.Endpoint.Host.Engine.Generation;
            string key = $"{target.Endpoint.Id}:{generation}";
            if (!ticket.TrySchedule(key)) { return; }
            bool queued = target.Endpoint.Host.Engine.TryEnqueueWhileRunning(generation, () =>
            {
                bool applied = ticket.Apply(key, () =>
                {
                    if (!owner._hosts.ContainsKey(Id) || !Host.Engine.IsRunning
                        || !owner._hosts.ContainsKey(target.Endpoint.Id)
                        || !target.Endpoint.Host.Engine.IsRunning)
                    {
                        return HandoffResult.Wait("交接宿主已停止");
                    }
                    // 重复配置可能在排队之后才启动，必须再次确认路由唯一。
                    int count = owner._hosts.Values.Count(e => e.Host.Engine.IsRunning
                        && e.Host.Engine.Find(ticket.Request.StationNo) is not null);
                    if (count != 1) { return HandoffResult.Wait("目标站台映射不唯一"); }
                    return target.Station!.TryHandoff(ticket.Request);
                });
                if (applied && ticket.Result.Status == HandoffStatus.Completed)
                {
                    string message = $"设备交接：{ticket.Request.DeviceId} 货叉{ticket.Request.ForkNo} "
                        + $"{ticket.Request.Operation} → 站台 {ticket.Request.StationNo}，动作 {ticket.Request.ActionId}";
                    target.Endpoint.Host.Log?.Invoke(message);
                    if (target.Endpoint != this) { Host.Log?.Invoke(message); }
                }
            });
            if (!queued) { ticket.Wait("目标引擎已停止，等待重新启动"); }
        }

        public void Release(HandoffTicket ticket)
        {
            ticket.Cancel();
            _tickets.TryRemove(ticket.Request.ActionId, out _);
        }

        public void CancelPending()
        {
            foreach (HandoffTicket ticket in _tickets.Values) { Release(ticket); }
        }

        public void Dispose()
        {
            CancelPending();
            owner._hosts.TryRemove(Id, out _);
        }
    }
}
