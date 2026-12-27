using System.Collections.Concurrent;
using PlcSimulator.Core.Events;
using PlcSimulator.Core.Interactions;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Devices.Stations;

namespace PlcSimulator.Hosting;

/// <summary>宿主的跨配置设备联动状态。</summary>
public enum InteractionLinkState
{
    Disabled,
    WaitingPeer,
    Linked,
}

/// <summary>供主窗口与状态栏展示的只读联动状态摘要。</summary>
public readonly record struct InteractionStatusSummary(
    InteractionLinkState State,
    string Text,
    string Detail);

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

    internal InteractionStatusSummary EvaluateStatus(SimulatorHost host)
    {
        List<SrmDeviceRuntime> interactiveSrms = host.SrmDevices
            .Where(static d => d.Options.Interaction.Enabled)
            .ToList();

        if (interactiveSrms.Count > 0)
        {
            return EvaluateSrmHostStatus(host, interactiveSrms);
        }

        if (host.Devices.Count > 0)
        {
            return EvaluateConveyorHostStatus(host);
        }

        return new InteractionStatusSummary(InteractionLinkState.Disabled, "未启用", "当前配置未启用设备联动");
    }

    private InteractionStatusSummary EvaluateSrmHostStatus(SimulatorHost host, List<SrmDeviceRuntime> interactiveSrms)
    {
        HashSet<string> expectedStations = CollectExpectedStations(interactiveSrms);
        if (expectedStations.Count == 0)
        {
            return new InteractionStatusSummary(
                InteractionLinkState.WaitingPeer,
                "已启用(待匹配)",
                "已启用联动，但未配置有效交接站台（需动作点 > 1）");
        }

        Endpoint[] runningHosts = _hosts.Values
            .Where(static e => e.Host.IsRunning && e.Host.Engine.IsRunning)
            .ToArray();

        if (!host.IsRunning || !host.Engine.IsRunning)
        {
            return new InteractionStatusSummary(
                InteractionLinkState.WaitingPeer,
                "已启用(待匹配)",
                $"当前堆垛机未运行，等待启动并匹配 {expectedStations.Count} 个交接站台");
        }

        int matched = 0;
        int duplicate = 0;
        foreach (string stationNo in expectedStations)
        {
            int hits = runningHosts.Count(e => e.Host.Engine.Find(stationNo) is not null);
            if (hits == 1)
            {
                matched++;
            }
            else if (hits > 1)
            {
                duplicate++;
            }
        }

        if (duplicate > 0)
        {
            return new InteractionStatusSummary(
                InteractionLinkState.WaitingPeer,
                "已启用(待匹配)",
                $"存在 {duplicate} 个交接站台在多个运行中的输送机配置里重复");
        }

        if (matched > 0)
        {
            return new InteractionStatusSummary(
                InteractionLinkState.Linked,
                "已联动",
                $"已匹配运行中输送机站台 {matched}/{expectedStations.Count} 个");
        }

        return new InteractionStatusSummary(
            InteractionLinkState.WaitingPeer,
            "已启用(待匹配)",
            $"等待对应的输送机配置启动（需匹配 {expectedStations.Count} 个交接站台）");
    }

    private InteractionStatusSummary EvaluateConveyorHostStatus(SimulatorHost host)
    {
        List<Endpoint> peerSrmEndpoints = _hosts.Values
            .Where(e => e.Host.SrmDevices.Any(static d => d.Options.Interaction.Enabled))
            .ToList();

        if (peerSrmEndpoints.Count == 0)
        {
            return new InteractionStatusSummary(InteractionLinkState.Disabled, "未启用", "当前没有启用联动的堆垛机配置");
        }

        HashSet<string> referencedStations = new(StringComparer.Ordinal);
        bool anyRunningPeer = false;

        foreach (Endpoint peer in peerSrmEndpoints)
        {
            HashSet<string> peerStations = CollectExpectedStations(
                peer.Host.SrmDevices.Where(static d => d.Options.Interaction.Enabled));

            bool intersects = false;
            foreach (string stationNo in peerStations)
            {
                if (host.Engine.Find(stationNo) is not null)
                {
                    referencedStations.Add(stationNo);
                    intersects = true;
                }
            }

            if (intersects && peer.Host.IsRunning && peer.Host.Engine.IsRunning)
            {
                anyRunningPeer = true;
            }
        }

        if (referencedStations.Count == 0)
        {
            return new InteractionStatusSummary(InteractionLinkState.Disabled, "未启用", "堆垛机未映射本输送机的站台");
        }

        if (!host.IsRunning || !host.Engine.IsRunning || !anyRunningPeer)
        {
            return new InteractionStatusSummary(
                InteractionLinkState.WaitingPeer,
                "已启用(待匹配)",
                $"已关联 {referencedStations.Count} 个堆垛机交接站台，等待双方均启动");
        }

        Endpoint[] runningHosts = _hosts.Values
            .Where(static e => e.Host.IsRunning && e.Host.Engine.IsRunning)
            .ToArray();

        int duplicate = referencedStations.Count(stationNo =>
            runningHosts.Count(e => e.Host.Engine.Find(stationNo) is not null) > 1);

        if (duplicate > 0)
        {
            return new InteractionStatusSummary(
                InteractionLinkState.WaitingPeer,
                "已启用(待匹配)",
                $"有 {duplicate} 个交接站台在多个运行配置中重复");
        }

        return new InteractionStatusSummary(
            InteractionLinkState.Linked,
            "已联动",
            $"已与运行中的堆垛机联动（{referencedStations.Count} 个交接站台）");
    }

    private static HashSet<string> CollectExpectedStations(IEnumerable<SrmDeviceRuntime> srms)
    {
        HashSet<string> result = new(StringComparer.Ordinal);
        foreach (SrmDeviceRuntime srm in srms)
        {
            foreach (string stationNo in srm.Options.PickStations.Concat(srm.Options.PutStations))
            {
                if (srm.Options.StationPoints.TryGetValue(stationNo, out int point) && point > 1)
                {
                    result.Add(stationNo);
                }
            }
        }

        return result;
    }

    internal sealed class Endpoint(DeviceInteractionCoordinator owner, SimulatorHost host)
        : IDeviceInteractionGateway, IDisposable
    {
        private readonly ConcurrentDictionary<Guid, HandoffTicket> _tickets = new();
        private readonly ConcurrentDictionary<Guid, string> _lastWaitReasons = new();
        public Guid Id { get; } = Guid.NewGuid();
        public SimulatorHost Host { get; } = host;

        public InteractionStatusSummary GetStatus() => owner.EvaluateStatus(Host);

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
                string waitReason = matches.Length == 0
                    ? $"站台 {ticket.Request.StationNo} 未运行或不存在"
                    : $"站台 {ticket.Request.StationNo} 在多个运行配置中重复";
                ticket.Wait(waitReason);
                RecordWait(ticket, waitReason);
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
                if (!applied)
                {
                    return;
                }

                if (ticket.Result.Status == HandoffStatus.Completed)
                {
                    _lastWaitReasons.TryRemove(ticket.Request.ActionId, out _);
                    string opText = FormatOperation(ticket.Request.Operation);
                    string message = $"设备交接：{ticket.Request.DeviceId} 货叉{ticket.Request.ForkNo} "
                        + $"{ticket.Request.Operation} → 站台 {ticket.Request.StationNo}，动作 {ticket.Request.ActionId}";
                    string summary = $"交接完成：{ticket.Request.DeviceId} 货叉{ticket.Request.ForkNo} {opText} → 站台 {ticket.Request.StationNo}";
                    string detail = $"堆垛机={ticket.Request.DeviceId}，货叉={ticket.Request.ForkNo}，操作={opText}，"
                        + $"站台={ticket.Request.StationNo}，动作ID={ticket.Request.ActionId}";

                    target.Endpoint.Host.Log?.Invoke(message);
                    target.Endpoint.Host.EventLog.Add(
                        SimulatorEventCategory.Handover,
                        SimulatorEventLevel.Info,
                        ticket.Request.DeviceId,
                        ticket.Request.StationNo,
                        summary,
                        detail);

                    if (target.Endpoint != this)
                    {
                        Host.Log?.Invoke(message);
                        Host.EventLog.Add(
                            SimulatorEventCategory.Handover,
                            SimulatorEventLevel.Info,
                            ticket.Request.DeviceId,
                            ticket.Request.StationNo,
                            summary,
                            detail);
                    }
                }
                else if (ticket.Result.Status == HandoffStatus.Waiting)
                {
                    RecordWait(ticket, ticket.Result.Reason, target.Endpoint.Host);
                }
            });
            if (!queued)
            {
                const string reason = "目标引擎已停止，等待重新启动";
                ticket.Wait(reason);
                RecordWait(ticket, reason);
            }
        }

        public void Release(HandoffTicket ticket)
        {
            ticket.Cancel();
            _tickets.TryRemove(ticket.Request.ActionId, out _);
            _lastWaitReasons.TryRemove(ticket.Request.ActionId, out _);
        }

        public void CancelPending()
        {
            foreach (HandoffTicket ticket in _tickets.Values) { Release(ticket); }
            _lastWaitReasons.Clear();
        }

        public void Dispose()
        {
            CancelPending();
            owner._hosts.TryRemove(Id, out _);
        }

        private void RecordWait(HandoffTicket ticket, string reason, SimulatorHost? targetHost = null)
        {
            // 对同一动作的相同等待原因做去重，避免 200ms 轮询刷屏写入事件时间线。
            if (_lastWaitReasons.TryGetValue(ticket.Request.ActionId, out string? previous)
                && string.Equals(previous, reason, StringComparison.Ordinal))
            {
                return;
            }

            _lastWaitReasons[ticket.Request.ActionId] = reason;
            string opText = FormatOperation(ticket.Request.Operation);
            string summary = $"交接等待：{ticket.Request.DeviceId} 货叉{ticket.Request.ForkNo} {opText} → 站台 {ticket.Request.StationNo}（{reason}）";
            string detail = $"堆垛机={ticket.Request.DeviceId}，货叉={ticket.Request.ForkNo}，操作={opText}，"
                + $"站台={ticket.Request.StationNo}，等待原因={reason}，动作ID={ticket.Request.ActionId}";

            Host.EventLog.Add(
                SimulatorEventCategory.Handover,
                SimulatorEventLevel.Warning,
                ticket.Request.DeviceId,
                ticket.Request.StationNo,
                summary,
                detail);

            if (targetHost is not null && !ReferenceEquals(targetHost, Host))
            {
                targetHost.EventLog.Add(
                    SimulatorEventCategory.Handover,
                    SimulatorEventLevel.Warning,
                    ticket.Request.DeviceId,
                    ticket.Request.StationNo,
                    summary,
                    detail);
            }
        }

        private static string FormatOperation(HandoffOperation operation) => operation switch
        {
            HandoffOperation.Pick => "取货",
            HandoffOperation.Put => "放货",
            _ => operation.ToString(),
        };
    }
}
