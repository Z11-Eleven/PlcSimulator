namespace PlcSimulator.Protocol.Socket;

public sealed class SocketServerOptions
{
    /// <summary>同一监听端口上，每个客户端 IP 的连接上限。</summary>
    public int MaxConnectionsPerIp { get; init; } = 8;

    public bool NoDelay { get; init; } = true;

    public bool RecordRawFrames { get; init; } = true;

    /// <summary>状态口和报警口的空闲关闭时间。指令口不因空闲而关闭。</summary>
    public int IdleTimeoutMs { get; init; } = 300_000;
}
