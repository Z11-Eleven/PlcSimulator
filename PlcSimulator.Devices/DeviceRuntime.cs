using PlcSimulator.Core.ByteOrder;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Core.Registers;
using PlcSimulator.Devices.Topology;

namespace PlcSimulator.Devices;

/// <summary>一台输送机设备在运行时的全部状态：数据区、协议模板、字节序策略。</summary>
public sealed class DeviceRuntime
{
    public DeviceRuntime(
        DeviceConfig config,
        IProtocolTemplate protocolTemplate,
        ByteOrderPolicy readPolicy,
        ByteOrderPolicy singleFieldWritePolicy)
        : this(config, ResolveDefinition(protocolTemplate), protocolTemplate, readPolicy, singleFieldWritePolicy)
    {
    }

    public DeviceRuntime(
        DeviceConfig config,
        ProtocolDefinition protocolDefinition,
        ByteOrderPolicy readPolicy,
        ByteOrderPolicy singleFieldWritePolicy)
        : this(config, protocolDefinition, protocolDefinition.ToProtocolTemplate(), readPolicy, singleFieldWritePolicy)
    {
    }

    private DeviceRuntime(
        DeviceConfig config,
        ProtocolDefinition protocolDefinition,
        IProtocolTemplate protocolTemplate,
        ByteOrderPolicy readPolicy,
        ByteOrderPolicy singleFieldWritePolicy)
    {
        Config = config;
        ProtocolDefinition = protocolDefinition;
        ProtocolTemplate = protocolTemplate;
        ReadPolicy = readPolicy;
        SingleFieldWritePolicy = singleFieldWritePolicy;

        IReadOnlyList<RegisterBlock> readBlocks = BuildBlocks(config, useWriteOffsets: false);
        Space = new DeviceRegisterSpace(config.Id, readBlocks);

        if (string.Equals(config.Protocol, "S7", StringComparison.OrdinalIgnoreCase)
            && config.S7Conveyor is { } s7
            && !IsSharedS7Region(s7))
        {
            IReadOnlyList<RegisterBlock> writeBlocks = BuildBlocks(config, useWriteOffsets: true);
            WriteSpace = new DeviceRegisterSpace($"{config.Id}-write", writeBlocks);
        }
        else if (string.Equals(config.Protocol, "S7", StringComparison.OrdinalIgnoreCase)
            && config.S7Conveyor is null
            && config.S7 is not null)
        {
            IReadOnlyList<RegisterBlock> writeBlocks = BuildBlocks(config, useWriteOffsets: true);
            WriteSpace = new DeviceRegisterSpace($"{config.Id}-commands", writeBlocks);
        }
        else
        {
            WriteSpace = Space;
        }

        IncomingSpace = WriteSpace;

        // 按全部站台建图（含别名站台）：别名站台占着一个坐标位置，建图时去掉它
        // 会把经过该位置的路径整条切断。图只建一次，跑货与路径诊断共用同一张。
        Topology = StationTopology.Build(config.Stations);

        Stations = [.. config.Stations.Select(s => new StationRuntime(this, s))];

        // 现场存在多个站台号共用同一段寄存器的情况：它们其实是同一个物理站台，
        // 只是 WCS 需要用两个图标来显示。这类站台必须共用同一个状态机，
        // 否则同一个任务号会被响应两次、心跳也会被重复置位。
        PhysicalStations = [.. Stations.DistinctBy(static s => (s.ByteOffset, s.Config.WriteByteOffset, s.Config.LengthBytes))];

        foreach (StationRuntime station in Stations)
        {
            StationRuntime primary = PhysicalStations.First(
                p => p.ByteOffset == station.ByteOffset
                    && p.Config.WriteByteOffset == station.Config.WriteByteOffset
                    && p.Config.LengthBytes == station.Config.LengthBytes);

            station.PrimaryStationNo = primary.StationNo;
            station.IsAlias = !ReferenceEquals(primary, station);
        }
    }

    public DeviceConfig Config { get; }

    public ProtocolDefinition ProtocolDefinition { get; }

    public IProtocolTemplate ProtocolTemplate { get; }

    /// <summary>模拟器回帧给 WCS 时，把内部表示转成线路表示所用的变换。</summary>
    public ByteOrderPolicy ReadPolicy { get; }

    /// <summary>WCS 单字段写入所用的变换（NTI 下完全不交换，心跳清零走这条路径）。</summary>
    public ByteOrderPolicy SingleFieldWritePolicy { get; }

    public ByteOrderPolicy IncomingPolicy => SingleFieldWritePolicy;

    public DeviceRegisterSpace Space { get; }
    public DeviceRegisterSpace IncomingSpace { get; }

    /// <summary>写入侧数据区；共用区模式下与 <see cref="Space"/> 为同一实例，S7 分 DB 时为独立写区。</summary>
    public DeviceRegisterSpace WriteSpace { get; }

    public StationTopology Topology { get; }

    public IReadOnlyList<StationRuntime> Stations { get; }

    public IReadOnlyList<StationRuntime> PhysicalStations { get; }

    public StationRuntime? FindStation(string stationNo)
        => Stations.FirstOrDefault(s => string.Equals(s.StationNo, stationNo, StringComparison.Ordinal));

    internal static bool IsSharedS7Region(S7ConveyorOptionsConfig s7)
        => s7.WriteDbNumber is null
            || (s7.WriteDbNumber == s7.ReadDbNumber && s7.WriteDbByteOffset == s7.ReadDbByteOffset);

    private static ProtocolDefinition ResolveDefinition(IProtocolTemplate template)
    {
        if (string.Equals(template.Name, NtiProtocol.ProtocolName, StringComparison.OrdinalIgnoreCase))
        {
            return BuiltInProtocols.Nti;
        }

        if (string.Equals(template.Name, CatlProtocol.ProtocolName, StringComparison.OrdinalIgnoreCase))
        {
            return BuiltInProtocols.Catl;
        }

        return ProtocolDefinition.FromTemplate(template);
    }

    private static IReadOnlyList<RegisterBlock> BuildBlocks(DeviceConfig config, bool useWriteOffsets)
    {
        if (config.Blocks.Count > 0)
        {
            return [.. config.Blocks.Select(static b => new RegisterBlock(b.Group, b.BaseByteOffset, b.LengthBytes))];
        }

        int maxEnd = 32;
        foreach (StationConfig station in config.Stations)
        {
            int offset = useWriteOffsets ? (station.WriteByteOffset ?? station.ByteOffset) : station.ByteOffset;
            maxEnd = Math.Max(maxEnd, offset + Math.Max(1, station.LengthBytes));
        }

        return [new RegisterBlock(string.Empty, 0, maxEnd)];
    }
}

/// <summary>一个站台对协议字段的统一读写视图。</summary>
public sealed class StationRuntime(DeviceRuntime device, StationConfig config)
{
    public DeviceRuntime Device { get; } = device;

    public StationConfig Config { get; } = config;

    public string StationNo => Config.StationNo;

    public string Name => Config.Name;

    public int ByteOffset => Config.ByteOffset;

    public int WriteByteOffset => Config.WriteByteOffset ?? Config.ByteOffset;

    public SimulationConfig Simulation => Config.Simulation;

    /// <summary>镜像站台所指向的主站台号；主站台指向自身。</summary>
    public string PrimaryStationNo { get; internal set; } = config.StationNo;

    /// <summary>是否为镜像站台：它和另一个站台号共用同一段寄存器，是同一个物理站台。</summary>
    public bool IsAlias { get; internal set; }

    // ---- 协议驱动字段读写 ----

    public string ReadFieldText(string area, ProtocolFieldConfig field)
    {
        (DeviceRegisterSpace space, int baseOffset, ByteOrderPolicy policy) = ResolveSpace(area);
        int spanLen = Math.Max(1, field.MaxEndByteOffset);
        Span<byte> buffer = spanLen <= 512 ? stackalloc byte[spanLen] : new byte[spanLen];
        space.TryReadBytes(baseOffset, buffer);
        return FieldCodec.ReadText(buffer, field, policy);
    }

    public bool TryWriteFieldText(string area, ProtocolFieldConfig field, string text, out string error)
    {
        (DeviceRegisterSpace space, int baseOffset, ByteOrderPolicy policy) = ResolveSpace(area);

        if (field.DataType == FieldKind.Bit)
        {
            if (!TryParseBitText(text, out bool bitVal))
            {
                error = $"位字段 {field.Name} 只能写入 0/1 或 true/false。";
                return false;
            }

            if (!FieldCodec.TryResolvePhysicalBit(field, policy, out int relByte, out int bitInByte))
            {
                error = $"位字段 {field.Name} 的容器或位号无效。";
                return false;
            }

            error = string.Empty;
            byte mask = (byte)(1 << bitInByte);
            return space.TryModifyByte(baseOffset + relByte, mask, bitVal ? mask : (byte)0);
        }

        int spanLen = Math.Max(1, field.MaxEndByteOffset);
        Span<byte> buffer = spanLen <= 512 ? stackalloc byte[spanLen] : new byte[spanLen];
        space.TryReadBytes(baseOffset, buffer);
        if (!FieldCodec.TryWriteText(buffer, field, policy, text, out error))
        {
            return false;
        }

        bool ok = WriteFieldBytesBack(space, baseOffset, field, buffer);
        if (ok && string.Equals(area, "read", StringComparison.OrdinalIgnoreCase))
        {
            MirrorOutgoingToStationS7(field, text);
        }

        return ok;
    }

    public bool TryReadInt64(string area, string fieldName, out long value, bool allowFallback = false)
    {
        value = 0;
        if (!TryResolveProtocolField(area, fieldName, allowFallback, out ProtocolFieldConfig field, out string resolvedArea))
        {
            return false;
        }

        (DeviceRegisterSpace space, int baseOffset, ByteOrderPolicy policy) = ResolveSpace(resolvedArea);
        int spanLen = Math.Max(1, field.MaxEndByteOffset);
        Span<byte> buffer = spanLen <= 512 ? stackalloc byte[spanLen] : new byte[spanLen];
        space.TryReadBytes(baseOffset, buffer);
        return FieldCodec.TryReadInt64(buffer, field, policy, out value);
    }

    public bool TryWriteInt64(string area, string fieldName, long value, bool allowFallback = false)
    {
        if (!TryResolveProtocolField(area, fieldName, allowFallback, out ProtocolFieldConfig field, out string resolvedArea))
        {
            return false;
        }

        (DeviceRegisterSpace space, int baseOffset, ByteOrderPolicy policy) = ResolveSpace(resolvedArea);
        if (field.DataType == FieldKind.Bit)
        {
            if (!FieldCodec.TryResolvePhysicalBit(field, policy, out int relByte, out int bitInByte))
            {
                return false;
            }

            byte mask = (byte)(1 << bitInByte);
            return space.TryModifyByte(baseOffset + relByte, mask, value != 0 ? mask : (byte)0);
        }

        int spanLen = Math.Max(1, field.MaxEndByteOffset);
        Span<byte> buffer = spanLen <= 512 ? stackalloc byte[spanLen] : new byte[spanLen];
        space.TryReadBytes(baseOffset, buffer);
        if (!FieldCodec.TryWriteInt64(buffer, field, policy, value))
        {
            return false;
        }

        bool ok = WriteFieldBytesBack(space, baseOffset, field, buffer);
        if (ok && string.Equals(resolvedArea, "read", StringComparison.OrdinalIgnoreCase))
        {
            MirrorOutgoingToStationS7(field, value);
        }

        return ok;
    }

    public bool TryReadCode(string area, string? fieldName, out string code, bool allowFallback = true)
    {
        code = string.Empty;
        if (string.IsNullOrWhiteSpace(fieldName)
            || !TryResolveProtocolField(area, fieldName, allowFallback, out ProtocolFieldConfig field, out string resolvedArea))
        {
            return false;
        }

        (DeviceRegisterSpace space, int baseOffset, ByteOrderPolicy policy) = ResolveSpace(resolvedArea);
        int spanLen = Math.Max(1, field.MaxEndByteOffset);
        Span<byte> buffer = spanLen <= 512 ? stackalloc byte[spanLen] : new byte[spanLen];
        space.TryReadBytes(baseOffset, buffer);
        code = FieldCodec.ReadCodeString(buffer, field, policy);
        return true;
    }

    public string ReadIncomingCode(string? fieldName)
        => TryReadCode("write", fieldName, out string code, allowFallback: true) ? code : string.Empty;

    public long ReadIncomingInt64(string? fieldName)
        => !string.IsNullOrWhiteSpace(fieldName) && TryReadInt64("write", fieldName, out long val, allowFallback: true) ? val : 0;

    public string ReadOutgoingText(string? fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !Device.ProtocolDefinition.TryGetField("read", fieldName, out ProtocolFieldConfig field))
        {
            return string.Empty;
        }

        return ReadFieldText("read", field);
    }

    public bool TryWriteOutgoingCode(string? fieldName, string code)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !Device.ProtocolDefinition.TryGetField("read", fieldName, out ProtocolFieldConfig field))
        {
            return false;
        }

        (DeviceRegisterSpace space, int baseOffset, ByteOrderPolicy policy) = ResolveSpace("read");
        int spanLen = Math.Max(1, field.MaxEndByteOffset);
        Span<byte> buffer = spanLen <= 512 ? stackalloc byte[spanLen] : new byte[spanLen];
        space.TryReadBytes(baseOffset, buffer);
        if (!FieldCodec.TryWriteCodeString(buffer, field, policy, code))
        {
            return false;
        }

        bool ok = WriteFieldBytesBack(space, baseOffset, field, buffer);
        if (ok)
        {
            MirrorOutgoingToStationS7(field, code);
        }

        return ok;
    }

    public bool TryWriteOutgoingInt64(string? fieldName, long value)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return false;
        }

        return TryWriteInt64("read", fieldName, value, allowFallback: false);
    }

    public bool TryWriteOutgoingText(string? fieldName, string value)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !Device.ProtocolDefinition.TryGetField("read", fieldName, out ProtocolFieldConfig field))
        {
            return false;
        }

        return TryWriteFieldText("read", field, value, out _);
    }

    public bool TryWriteIncomingCode(string? fieldName, string code)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !Device.ProtocolDefinition.TryGetField("write", fieldName, out ProtocolFieldConfig field))
        {
            return false;
        }

        (DeviceRegisterSpace space, int baseOffset, ByteOrderPolicy policy) = ResolveSpace("write");
        int spanLen = Math.Max(1, field.MaxEndByteOffset);
        Span<byte> buffer = spanLen <= 512 ? stackalloc byte[spanLen] : new byte[spanLen];
        space.TryReadBytes(baseOffset, buffer);
        if (!FieldCodec.TryWriteCodeString(buffer, field, policy, code))
        {
            return false;
        }

        return WriteFieldBytesBack(space, baseOffset, field, buffer);
    }

    public bool TryWriteIncomingInt64(string? fieldName, long value)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return false;
        }

        return TryWriteInt64("write", fieldName, value, allowFallback: false);
    }

    public bool TryWriteIncomingText(string? fieldName, string value)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !Device.ProtocolDefinition.TryGetField("write", fieldName, out ProtocolFieldConfig field))
        {
            return false;
        }

        return TryWriteFieldText("write", field, value, out _);
    }

    public bool WriteOutgoingFlag(string? fieldName, bool value)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !Device.ProtocolDefinition.TryGetField("read", fieldName, out ProtocolFieldConfig field))
        {
            return false;
        }

        (DeviceRegisterSpace space, int baseOffset, ByteOrderPolicy policy) = ResolveSpace("read");
        if (field.DataType == FieldKind.Bit)
        {
            if (!FieldCodec.TryResolvePhysicalBit(field, policy, out int relByte, out int bitInByte))
            {
                return false;
            }

            long trueVal = field.TrueValue ?? 1;
            long falseVal = field.FalseValue ?? 0;
            bool bitOn = (value ? trueVal : falseVal) != 0;
            byte mask = (byte)(1 << bitInByte);
            return space.TryModifyByte(baseOffset + relByte, mask, bitOn ? mask : (byte)0);
        }

        int spanLen = Math.Max(1, field.MaxEndByteOffset);
        Span<byte> buffer = spanLen <= 512 ? stackalloc byte[spanLen] : new byte[spanLen];
        space.TryReadBytes(baseOffset, buffer);
        if (!FieldCodec.TryWriteFlag(buffer, field, policy, value))
        {
            return false;
        }

        return WriteFieldBytesBack(space, baseOffset, field, buffer);
    }

    public void ClearFieldInArea(string area, string? fieldName)
        => ClearFieldInArea(area, fieldName, protectedOffsets: null);

    private void ClearFieldInArea(string area, string? fieldName, HashSet<int>? protectedOffsets)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !Device.ProtocolDefinition.TryGetField(area, fieldName, out ProtocolFieldConfig field))
        {
            return;
        }

        (DeviceRegisterSpace space, int baseOffset, ByteOrderPolicy policy) = ResolveSpace(area);
        if (field.DataType == FieldKind.Bit)
        {
            if (FieldCodec.TryResolvePhysicalBit(field, policy, out int relByte, out int bitInByte)
                && (protectedOffsets is null || !protectedOffsets.Contains(relByte)))
            {
                byte mask = (byte)(1 << bitInByte);
                space.TryModifyByte(baseOffset + relByte, mask, 0);
            }

            return;
        }

        if (protectedOffsets is { Count: > 0 })
        {
            byte[] zero = [0];
            foreach (int idx in field.ResolvePhysicalByteOffsets())
            {
                if (!protectedOffsets.Contains(idx))
                {
                    space.TryWriteBytes(baseOffset + idx, zero);
                }
            }

            return;
        }

        if (field.ByteIndices is { Count: > 0 } indices)
        {
            byte[] zero = [0];
            foreach (int idx in indices)
            {
                space.TryWriteBytes(baseOffset + idx, zero);
            }
        }
        else if (field.EffectiveSizeInBytes > 0)
        {
            space.TryClearRange(baseOffset + field.ByteOffset, field.EffectiveSizeInBytes);
        }
    }

    public IReadOnlyList<ProtocolFieldConfig> EnumerateProtocolFields()
    {
        List<ProtocolFieldConfig> fields = [.. Device.ProtocolDefinition.GetFields("read")];

        foreach (ProtocolFieldConfig field in Device.ProtocolDefinition.GetFields("write"))
        {
            if (!fields.Exists(f => string.Equals(f.Name, field.Name, StringComparison.OrdinalIgnoreCase)))
            {
                fields.Add(field);
            }
        }

        return fields;
    }

    // ---- 兼容原有强类型便捷方法 ----

    public ushort ReadIncomingU16(string fieldName)
        => TryReadInt64("write", fieldName, out long val, allowFallback: true)
            ? unchecked((ushort)val)
            : throw MissingField("write", fieldName);

    public void WriteOutgoingU16(string fieldName, ushort value)
    {
        if (!TryWriteInt64("read", fieldName, value, allowFallback: false))
        {
            throw MissingField("read", fieldName);
        }
    }

    public void WriteOutgoingU8(string fieldName, byte value)
    {
        if (!TryWriteInt64("read", fieldName, value, allowFallback: false))
        {
            throw MissingField("read", fieldName);
        }
    }

    public byte ReadIncomingU8(string fieldName)
        => TryReadInt64("write", fieldName, out long val, allowFallback: true)
            ? unchecked((byte)val)
            : throw MissingField("write", fieldName);

    public string ReadIncomingAscii(string fieldName)
    {
        if (!TryResolveProtocolField("write", fieldName, allowFallback: true, out ProtocolFieldConfig field, out string resolvedArea))
        {
            throw MissingField("write", fieldName);
        }

        return ReadFieldText(resolvedArea, field);
    }

    public void WriteOutgoingAscii(string fieldName, string value)
    {
        if (!Device.ProtocolDefinition.TryGetField("read", fieldName, out ProtocolFieldConfig field))
        {
            throw MissingField("read", fieldName);
        }

        TryWriteFieldText("read", field, value, out _);
    }

    public void ClearIncoming(string fieldName)
        => ClearFieldInArea("write", fieldName);

    public void AcceptCargo(
        ushort taskNum,
        string barcode,
        ushort goodsType,
        string fromStationNo,
        string toStationNo)
        => AcceptCargo(taskNum == 0 ? string.Empty : taskNum.ToString(), barcode, goodsType, fromStationNo, toStationNo);

    public void AcceptCargo(
        string taskCode,
        string barcode,
        long goodsType,
        string fromStationNo,
        string toStationNo)
    {
        ConveyorSemanticsConfig sem = Device.ProtocolDefinition.ConveyorSemantics ?? new ConveyorSemanticsConfig();

        TryWriteOutgoingCode(sem.TaskNumField, taskCode);
        TryWriteOutgoingText(sem.BarcodeField, barcode);
        TryWriteOutgoingInt64(sem.GoodsTypeField, goodsType);
        TryWriteOutgoingCode(sem.FromField, fromStationNo);
        TryWriteOutgoingCode(sem.ToField, toStationNo);
    }

    public void ClearTaskFields()
    {
        ConveyorSemanticsConfig sem = Device.ProtocolDefinition.ConveyorSemantics ?? new ConveyorSemanticsConfig();
        string?[] fields = [sem.TaskNumField, sem.GoodsTypeField, sem.FromField, sem.ToField, sem.BarcodeField];

        HashSet<int>? protectedReadOffsets = null;
        if (!string.IsNullOrWhiteSpace(sem.HandshakeField)
            && Device.ProtocolDefinition.TryGetField("read", sem.HandshakeField, out ProtocolFieldConfig hsField))
        {
            protectedReadOffsets = [.. hsField.ResolvePhysicalByteOffsets()];
        }

        foreach (string? name in fields)
        {
            ClearFieldInArea("read", name, protectedReadOffsets);
            ClearFieldInArea("write", name, ReferenceEquals(Device.WriteSpace, Device.Space) ? protectedReadOffsets : null);
        }

        if (Config.S7 is not null
            && Device.Config.S7Conveyor is null
            && !ReferenceEquals(Device.WriteSpace, Device.Space))
        {
            WriteS7Command(0);
        }
    }

    public ushort ReadS7Command()
    {
        Span<byte> bytes = stackalloc byte[2];
        Device.WriteSpace.TryReadBytes(WriteByteOffset + 2, bytes);
        return (ushort)((bytes[0] << 8) | bytes[1]);
    }

    public void WriteS7Command(ushort value)
    {
        Span<byte> bytes = [(byte)(value >> 8), (byte)(value & 0xFF)];
        Device.WriteSpace.TryWriteBytes(WriteByteOffset + 2, bytes);
    }

    /// <summary>将客户端写字段投影到上报布局（站台级 S7 输送线），保留状态字及其他只读字段。</summary>
    public void PublishIncomingFields(int offset, int length)
    {
        foreach (ProtocolFieldConfig field in Device.ProtocolDefinition.GetFields("write"))
        {
            if (field.ByteOffset >= offset + length || field.MaxEndByteOffset <= offset
                || !Device.ProtocolDefinition.TryGetField("read", field.Name, out _))
            {
                continue;
            }

            if (field.DataType == FieldKind.Ascii)
            {
                TryWriteOutgoingText(field.Name, ReadFieldText("write", field));
            }
            else if (TryReadInt64("write", field.Name, out long value, allowFallback: false))
            {
                TryWriteOutgoingInt64(field.Name, value);
            }
        }
    }

    private void MirrorOutgoingToStationS7(ProtocolFieldConfig readField, string text)
    {
        if (Config.S7 is null || Device.Config.S7Conveyor is not null
            || ReferenceEquals(Device.WriteSpace, Device.Space)
            || !Device.ProtocolDefinition.TryGetField("write", readField.Name, out ProtocolFieldConfig writeField))
        {
            return;
        }

        int spanLen = Math.Max(1, writeField.MaxEndByteOffset);
        Span<byte> buffer = spanLen <= 512 ? stackalloc byte[spanLen] : new byte[spanLen];
        Device.WriteSpace.TryReadBytes(WriteByteOffset, buffer);
        if (FieldCodec.TryWriteText(buffer, writeField, Device.IncomingPolicy, text, out _))
        {
            WriteFieldBytesBack(Device.WriteSpace, WriteByteOffset, writeField, buffer);
        }
    }

    private void MirrorOutgoingToStationS7(ProtocolFieldConfig readField, long value)
    {
        if (Config.S7 is null || Device.Config.S7Conveyor is not null
            || ReferenceEquals(Device.WriteSpace, Device.Space)
            || !Device.ProtocolDefinition.TryGetField("write", readField.Name, out ProtocolFieldConfig writeField))
        {
            return;
        }

        int spanLen = Math.Max(1, writeField.MaxEndByteOffset);
        Span<byte> buffer = spanLen <= 512 ? stackalloc byte[spanLen] : new byte[spanLen];
        Device.WriteSpace.TryReadBytes(WriteByteOffset, buffer);
        if (FieldCodec.TryWriteInt64(buffer, writeField, Device.IncomingPolicy, value))
        {
            WriteFieldBytesBack(Device.WriteSpace, WriteByteOffset, writeField, buffer);
        }
    }
    public ushort ReadOutgoingU16(string fieldName)
        => TryReadInt64("read", fieldName, out long val, allowFallback: false)
            ? unchecked((ushort)val)
            : throw MissingField("read", fieldName);

    public byte ReadOutgoingU8(string fieldName)
        => TryReadInt64("read", fieldName, out long val, allowFallback: false)
            ? unchecked((byte)val)
            : throw MissingField("read", fieldName);

    public string ReadOutgoingAscii(string fieldName)
    {
        if (!Device.ProtocolDefinition.TryGetField("read", fieldName, out ProtocolFieldConfig field))
        {
            throw MissingField("read", fieldName);
        }

        return ReadFieldText("read", field);
    }

    public IReadOnlyList<FieldDescriptor> EnumerateFields()
    {
        List<FieldDescriptor> fields = [.. Device.ProtocolTemplate.ReadFields];

        foreach (FieldDescriptor field in Device.ProtocolTemplate.WriteFields)
        {
            if (!fields.Exists(f => string.Equals(f.Name, field.Name, StringComparison.OrdinalIgnoreCase)))
            {
                fields.Add(field);
            }
        }

        return fields;
    }

    private (DeviceRegisterSpace Space, int BaseOffset, ByteOrderPolicy Policy) ResolveSpace(string area)
    {
        if (string.Equals(area, "write", StringComparison.OrdinalIgnoreCase))
        {
            return (Device.WriteSpace, WriteByteOffset, Device.IncomingPolicy);
        }

        return (Device.Space, ByteOffset, Device.ReadPolicy);
    }

    private bool TryResolveProtocolField(
        string area,
        string fieldName,
        bool allowFallback,
        out ProtocolFieldConfig field,
        out string resolvedArea)
    {
        if (allowFallback)
        {
            bool found = Device.ProtocolDefinition.TryGetFieldWithFallback(area, fieldName, out field, out resolvedArea);
            if (found && string.Equals(area, "write", StringComparison.OrdinalIgnoreCase))
            {
                // 如果 write 区是独立偏移或独立 DB，仍然走 write 区数据空间，即使字段表回退自 read。
                if (!ReferenceEquals(Device.WriteSpace, Device.Space) || WriteByteOffset != ByteOffset)
                {
                    resolvedArea = "write";
                }
            }

            return found;
        }

        resolvedArea = area;
        return Device.ProtocolDefinition.TryGetField(area, fieldName, out field);
    }

    private static bool WriteFieldBytesBack(
        DeviceRegisterSpace space,
        int baseOffset,
        ProtocolFieldConfig field,
        ReadOnlySpan<byte> buffer)
    {
        if (field.ByteIndices is { Count: > 0 } indices)
        {
            bool allOk = true;
            foreach (int idx in indices)
            {
                allOk &= space.TryWriteBytes(baseOffset + idx, buffer.Slice(idx, 1));
            }

            return allOk;
        }

        int size = field.EffectiveSizeInBytes;
        return size > 0 && space.TryWriteBytes(baseOffset + field.ByteOffset, buffer.Slice(field.ByteOffset, size));
    }

    private InvalidOperationException MissingField(string area, string fieldName)
        => new($"对接协议 {Device.ProtocolDefinition.Name} 的 {area} 区中没有字段 \"{fieldName}\"。");

    private static bool TryParseBitText(string text, out bool value)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed == "1" || trimmed.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            value = true;
            return true;
        }

        if (trimmed == "0" || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            value = false;
            return true;
        }

        value = false;
        return false;
    }
}
