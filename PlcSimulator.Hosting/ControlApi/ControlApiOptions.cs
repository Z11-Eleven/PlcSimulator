namespace PlcSimulator.Hosting.ControlApi;

/// <summary>
/// 本地 HTTP 控制 API 配置项：
/// 默认关闭，仅绑定本机回环地址 <c>127.0.0.1</c>，严禁暴露到非回环网卡。
/// </summary>
public sealed class ControlApiOptions
{
    public const int DefaultPort = 18080;
    public const int DefaultMaxRequestBodyBytes = 64 * 1024;

    /// <summary>是否启用本地控制 API（默认 false）。</summary>
    public bool Enabled { get; set; }

    /// <summary>监听端口（传 0 表示由操作系统分配空闲端口，便于测试）。</summary>
    public int Port { get; set; } = DefaultPort;

    /// <summary>单个 HTTP 请求体最大允许字节数（默认 64KB）。</summary>
    public int MaxRequestBodyBytes { get; set; } = DefaultMaxRequestBodyBytes;
}

/// <summary>暴露给本地控制 API 的单个会话绑定。</summary>
public sealed record ControlApiSessionBinding(
    string Name,
    string Path,
    SimulatorHost Host);
