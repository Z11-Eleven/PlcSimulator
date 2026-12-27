using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PlcSimulator.Core.Faults;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Devices.Stations;

namespace PlcSimulator.Hosting.ControlApi;

/// <summary>
/// 零外部依赖的轻量本地 HTTP/1.1 JSON 控制 API 服务（纯内置 <see cref="TcpListener"/> 实现）：
/// 强制仅绑定 <see cref="IPAddress.Loopback"/>（127.0.0.1），默认关闭，免管理员 URLACL 权限。
/// </summary>
public sealed class LocalControlApiServer : IAsyncDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int ReadTimeoutMs = 5000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Func<IReadOnlyList<ControlApiSessionBinding>> _sessionsProvider;
    private readonly ControlApiOptions _options;
    private readonly ConcurrentDictionary<int, Task> _clientTasks = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _clientIdSeed;

    public LocalControlApiServer(
        Func<IReadOnlyList<ControlApiSessionBinding>> sessionsProvider,
        ControlApiOptions? options = null)
    {
        _sessionsProvider = sessionsProvider ?? throw new ArgumentNullException(nameof(sessionsProvider));
        _options = options ?? new ControlApiOptions();
    }

    public LocalControlApiServer(SimulatorHost host, string name = "default", ControlApiOptions? options = null)
        : this(() => [new ControlApiSessionBinding(name, string.Empty, host)], options)
    {
        ArgumentNullException.ThrowIfNull(host);
    }

    public bool IsRunning => _listener is not null;

    public int BoundPort { get; private set; }

    public string BaseUrl => IsRunning ? $"http://127.0.0.1:{BoundPort}" : string.Empty;

    public ControlApiOptions Options => _options;

    /// <summary>仅在 <paramref name="forceStart"/> 为 true 或 <see cref="ControlApiOptions.Enabled"/> 为 true 时启动。</summary>
    public Task StartAsync(int? portOverride = null, bool forceStart = true, CancellationToken cancellationToken = default)
    {
        if (IsRunning)
        {
            return Task.CompletedTask;
        }

        if (!forceStart && !_options.Enabled)
        {
            return Task.CompletedTask;
        }

        int port = portOverride ?? _options.Port;
        if (port < 0 || port > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(portOverride), $"端口必须在 0..65535 之间，实际：{port}");
        }

        // 强制仅绑定 IPAddress.Loopback (127.0.0.1)，严禁绑定 0.0.0.0 或外部网卡。
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();

        _listener = listener;
        BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _acceptLoop = AcceptLoopAsync(listener, _cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        TcpListener? listener = _listener;
        CancellationTokenSource? cts = _cts;
        Task? acceptLoop = _acceptLoop;

        _listener = null;
        _cts = null;
        _acceptLoop = null;
        BoundPort = 0;

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (listener is not null)
        {
            try
            {
                listener.Stop();
            }
            catch
            {
            }
        }

        if (acceptLoop is not null)
        {
            try
            {
                await acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        Task[] active = [.. _clientTasks.Values];
        if (active.Length > 0)
        {
            try
            {
                await Task.WhenAll(active).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        cts?.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }

            int id = Interlocked.Increment(ref _clientIdSeed);
            Task task = HandleClientSafeAsync(id, client, cancellationToken);
            _clientTasks[id] = task;
        }
    }

    private async Task HandleClientSafeAsync(int id, TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            using (client)
            {
                // 双重回环防线 1：拒绝任何非回环远端地址。
                if (client.Client.RemoteEndPoint is not IPEndPoint remoteEp || !IPAddress.IsLoopback(remoteEp.Address))
                {
                    return;
                }

                using NetworkStream stream = client.GetStream();
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readCts.CancelAfter(ReadTimeoutMs);

                HttpParseResult parsed = await ReadHttpRequestAsync(stream, _options.MaxRequestBodyBytes, readCts.Token).ConfigureAwait(false);
                if (parsed.ErrorStatus is int errStatus)
                {
                    await WriteJsonResponseAsync(stream, errStatus, new { ok = false, error = parsed.ErrorMessage }, cancellationToken).ConfigureAwait(false);
                    return;
                }

                HttpRequestData req = parsed.Request!;

                // 双重回环防线 2：严格校验 Host 头仅允许本机回环主机名/IP（拒绝缺失或空白 Host）。
                if (!req.Headers.TryGetValue("Host", out string? hostHeader) || !IsLoopbackHostHeader(hostHeader))
                {
                    await WriteJsonResponseAsync(stream, 403, new { ok = false, error = "仅允许本机回环地址访问（127.0.0.1 / localhost）。" }, cancellationToken).ConfigureAwait(false);
                    return;
                }

                (int status, object payload) = await DispatchAsync(req, cancellationToken).ConfigureAwait(false);
                await WriteJsonResponseAsync(stream, status, payload, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            // 客户端提前断开或读超时，安全吞掉不冲击监听主循环。
        }
        finally
        {
            _clientTasks.TryRemove(id, out _);
        }
    }

    private async Task<(int StatusCode, object Payload)> DispatchAsync(HttpRequestData request, CancellationToken cancellationToken)
    {
        string method = request.Method.ToUpperInvariant();
        string path = request.Path.TrimEnd('/');
        if (path.Length == 0)
        {
            path = "/";
        }

        // 1. GET /health
        if (string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase))
        {
            if (method != "GET")
            {
                return (405, new { ok = false, error = "仅支持 GET /health" });
            }

            IReadOnlyList<ControlApiSessionBinding> sessions = _sessionsProvider();
            return (200, new { ok = true, sessions = sessions.Count, boundPort = BoundPort });
        }

        // 2. GET /snapshots
        if (string.Equals(path, "/snapshots", StringComparison.OrdinalIgnoreCase))
        {
            if (method != "GET")
            {
                return (405, new { ok = false, error = "仅支持 GET /snapshots" });
            }

            return (200, BuildSnapshotsPayload(request.Query));
        }

        // 3. POST /faults/toggle
        if (string.Equals(path, "/faults/toggle", StringComparison.OrdinalIgnoreCase))
        {
            if (method != "POST")
            {
                return (405, new { ok = false, error = "仅支持 POST /faults/toggle" });
            }

            return HandleFaultToggle(request);
        }

        // 4. POST /stations/{no}/load | POST /stations/{no}/manual
        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 3 && string.Equals(segments[0], "stations", StringComparison.OrdinalIgnoreCase))
        {
            string stationNo = Uri.UnescapeDataString(segments[1]);
            string op = segments[2];

            if (string.Equals(op, "load", StringComparison.OrdinalIgnoreCase))
            {
                if (method != "POST")
                {
                    return (405, new { ok = false, error = "仅支持 POST /stations/{no}/load" });
                }

                return await HandleStationLoadAsync(stationNo, request, cancellationToken).ConfigureAwait(false);
            }

            if (string.Equals(op, "manual", StringComparison.OrdinalIgnoreCase))
            {
                if (method != "POST")
                {
                    return (405, new { ok = false, error = "仅支持 POST /stations/{no}/manual" });
                }

                return await HandleStationManualAsync(stationNo, request, cancellationToken).ConfigureAwait(false);
            }
        }

        return (404, new { ok = false, error = $"未找到接口：{request.Path}" });
    }

    private object BuildSnapshotsPayload(Dictionary<string, string> query)
    {
        query.TryGetValue("session", out string? sessionFilter);
        query.TryGetValue("deviceId", out string? deviceFilter);

        IReadOnlyList<ControlApiSessionBinding> bindings = _sessionsProvider();
        List<object> sessionItems = [];

        foreach (ControlApiSessionBinding binding in bindings)
        {
            if (!string.IsNullOrWhiteSpace(sessionFilter)
                && !string.Equals(binding.Name, sessionFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            SimulatorHost host = binding.Host;
            var stations = host.Engine.Snapshots()
                .Where(s => string.IsNullOrWhiteSpace(deviceFilter)
                    || string.Equals(s.DeviceId, deviceFilter, StringComparison.OrdinalIgnoreCase))
                .Select(static s => new
                {
                    deviceId = s.DeviceId,
                    stationNo = s.StationNo,
                    name = s.StationName,
                    state = s.State.ToString(),
                    stateText = s.StateText,
                    loaded = s.Loaded,
                    manual = s.Manual,
                    fault = s.Fault,
                    barcode = s.Barcode,
                    taskCode = s.TaskDisplay,
                    lastEvent = s.LastEvent,
                })
                .ToList();

            var srms = host.Engine.DeviceMachines
                .OfType<SrmMachine>()
                .Where(m => string.IsNullOrWhiteSpace(deviceFilter)
                    || string.Equals(m.DeviceId, deviceFilter, StringComparison.OrdinalIgnoreCase))
                .Select(static m => new
                {
                    deviceId = m.DeviceId,
                    manual = m.Manual,
                    fireAlarm = m.FireAlarm,
                    faulted = m.Faulted,
                    hasActiveAlarms = m.Runtime.HasActiveAlarms,
                    lastEvent = m.LastEvent,
                })
                .ToList();

            IFaultInjector faultInjector = host.FaultInjector;
            sessionItems.Add(new
            {
                name = binding.Name,
                running = host.IsRunning,
                activeConnections = host.ActiveConnectionCount,
                endpoints = host.ConfiguredEndpoints,
                faultInjection = new
                {
                    globalEnabled = faultInjector.GlobalEnabled,
                    totalRules = faultInjector.Rules.Count,
                    activeRules = faultInjector.Rules.Count(static r => r.RuntimeEnabled),
                },
                stations,
                srms,
            });
        }

        return new
        {
            ok = true,
            timestampUtc = DateTime.UtcNow,
            sessions = sessionItems,
        };
    }

    private async Task<(int StatusCode, object Payload)> HandleStationLoadAsync(
        string stationNo,
        HttpRequestData request,
        CancellationToken cancellationToken)
    {
        if (!TryParseOptionalBody<StationLoadBody>(request.Body, out StationLoadBody? body, out string? parseError))
        {
            return (400, new { ok = false, error = parseError });
        }

        string? sessionFilter = body?.Session ?? GetQueryValue(request.Query, "session");
        string? deviceFilter = body?.DeviceId ?? GetQueryValue(request.Query, "deviceId");

        if (!TryFindStation(stationNo, sessionFilter, deviceFilter, out ControlApiSessionBinding? binding, out ConveyorStationMachine? machine))
        {
            return (404, new { ok = false, error = $"找不到站台：{stationNo}" });
        }

        bool richPayload = body is not null
            && (!string.IsNullOrWhiteSpace(body.Barcode)
                || body.GoodsType.HasValue
                || !string.IsNullOrWhiteSpace(body.TaskCode)
                || !string.IsNullOrWhiteSpace(body.ToStationNo));

        (bool ok, string message, StationSnapshot snapshot) = await RunOnEngineAsync(binding!.Host, () =>
        {
            if (richPayload)
            {
                bool injected = machine!.TryInjectCargo(
                    body!.Barcode,
                    body.GoodsType ?? 0,
                    body.TaskCode,
                    body.ToStationNo,
                    out string err);
                return (injected, injected ? "上货成功" : err, machine.Snapshot());
            }

            machine!.SetLoaded(true);
            return (true, "已置为有货", machine.Snapshot());
        }, cancellationToken).ConfigureAwait(false);

        return ok
            ? (200, new
            {
                ok = true,
                session = binding.Name,
                stationNo = snapshot.StationNo,
                state = snapshot.State.ToString(),
                loaded = snapshot.Loaded,
                barcode = snapshot.Barcode,
                taskCode = snapshot.TaskDisplay,
                message,
            })
            : (400, new { ok = false, error = message });
    }

    private async Task<(int StatusCode, object Payload)> HandleStationManualAsync(
        string stationNo,
        HttpRequestData request,
        CancellationToken cancellationToken)
    {
        if (!TryParseOptionalBody<StationManualBody>(request.Body, out StationManualBody? body, out string? parseError))
        {
            return (400, new { ok = false, error = parseError });
        }

        string? sessionFilter = body?.Session ?? GetQueryValue(request.Query, "session");
        string? deviceFilter = body?.DeviceId ?? GetQueryValue(request.Query, "deviceId");

        if (!TryFindStation(stationNo, sessionFilter, deviceFilter, out ControlApiSessionBinding? binding, out ConveyorStationMachine? machine))
        {
            return (404, new { ok = false, error = $"找不到站台：{stationNo}" });
        }

        bool manual = body?.Manual ?? true;
        StationSnapshot snapshot = await RunOnEngineAsync(binding!.Host, () =>
        {
            machine!.SetManual(manual);
            return machine.Snapshot();
        }, cancellationToken).ConfigureAwait(false);

        return (200, new
        {
            ok = true,
            session = binding.Name,
            stationNo = snapshot.StationNo,
            manual = snapshot.Manual,
            state = snapshot.State.ToString(),
        });
    }

    private (int StatusCode, object Payload) HandleFaultToggle(HttpRequestData request)
    {
        if (!TryParseOptionalBody<FaultToggleBody>(request.Body, out FaultToggleBody? body, out string? parseError))
        {
            return (400, new { ok = false, error = parseError });
        }

        string? sessionFilter = body?.Session ?? GetQueryValue(request.Query, "session");
        IReadOnlyList<ControlApiSessionBinding> bindings = _sessionsProvider();
        ControlApiSessionBinding? target = ResolveSessionForFault(bindings, sessionFilter);
        if (target is null)
        {
            return (404, new { ok = false, error = "当前没有可操作的会话" });
        }

        IFaultInjector injector = target.Host.FaultInjector;
        if (string.IsNullOrWhiteSpace(body?.RuleName))
        {
            bool next = body?.Enabled ?? !injector.GlobalEnabled;
            injector.SetGlobalEnabled(next);
            return (200, new
            {
                ok = true,
                session = target.Name,
                globalEnabled = injector.GlobalEnabled,
            });
        }

        IReadOnlyList<FaultRuleStatus> rules = injector.Rules;
        for (int i = 0; i < rules.Count; i++)
        {
            if (string.Equals(rules[i].Name, body.RuleName, StringComparison.OrdinalIgnoreCase))
            {
                bool next = body.Enabled ?? !rules[i].RuntimeEnabled;
                injector.SetRuleEnabledAt(i, next);
                return (200, new
                {
                    ok = true,
                    session = target.Name,
                    ruleName = rules[i].Name,
                    ruleEnabled = next,
                    globalEnabled = injector.GlobalEnabled,
                });
            }
        }

        return (404, new { ok = false, error = $"找不到故障规则：{body.RuleName}" });
    }

    private bool TryFindStation(
        string stationNo,
        string? sessionFilter,
        string? deviceFilter,
        out ControlApiSessionBinding? matchedBinding,
        out ConveyorStationMachine? matchedMachine)
    {
        IReadOnlyList<ControlApiSessionBinding> bindings = _sessionsProvider();
        // 优先匹配运行中的会话，再回退到已加载会话。
        IEnumerable<ControlApiSessionBinding> ordered = bindings
            .Where(b => string.IsNullOrWhiteSpace(sessionFilter)
                || string.Equals(b.Name, sessionFilter, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static b => b.Host.IsRunning);

        foreach (ControlApiSessionBinding binding in ordered)
        {
            ConveyorStationMachine? machine = binding.Host.Engine.Find(stationNo);
            if (machine is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(deviceFilter)
                && !string.Equals(machine.Station.Device.Config.Id, deviceFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matchedBinding = binding;
            matchedMachine = machine;
            return true;
        }

        matchedBinding = null;
        matchedMachine = null;
        return false;
    }

    private static ControlApiSessionBinding? ResolveSessionForFault(
        IReadOnlyList<ControlApiSessionBinding> bindings,
        string? sessionFilter)
    {
        if (!string.IsNullOrWhiteSpace(sessionFilter))
        {
            return bindings.FirstOrDefault(b => string.Equals(b.Name, sessionFilter, StringComparison.OrdinalIgnoreCase));
        }

        return bindings.FirstOrDefault(static b => b.Host.IsRunning) ?? bindings.FirstOrDefault();
    }

    private static async Task<T> RunOnEngineAsync<T>(
        SimulatorHost host,
        Func<T> func,
        CancellationToken cancellationToken)
    {
        if (!host.Engine.IsRunning)
        {
            return func();
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.Enqueue(() =>
        {
            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        using CancellationTokenRegistration reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        return await tcs.Task.ConfigureAwait(false);
    }

    private static bool TryParseOptionalBody<T>(string body, out T? parsed, out string? error)
    {
        parsed = default;
        error = null;
        if (string.IsNullOrWhiteSpace(body))
        {
            return true;
        }

        try
        {
            parsed = JsonSerializer.Deserialize<T>(body, JsonOptions);
            return true;
        }
        catch (JsonException)
        {
            error = "请求体不是合法的 JSON 格式。";
            return false;
        }
    }

    private static string? GetQueryValue(Dictionary<string, string> query, string key)
        => query.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    internal static bool IsLoopbackHostHeader(string? hostHeader)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
        {
            return false;
        }

        string value = hostHeader.Trim();

        if (value.StartsWith('['))
        {
            if (string.Equals(value, "[::1]", StringComparison.Ordinal))
            {
                return true;
            }

            if (value.StartsWith("[::1]:", StringComparison.Ordinal))
            {
                return IsValidPort(value[6..]);
            }

            return false;
        }

        int colonIdx = value.IndexOf(':');
        string hostOnly;
        if (colonIdx >= 0)
        {
            if (value.IndexOf(':', colonIdx + 1) >= 0)
            {
                return false;
            }

            if (!IsValidPort(value[(colonIdx + 1)..]))
            {
                return false;
            }

            hostOnly = value[..colonIdx];
        }
        else
        {
            hostOnly = value;
        }

        return string.Equals(hostOnly, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hostOnly, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidPort(string portText)
    {
        if (portText.Length == 0 || portText.Length > 5)
        {
            return false;
        }

        for (int i = 0; i < portText.Length; i++)
        {
            char ch = portText[i];
            if (ch < '0' || ch > '9')
            {
                return false;
            }
        }

        return int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            && port >= 1
            && port <= 65535;
    }

    private static async Task<HttpParseResult> ReadHttpRequestAsync(
        NetworkStream stream,
        int maxBodyBytes,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[4096];
        using var headerMem = new MemoryStream();
        int headerEnd = -1;

        while (headerEnd < 0)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                return HttpParseResult.Fail(400, "空 HTTP 请求。");
            }

            headerMem.Write(buffer, 0, read);
            if (headerMem.Length > MaxHeaderBytes)
            {
                return HttpParseResult.Fail(431, "HTTP 请求头超出大小限制。");
            }

            headerEnd = FindHeaderTerminator(headerMem.GetBuffer(), (int)headerMem.Length);
        }

        byte[] all = headerMem.GetBuffer();
        int totalRead = (int)headerMem.Length;
        string headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            return HttpParseResult.Fail(400, "缺少请求行。");
        }

        string[] parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return HttpParseResult.Fail(400, "请求行格式错误。");
        }

        string method = parts[0];
        string rawTarget = parts[1];
        string path = rawTarget;
        Dictionary<string, string> query = new(StringComparer.OrdinalIgnoreCase);
        int qIdx = rawTarget.IndexOf('?');
        if (qIdx >= 0)
        {
            path = rawTarget[..qIdx];
            ParseQueryString(rawTarget[(qIdx + 1)..], query);
        }

        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        int contentLength = 0;
        if (headers.TryGetValue("Content-Length", out string? lenStr))
        {
            if (!int.TryParse(lenStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength) || contentLength < 0)
            {
                return HttpParseResult.Fail(400, "非法的 Content-Length 请求头。");
            }

            if (contentLength > maxBodyBytes)
            {
                return HttpParseResult.Fail(413, $"请求体大小超过上限（{maxBodyBytes} 字节）。");
            }
        }

        int bodyStart = headerEnd + 4;
        int alreadyHave = Math.Max(0, totalRead - bodyStart);
        byte[] bodyBytes = contentLength > 0 ? new byte[contentLength] : [];
        if (contentLength > 0)
        {
            int copied = Math.Min(alreadyHave, contentLength);
            if (copied > 0)
            {
                Buffer.BlockCopy(all, bodyStart, bodyBytes, 0, copied);
            }

            int offset = copied;
            while (offset < contentLength)
            {
                int read = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    return HttpParseResult.Fail(400, "HTTP 请求体不完整。");
                }

                offset += read;
            }
        }

        string bodyText = bodyBytes.Length > 0 ? Encoding.UTF8.GetString(bodyBytes) : string.Empty;
        return HttpParseResult.Success(new HttpRequestData(method, path, query, headers, bodyText));
    }

    private static int FindHeaderTerminator(byte[] data, int length)
    {
        for (int i = 0; i <= length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static void ParseQueryString(string rawQuery, Dictionary<string, string> target)
    {
        foreach (string pair in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0)
            {
                string key = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
                string val = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                target[key] = val;
            }
        }
    }

    private static async Task WriteJsonResponseAsync(
        NetworkStream stream,
        int statusCode,
        object payload,
        CancellationToken cancellationToken)
    {
        string reason = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            413 => "Payload Too Large",
            431 => "Request Header Fields Too Large",
            _ => "Internal Server Error",
        };

        byte[] bodyBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOptions));
        string header = $"HTTP/1.1 {statusCode} {reason}\r\n"
            + "Content-Type: application/json; charset=utf-8\r\n"
            + $"Content-Length: {bodyBytes.Length}\r\n"
            + "Connection: close\r\n"
            + "X-Content-Type-Options: nosniff\r\n\r\n";

        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed record HttpRequestData(
        string Method,
        string Path,
        Dictionary<string, string> Query,
        Dictionary<string, string> Headers,
        string Body);

    private sealed record HttpParseResult(HttpRequestData? Request, int? ErrorStatus, string ErrorMessage)
    {
        public static HttpParseResult Success(HttpRequestData req) => new(req, null, string.Empty);

        public static HttpParseResult Fail(int status, string message) => new(null, status, message);
    }

    private sealed class StationLoadBody
    {
        public string? Barcode { get; set; }

        public long? GoodsType { get; set; }

        public string? TaskCode { get; set; }

        public string? ToStationNo { get; set; }

        public string? DeviceId { get; set; }

        public string? Session { get; set; }
    }

    private sealed class StationManualBody
    {
        public bool? Manual { get; set; }

        public string? DeviceId { get; set; }

        public string? Session { get; set; }
    }

    private sealed class FaultToggleBody
    {
        public bool? Enabled { get; set; }

        public string? RuleName { get; set; }

        public string? Session { get; set; }
    }
}
