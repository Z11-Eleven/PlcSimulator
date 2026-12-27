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

    /// <summary>主动断开活跃客户端连接；deviceId 为空时断开全部连接，返回实际断开数。</summary>
    Task<int> DisconnectClientsAsync(string? deviceId = null) => Task.FromResult(0);
}
