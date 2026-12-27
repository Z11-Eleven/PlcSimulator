using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Faults;
using PlcSimulator.Core.Frames;
using PlcSimulator.Core.Protocol;

namespace PlcSimulator.Protocol.Socket;

/// <summary>
/// 自定义 Socket 协议的服务端：每台设备监听三个端口。
/// <para>
/// 与 Modbus 侧的关键差别在「谁主动」——指令口由 WCS 单向下发，模拟器只收不回
/// （WCS 在 2000 端口没有接收处理分支，回写只会污染对端缓冲）；
/// 状态口与报警口由 WCS 每次发一个轮询字节驱动，收到几个字节就回几帧。
/// 这正对应 WCS 的行为（<c>ScSocket.cs</c> 每周期在两个口各发一个 0xFF）。
/// </para>
/// </summary>
public sealed class SocketTcpServer : IProtocolServer
{
    /// <summary>轮询触发字节。WCS 在状态口与报警口每周期发一个它。</summary>
    public const byte PollTriggerByte = 0xFF;

    private readonly IReadOnlyList<SocketDeviceEndpoint> _endpoints;
    private readonly SocketServerOptions _options;
    private readonly IFrameLog _frameLog;
    private readonly IFaultInjector _faultInjector;
    private readonly List<ListenerContext> _listeners = [];
    private readonly ConcurrentDictionary<long, ActiveClient> _activeClients = new();
    private readonly List<Task> _backgroundTasks = [];
    private CancellationTokenSource? _cts;
    private long _connectionCounter;
    private int _activeConnections;

    public SocketTcpServer(
        IEnumerable<SocketDeviceEndpoint> endpoints,
        SocketServerOptions? options = null,
        IFrameLog? frameLog = null,
        IFaultInjector? faultInjector = null)
    {
        _endpoints = [.. endpoints];
        _options = options ?? new SocketServerOptions();
        _frameLog = frameLog ?? NullFrameLog.Instance;
        _faultInjector = faultInjector ?? PassThroughFaultInjector.Instance;

        Endpoints =
        [
            .. _endpoints.SelectMany(static e => e.Ports().Select(p => new IPEndPoint(e.Address, p.Port)))
        ];
    }

    public string ProtocolName => "Socket";

    public IReadOnlyList<IPEndPoint> Endpoints { get; }

    public bool IsRunning => _cts is not null;

    public int ActiveConnectionCount => Math.Max(0, Volatile.Read(ref _activeConnections));

    public event Action<ClientConnectionEvent>? ConnectionEvent;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (IsRunning)
        {
            throw new InvalidOperationException("服务端已经启动。");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        CancellationToken token = _cts.Token;
        foreach (SocketDeviceEndpoint endpoint in _endpoints)
        {
            foreach ((SocketPortRole role, int port) in endpoint.Ports())
            {
                // 独占绑定，不设 SO_REUSEADDR：端口被占时让 Start() 直接抛 SocketException，
                // 比两个实例分摊流量、表现为"改了配置却不生效"好查得多。
                var listener = new TcpListener(endpoint.Address, port);
                try
                {
                    listener.Start();
                }
                catch (SocketException ex)
                {
                    throw new InvalidOperationException(
                        LocalNetworkChecker.FormatBindError(ProtocolName, endpoint.Address, port, ex), ex);
                }

                var context = new ListenerContext(
                    listener,
                    endpoint,
                    role,
                    (IPEndPoint)listener.LocalEndpoint);

                _listeners.Add(context);
                _backgroundTasks.Add(Task.Run(() => AcceptLoopAsync(context, token), CancellationToken.None));
            }
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts = _cts;
        if (cts is null)
        {
            return;
        }

        _cts = null;

        await cts.CancelAsync().ConfigureAwait(false);

        foreach (ListenerContext context in _listeners)
        {
            try
            {
                context.Listener.Stop();
            }
            catch (SocketException)
            {
                // 监听器已关闭。
            }
        }

        foreach (ActiveClient active in _activeClients.Values)
        {
            active.CloseSilently();
        }

        try
        {
            await Task.WhenAll(_backgroundTasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 预期的取消。
        }

        Task[] remainingClients = [.. _activeClients.Values.Select(static c => c.Task).Where(static t => t is not null)!];
        if (remainingClients.Length > 0)
        {
            try
            {
                await Task.WhenAll(remainingClients).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 客户端关闭收尾中的预期取消或超时。
            }
        }

        _backgroundTasks.Clear();
        _listeners.Clear();
        _activeClients.Clear();
        cts.Dispose();
    }

    public async Task<int> DisconnectClientsAsync(string? deviceId = null, bool manualKick = false)
    {
        List<Task> closingTasks = [];
        int disconnected = 0;

        foreach (ActiveClient active in _activeClients.Values)
        {
            if (!string.IsNullOrWhiteSpace(deviceId)
                && !string.Equals(active.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (active.TryForceDisconnect(manualKick))
            {
                disconnected++;
                if (active.Task is { } task)
                {
                    closingTasks.Add(task);
                }
            }
        }

        if (closingTasks.Count > 0)
        {
            await Task.WhenAny(Task.WhenAll(closingTasks), Task.Delay(500)).ConfigureAwait(false);
        }

        return disconnected;
    }

    public IReadOnlyList<ClientConnectionSnapshot> GetClientConnections()
    {
        List<ActiveClient> snapshot = [.. _activeClients.Values];
        snapshot.Sort(static (a, b) => a.Sequence.CompareTo(b.Sequence));
        return [.. snapshot.Select(static c => c.ToSnapshot())];
    }

    public async Task<bool> DisconnectClientAsync(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return false;
        }

        ActiveClient? target = null;
        foreach (ActiveClient active in _activeClients.Values)
        {
            if (string.Equals(active.SnapshotConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
            {
                target = active;
                break;
            }
        }

        if (target is null || !target.TryForceDisconnect(manualKick: true))
        {
            return false;
        }

        if (target.Task is { } task)
        {
            await Task.WhenAny(task, Task.Delay(500)).ConfigureAwait(false);
        }

        return true;
    }

    public IReadOnlyList<ListenEndpointSnapshot> GetListenEndpoints()
    {
        if (_listeners.Count > 0)
        {
            ActiveClient[] clients = [.. _activeClients.Values];
            List<ListenEndpointSnapshot> results = new(_listeners.Count);
            foreach (ListenerContext ctx in _listeners)
            {
                int count = clients.Count(c => ReferenceEquals(c.ListenerContext, ctx));
                results.Add(new ListenEndpointSnapshot(
                    ProtocolName,
                    $"{ctx.LocalEndPoint.Address}:{ctx.LocalEndPoint.Port}",
                    $"{ctx.Endpoint.Session.DeviceId} · {FormatRoleChinese(ctx.Role)}",
                    count));
            }

            return results;
        }

        List<ListenEndpointSnapshot> configured = [];
        foreach (SocketDeviceEndpoint ep in _endpoints)
        {
            foreach ((SocketPortRole role, int port) in ep.Ports())
            {
                configured.Add(new ListenEndpointSnapshot(
                    ProtocolName,
                    $"{ep.Address}:{port}",
                    $"{ep.Session.DeviceId} · {FormatRoleChinese(role)}",
                    0));
            }
        }

        return configured;
    }

    private static string FormatRoleShort(SocketPortRole role) => role switch
    {
        SocketPortRole.Command => "Cmd",
        SocketPortRole.Status => "Status",
        SocketPortRole.Alarm => "Alarm",
        _ => role.ToString(),
    };

    private static string FormatRoleChinese(SocketPortRole role) => role switch
    {
        SocketPortRole.Command => "指令口",
        SocketPortRole.Status => "状态口",
        SocketPortRole.Alarm => "报警口",
        _ => role.ToString(),
    };

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task AcceptLoopAsync(ListenerContext context, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await context.Listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
            string remoteEndpoint = client.Client.RemoteEndPoint?.ToString() ?? remoteIp;
            int active = context.ConnectionsPerIp.AddOrUpdate(remoteIp, 1, static (_, current) => current + 1);

            if (active > _options.MaxConnectionsPerIp)
            {
                LogControl(context, null, $"{remoteIp} 的连接数已达上限 {_options.MaxConnectionsPerIp}，关闭新连接");
                context.ConnectionsPerIp.AddOrUpdate(remoteIp, 0, static (_, current) => Math.Max(0, current - 1));
                client.Dispose();
                continue;
            }

            long sequence = Interlocked.Increment(ref _connectionCounter);
            string connectionId = $"#{sequence}";
            string deviceId = context.Endpoint.Session.DeviceId;
            Interlocked.Increment(ref _activeConnections);
            var disconnectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            string listenEndpointText = $"{FormatRoleShort(context.Role)}:{context.LocalEndPoint.Port} ({context.LocalEndPoint.Address})";
            var activeClient = new ActiveClient(
                sequence,
                client,
                context,
                deviceId,
                listenEndpointText,
                remoteEndpoint,
                disconnectCts);
            _activeClients[sequence] = activeClient;
            RaiseConnectionEvent(ClientConnectionEventKind.Connected, activeClient, "客户端建立连接");
            activeClient.Task = Task.Run(
                () => HandleConnectionAsync(sequence, activeClient, context, connectionId, remoteIp, cancellationToken),
                CancellationToken.None);
        }
    }

    private async Task HandleConnectionAsync(
        long sequence,
        ActiveClient activeClient,
        ListenerContext context,
        string connectionId,
        string remoteIp,
        CancellationToken serverToken)
    {
        TcpClient client = activeClient.Client;
        string deviceId = activeClient.DeviceId;
        CancellationToken connectionToken = activeClient.DisconnectCts.Token;

        // 每条连接自己的空闲令牌：每处理一次就重置，卡死不发数据的一端会自己让出配额。
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(connectionToken);
        // 指令口没有定时轮询，设备空闲时也要保留 WCS 的连接。
        if (context.Role != SocketPortRole.Command)
        {
            ResetIdleTimeout(idleCts);
        }

        string disconnectReason = "连接关闭";

        try
        {
            if (_options.NoDelay)
            {
                client.NoDelay = true;
            }

            using (client)
            {
                NetworkStream stream = client.GetStream();

                if (context.Role == SocketPortRole.Command)
                {
                    await PumpCommandPortAsync(stream, activeClient, context, connectionId, remoteIp, deviceId, idleCts).ConfigureAwait(false);
                }
                else
                {
                    await PumpPolledPortAsync(stream, activeClient, context, connectionId, remoteIp, deviceId, idleCts).ConfigureAwait(false);
                }
            }
        }
        catch (EndOfStreamException)
        {
            // 对端正常关闭。
            disconnectReason = "客户端正常断开";
        }
        catch (OperationCanceledException) when (activeClient.IsForceDisconnected)
        {
            disconnectReason = activeClient.IsManualKick ? "管理员手动踢断" : "故障注入强制断连";
            LogControl(context, connectionId,
                activeClient.IsManualKick ? "在线连接监视器：手动踢断连接" : "故障注入「强制断开当前连接」：断开连接",
                deviceId);
        }
        catch (OperationCanceledException) when (!serverToken.IsCancellationRequested)
        {
            disconnectReason = $"空闲超过 {_options.IdleTimeoutMs / 1000} 秒超时关闭";
            LogControl(context, connectionId, $"空闲超过 {_options.IdleTimeoutMs / 1000} 秒，关闭连接", deviceId);
        }
        catch (OperationCanceledException)
        {
            // 服务停止。
            disconnectReason = "服务端停止";
        }
        catch (IOException) when (activeClient.IsForceDisconnected)
        {
            disconnectReason = activeClient.IsManualKick ? "管理员手动踢断" : "故障注入强制断连";
            LogControl(context, connectionId,
                activeClient.IsManualKick ? "在线连接监视器：手动踢断连接" : "故障注入「强制断开当前连接」：断开连接",
                deviceId);
        }
        catch (IOException)
        {
            // 连接被重置。
            disconnectReason = "对端重置连接";
        }
        catch (SocketException) when (activeClient.IsForceDisconnected)
        {
            disconnectReason = activeClient.IsManualKick ? "管理员手动踢断" : "故障注入强制断连";
            LogControl(context, connectionId,
                activeClient.IsManualKick ? "在线连接监视器：手动踢断连接" : "故障注入「强制断开当前连接」：断开连接",
                deviceId);
        }
        catch (SocketException)
        {
            // 连接被重置。
            disconnectReason = "对端重置连接";
        }
        catch (ObjectDisposedException) when (activeClient.IsForceDisconnected)
        {
            disconnectReason = activeClient.IsManualKick ? "管理员手动踢断" : "故障注入强制断连";
            LogControl(context, connectionId,
                activeClient.IsManualKick ? "在线连接监视器：手动踢断连接" : "故障注入「强制断开当前连接」：断开连接",
                deviceId);
        }
        catch (Exception ex)
        {
            // 兜底：状态机或数据区抛出的意外异常不能让连接无声消失、无人知晓。
            disconnectReason = $"连接处理异常：{ex.Message}";
            LogControl(context, connectionId, $"连接处理异常：{ex.Message}", deviceId);
        }
        finally
        {
            _activeClients.TryRemove(sequence, out _);
            activeClient.DisconnectCts.Dispose();
            Interlocked.Decrement(ref _activeConnections);
            context.ConnectionsPerIp.AddOrUpdate(remoteIp, 0, static (_, current) => Math.Max(0, current - 1));
            RaiseConnectionEvent(
                activeClient.IsForceDisconnected
                    ? ClientConnectionEventKind.ForceDisconnected
                    : ClientConnectionEventKind.Disconnected,
                activeClient,
                disconnectReason);
        }
    }

    /// <summary>
    /// 指令口：按定长读帧，交设备处理，**不回任何字节**。
    /// </summary>
    private async Task PumpCommandPortAsync(
        NetworkStream stream,
        ActiveClient activeClient,
        ListenerContext context,
        string connectionId,
        string remoteIp,
        string deviceId,
        CancellationTokenSource idleCts)
    {
        ISocketDeviceSession session = context.Endpoint.Session;
        byte[] frame = new byte[session.CommandFrameLength];

        while (!idleCts.IsCancellationRequested)
        {
            await stream.ReadExactlyAsync(frame, idleCts.Token).ConfigureAwait(false);
            activeClient.RecordReceive(frame.Length);

            long startedAt = Stopwatch.GetTimestamp();
            FaultDecision decision = EvaluateFault(
                deviceId,
                connectionId,
                remoteIp,
                ConnectionRole.Write,
                context.LocalEndPoint.Port,
                frame.Length);

            switch (decision.Action)
            {
                case FaultAction.SilentDrop:
                    LogFrame(context, connectionId, deviceId, FrameDirection.Received,
                        $"指令帧 {frame.Length} 字节 → 故障注入「{decision.RuleName}」：静默不响应", frame, startedAt);
                    continue;

                case FaultAction.CloseConnection:
                    LogFrame(context, connectionId, deviceId, FrameDirection.Received,
                        $"指令帧 {frame.Length} 字节 → 故障注入「{decision.RuleName}」：断开连接", frame, startedAt);
                    return;

                case FaultAction.ExceptionResponse:
                    LogFrame(context, connectionId, deviceId, FrameDirection.Received,
                        $"指令帧 {frame.Length} 字节 → 故障注入「{decision.RuleName}」：异常拒绝（静默丢弃）", frame, startedAt);
                    continue;

                case FaultAction.DelayThenException:
                    await Task.Delay(decision.DelayMs, idleCts.Token).ConfigureAwait(false);
                    LogFrame(context, connectionId, deviceId, FrameDirection.Received,
                        $"指令帧 {frame.Length} 字节 → 故障注入「{decision.RuleName}」：延时 {decision.DelayMs} ms 后异常拒绝（静默丢弃）",
                        frame, startedAt);
                    continue;

                case FaultAction.DelayThenPass:
                    await Task.Delay(decision.DelayMs, idleCts.Token).ConfigureAwait(false);
                    LogFrame(context, connectionId, deviceId, FrameDirection.Received,
                        $"指令帧 {frame.Length} 字节 → 故障注入「{decision.RuleName}」：延时 {decision.DelayMs} ms",
                        frame, startedAt);
                    break;

                default:
                    LogFrame(context, connectionId, deviceId, FrameDirection.Received,
                        $"指令帧 {frame.Length} 字节", frame, startedAt);
                    break;
            }

            session.OnCommandFrame(frame);
        }
    }

    /// <summary>
    /// 状态口与报警口：每读到一个字节就回一帧。
    /// 逐字节应答天然支持对端连发，也匹配 WCS「每周期一个 0xFF」的节奏。
    /// </summary>
    private async Task PumpPolledPortAsync(
        NetworkStream stream,
        ActiveClient activeClient,
        ListenerContext context,
        string connectionId,
        string remoteIp,
        string deviceId,
        CancellationTokenSource idleCts)
    {
        ISocketDeviceSession session = context.Endpoint.Session;
        bool isStatus = context.Role == SocketPortRole.Status;
        string frameKind = isStatus ? "状态帧" : "报警帧";

        byte[] trigger = new byte[1];
        byte[] response = new byte[isStatus ? session.StatusFrameLength : session.AlarmFrameLength];

        while (!idleCts.IsCancellationRequested)
        {
            await stream.ReadExactlyAsync(trigger, idleCts.Token).ConfigureAwait(false);
            ResetIdleTimeout(idleCts);
            activeClient.RecordReceive(trigger.Length);

            if (trigger[0] != PollTriggerByte)
            {
                // 不是约定的轮询字节仍然应答：对端若换了触发约定，这条日志能立刻说明问题，
                // 而死等只会表现为"堆垛机状态不刷新"。
                LogControl(
                    context,
                    connectionId,
                    $"收到非轮询字节 0x{trigger[0]:X2}，仍按一次轮询应答",
                    deviceId);
            }

            long startedAt = Stopwatch.GetTimestamp();
            FaultDecision decision = EvaluateFault(
                deviceId,
                connectionId,
                remoteIp,
                ConnectionRole.Read,
                context.LocalEndPoint.Port,
                response.Length);

            string? faultNote = null;
            switch (decision.Action)
            {
                case FaultAction.SilentDrop:
                    LogFrame(context, connectionId, deviceId, FrameDirection.Received,
                        $"{frameKind}轮询 → 故障注入「{decision.RuleName}」：静默不响应", trigger, startedAt);
                    continue;

                case FaultAction.CloseConnection:
                    LogFrame(context, connectionId, deviceId, FrameDirection.Received,
                        $"{frameKind}轮询 → 故障注入「{decision.RuleName}」：断开连接", trigger, startedAt);
                    return;

                case FaultAction.ExceptionResponse:
                    LogFrame(context, connectionId, deviceId, FrameDirection.Received,
                        $"{frameKind}轮询 → 故障注入「{decision.RuleName}」：异常拒绝（静默不响应）", trigger, startedAt);
                    continue;

                case FaultAction.DelayThenException:
                    await Task.Delay(decision.DelayMs, idleCts.Token).ConfigureAwait(false);
                    LogFrame(context, connectionId, deviceId, FrameDirection.Received,
                        $"{frameKind}轮询 → 故障注入「{decision.RuleName}」：延时 {decision.DelayMs} ms 后异常拒绝（静默不响应）",
                        trigger, startedAt);
                    continue;

                case FaultAction.DelayThenPass:
                    await Task.Delay(decision.DelayMs, idleCts.Token).ConfigureAwait(false);
                    faultNote = $" → 故障注入「{decision.RuleName}」：延时 {decision.DelayMs} ms";
                    break;
            }

            int length = isStatus ? session.WriteStatusFrame(response) : session.WriteAlarmFrame(response);

            await stream.WriteAsync(response.AsMemory(0, length), idleCts.Token).ConfigureAwait(false);
            activeClient.RecordSend(length);

            string summary = $"{frameKind} {length} 字节{faultNote}";
            LogFrame(context, connectionId, deviceId, FrameDirection.Sent, summary, response, startedAt, length);
        }
    }

    private FaultDecision EvaluateFault(
        string deviceId,
        string connectionId,
        string remoteIp,
        ConnectionRole role,
        int localPort,
        int frameLength)
    {
        if (!_faultInjector.Enabled)
        {
            return FaultDecision.Pass;
        }

        var faultContext = new FaultRequestContext(
            deviceId,
            connectionId,
            remoteIp,
            role,
            0,
            (ushort)Math.Clamp(localPort, 0, ushort.MaxValue),
            (ushort)Math.Clamp(frameLength, 0, ushort.MaxValue));

        return _faultInjector.Decide(in faultContext);
    }

    /// <summary>把空闲计时重新开始。CancelAfter 可以反复调用，等于重置。</summary>
    private void ResetIdleTimeout(CancellationTokenSource idleCts)
    {
        if (_options.IdleTimeoutMs > 0)
        {
            idleCts.CancelAfter(_options.IdleTimeoutMs);
        }
    }

    private void LogFrame(
        ListenerContext context,
        string connectionId,
        string deviceId,
        FrameDirection direction,
        string summary,
        byte[] raw,
        long startedAt,
        int? length = null)
    {
        double latencyMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

        _frameLog.Add(new FrameLogEntry(
            DateTime.Now,
            $"{context.LocalEndPoint.Address}:{context.LocalEndPoint.Port} {connectionId}",
            deviceId,
            direction,
            summary,
            _options.RecordRawFrames ? raw.AsSpan(0, length ?? raw.Length).ToArray() : null,
            latencyMs));
    }

    private void LogControl(ListenerContext context, string? connectionId, string message, string? deviceId = null)
        => _frameLog.Add(new FrameLogEntry(
            DateTime.Now,
            $"{context.LocalEndPoint.Address}:{context.LocalEndPoint.Port} {connectionId}",
            deviceId ?? context.Endpoint.Session.DeviceId,
            FrameDirection.Received,
            message,
            null,
            0));

    private void RaiseConnectionEvent(ClientConnectionEventKind kind, ActiveClient active, string reason)
    {
        Action<ClientConnectionEvent>? handler = ConnectionEvent;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(new ClientConnectionEvent(
                kind,
                active.SnapshotConnectionId,
                ProtocolName,
                active.ListenEndpointText,
                active.RemoteEndpointText,
                active.DeviceId,
                reason));
        }
        catch
        {
            // 协议层隔离事件订阅异常。
        }
    }

    private sealed record ListenerContext(
        TcpListener Listener,
        SocketDeviceEndpoint Endpoint,
        SocketPortRole Role,
        IPEndPoint LocalEndPoint)
    {
        public ConcurrentDictionary<string, int> ConnectionsPerIp { get; } = new(StringComparer.Ordinal);
    }

    private sealed class ActiveClient
    {
        private int _forceDisconnected;
        private int _manualKick;
        private long _bytesReceived;
        private long _bytesSent;
        private long _framesReceived;
        private long _framesSent;
        private long _lastActivityUtcTicks;

        public ActiveClient(
            long sequence,
            TcpClient client,
            ListenerContext listenerContext,
            string deviceId,
            string listenEndpointText,
            string remoteEndpointText,
            CancellationTokenSource disconnectCts)
        {
            Sequence = sequence;
            Client = client;
            ListenerContext = listenerContext;
            DeviceId = deviceId;
            SnapshotConnectionId = $"socket-{sequence}";
            ListenEndpointText = listenEndpointText;
            RemoteEndpointText = remoteEndpointText;
            DisconnectCts = disconnectCts;
            ConnectedAt = DateTimeOffset.Now;
            _lastActivityUtcTicks = ConnectedAt.UtcTicks;
        }

        public long Sequence { get; }

        public TcpClient Client { get; }

        public ListenerContext ListenerContext { get; }

        public string DeviceId { get; }

        public string SnapshotConnectionId { get; }

        public string ListenEndpointText { get; }

        public string RemoteEndpointText { get; }

        public DateTimeOffset ConnectedAt { get; }

        public CancellationTokenSource DisconnectCts { get; }

        public Task? Task { get; set; }

        public bool IsForceDisconnected => Volatile.Read(ref _forceDisconnected) != 0;

        public bool IsManualKick => Volatile.Read(ref _manualKick) != 0;

        public void RecordReceive(int byteCount)
        {
            Interlocked.Add(ref _bytesReceived, byteCount);
            Interlocked.Increment(ref _framesReceived);
            Interlocked.Exchange(ref _lastActivityUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
        }

        public void RecordSend(int byteCount)
        {
            Interlocked.Add(ref _bytesSent, byteCount);
            Interlocked.Increment(ref _framesSent);
            Interlocked.Exchange(ref _lastActivityUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
        }

        public ClientConnectionSnapshot ToSnapshot()
        {
            DateTimeOffset lastActivity = new DateTimeOffset(
                Interlocked.Read(ref _lastActivityUtcTicks),
                TimeSpan.Zero).ToLocalTime();

            return new ClientConnectionSnapshot(
                SnapshotConnectionId,
                "Socket",
                ListenEndpointText,
                RemoteEndpointText,
                ConnectedAt,
                Interlocked.Read(ref _bytesReceived),
                Interlocked.Read(ref _bytesSent),
                Interlocked.Read(ref _framesReceived),
                Interlocked.Read(ref _framesSent),
                lastActivity,
                DeviceId);
        }

        public bool TryForceDisconnect(bool manualKick)
        {
            if (Interlocked.Exchange(ref _forceDisconnected, 1) != 0)
            {
                return false;
            }

            if (manualKick)
            {
                Volatile.Write(ref _manualKick, 1);
            }

            CloseSilently();
            return true;
        }

        public void CloseSilently()
        {
            try
            {
                DisconnectCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                Client.Client.Shutdown(SocketShutdown.Both);
            }
            catch
            {
            }

            try
            {
                Client.Close();
            }
            catch
            {
            }
        }
    }
}
