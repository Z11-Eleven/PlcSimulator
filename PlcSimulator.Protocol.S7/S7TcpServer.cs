using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Faults;
using PlcSimulator.Core.Frames;
using PlcSimulator.Core.Protocol;

namespace PlcSimulator.Protocol.S7;

public sealed record S7DeviceEndpoint(IPAddress Address, int Port, IS7DeviceSession Session, int MaxPduLength = 960);

/// <summary>ISO-on-TCP / COTP / S7comm DB 服务端。支持全动作热生效故障注入与主动断连。</summary>
public sealed class S7TcpServer : IProtocolServer
{
    private readonly S7DeviceEndpoint[] _endpoints;
    private readonly int _maxConnectionsPerIp;
    private readonly bool _recordRawFrames;
    private readonly IFrameLog _frameLog;
    private readonly IFaultInjector _faultInjector;
    private readonly List<TcpListener> _listeners = [];
    private readonly List<Task> _acceptTasks = [];
    private readonly ConcurrentDictionary<long, ActiveClient> _activeClients = new();
    private readonly ConcurrentDictionary<string, int> _connections = new();
    private CancellationTokenSource? _cts;
    private long _sequence;
    private int _activeConnections;

    public S7TcpServer(
        IEnumerable<S7DeviceEndpoint> endpoints,
        int maxConnectionsPerIp = 8,
        bool recordRawFrames = true,
        IFrameLog? frameLog = null,
        IFaultInjector? faultInjector = null)
    {
        _endpoints = endpoints.ToArray();
        _maxConnectionsPerIp = maxConnectionsPerIp;
        _recordRawFrames = recordRawFrames;
        _frameLog = frameLog ?? NullFrameLog.Instance;
        _faultInjector = faultInjector ?? PassThroughFaultInjector.Instance;
    }

    public string ProtocolName => "S7";
    public bool IsRunning => _cts is not null;
    public int ActiveConnectionCount => Math.Max(0, Volatile.Read(ref _activeConnections));
    public IReadOnlyList<IPEndPoint> Endpoints => _listeners.Select(l => (IPEndPoint)l.LocalEndpoint).ToArray();

    public event Action<ClientConnectionEvent>? ConnectionEvent;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (IsRunning)
        {
            return;
        }
        cancellationToken.ThrowIfCancellationRequested();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            // 全部绑定成功后才接收连接；失败时回收已占用的端口。
            foreach (S7DeviceEndpoint endpoint in _endpoints)
            {
                var listener = new TcpListener(endpoint.Address, endpoint.Port);
                try
                {
                    listener.Start();
                }
                catch (SocketException ex)
                {
                    throw new InvalidOperationException(
                        LocalNetworkChecker.FormatBindError(ProtocolName, endpoint.Address, endpoint.Port, ex), ex);
                }

                _listeners.Add(listener);
            }
            for (int i = 0; i < _listeners.Count; i++)
            {
                _acceptTasks.Add(AcceptAsync(_listeners[i], _endpoints[i], i, _cts.Token));
            }
        }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts = _cts;
        if (cts is null)
        {
            return;
        }
        await cts.CancelAsync().ConfigureAwait(false);
        foreach (TcpListener listener in _listeners)
        {
            listener.Stop();
        }
        foreach (ActiveClient active in _activeClients.Values)
        {
            active.CloseSilently();
        }
        await Task.WhenAll(_acceptTasks).ConfigureAwait(false);
        Task[] clientTasks = [.. _activeClients.Values.Select(static c => c.Task).Where(static t => t is not null)!];
        if (clientTasks.Length > 0)
        {
            await Task.WhenAll(clientTasks).ConfigureAwait(false);
        }
        _acceptTasks.Clear();
        _listeners.Clear();
        _activeClients.Clear();
        _connections.Clear();
        _cts = null;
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
        ActiveClient[] clients = [.. _activeClients.Values];
        List<ListenEndpointSnapshot> results = new(_endpoints.Length);

        for (int i = 0; i < _endpoints.Length; i++)
        {
            S7DeviceEndpoint ep = _endpoints[i];
            IPEndPoint? bound = i < _listeners.Count ? _listeners[i].LocalEndpoint as IPEndPoint : null;
            string endpointText = bound is not null ? $"{bound.Address}:{bound.Port}" : $"{ep.Address}:{ep.Port}";
            int count = clients.Count(c => c.EndpointIndex == i);
            results.Add(new ListenEndpointSnapshot(ProtocolName, endpointText, ep.Session.DeviceId, count));
        }

        return results;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task AcceptAsync(TcpListener listener, S7DeviceEndpoint endpoint, int endpointIndex, CancellationToken token)
    {
        var localEndPoint = (IPEndPoint)listener.LocalEndpoint;
        string listenEndpointText = $"{localEndPoint.Address}:{localEndPoint.Port}";

        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                break;
            }
            string ip = ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString();
            string remoteEndpoint = client.Client.RemoteEndPoint?.ToString() ?? ip;
            int count = _connections.AddOrUpdate(ip, 1, (_, value) => value + 1);
            if (count > _maxConnectionsPerIp)
            {
                _connections.AddOrUpdate(ip, 0, (_, value) => Math.Max(0, value - 1));
                client.Dispose();
                continue;
            }
            long id = Interlocked.Increment(ref _sequence);
            Interlocked.Increment(ref _activeConnections);
            var disconnectCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var active = new ActiveClient(
                id,
                endpointIndex,
                client,
                endpoint.Session.DeviceId,
                listenEndpointText,
                remoteEndpoint,
                disconnectCts);
            _activeClients[id] = active;
            RaiseConnectionEvent(ClientConnectionEventKind.Connected, active, "客户端建立连接");
            Task task = ServeAsync(active, endpoint, ip, id, token);
            active.Task = task;
        }
    }

    private async Task ServeAsync(ActiveClient active, S7DeviceEndpoint endpoint, string ip, long id, CancellationToken serverToken)
    {
        TcpClient client = active.Client;
        CancellationToken connectionToken = active.DisconnectCts.Token;

        using (client)
        {
            client.NoDelay = true;
            var processor = new S7RequestProcessor(endpoint.Session, endpoint.MaxPduLength);
            bool connected = false;
            string disconnectReason = "连接关闭";
            try
            {
                NetworkStream stream = client.GetStream();
                while (!connectionToken.IsCancellationRequested)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(connectionToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    byte[] frame = await ReadFrameAsync(stream, timeout.Token).ConfigureAwait(false);
                    active.RecordReceive(frame.Length);
                    long startedAt = Stopwatch.GetTimestamp();
                    string requestSummary = DescribeRequest(frame);

                    byte[] response;
                    if (!connected)
                    {
                        Log(frame, FrameDirection.Received, requestSummary, endpoint, id, startedAt);
                        if (frame.Length < 11 || frame[4] != frame.Length - 5 || frame[5] != 0xE0)
                        {
                            throw new InvalidDataException("无效的 COTP 连接请求。");
                        }
                        response = frame.ToArray();
                        response[5] = 0xD0;
                        response[6] = frame[8];
                        response[7] = frame[9];
                        response[8] = 0;
                        response[9] = 1;
                        connected = true;
                    }
                    else
                    {
                        if (frame.Length < 17 || frame[4] != 2 || frame[5] != 0xF0 || frame[6] != 0x80)
                        {
                            Log(frame, FrameDirection.Received, requestSummary, endpoint, id, startedAt);
                            throw new InvalidDataException("不支持的 COTP 数据报文。");
                        }

                        FaultDecision decision = EvaluateFault(frame, endpoint, ip, id);
                        switch (decision.Action)
                        {
                            case FaultAction.SilentDrop:
                                Log(frame, FrameDirection.Received,
                                    $"{requestSummary} → 故障注入「{decision.RuleName}」：静默不响应", endpoint, id, startedAt);
                                continue;

                            case FaultAction.CloseConnection:
                                disconnectReason = $"故障规则「{decision.RuleName}」断开连接";
                                Log(frame, FrameDirection.Received,
                                    $"{requestSummary} → 故障注入「{decision.RuleName}」：断开连接", endpoint, id, startedAt);
                                return;

                            case FaultAction.ExceptionResponse:
                            {
                                ushort s7Error = BuildS7ErrorCode(decision.ExceptionCode);
                                Log(frame, FrameDirection.Received,
                                    $"{requestSummary} → 故障注入「{decision.RuleName}」：异常 0x{s7Error:X4}", endpoint, id, startedAt);
                                response = BuildS7ErrorFrame(ReadReference(frame), s7Error);
                                await stream.WriteAsync(response, timeout.Token).ConfigureAwait(false);
                                active.RecordSend(response.Length);
                                Log(response, FrameDirection.Sent,
                                    $"{requestSummary} 应答：故障注入「{decision.RuleName}」错误 0x{s7Error:X4}", endpoint, id, startedAt);
                                continue;
                            }

                            case FaultAction.DelayThenException:
                            {
                                await Task.Delay(decision.DelayMs, connectionToken).ConfigureAwait(false);
                                ushort s7Error = BuildS7ErrorCode(decision.ExceptionCode);
                                Log(frame, FrameDirection.Received,
                                    $"{requestSummary} → 故障注入「{decision.RuleName}」：延时 {decision.DelayMs} ms 后返回异常 0x{s7Error:X4}",
                                    endpoint, id, startedAt);
                                response = BuildS7ErrorFrame(ReadReference(frame), s7Error);
                                await stream.WriteAsync(response, connectionToken).ConfigureAwait(false);
                                active.RecordSend(response.Length);
                                Log(response, FrameDirection.Sent,
                                    $"{requestSummary} 应答：故障注入「{decision.RuleName}」错误 0x{s7Error:X4}", endpoint, id, startedAt);
                                continue;
                            }

                            case FaultAction.DelayThenPass:
                                await Task.Delay(decision.DelayMs, connectionToken).ConfigureAwait(false);
                                Log(frame, FrameDirection.Received,
                                    $"{requestSummary} → 故障注入「{decision.RuleName}」：延时 {decision.DelayMs} ms", endpoint, id, startedAt);
                                break;

                            default:
                                Log(frame, FrameDirection.Received, requestSummary, endpoint, id, startedAt);
                                break;
                        }

                        byte[] pdu = processor.Process(frame.AsSpan(7));
                        response = new byte[7 + pdu.Length];
                        response[0] = 3;
                        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2), (ushort)response.Length);
                        response[4] = 2;
                        response[5] = 0xF0;
                        response[6] = 0x80;
                        pdu.CopyTo(response, 7);
                    }

                    await stream.WriteAsync(response, connectionToken).ConfigureAwait(false);
                    active.RecordSend(response.Length);
                    string replySummary = requestSummary + " 应答";
                    if (response.Length >= 19 && response[7] == 0x32 && response[8] == 3)
                    {
                        ushort error = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(17));
                        replySummary += error == 0 ? "：已应答" : $"：错误 0x{error:X4}";
                        if (requestSummary.StartsWith("写入 ", StringComparison.Ordinal) && response.Length > 21)
                        {
                            replySummary += $"，项返回码 {Convert.ToHexString(response.AsSpan(21))}";
                        }
                    }
                    Log(response, FrameDirection.Sent, replySummary, endpoint, id, startedAt);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
            {
                if (active.IsForceDisconnected)
                {
                    disconnectReason = active.IsManualKick ? "管理员手动踢断" : "故障注入强制断连";
                    Log([], FrameDirection.Received,
                        active.IsManualKick ? "在线连接监视器：手动踢断连接" : "故障注入「强制断开当前连接」：断开连接",
                        endpoint, id, 0);
                }
                else if (serverToken.IsCancellationRequested)
                {
                    disconnectReason = "服务端停止";
                }
                else
                {
                    disconnectReason = ex is EndOfStreamException ? "客户端正常断开" : ex.Message;
                    Log([], FrameDirection.Received, $"连接关闭：{ex.Message}", endpoint, id, 0);
                }
            }
            finally
            {
                _activeClients.TryRemove(id, out _);
                active.DisconnectCts.Dispose();
                Interlocked.Decrement(ref _activeConnections);
                _connections.AddOrUpdate(ip, 0, (_, value) => Math.Max(0, value - 1));
                RaiseConnectionEvent(
                    active.IsForceDisconnected
                        ? ClientConnectionEventKind.ForceDisconnected
                        : ClientConnectionEventKind.Disconnected,
                    active,
                    disconnectReason);
            }
        }
    }

    private FaultDecision EvaluateFault(ReadOnlySpan<byte> frame, S7DeviceEndpoint endpoint, string remoteIp, long id)
    {
        if (!_faultInjector.Enabled)
        {
            return FaultDecision.Pass;
        }

        // 只拦截业务 Read Var (0x04) / Write Var (0x05)，保留 COTP 建连与 PDU 协商。
        if (frame.Length < 19 || frame[7] != 0x32 || frame[8] != 1 || frame[17] is not (4 or 5))
        {
            return FaultDecision.Pass;
        }

        byte functionCode = frame[17];
        ConnectionRole role = functionCode == 5 ? ConnectionRole.Write : ConnectionRole.Read;
        ushort address = 0;
        ushort quantity = 0;

        if (frame[18] > 0 && frame.Length >= 31)
        {
            ReadOnlySpan<byte> firstItem = frame.Slice(19, 12);
            int bitAddress = (firstItem[9] << 16) | (firstItem[10] << 8) | firstItem[11];
            int byteOffset = bitAddress / 8;
            address = (ushort)Math.Clamp(byteOffset, 0, ushort.MaxValue);
            quantity = BinaryPrimitives.ReadUInt16BigEndian(firstItem[4..]);
        }

        var faultContext = new FaultRequestContext(
            endpoint.Session.DeviceId,
            $"s7-{id}",
            remoteIp,
            role,
            functionCode,
            address,
            quantity);

        return _faultInjector.Decide(in faultContext);
    }

    private static ushort ReadReference(ReadOnlySpan<byte> frame)
        => frame.Length >= 13 ? BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(11, 2)) : (ushort)0;

    private static ushort BuildS7ErrorCode(byte exceptionCode)
        => (ushort)(0x8100 | exceptionCode);

    private static byte[] BuildS7ErrorFrame(ushort reference, ushort errorCode)
    {
        byte[] response = new byte[19];
        response[0] = 3;
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2), (ushort)response.Length);
        response[4] = 2;
        response[5] = 0xF0;
        response[6] = 0x80;
        response[7] = 0x32;
        response[8] = 3;
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(11), reference);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(17), errorCode);
        return response;
    }

    private static async Task<byte[]> ReadFrameAsync(NetworkStream stream, CancellationToken token)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
        if (header[0] != 3 || header[1] != 0 || length < 7 || length > 967)
        {
            throw new InvalidDataException("无效的 TPKT 头或长度。");
        }
        byte[] frame = new byte[length];
        header.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(4), token).ConfigureAwait(false);
        return frame;
    }

    private void Log(byte[] raw, FrameDirection direction, string summary, S7DeviceEndpoint endpoint, long id, long startedAt)
    {
        double latencyMs = startedAt > 0 ? Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds : 0;
        _frameLog.Add(new FrameLogEntry(
            DateTime.Now,
            $"s7-{id}",
            endpoint.Session.DeviceId,
            direction,
            $"[S7] {summary}（{raw.Length} 字节）",
            _recordRawFrames && raw.Length > 0 ? raw : null,
            latencyMs));
    }

    private static string DescribeRequest(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 19 || frame[7] != 0x32 || frame[8] != 1)
        {
            return "COTP 连接请求";
        }
        if (frame[17] == 0xF0)
        {
            return "协商 PDU";
        }
        if (frame[17] is not (4 or 5) || frame[18] == 0 || frame.Length < 19 + frame[18] * 12)
        {
            return "收到 S7 请求";
        }
        var addresses = new List<string>();
        for (int i = 0; i < frame[18]; i++)
        {
            var item = frame.Slice(19 + i * 12, 12);
            int db = BinaryPrimitives.ReadUInt16BigEndian(item[6..]);
            int bits = (item[9] << 16) | (item[10] << 8) | item[11];
            int count = BinaryPrimitives.ReadUInt16BigEndian(item[4..]);
            addresses.Add($"DB{db}.{bits / 8}，类型 {item[3]}，数量 {count}");
        }
        return (frame[17] == 5 ? "写入 " : "读取 ") + string.Join(" / ", addresses);
    }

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
            int endpointIndex,
            TcpClient client,
            string deviceId,
            string listenEndpointText,
            string remoteEndpointText,
            CancellationTokenSource disconnectCts)
        {
            Sequence = sequence;
            EndpointIndex = endpointIndex;
            Client = client;
            DeviceId = deviceId;
            SnapshotConnectionId = $"s7-{sequence}";
            ListenEndpointText = listenEndpointText;
            RemoteEndpointText = remoteEndpointText;
            DisconnectCts = disconnectCts;
            ConnectedAt = DateTimeOffset.Now;
            _lastActivityUtcTicks = ConnectedAt.UtcTicks;
        }

        public long Sequence { get; }

        public int EndpointIndex { get; }

        public TcpClient Client { get; }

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
                "S7",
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
