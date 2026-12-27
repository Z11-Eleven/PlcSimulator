using System.Collections.Concurrent;
using PlcSimulator.Core.ByteOrder;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocol;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Core.Registers;

namespace PlcSimulator.Devices.Srm;

/// <summary>
/// 一台堆垛机的数据区与 Socket / S7 / Modbus 会话。
/// 完全由 <see cref="ProtocolDefinition"/> 驱动字节布局、帧长与指令触发方式。
/// </summary>
public sealed class SrmDeviceRuntime : ISocketDeviceSession, IS7DeviceSession
{
    private const int MaxPendingCommands = 64;

    private readonly ConcurrentQueue<SrmRuntimeCommand> _commands = new();
    private readonly object _commandSync = new();
    private readonly byte[] _s7Command;
    private readonly bool[] _s7Received;
    private readonly bool[] _modbusReceived;
    private readonly int _socketPayloadOffset;
    private long _alarmRevision;
    private long _cachedHasActiveAlarmRev = -1;
    private bool _cachedHasActiveAlarms;

    private SrmDeviceRuntime(
        DeviceConfig config,
        ProtocolDefinition protocolDefinition,
        SocketPortsConfig ports,
        SrmOptionsConfig options,
        ByteOrderPolicy readPolicy,
        ByteOrderPolicy writePolicy)
    {
        Config = config;
        ProtocolDefinition = protocolDefinition;
        Ports = ports;
        Options = options;
        ReadPolicy = readPolicy;
        WritePolicy = writePolicy;

        _socketPayloadOffset = protocolDefinition.GetArea("command")?.PayloadOffset ?? SrmLayout.CommandPayloadOffset;
        CommandAreaLength = Math.Max(1, protocolDefinition.GetAreaRequiredBytes("command"));

        int minStatus = Math.Max(1, protocolDefinition.GetAreaRequiredBytes("status"));
        int minAlarm = Math.Max(1, protocolDefinition.GetAreaRequiredBytes("alarm"));

        if (string.Equals(config.Protocol, "Modbus", StringComparison.OrdinalIgnoreCase) && config.ModbusSrm is { } modbus)
        {
            CommandAreaBase = modbus.CommandByteOffset + modbus.CommandPayloadOffset;
            StatusAreaBase = modbus.StatusByteOffset;
            AlarmAreaBase = modbus.AlarmByteOffset;
            StatusAreaLength = Math.Max(minStatus, modbus.StatusLength ?? protocolDefinition.GetAreaDefaultBytes("status"));
            AlarmAreaLength = Math.Max(minAlarm, modbus.AlarmLength ?? protocolDefinition.GetAreaDefaultBytes("alarm"));

            if (config.Blocks.Count > 0)
            {
                Space = new DeviceRegisterSpace(
                    config.Id,
                    config.Blocks.Select(static b => new RegisterBlock(b.Group, b.BaseByteOffset, b.LengthBytes)));
            }
            else
            {
                int totalEnd = Math.Max(
                    CommandAreaBase + CommandAreaLength,
                    Math.Max(StatusAreaBase + StatusAreaLength, AlarmAreaBase + AlarmAreaLength));
                Space = new DeviceRegisterSpace(config.Id, [new RegisterBlock("srm", 0, Math.Max(1, totalEnd))]);
            }
        }
        else
        {
            CommandAreaBase = 0;
            StatusAreaBase = CommandAreaLength <= SrmLayout.CommandAreaLength
                ? SrmLayout.StatusAreaBase
                : Align16(CommandAreaLength);

            int configuredStatus = string.Equals(config.Protocol, "S7", StringComparison.OrdinalIgnoreCase)
                ? config.S7!.StatusLength
                : ports.StatusFrameLength;
            int statusBaseline = protocolDefinition.IsBuiltIn ? SrmLayout.StatusAreaLength : minStatus;
            StatusAreaLength = Math.Max(statusBaseline, Math.Max(minStatus, configuredStatus));

            AlarmAreaBase = StatusAreaBase == SrmLayout.StatusAreaBase && StatusAreaLength <= SrmLayout.StatusAreaLength
                ? SrmLayout.AlarmAreaBase
                : Align16(StatusAreaBase + StatusAreaLength);

            int configuredAlarm = string.Equals(config.Protocol, "S7", StringComparison.OrdinalIgnoreCase)
                ? config.S7!.AlarmLength
                : ports.AlarmFrameLength;
            int alarmBaseline = protocolDefinition.IsBuiltIn ? SrmLayout.AlarmAreaLength : minAlarm;
            AlarmAreaLength = Math.Max(alarmBaseline, Math.Max(minAlarm, configuredAlarm));

            Space = new DeviceRegisterSpace(
                config.Id,
                [
                    new RegisterBlock("command", CommandAreaBase, CommandAreaLength),
                    new RegisterBlock("status", StatusAreaBase, StatusAreaLength),
                    new RegisterBlock("alarm", AlarmAreaBase, AlarmAreaLength),
                ]);
        }

        int s7BufLen = config.S7 is not null
            ? Math.Max(SrmLayout.CommandFrameLength, config.S7.ResolveCommandLength(protocolDefinition))
            : SrmLayout.CommandFrameLength;
        _s7Command = new byte[Math.Max(s7BufLen, CommandAreaLength + _socketPayloadOffset)];
        _s7Received = new bool[CommandAreaLength];
        _modbusReceived = new bool[CommandAreaLength];
    }

    public DeviceConfig Config { get; }

    public ProtocolDefinition ProtocolDefinition { get; }

    public SocketPortsConfig Ports { get; }

    public SrmOptionsConfig Options { get; }

    public ByteOrderPolicy ReadPolicy { get; }

    public ByteOrderPolicy WritePolicy { get; }

    public DeviceRegisterSpace Space { get; }

    public string DeviceId => Config.Id;

    public string Name => Config.Name;

    public int CommandAreaBase { get; }

    public int CommandAreaLength { get; }

    public int StatusAreaBase { get; }

    public int StatusAreaLength { get; }

    public int AlarmAreaBase { get; }

    public int AlarmAreaLength { get; }

    public int CommandFrameLength =>
        _socketPayloadOffset == 2 && CommandAreaLength == SrmLayout.CommandAreaLength
            ? SrmLayout.CommandFrameLength
            : _socketPayloadOffset + CommandAreaLength;

    public int StatusFrameLength => Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase)
        ? Config.S7!.StatusLength
        : Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase)
            ? StatusAreaLength
            : Ports.StatusFrameLength;

    public int AlarmFrameLength => Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase)
        ? Config.S7!.AlarmLength
        : Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase)
            ? AlarmAreaLength
            : Ports.AlarmFrameLength;

    public long DroppedCommands { get; private set; }

    /// <summary>报警位图单调递增版本号，供 UI 轻量检测变化而不与脏区队列争抢。</summary>
    public long AlarmRevision => Volatile.Read(ref _alarmRevision);

    /// <summary>当前是否存在任意活跃报警位（按版本号缓存，高频刷新零分配）。</summary>
    public bool HasActiveAlarms
    {
        get
        {
            long rev = AlarmRevision;
            if (Volatile.Read(ref _cachedHasActiveAlarmRev) == rev)
            {
                return Volatile.Read(ref _cachedHasActiveAlarms);
            }

            Span<byte> buffer = AlarmAreaLength <= 256 ? stackalloc byte[AlarmAreaLength] : new byte[AlarmAreaLength];
            Space.TryReadBytes(AlarmAreaBase, buffer);
            bool any = false;
            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i] != 0)
                {
                    any = true;
                    break;
                }
            }

            Volatile.Write(ref _cachedHasActiveAlarms, any);
            Volatile.Write(ref _cachedHasActiveAlarmRev, rev);
            return any;
        }
    }

    public static SrmDeviceRuntime Create(
        DeviceConfig config,
        ProtocolDefinition? protocolDefinition = null,
        ByteOrderPolicy? readPolicy = null,
        ByteOrderPolicy? writePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        ProtocolDefinition protocol = protocolDefinition ?? ProtocolCatalog.Resolve(config.ProtocolType);

        bool isS7 = string.Equals(config.Protocol, "S7", StringComparison.OrdinalIgnoreCase);
        bool isModbus = string.Equals(config.Protocol, "Modbus", StringComparison.OrdinalIgnoreCase);

        if (isS7 && config.S7 is null)
        {
            throw new InvalidDataException($"设备 {config.Id} 是 S7 设备，但缺少 s7 配置。");
        }

        if (isModbus && config.ModbusSrm is null)
        {
            throw new InvalidDataException($"设备 {config.Id} 是 Modbus 堆垛机，但缺少 modbusSrm 配置。");
        }

        SocketPortsConfig ports = isS7 || isModbus
            ? new SocketPortsConfig()
            : config.SocketPorts ?? throw new InvalidDataException($"设备 {config.Id} 是 Socket 设备，但缺少 socketPorts 配置。");

        SrmOptionsConfig options = config.Srm
            ?? throw new InvalidDataException($"设备 {config.Id} 是堆垛机，但缺少 srm 配置。");

        SrmDeviceRuntime runtime = new(
            config,
            protocol,
            ports,
            options,
            readPolicy ?? ByteOrderPolicy.Identity,
            writePolicy ?? ByteOrderPolicy.Identity);
        runtime.ApplyInitialValues();
        return runtime;
    }

    // ---- Socket 会话 ----

    public void OnCommandFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length >= CommandFrameLength)
        {
            OnCommandPayload(frame.Slice(_socketPayloadOffset, CommandAreaLength));
        }
    }

    public int WriteStatusFrame(Span<byte> destination)
    {
        int length = Math.Min(StatusFrameLength, destination.Length);
        Space.TryReadBytes(StatusAreaBase, destination[..length]);
        return length;
    }

    public int WriteAlarmFrame(Span<byte> destination)
    {
        int length = Math.Min(AlarmFrameLength, destination.Length);
        Space.TryReadBytes(AlarmAreaBase, destination[..length]);
        return length;
    }

    // ---- S7 会话 ----

    public S7AccessResult ReadDb(ushort dbNumber, int byteOffset, Span<byte> destination)
    {
        S7OptionsConfig options = Config.S7!;
        int commandLength = options.ResolveCommandLength(ProtocolDefinition);
        if (options.Command.DbNumber == dbNumber && Covers(options.Command, commandLength, byteOffset, destination.Length))
        {
            lock (_commandSync)
            {
                _s7Command.AsSpan(byteOffset - options.Command.ByteOffset, destination.Length).CopyTo(destination);
            }

            return S7AccessResult.Success;
        }

        foreach ((S7DbRegionConfig address, int baseOffset, int length) in DbRegions(options, commandLength))
        {
            if (address.DbNumber == dbNumber && Covers(address, length, byteOffset, destination.Length))
            {
                Space.TryReadBytes(baseOffset + byteOffset - address.ByteOffset, destination);
                return S7AccessResult.Success;
            }
        }

        return DbRegions(options, commandLength).Any(region => region.Address.DbNumber == dbNumber)
            ? S7AccessResult.InvalidAddress
            : S7AccessResult.ObjectNotFound;
    }

    public S7AccessResult WriteDb(ushort dbNumber, int byteOffset, ReadOnlySpan<byte> source)
    {
        S7OptionsConfig options = Config.S7!;
        int commandLength = options.ResolveCommandLength(ProtocolDefinition);
        if (options.Command.DbNumber == dbNumber && Covers(options.Command, commandLength, byteOffset, source.Length))
        {
            lock (_commandSync)
            {
                int offset = byteOffset - options.Command.ByteOffset;
                source.CopyTo(_s7Command.AsSpan(offset));

                int payloadOffset = options.CommandPayloadOffset;
                int start = Math.Max(offset, payloadOffset);
                int end = Math.Min(offset + source.Length, payloadOffset + CommandAreaLength);
                if (end > start)
                {
                    int payloadStart = start - payloadOffset;
                    int payloadLen = end - start;
                    Array.Fill(_s7Received, true, payloadStart, payloadLen);
                    Space.TryWriteBytes(
                        CommandAreaBase + payloadStart,
                        _s7Command.AsSpan(start, payloadLen));

                    if (ShouldTriggerCommand(_s7Received, payloadStart, payloadLen))
                    {
                        OnCommandPayload(_s7Command.AsSpan(payloadOffset, CommandAreaLength));
                        Array.Clear(_s7Received);
                    }
                }
            }

            return S7AccessResult.Success;
        }

        foreach ((S7DbRegionConfig address, _, int length) in DbRegions(options, commandLength))
        {
            if (address.DbNumber == dbNumber && Covers(address, length, byteOffset, source.Length))
            {
                return S7AccessResult.AccessDenied;
            }
        }

        return DbRegions(options, commandLength).Any(region => region.Address.DbNumber == dbNumber)
            ? S7AccessResult.InvalidAddress
            : S7AccessResult.ObjectNotFound;
    }

    // ---- Modbus 写入回调与地址反查 ----

    public void OnModbusRegistersWritten(ushort registerAddress, ReadOnlySpan<byte> payload)
    {
        if (Config.ModbusSrm is not { } modbus)
        {
            return;
        }

        int byteStart = registerAddress * 2;
        int byteEnd = byteStart + payload.Length;
        int cmdPayloadStart = modbus.CommandByteOffset + modbus.CommandPayloadOffset;
        int cmdPayloadEnd = cmdPayloadStart + CommandAreaLength;

        int overlapStart = Math.Max(byteStart, cmdPayloadStart);
        int overlapEnd = Math.Min(byteEnd, cmdPayloadEnd);
        if (overlapEnd <= overlapStart)
        {
            return;
        }

        lock (_commandSync)
        {
            int relStart = overlapStart - cmdPayloadStart;
            int relLen = overlapEnd - overlapStart;
            Array.Fill(_modbusReceived, true, relStart, relLen);

            if (ShouldTriggerCommand(_modbusReceived, relStart, relLen))
            {
                byte[] currentPayload = new byte[CommandAreaLength];
                Space.TryReadBytes(CommandAreaBase, currentPayload);
                TrySubmitPayload(currentPayload);
                Array.Clear(_modbusReceived);
            }
        }
    }

    public string? DescribeModbusAddress(ushort registerAddress)
    {
        int byteOffset = registerAddress * 2;
        if (TryDescribeAreaOffset("command", CommandAreaBase, CommandAreaLength, byteOffset, out string? desc)
            || TryDescribeAreaOffset("status", StatusAreaBase, StatusAreaLength, byteOffset, out desc)
            || TryDescribeAreaOffset("alarm", AlarmAreaBase, AlarmAreaLength, byteOffset, out desc))
        {
            return desc;
        }

        return null;
    }

    // ---- 点位监视通用读写 ----

    public (int BaseOffset, int Length) ResolveAreaRange(string area) => area.ToLowerInvariant() switch
    {
        "command" => (CommandAreaBase, CommandAreaLength),
        "status" => (StatusAreaBase, StatusAreaLength),
        "alarm" => (AlarmAreaBase, AlarmAreaLength),
        _ => (0, 0),
    };

    public string ReadFieldText(string area, ProtocolFieldConfig field)
    {
        (int baseOffset, int length) = ResolveAreaRange(area);
        if (length <= 0)
        {
            return string.Empty;
        }

        int readLen = Math.Max(length, field.MaxEndByteOffset);
        Span<byte> buffer = readLen <= 512 ? stackalloc byte[readLen] : new byte[readLen];
        Space.TryReadBytes(baseOffset, buffer);
        return FieldCodec.ReadText(buffer, field, ResolvePolicy(area));
    }

    public bool TryWriteFieldText(string area, ProtocolFieldConfig field, string text, out string error)
    {
        (int baseOffset, int length) = ResolveAreaRange(area);
        if (length <= 0)
        {
            error = $"未知区域 {area}。";
            return false;
        }

        ByteOrderPolicy policy = ResolvePolicy(area);

        if (field.DataType == FieldKind.Bit)
        {
            if (!FieldCodec.TryResolvePhysicalBit(field, policy, out int relByte, out int bitInByte))
            {
                error = $"位字段 {field.Name} 的位号无效。";
                return false;
            }

            string trimmed = (text ?? string.Empty).Trim();
            bool bitVal;
            if (trimmed == "1" || trimmed.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                bitVal = true;
            }
            else if (trimmed == "0" || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                bitVal = false;
            }
            else
            {
                error = $"位字段 {field.Name} 只能写入 0/1 或 true/false。";
                return false;
            }

            error = string.Empty;
            byte mask = (byte)(1 << bitInByte);
            bool modified = Space.TryModifyByte(baseOffset + relByte, mask, bitVal ? mask : (byte)0);
            if (modified && string.Equals(area, "alarm", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _alarmRevision);
            }

            return modified;
        }

        int spanLen = Math.Max(length, field.MaxEndByteOffset);
        Span<byte> buffer = spanLen <= 512 ? stackalloc byte[spanLen] : new byte[spanLen];
        Space.TryReadBytes(baseOffset, buffer);
        if (!FieldCodec.TryWriteText(buffer, field, policy, text, out error))
        {
            return false;
        }

        if (field.ByteIndices is { Count: > 0 } indices)
        {
            foreach (int idx in indices)
            {
                Space.TryWriteBytes(baseOffset + idx, buffer.Slice(idx, 1));
            }
        }
        else
        {
            Space.TryWriteBytes(baseOffset + field.ByteOffset, buffer.Slice(field.ByteOffset, field.EffectiveSizeInBytes));
        }

        if (string.Equals(area, "alarm", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref _alarmRevision);
        }

        if (string.Equals(area, "command", StringComparison.OrdinalIgnoreCase) && Config.S7 is { } s7)
        {
            lock (_commandSync)
            {
                buffer[..Math.Min(CommandAreaLength, _s7Command.Length - s7.CommandPayloadOffset)]
                    .CopyTo(_s7Command.AsSpan(s7.CommandPayloadOffset));
            }
        }

        return true;
    }

    public bool SubmitCurrentCommandArea()
    {
        byte[] payload = new byte[CommandAreaLength];
        Space.TryReadBytes(CommandAreaBase, payload);
        return TrySubmitPayload(payload);
    }

    /// <summary>
    /// 模拟 WCS 将结构化指令写入指令区并提交状态机执行，
    /// 同步维护数据区及 S7 / Modbus 指令缓存，确保所有传输模式与点位监视一致可见。
    /// </summary>
    public bool WriteAndSubmitCommand(in SrmRuntimeCommand command, string? barcode = null)
    {
        byte[] payload = new byte[CommandAreaLength];
        SrmFrames.BuildCommandPayload(ProtocolDefinition, command, payload, WritePolicy);

        if (!string.IsNullOrWhiteSpace(barcode)
            && ProtocolDefinition.TryGetField("command", "barcode", out ProtocolFieldConfig barcodeField))
        {
            FieldCodec.TryWriteText(payload, barcodeField, WritePolicy, barcode.Trim(), out _);
        }

        lock (_commandSync)
        {
            Space.TryWriteBytes(CommandAreaBase, payload);

            if (Config.S7 is { } s7)
            {
                Array.Clear(_s7Command);
                int copyLen = Math.Min(payload.Length, Math.Max(0, _s7Command.Length - s7.CommandPayloadOffset));
                if (copyLen > 0)
                {
                    payload.AsSpan(0, copyLen).CopyTo(_s7Command.AsSpan(s7.CommandPayloadOffset));
                }

                Array.Clear(_s7Received);
            }

            Array.Clear(_modbusReceived);
        }

        return TrySubmitPayload(payload);
    }

    // ---- 指令交接：通信线程 → 引擎线程 ----

    public void SubmitCommand(in SrmCommand command)
        => SubmitCommand(SrmRuntimeCommand.FromLegacy(command));

    public void SubmitCommand(in SrmRuntimeCommand command)
    {
        if (_commands.Count >= MaxPendingCommands)
        {
            _commands.TryDequeue(out _);
            DroppedCommands++;
        }

        _commands.Enqueue(command);
    }

    public bool TryDequeueCommand(out SrmRuntimeCommand command) => _commands.TryDequeue(out command);

    public int PendingCommandCount => _commands.Count;

    // ---- 数据区读写：引擎线程调用 ----

    public void WriteStatus(in SrmStatusValues values)
        => WriteStatus(SrmRuntimeStatus.FromLegacy(values));

    public void WriteStatus(in SrmRuntimeStatus values)
    {
        byte[] buffer = new byte[StatusAreaLength];
        Space.TryReadBytes(StatusAreaBase, buffer);
        SrmFrames.WriteStatus(ProtocolDefinition, buffer, values, ReadPolicy);
        Space.TryWriteBytes(StatusAreaBase, buffer);
    }

    public void ClearAlarmBitmap()
    {
        byte[] zeros = new byte[AlarmAreaLength];
        Space.TryWriteBytes(AlarmAreaBase, zeros);
        Interlocked.Increment(ref _alarmRevision);
    }

    /// <summary>读取当前报警位图完整原始字节（同步覆盖 S7 DB70 / Socket 6000 / Modbus 报警区）。</summary>
    public byte[] ReadAlarmBytes()
    {
        byte[] buffer = new byte[AlarmAreaLength];
        Space.TryReadBytes(AlarmAreaBase, buffer);
        return buffer;
    }

    /// <summary>按字节偏移与位索引原子置位或清除单个报警位；越界时返回 false 不抛异常。</summary>
    public bool SetAlarmBit(int byteOffset, int bitIndex, bool active)
    {
        if (byteOffset < 0 || byteOffset >= AlarmAreaLength || bitIndex is < 0 or > 7)
        {
            return false;
        }

        byte mask = (byte)(1 << bitIndex);
        bool ok = Space.TryModifyByte(AlarmAreaBase + byteOffset, mask, active ? mask : (byte)0);
        if (ok)
        {
            Interlocked.Increment(ref _alarmRevision);
        }

        return ok;
    }

    /// <summary>列出当前全部置位的报警位（按字节偏移、位索引升序）。</summary>
    public IReadOnlyList<SrmAlarmBit> GetActiveAlarmBits()
    {
        byte[] bytes = ReadAlarmBytes();
        List<SrmAlarmBit> active = [];

        for (int b = 0; b < bytes.Length; b++)
        {
            byte value = bytes[b];
            if (value == 0)
            {
                continue;
            }

            for (int bit = 0; bit < 8; bit++)
            {
                if ((value & (1 << bit)) != 0)
                {
                    active.Add(new SrmAlarmBit(b, bit));
                }
            }
        }

        return active;
    }

    /// <summary>读取指定逻辑区（command / status / alarm）的完整原始字节，供原始字节视图展示。</summary>
    public byte[] ReadAreaBytes(string area)
    {
        (int baseOffset, int length) = ResolveAreaRange(area);
        if (length <= 0)
        {
            return [];
        }

        byte[] buffer = new byte[length];
        Space.TryReadBytes(baseOffset, buffer);
        return buffer;
    }

    public void ApplyInitialValues()
    {
        lock (_commandSync)
        {
            Array.Clear(_s7Command);
            Array.Clear(_s7Received);
            Array.Clear(_modbusReceived);
        }

        SrmPoint initial = SrmPoint.FromConfig(Options.InitialPoint);
        SrmSemanticsConfig sem = ProtocolDefinition.SrmSemantics ?? new SrmSemanticsConfig();

        int mode = Options.Fault
            ? sem.ModeFault
            : Options.Auto ? sem.ModeStandby : sem.ModeManual;

        byte[] statusZeros = new byte[StatusAreaLength];
        Space.TryWriteBytes(StatusAreaBase, statusZeros);

        WriteStatus(new SrmRuntimeStatus(
            Fork1TaskNum: string.Empty,
            Fork2TaskNum: string.Empty,
            FunctionReport: sem.Idle,
            FunctionMode: mode,
            ForkStatus: 0,
            ActiveFork: 0,
            ActionPoint: initial.ActionPoint,
            Aisle: initial.Aisle,
            Row: initial.Row,
            Column: initial.Column,
            Cell: initial.Cell,
            Level: initial.Level,
            Depth: initial.Depth,
            PhotoSensor: 0,
            Face1: 0,
            Face2: 0,
            FireAlarm: Options.FireAlarm ? 1 : 0,
            Auto: Options.Auto && !Options.Fault,
            Manual: !Options.Auto && !Options.Fault,
            Ready: Options.Auto && !Options.Fault,
            Fault: Options.Fault,
            Fork1Loaded: false,
            Fork2Loaded: false));

        ClearAlarmBitmap();
        Space.TryClearRange(CommandAreaBase, CommandAreaLength);
    }

    private void OnCommandPayload(ReadOnlySpan<byte> payload)
    {
        int len = Math.Min(CommandAreaLength, payload.Length);
        Space.TryWriteBytes(CommandAreaBase, payload[..len]);
        TrySubmitPayload(payload);
    }

    private bool TrySubmitPayload(ReadOnlySpan<byte> payload)
    {
        if (!SrmFrames.TryParseCommandPayload(ProtocolDefinition, payload, out SrmRuntimeCommand command, WritePolicy))
        {
            return false;
        }

        SubmitCommand(command);
        return true;
    }

    private bool ShouldTriggerCommand(bool[] receivedFlags, int writtenStart, int writtenLength)
    {
        ProtocolAreaConfig? cmdArea = ProtocolDefinition.GetArea("command");
        if (cmdArea?.TriggerMode != CommandTriggerMode.OnFieldWrite)
        {
            return receivedFlags.All(static received => received);
        }

        string triggerFieldName = string.IsNullOrWhiteSpace(cmdArea.TriggerField)
            ? (ProtocolDefinition.SrmSemantics?.CommandTypeField ?? "commandtype")
            : cmdArea.TriggerField;

        if (!ProtocolDefinition.TryGetField("command", triggerFieldName, out ProtocolFieldConfig field))
        {
            return writtenLength > 0;
        }

        int writtenEnd = writtenStart + writtenLength;
        foreach (int idx in field.ResolvePhysicalByteOffsets())
        {
            if (idx >= writtenStart && idx < writtenEnd)
            {
                return true;
            }
        }

        return false;
    }

    private ByteOrderPolicy ResolvePolicy(string area)
        => string.Equals(area, "command", StringComparison.OrdinalIgnoreCase) ? WritePolicy : ReadPolicy;

    private bool TryDescribeAreaOffset(string area, int areaBase, int areaLength, int byteOffset, out string? description)
    {
        description = null;
        if (byteOffset < areaBase || byteOffset >= areaBase + areaLength)
        {
            return false;
        }

        int relative = byteOffset - areaBase;
        foreach (ProtocolFieldConfig field in ProtocolDefinition.GetFields(area))
        {
            foreach (int idx in field.ResolvePhysicalByteOffsets())
            {
                if (idx == relative)
                {
                    description = $"{DeviceId}.{area}.{field.Name}";
                    return true;
                }
            }
        }

        description = $"{DeviceId}.{area}@+{relative}";
        return true;
    }

    private static bool Covers(S7DbRegionConfig region, int length, int offset, int count)
        => count > 0 && offset >= region.ByteOffset && count <= length
            && offset - region.ByteOffset <= length - count;

    private (S7DbRegionConfig Address, int Base, int Length)[] DbRegions(S7OptionsConfig options, int commandLength)
        =>
        [
            (options.Command, CommandAreaBase, commandLength),
            (options.Status, StatusAreaBase, options.StatusLength),
            (options.Alarm, AlarmAreaBase, options.AlarmLength),
        ];

    private static int Align16(int value) => ((value + 15) / 16) * 16;
}

/// <summary>一条活跃报警位的坐标（相对报警区起始字节的偏移与位索引 0..7）。</summary>
public readonly record struct SrmAlarmBit(int ByteOffset, int BitIndex);
