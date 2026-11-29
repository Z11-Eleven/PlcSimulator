using System.Globalization;
using PlcSimulator.Core.ByteOrder;

namespace PlcSimulator.Core.Protocols;

/// <summary>
/// 堆垛机报文的编解码。纯函数：不碰 socket，也不持有状态。
/// </summary>
public static class SrmFrames
{
    /// <summary>状态区里最大字段偏移 + 1。</summary>
    private const int MinStatusBytes = 23;

    /// <summary>
    /// 解析 WCS 发来的 26 字节指令帧。长度不足时返回 false，不抛异常。
    /// </summary>
    public static bool TryParseCommand(ReadOnlySpan<byte> frame, out SrmCommand command)
    {
        command = default;

        if (frame.Length < SrmLayout.CommandFrameLength)
        {
            return false;
        }

        return TryParseCommandPayload(frame[SrmLayout.CommandPayloadOffset..], out command);
    }

    /// <summary>解析原有的 23 字节业务负载，Socket 与 S7 共用同一套字段。</summary>
    public static bool TryParseCommandPayload(ReadOnlySpan<byte> payload, out SrmCommand command)
    {
        command = default;
        if (payload.Length < SrmLayout.CommandAreaLength)
        {
            return false;
        }

        command = new SrmCommand(
            Fork1TaskNum: ReadU16(payload, 2),
            Fork2TaskNum: ReadU16(payload, 0),
            CommandType: payload[4],
            ForkNo: payload[7],
            Fork1GoodsType: payload[5],
            Fork2GoodsType: payload[6],
            ActionPoint: payload[8],
            Aisle: payload[9],
            Row: payload[10],
            Column: payload[11],
            Cell: payload[12],
            Level: payload[13],
            Depth: payload[14],
            FireFlag: payload[19],
            Face1: payload[21],
            Face2: payload[22]);

        return true;
    }

    /// <summary>
    /// 按 WCS 的组帧方式生成一条 26 字节指令帧（前导两字节为 0，
    /// 对应 <c>NTIScBLL.cs:2250-2254</c> 的 <c>new byte[26]</c> + 偏移 2 拷贝）。
    /// 供命令行驱动器与测试扮演 WCS 时使用。
    /// </summary>
    public static void BuildCommandFrame(in SrmCommand command, Span<byte> destination)
    {
        if (destination.Length < SrmLayout.CommandFrameLength)
        {
            throw new ArgumentException(
                $"指令帧至少需要 {SrmLayout.CommandFrameLength} 字节，实际 {destination.Length} 字节。",
                nameof(destination));
        }

        destination[..SrmLayout.CommandFrameLength].Clear();
        Span<byte> payload = destination[SrmLayout.CommandPayloadOffset..];

        WriteU16(payload, 0, command.Fork2TaskNum);
        WriteU16(payload, 2, command.Fork1TaskNum);
        payload[4] = command.CommandType;
        payload[5] = command.Fork1GoodsType;
        payload[6] = command.Fork2GoodsType;
        payload[7] = command.ForkNo;
        payload[8] = command.ActionPoint;
        payload[9] = command.Aisle;
        payload[10] = command.Row;
        payload[11] = command.Column;
        payload[12] = command.Cell;
        payload[13] = command.Level;
        payload[14] = command.Depth;
        payload[19] = command.FireFlag;
        payload[21] = command.Face1;
        payload[22] = command.Face2;
    }

    /// <summary>
    /// 把一套状态值编码进状态区。偏移 0..2 是保留字节（WCS 的解析器从不读取），恒为 0。
    /// </summary>
    public static void WriteStatus(Span<byte> destination, in SrmStatusValues values)
    {
        if (destination.Length < MinStatusBytes)
        {
            throw new ArgumentException(
                $"状态区至少需要 {MinStatusBytes} 字节，实际 {destination.Length} 字节。",
                nameof(destination));
        }

        destination[0] = 0;
        destination[1] = 0;

        WriteU16(destination, 2, values.Fork2TaskNum);
        WriteU16(destination, 4, values.Fork1TaskNum);
        destination[6] = values.FunctionReport;
        destination[7] = values.FunctionMode;
        destination[8] = values.ForkStatus;
        destination[9] = values.ActiveFork;
        destination[10] = values.ActionPoint;
        destination[11] = values.Aisle;
        destination[12] = values.Row;
        destination[13] = values.Column;
        destination[14] = values.Cell;
        destination[15] = values.Level;
        destination[16] = values.Depth;
        destination[18] = values.PhotoSensor;
        destination[20] = values.Face1;
        destination[21] = values.Face2;
        destination[22] = values.FireAlarm;
    }

    private static ushort ReadU16(ReadOnlySpan<byte> buffer, int offset)
        => (ushort)((buffer[offset] << 8) | buffer[offset + 1]);

    private static void WriteU16(Span<byte> buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)(value >> 8);
        buffer[offset + 1] = (byte)(value & 0xFF);
    }

    // ---- 数据驱动（自定义协议）编解码 ----

    public static bool TryParseCommand(
        ProtocolDefinition protocol,
        ReadOnlySpan<byte> frame,
        out SrmRuntimeCommand command,
        ByteOrderPolicy? devicePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        command = default;

        int payloadOffset = protocol.GetArea("command")?.PayloadOffset ?? 0;
        if (frame.Length < payloadOffset)
        {
            return false;
        }

        return TryParseCommandPayload(protocol, frame[payloadOffset..], out command, devicePolicy);
    }

    public static bool TryParseCommandPayload(
        ProtocolDefinition protocol,
        ReadOnlySpan<byte> payload,
        out SrmRuntimeCommand command,
        ByteOrderPolicy? devicePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        command = default;

        int required = protocol.GetAreaRequiredBytes("command");
        if (payload.Length < required)
        {
            return false;
        }

        SrmSemanticsConfig srm = protocol.SrmSemantics ?? new SrmSemanticsConfig();

        command = new SrmRuntimeCommand(
            Fork1TaskNum: ReadCode(protocol, "command", srm.CommandFork1TaskField, payload, devicePolicy),
            Fork2TaskNum: ReadCode(protocol, "command", srm.CommandFork2TaskField, payload, devicePolicy),
            CommandType: ReadInt(protocol, "command", srm.CommandTypeField, payload, devicePolicy),
            ForkNo: ReadInt(protocol, "command", srm.CommandForkNoField, payload, devicePolicy),
            Fork1GoodsType: ReadInt(protocol, "command", srm.CommandFork1GoodsTypeField, payload, devicePolicy),
            Fork2GoodsType: ReadInt(protocol, "command", srm.CommandFork2GoodsTypeField, payload, devicePolicy),
            ActionPoint: ReadInt(protocol, "command", srm.CommandActionPointField, payload, devicePolicy),
            Aisle: ReadInt(protocol, "command", srm.CommandAisleField, payload, devicePolicy),
            Row: ReadInt(protocol, "command", srm.CommandRowField, payload, devicePolicy),
            Column: ReadInt(protocol, "command", srm.CommandColumnField, payload, devicePolicy),
            Cell: ReadInt(protocol, "command", srm.CommandCellField, payload, devicePolicy),
            Level: ReadInt(protocol, "command", srm.CommandLevelField, payload, devicePolicy),
            Depth: ReadInt(protocol, "command", srm.CommandDepthField, payload, devicePolicy),
            FireFlag: ReadFlagOrInt(protocol, "command", srm.CommandFireFlagField, payload, devicePolicy),
            Face1: ReadInt(protocol, "command", srm.CommandFace1Field, payload, devicePolicy),
            Face2: ReadInt(protocol, "command", srm.CommandFace2Field, payload, devicePolicy));

        return true;
    }

    public static void BuildCommandFrame(
        ProtocolDefinition protocol,
        in SrmRuntimeCommand command,
        Span<byte> destination,
        ByteOrderPolicy? devicePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(protocol);

        int payloadOffset = protocol.GetArea("command")?.PayloadOffset ?? 0;
        int required = Math.Max(1, protocol.GetAreaRequiredBytes("command"));
        int minFrameLength = payloadOffset + required;

        if (destination.Length < minFrameLength)
        {
            throw new ArgumentException(
                $"指令帧至少需要 {minFrameLength} 字节，实际 {destination.Length} 字节。",
                nameof(destination));
        }

        destination[..minFrameLength].Clear();
        BuildCommandPayload(protocol, command, destination[payloadOffset..], devicePolicy);
    }

    public static void BuildCommandPayload(
        ProtocolDefinition protocol,
        in SrmRuntimeCommand command,
        Span<byte> destination,
        ByteOrderPolicy? devicePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(protocol);

        int required = protocol.GetAreaRequiredBytes("command");
        if (destination.Length < required)
        {
            throw new ArgumentException(
                $"指令负载至少需要 {required} 字节，实际 {destination.Length} 字节。",
                nameof(destination));
        }

        SrmSemanticsConfig srm = protocol.SrmSemantics ?? new SrmSemanticsConfig();

        WriteCode(protocol, "command", srm.CommandFork1TaskField, destination, command.Fork1TaskNum, devicePolicy);
        WriteCode(protocol, "command", srm.CommandFork2TaskField, destination, command.Fork2TaskNum, devicePolicy);
        WriteInt(protocol, "command", srm.CommandTypeField, destination, command.CommandType, devicePolicy);
        WriteInt(protocol, "command", srm.CommandForkNoField, destination, command.ForkNo, devicePolicy);
        WriteInt(protocol, "command", srm.CommandFork1GoodsTypeField, destination, command.Fork1GoodsType, devicePolicy);
        WriteInt(protocol, "command", srm.CommandFork2GoodsTypeField, destination, command.Fork2GoodsType, devicePolicy);
        WriteInt(protocol, "command", srm.CommandActionPointField, destination, command.ActionPoint, devicePolicy);
        WriteInt(protocol, "command", srm.CommandAisleField, destination, command.Aisle, devicePolicy);
        WriteInt(protocol, "command", srm.CommandRowField, destination, command.Row, devicePolicy);
        WriteInt(protocol, "command", srm.CommandColumnField, destination, command.Column, devicePolicy);
        WriteInt(protocol, "command", srm.CommandCellField, destination, command.Cell, devicePolicy);
        WriteInt(protocol, "command", srm.CommandLevelField, destination, command.Level, devicePolicy);
        WriteInt(protocol, "command", srm.CommandDepthField, destination, command.Depth, devicePolicy);
        WriteInt(protocol, "command", srm.CommandFireFlagField, destination, command.FireFlag, devicePolicy);
        WriteInt(protocol, "command", srm.CommandFace1Field, destination, command.Face1, devicePolicy);
        WriteInt(protocol, "command", srm.CommandFace2Field, destination, command.Face2, devicePolicy);
    }

    public static void WriteStatus(
        ProtocolDefinition protocol,
        Span<byte> destination,
        in SrmRuntimeStatus values,
        ByteOrderPolicy? devicePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(protocol);

        int required = protocol.GetAreaRequiredBytes("status");
        if (destination.Length < required)
        {
            throw new ArgumentException(
                $"状态区至少需要 {required} 字节，实际 {destination.Length} 字节。",
                nameof(destination));
        }

        SrmSemanticsConfig srm = protocol.SrmSemantics ?? new SrmSemanticsConfig();

        WriteCode(protocol, "status", srm.StatusFork1TaskField, destination, values.Fork1TaskNum, devicePolicy);
        WriteCode(protocol, "status", srm.StatusFork2TaskField, destination, values.Fork2TaskNum, devicePolicy);
        WriteInt(protocol, "status", srm.StatusReportField, destination, values.FunctionReport, devicePolicy);
        WriteInt(protocol, "status", srm.StatusModeField, destination, values.FunctionMode, devicePolicy);
        WriteInt(protocol, "status", srm.StatusForkStatusField, destination, values.ForkStatus, devicePolicy);
        WriteInt(protocol, "status", srm.StatusActiveForkField, destination, values.ActiveFork, devicePolicy);
        WriteInt(protocol, "status", srm.StatusActionPointField, destination, values.ActionPoint, devicePolicy);
        WriteInt(protocol, "status", srm.StatusAisleField, destination, values.Aisle, devicePolicy);
        WriteInt(protocol, "status", srm.StatusRowField, destination, values.Row, devicePolicy);
        WriteInt(protocol, "status", srm.StatusColumnField, destination, values.Column, devicePolicy);
        WriteInt(protocol, "status", srm.StatusCellField, destination, values.Cell, devicePolicy);
        WriteInt(protocol, "status", srm.StatusLevelField, destination, values.Level, devicePolicy);
        WriteInt(protocol, "status", srm.StatusDepthField, destination, values.Depth, devicePolicy);
        WriteInt(protocol, "status", srm.StatusPhotoField, destination, values.PhotoSensor, devicePolicy);
        WriteInt(protocol, "status", srm.StatusFace1Field, destination, values.Face1, devicePolicy);
        WriteInt(protocol, "status", srm.StatusFace2Field, destination, values.Face2, devicePolicy);

        WriteFlagOrInt(protocol, "status", srm.StatusFireField, destination, values.FireAlarm != 0, values.FireAlarm, devicePolicy);
        WriteOptionalFlag(protocol, "status", srm.StatusModeAutoField, destination, values.Auto, devicePolicy);
        WriteOptionalFlag(protocol, "status", srm.StatusModeManualField, destination, values.Manual, devicePolicy);
        WriteOptionalFlag(protocol, "status", srm.StatusModeReadyField, destination, values.Ready, devicePolicy);
        WriteOptionalFlag(protocol, "status", srm.StatusModeFaultField, destination, values.Fault, devicePolicy);
        WriteOptionalFlag(protocol, "status", srm.StatusFork1LoadedField, destination, values.Fork1Loaded, devicePolicy);
        WriteOptionalFlag(protocol, "status", srm.StatusFork2LoadedField, destination, values.Fork2Loaded, devicePolicy);
    }

    private static int ReadInt(
        ProtocolDefinition protocol,
        string area,
        string? fieldName,
        ReadOnlySpan<byte> payload,
        ByteOrderPolicy? devicePolicy)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !protocol.TryGetField(area, fieldName, out ProtocolFieldConfig field))
        {
            return 0;
        }

        return FieldCodec.TryReadInt64(payload, field, devicePolicy, out long value) ? (int)value : 0;
    }

    private static int ReadFlagOrInt(
        ProtocolDefinition protocol,
        string area,
        string? fieldName,
        ReadOnlySpan<byte> payload,
        ByteOrderPolicy? devicePolicy)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !protocol.TryGetField(area, fieldName, out ProtocolFieldConfig field))
        {
            return 0;
        }

        if (field.DataType == FieldKind.Bit || field.TrueValue.HasValue || field.FalseValue.HasValue)
        {
            return FieldCodec.TryReadFlag(payload, field, devicePolicy, out bool flag) && flag ? 1 : 0;
        }

        return FieldCodec.TryReadInt64(payload, field, devicePolicy, out long value) ? (int)value : 0;
    }

    private static string ReadCode(
        ProtocolDefinition protocol,
        string area,
        string? fieldName,
        ReadOnlySpan<byte> payload,
        ByteOrderPolicy? devicePolicy)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !protocol.TryGetField(area, fieldName, out ProtocolFieldConfig field))
        {
            return string.Empty;
        }

        return FieldCodec.ReadCodeString(payload, field, devicePolicy);
    }

    private static void WriteInt(
        ProtocolDefinition protocol,
        string area,
        string? fieldName,
        Span<byte> buffer,
        int value,
        ByteOrderPolicy? devicePolicy)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !protocol.TryGetField(area, fieldName, out ProtocolFieldConfig field))
        {
            return;
        }

        FieldCodec.TryWriteInt64(buffer, field, devicePolicy, value);
    }

    private static void WriteCode(
        ProtocolDefinition protocol,
        string area,
        string? fieldName,
        Span<byte> buffer,
        string value,
        ByteOrderPolicy? devicePolicy)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !protocol.TryGetField(area, fieldName, out ProtocolFieldConfig field))
        {
            return;
        }

        FieldCodec.TryWriteCodeString(buffer, field, devicePolicy, value);
    }

    private static void WriteOptionalFlag(
        ProtocolDefinition protocol,
        string area,
        string? fieldName,
        Span<byte> buffer,
        bool value,
        ByteOrderPolicy? devicePolicy)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !protocol.TryGetField(area, fieldName, out ProtocolFieldConfig field))
        {
            return;
        }

        FieldCodec.TryWriteFlag(buffer, field, devicePolicy, value);
    }

    private static void WriteFlagOrInt(
        ProtocolDefinition protocol,
        string area,
        string? fieldName,
        Span<byte> buffer,
        bool flag,
        int rawValue,
        ByteOrderPolicy? devicePolicy)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !protocol.TryGetField(area, fieldName, out ProtocolFieldConfig field))
        {
            return;
        }

        if (field.DataType == FieldKind.Bit || field.TrueValue.HasValue || field.FalseValue.HasValue)
        {
            FieldCodec.TryWriteFlag(buffer, field, devicePolicy, flag);
            return;
        }

        FieldCodec.TryWriteInt64(buffer, field, devicePolicy, rawValue);
    }
}
