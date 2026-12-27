using System.Net;

namespace PlcSimulator.Core.Protocol;

/// <summary>
/// 传输无关的协议服务端抽象。Modbus、Socket 与 S7 都实现它，
/// 宿主按配置的 protocol 字段实例化，互不影响。
/// </summary>
public interface IProtocolServer : IAsyncDisposable
{
    string ProtocolName { get; }

    IReadOnlyList<IPEndPoint> Endpoints { get; }

    bool IsRunning { get; }

    /// <summary>当前活跃的客户端连接数。</summary>
    int ActiveConnectionCount => 0;

    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync();

    /// <summary>主动断开活跃客户端连接；deviceId 为空时断开全部连接，manualKick 区分管理员手动断开与故障注入强制断连，返回实际断开数。</summary>
    Task<int> DisconnectClientsAsync(string? deviceId = null, bool manualKick = false) => Task.FromResult(0);

    /// <summary>获取当前全部在线客户端连接的快照列表。</summary>
    IReadOnlyList<ClientConnectionSnapshot> GetClientConnections() => [];

    /// <summary>按连接 ID 精确断开单个在线客户端连接，返回是否命中并触发断开。</summary>
    Task<bool> DisconnectClientAsync(string connectionId) => Task.FromResult(false);

    /// <summary>获取监听端点及其当前活跃连接数的只读汇总。</summary>
    IReadOnlyList<ListenEndpointSnapshot> GetListenEndpoints() => [];

    /// <summary>客户端连入、正常断开或被强制/手动踢断时触发的轻量通知。</summary>
    event Action<ClientConnectionEvent>? ConnectionEvent
    {
        add { }
        remove { }
    }
}
