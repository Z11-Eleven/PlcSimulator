namespace PlcSimulator.Core.Protocol;

/// <summary>单条在线客户端连接的只读快照。</summary>
public sealed record ClientConnectionSnapshot(
    string ConnectionId,
    string Protocol,
    string ListenEndpoint,
    string RemoteEndpoint,
    DateTimeOffset ConnectedAt,
    long BytesReceived,
    long BytesSent,
    long FramesReceived,
    long FramesSent,
    DateTimeOffset LastActivityAt,
    string? DeviceId = null);

/// <summary>单个监听端点的只读状态快照。</summary>
public sealed record ListenEndpointSnapshot(
    string Protocol,
    string Endpoint,
    string RoleOrDevice,
    int ActiveConnections);

/// <summary>客户端连接生命周期事件类型。</summary>
public enum ClientConnectionEventKind
{
    Connected,
    Disconnected,
    ForceDisconnected,
}

/// <summary>协议服务端发出的客户端连接变化事件（协议层不反向依赖 Hosting）。</summary>
public sealed record ClientConnectionEvent(
    ClientConnectionEventKind Kind,
    string ConnectionId,
    string Protocol,
    string ListenEndpoint,
    string RemoteEndpoint,
    string? DeviceId,
    string Reason);
