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

    public async Task<int> DisconnectClientsAsync(string? deviceId = null)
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

            if (active.TryForceDisconnect())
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
            var activeClient = new ActiveClient(client, deviceId, disconnectCts);
            _activeClients[sequence] = activeClient;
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
                    await PumpCommandPortAsync(stream, context, connectionId, remoteIp, deviceId, idleCts).ConfigureAwait(false);
                }
                else
                {
                    await PumpPolledPortAsync(stream, context, connectionId, remoteIp, deviceId, idleCts).ConfigureAwait(false);
                }
            }
        }
        catch (EndOfStreamException)
        {
            // 对端正常关闭。
        }
        catch (OperationCanceledException) when (activeClient.IsForceDisconnected)
        {
            LogControl(context, connectionId, "故障注入「强制断开当前连接」：断开连接", deviceId);
        }
        catch (OperationCanceledException) when (!serverToken.IsCancellationRequested)
        {
            LogControl(context, connectionId, $"空闲超过 {_options.IdleTimeoutMs / 1000} 秒，关闭连接", deviceId);
        }
        catch (OperationCanceledException)
        {
            // 服务停止。
        }
        catch (IOException) when (activeClient.IsForceDisconnected)
        {
            LogControl(context, connectionId, "故障注入「强制断开当前连接」：断开连接", deviceId);
        }
        catch (IOException)
        {
            // 连接被重置。
        }
        catch (SocketException) when (activeClient.IsForceDisconnected)
        {
            LogControl(context, connectionId, "故障注入「强制断开当前连接」：断开连接", deviceId);
        }
        catch (SocketException)
        {
            // 连接被重置。
        }
        catch (ObjectDisposedException) when (activeClient.IsForceDisconnected)
        {
            LogControl(context, connectionId, "故障注入「强制断开当前连接」：断开连接", deviceId);
        }
        catch (Exception ex)
        {
            // 兜底：状态机或数据区抛出的意外异常不能让连接无声消失、无人知晓。
            LogControl(context, connectionId, $"连接处理异常：{ex.Message}", deviceId);
        }
        finally
        {
            _activeClients.TryRemove(sequence, out _);
            activeClient.DisconnectCts.Dispose();
            Interlocked.Decrement(ref _activeConnections);
            context.ConnectionsPerIp.AddOrUpdate(remoteIp, 0, static (_, current) => Math.Max(0, current - 1));
        }
    }

    /// <summary>
    /// 指令口：按定长读帧，交设备处理，**不回任何字节**。
    /// </summary>
    private async Task PumpCommandPortAsync(
        NetworkStream stream,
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

    private sealed record ListenerContext(
        TcpListener Listener,
        SocketDeviceEndpoint Endpoint,
        SocketPortRole Role,
        IPEndPoint LocalEndPoint)
    {
        public ConcurrentDictionary<string, int> ConnectionsPerIp { get; } = new(StringComparer.Ordinal);
    }

    private sealed class ActiveClient(TcpClient client, string deviceId, CancellationTokenSource disconnectCts)
    {
        private int _forceDisconnected;

        public TcpClient Client { get; } = client;

        public string DeviceId { get; } = deviceId;

        public CancellationTokenSource DisconnectCts { get; } = disconnectCts;

        public Task? Task { get; set; }

        public bool IsForceDisconnected => Volatile.Read(ref _forceDisconnected) != 0;

        public bool TryForceDisconnect()
        {
            if (Interlocked.Exchange(ref _forceDisconnected, 1) != 0)
            {
                return false;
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
