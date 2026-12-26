using System.Buffers.Binary;

namespace PlcSimulator.Core.Frames;

public enum FrameDirection
{
    Received,
    Sent,
}

/// <summary>一次报文收发的记录。原始字节只在开启 rawFrames 时填充。</summary>
public readonly record struct FrameLogEntry(
    DateTime Timestamp,
    string ConnectionId,
    string DeviceId,
    FrameDirection Direction,
    string Summary,
    byte[]? Raw,
    double LatencyMs)
{
    public string DirectionText => Direction == FrameDirection.Received ? "→" : "←";

    /// <summary>识别报文所属协议标签：S7 / Modbus / Socket / Other。</summary>
    public string ProtocolTag => DetectProtocolTag();

    /// <summary>是否属于写入类报文（全协议：Modbus 写功能码、S7 写入、Socket 指令帧）。</summary>
    public bool IsWriteFrame => DetectIsWriteFrame();

    /// <summary>是否属于故障注入命中、协议异常响应或传输错误报文。</summary>
    public bool IsFaultOrError => DetectIsFaultOrError();

    private string DetectProtocolTag()
    {
        string summary = Summary ?? string.Empty;
        string connection = ConnectionId ?? string.Empty;

        if (summary.StartsWith("[S7]", StringComparison.OrdinalIgnoreCase)
            || connection.StartsWith("s7-", StringComparison.OrdinalIgnoreCase))
        {
            return "S7";
        }

        if (summary.Contains("FC=0x", StringComparison.OrdinalIgnoreCase)
            || summary.Contains("MBAP", StringComparison.OrdinalIgnoreCase))
        {
            return "Modbus";
        }

        if (summary.Contains("指令帧", StringComparison.Ordinal)
            || summary.Contains("状态帧", StringComparison.Ordinal)
            || summary.Contains("报警帧", StringComparison.Ordinal)
            || summary.Contains("轮询字节", StringComparison.Ordinal))
        {
            return "Socket";
        }

        if (Raw is { Length: >= 7 } raw && raw[0] == 3 && raw[1] == 0
            && BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(2)) == raw.Length)
        {
            return "S7";
        }

        if (TryGetModbusFunctionCode(Raw, out _))
        {
            return "Modbus";
        }

        return "Other";
    }

    private bool DetectIsWriteFrame()
    {
        string protocol = ProtocolTag;
        string summary = Summary ?? string.Empty;

        if (protocol == "S7")
        {
            if (summary.Contains("写入 ", StringComparison.Ordinal))
            {
                return true;
            }

            if (Raw is { Length: >= 18 } raw && raw[7] == 0x32)
            {
                int paramOffset = raw[8] == 3 ? 19 : 17;
                if (raw.Length > paramOffset && raw[paramOffset] == 5)
                {
                    return true;
                }
            }

            return false;
        }

        if (protocol == "Modbus")
        {
            if (TryGetModbusFunctionCode(Raw, out byte fc))
            {
                byte baseFc = (byte)(fc & 0x7F);
                return baseFc is 0x05 or 0x06 or 0x0F or 0x10 or 0x17;
            }

            return summary.Contains("FC=0x05", StringComparison.OrdinalIgnoreCase)
                || summary.Contains("FC=0x06", StringComparison.OrdinalIgnoreCase)
                || summary.Contains("FC=0x0F", StringComparison.OrdinalIgnoreCase)
                || summary.Contains("FC=0x10", StringComparison.OrdinalIgnoreCase)
                || summary.Contains("FC=0x17", StringComparison.OrdinalIgnoreCase)
                || summary.Contains("写请求", StringComparison.Ordinal);
        }

        if (protocol == "Socket")
        {
            return summary.StartsWith("指令帧", StringComparison.Ordinal);
        }

        return summary.Contains("写入", StringComparison.Ordinal)
            || summary.Contains("指令帧", StringComparison.Ordinal);
    }

    private bool DetectIsFaultOrError()
    {
        string summary = Summary ?? string.Empty;
        if (summary.Contains("故障", StringComparison.Ordinal)
            || summary.Contains("异常", StringComparison.Ordinal)
            || summary.Contains("错误", StringComparison.Ordinal)
            || summary.Contains("失败", StringComparison.Ordinal)
            || summary.Contains("非法", StringComparison.Ordinal)
            || summary.Contains("断开连接", StringComparison.Ordinal)
            || summary.Contains("静默不响应", StringComparison.Ordinal)
            || summary.Contains("已达上限", StringComparison.Ordinal))
        {
            return true;
        }

        string protocol = ProtocolTag;
        if (protocol == "Modbus" && TryGetModbusFunctionCode(Raw, out byte fc) && (fc & 0x80) != 0)
        {
            return true;
        }

        if (protocol == "S7" && Raw is { Length: >= 19 } raw && raw[7] == 0x32 && raw[8] == 3)
        {
            ushort err = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(17));
            if (err != 0)
            {
                return true;
            }

            if (raw.Length > 21 && raw[19] == 5 && raw[21] != 0xFF)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool HasMbapHeader(ReadOnlySpan<byte> raw)
        => raw.Length >= 9
            && raw[2] == 0
            && raw[3] == 0
            && BinaryPrimitives.ReadUInt16BigEndian(raw[4..]) == raw.Length - 6;

    private static bool TryGetModbusFunctionCode(byte[]? raw, out byte functionCode)
    {
        functionCode = 0;
        if (raw is null || raw.Length == 0)
        {
            return false;
        }

        int pduOffset = HasMbapHeader(raw) ? 7 : 0;
        if (raw.Length <= pduOffset)
        {
            return false;
        }

        byte candidate = raw[pduOffset];
        byte baseFc = (byte)(candidate & 0x7F);
        if (baseFc is 0x01 or 0x02 or 0x03 or 0x04 or 0x05 or 0x06 or 0x0F or 0x10 or 0x17)
        {
            functionCode = candidate;
            return true;
        }

        return false;
    }
}

/// <summary>报文日志接收端。GUI 与文件落盘都通过它订阅，协议层不认识具体实现。</summary>
public interface IFrameLog
{
    void Add(in FrameLogEntry entry);

    event EventHandler<FrameLogEntry>? EntryAdded;
}

/// <summary>丢弃全部记录的实现，用于纯命令行与测试场景。</summary>
public sealed class NullFrameLog : IFrameLog
{
    public static readonly NullFrameLog Instance = new();

    public event EventHandler<FrameLogEntry>? EntryAdded
    {
        add { }
        remove { }
    }

    public void Add(in FrameLogEntry entry)
    {
    }
}
