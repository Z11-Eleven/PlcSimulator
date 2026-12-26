using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using PlcSimulator.Core.ByteOrder;

namespace PlcSimulator.Core.Protocols;

/// <summary>
/// 数据驱动的字段编解码器：统一处理字节切片（连续与离散 ByteIndices）、
/// 字段级字节序（与旧设备级 ByteOrderPolicy 兼容不叠加）、单字节/字内位寻址及各种数值/文本解析。
/// </summary>
public static class FieldCodec
{
    public static FieldByteOrder ResolveEffectiveByteOrder(
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy = null)
    {
        if (field.ByteOrder != FieldByteOrder.Inherit)
        {
            return field.ByteOrder;
        }

        if (devicePolicy is not null && !devicePolicy.IsIdentity && field.ByteIndices is not { Count: > 0 })
        {
            FieldDescriptor descriptor = field.ToFieldDescriptor();
            if (devicePolicy.CoversField(descriptor))
            {
                return FieldByteOrder.SwapPairs;
            }
        }

        return FieldByteOrder.BigEndian;
    }

    public static bool TryResolvePhysicalBit(
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy,
        out int relativeByteOffset,
        out int bitInByte)
    {
        relativeByteOffset = 0;
        bitInByte = 0;

        if (field.DataType != FieldKind.Bit || field.BitIndex is not int bitIndex)
        {
            return false;
        }

        int containerBytes = field.EffectiveSizeInBytes;
        int maxBit = containerBytes * 8 - 1;
        if (bitIndex < 0 || bitIndex > maxBit)
        {
            return false;
        }

        FieldByteOrder order = ResolveEffectiveByteOrder(field, devicePolicy);
        int slotIndex;

        switch (field.BitContainer)
        {
            case BitContainerKind.Byte:
                slotIndex = 0;
                break;

            case BitContainerKind.U16:
            {
                int beByte = 1 - (bitIndex / 8);
                slotIndex = order is FieldByteOrder.LittleEndian or FieldByteOrder.SwapPairs
                    ? 1 - beByte
                    : beByte;
                break;
            }

            case BitContainerKind.U32:
            {
                int beByte = 3 - (bitIndex / 8);
                slotIndex = order switch
                {
                    FieldByteOrder.LittleEndian => 3 - beByte,
                    FieldByteOrder.SwapPairs => beByte ^ 1,
                    FieldByteOrder.WordSwap => beByte ^ 2,
                    _ => beByte,
                };
                break;
            }

            default:
                return false;
        }

        bitInByte = bitIndex % 8;

        if (field.ByteIndices is { Count: > 0 } indices)
        {
            if (slotIndex < 0 || slotIndex >= indices.Count)
            {
                return false;
            }

            relativeByteOffset = indices[slotIndex];
        }
        else
        {
            relativeByteOffset = field.ByteOffset + slotIndex;
        }

        return relativeByteOffset >= 0;
    }

    public static bool TryGatherBytes(
        ReadOnlySpan<byte> buffer,
        ProtocolFieldConfig field,
        Span<byte> destination)
    {
        int count = field.EffectiveSizeInBytes;
        if (count <= 0 || destination.Length < count)
        {
            return false;
        }

        if (field.ByteIndices is { Count: > 0 } indices)
        {
            if (indices.Count < count)
            {
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                int index = indices[i];
                if (index < 0 || index >= buffer.Length)
                {
                    return false;
                }

                destination[i] = buffer[index];
            }

            return true;
        }

        if (field.ByteOffset < 0 || field.ByteOffset + count > buffer.Length)
        {
            return false;
        }

        buffer.Slice(field.ByteOffset, count).CopyTo(destination);
        return true;
    }

    public static bool TryScatterBytes(
        Span<byte> buffer,
        ProtocolFieldConfig field,
        ReadOnlySpan<byte> source)
    {
        int count = field.EffectiveSizeInBytes;
        if (count <= 0 || source.Length < count)
        {
            return false;
        }

        if (field.ByteIndices is { Count: > 0 } indices)
        {
            if (indices.Count < count)
            {
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                int index = indices[i];
                if (index < 0 || index >= buffer.Length)
                {
                    return false;
                }

                buffer[index] = source[i];
            }

            return true;
        }

        if (field.ByteOffset < 0 || field.ByteOffset + count > buffer.Length)
        {
            return false;
        }

        source[..count].CopyTo(buffer.Slice(field.ByteOffset, count));
        return true;
    }

    public static bool TryReadInt64(
        ReadOnlySpan<byte> buffer,
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy,
        out long value)
    {
        value = 0;

        if (field.DataType == FieldKind.Bit)
        {
            if (!TryResolvePhysicalBit(field, devicePolicy, out int byteOffset, out int bitInByte)
                || byteOffset < 0 || byteOffset >= buffer.Length)
            {
                return false;
            }

            value = (buffer[byteOffset] & (1 << bitInByte)) != 0 ? 1 : 0;
            return true;
        }

        int count = field.EffectiveSizeInBytes;
        if (count is not (1 or 2 or 4))
        {
            return false;
        }

        Span<byte> raw = stackalloc byte[4];
        if (!TryGatherBytes(buffer, field, raw[..count]))
        {
            return false;
        }

        FieldByteOrder order = ResolveEffectiveByteOrder(field, devicePolicy);

        switch (field.DataType)
        {
            case FieldKind.U8:
                value = raw[0];
                return true;

            case FieldKind.I8:
                value = unchecked((sbyte)raw[0]);
                return true;

            case FieldKind.U16:
                value = ReadU16(raw[..2], order);
                return true;

            case FieldKind.I16:
                value = unchecked((short)ReadU16(raw[..2], order));
                return true;

            case FieldKind.U32:
                value = ReadU32(raw[..4], order);
                return true;

            case FieldKind.I32:
                value = unchecked((int)ReadU32(raw[..4], order));
                return true;

            default:
                return false;
        }
    }

    public static bool TryWriteInt64(
        Span<byte> buffer,
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy,
        long value)
    {
        if (field.DataType == FieldKind.Bit)
        {
            if (!TryResolvePhysicalBit(field, devicePolicy, out int byteOffset, out int bitInByte)
                || byteOffset < 0 || byteOffset >= buffer.Length)
            {
                return false;
            }

            byte mask = (byte)(1 << bitInByte);
            buffer[byteOffset] = value != 0
                ? (byte)(buffer[byteOffset] | mask)
                : (byte)(buffer[byteOffset] & ~mask);
            return true;
        }

        int count = field.EffectiveSizeInBytes;
        if (count is not (1 or 2 or 4))
        {
            return false;
        }

        Span<byte> raw = stackalloc byte[4];
        FieldByteOrder order = ResolveEffectiveByteOrder(field, devicePolicy);

        switch (field.DataType)
        {
            case FieldKind.U8:
                raw[0] = (byte)value;
                break;

            case FieldKind.I8:
                raw[0] = unchecked((byte)(sbyte)value);
                break;

            case FieldKind.U16:
            case FieldKind.I16:
                WriteU16(raw[..2], unchecked((ushort)value), order);
                break;

            case FieldKind.U32:
            case FieldKind.I32:
                WriteU32(raw[..4], unchecked((uint)value), order);
                break;

            default:
                return false;
        }

        return TryScatterBytes(buffer, field, raw[..count]);
    }

    public static bool TryReadDouble(
        ReadOnlySpan<byte> buffer,
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy,
        out double value)
    {
        if (field.DataType == FieldKind.Float32)
        {
            value = 0;
            Span<byte> raw = stackalloc byte[4];
            if (!TryGatherBytes(buffer, field, raw))
            {
                return false;
            }

            uint bits = ReadU32(raw, ResolveEffectiveByteOrder(field, devicePolicy));
            value = BitConverter.UInt32BitsToSingle(bits);
            return true;
        }

        if (TryReadInt64(buffer, field, devicePolicy, out long intValue))
        {
            value = intValue;
            return true;
        }

        value = 0;
        return false;
    }

    public static bool TryWriteDouble(
        Span<byte> buffer,
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy,
        double value)
    {
        if (field.DataType == FieldKind.Float32)
        {
            uint bits = BitConverter.SingleToUInt32Bits((float)value);
            Span<byte> raw = stackalloc byte[4];
            WriteU32(raw, bits, ResolveEffectiveByteOrder(field, devicePolicy));
            return TryScatterBytes(buffer, field, raw);
        }

        return TryWriteInt64(buffer, field, devicePolicy, (long)Math.Round(value));
    }

    public static string ReadText(
        ReadOnlySpan<byte> buffer,
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy = null)
    {
        switch (field.DataType)
        {
            case FieldKind.Ascii:
            {
                int len = field.EffectiveSizeInBytes;
                if (len <= 0)
                {
                    return string.Empty;
                }

                Span<byte> temp = len <= 256 ? stackalloc byte[len] : new byte[len];
                if (!TryGatherBytes(buffer, field, temp))
                {
                    return string.Empty;
                }

                ApplySequenceOrder(temp, ResolveEffectiveByteOrder(field, devicePolicy));
                return DecodeAscii(temp);
            }

            case FieldKind.Hex:
            {
                int len = field.EffectiveSizeInBytes;
                if (len <= 0)
                {
                    return string.Empty;
                }

                Span<byte> temp = len <= 256 ? stackalloc byte[len] : new byte[len];
                if (!TryGatherBytes(buffer, field, temp))
                {
                    return string.Empty;
                }

                ApplySequenceOrder(temp, ResolveEffectiveByteOrder(field, devicePolicy));
                return HexFormat.ToHex(temp);
            }

            case FieldKind.Float32:
                return TryReadDouble(buffer, field, devicePolicy, out double floatVal)
                    ? floatVal.ToString("G", CultureInfo.InvariantCulture)
                    : string.Empty;

            default:
                return TryReadInt64(buffer, field, devicePolicy, out long intVal)
                    ? intVal.ToString(CultureInfo.InvariantCulture)
                    : string.Empty;
        }
    }

    public static bool TryWriteText(
        Span<byte> buffer,
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy,
        string text,
        out string error)
    {
        error = string.Empty;
        text ??= string.Empty;

        switch (field.DataType)
        {
            case FieldKind.Ascii:
            {
                int len = field.EffectiveSizeInBytes;
                if (len <= 0)
                {
                    error = $"字段 {field.Name} 长度为 0。";
                    return false;
                }

                Span<byte> temp = len <= 256 ? stackalloc byte[len] : new byte[len];
                temp.Clear();
                int count = Math.Min(text.Length, len);
                for (int i = 0; i < count; i++)
                {
                    temp[i] = (byte)text[i];
                }

                ApplySequenceOrder(temp, ResolveEffectiveByteOrder(field, devicePolicy));
                if (!TryScatterBytes(buffer, field, temp))
                {
                    error = $"字段 {field.Name} 越界。";
                    return false;
                }

                return true;
            }

            case FieldKind.Hex:
            {
                int len = field.EffectiveSizeInBytes;
                if (len <= 0)
                {
                    error = $"字段 {field.Name} 长度为 0。";
                    return false;
                }

                if (!TryParseHexBytes(text, len, out byte[] parsed))
                {
                    error = $"字段 {field.Name} 需要有效的十六进制字节（最多 {len} 字节）。";
                    return false;
                }

                ApplySequenceOrder(parsed, ResolveEffectiveByteOrder(field, devicePolicy));
                if (!TryScatterBytes(buffer, field, parsed))
                {
                    error = $"字段 {field.Name} 越界。";
                    return false;
                }

                return true;
            }

            case FieldKind.Bit:
            {
                if (!TryParseBoolOrBit(text, out bool bit))
                {
                    error = $"位字段 {field.Name} 只能写入 0/1 或 true/false。";
                    return false;
                }

                if (!TryWriteInt64(buffer, field, devicePolicy, bit ? 1 : 0))
                {
                    error = $"位字段 {field.Name} 越界或位号无效。";
                    return false;
                }

                return true;
            }

            case FieldKind.Float32:
            {
                if (!float.TryParse(text, CultureInfo.InvariantCulture, out float f))
                {
                    error = $"字段 {field.Name} 需要有效的浮点数。";
                    return false;
                }

                if (!TryWriteDouble(buffer, field, devicePolicy, f))
                {
                    error = $"字段 {field.Name} 越界。";
                    return false;
                }

                return true;
            }

            case FieldKind.U8:
                if (!byte.TryParse(text, CultureInfo.InvariantCulture, out byte u8))
                {
                    error = $"字段 {field.Name} 需要 0..255 整数。";
                    return false;
                }

                return TryWriteChecked(buffer, field, devicePolicy, u8, out error);

            case FieldKind.I8:
                if (!sbyte.TryParse(text, CultureInfo.InvariantCulture, out sbyte i8))
                {
                    error = $"字段 {field.Name} 需要 -128..127 整数。";
                    return false;
                }

                return TryWriteChecked(buffer, field, devicePolicy, i8, out error);

            case FieldKind.U16:
                if (!ushort.TryParse(text, CultureInfo.InvariantCulture, out ushort u16))
                {
                    error = $"字段 {field.Name} 需要 0..65535 整数。";
                    return false;
                }

                return TryWriteChecked(buffer, field, devicePolicy, u16, out error);

            case FieldKind.I16:
                if (!short.TryParse(text, CultureInfo.InvariantCulture, out short i16))
                {
                    error = $"字段 {field.Name} 需要 -32768..32767 整数。";
                    return false;
                }

                return TryWriteChecked(buffer, field, devicePolicy, i16, out error);

            case FieldKind.U32:
                if (!uint.TryParse(text, CultureInfo.InvariantCulture, out uint u32))
                {
                    error = $"字段 {field.Name} 需要 0..4294967295 整数。";
                    return false;
                }

                return TryWriteChecked(buffer, field, devicePolicy, u32, out error);

            case FieldKind.I32:
                if (!int.TryParse(text, CultureInfo.InvariantCulture, out int i32))
                {
                    error = $"字段 {field.Name} 需要 32 位有符号整数。";
                    return false;
                }

                return TryWriteChecked(buffer, field, devicePolicy, i32, out error);

            default:
                error = $"不支持写入 {field.DataType} 类型。";
                return false;
        }
    }

    public static bool TryReadFlag(
        ReadOnlySpan<byte> buffer,
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy,
        out bool flag)
    {
        flag = false;
        if (!TryReadInt64(buffer, field, devicePolicy, out long raw))
        {
            return false;
        }

        long trueValue = field.TrueValue ?? 1;
        flag = raw == trueValue;
        return true;
    }

    public static bool TryWriteFlag(
        Span<byte> buffer,
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy,
        bool flag)
    {
        long trueValue = field.TrueValue ?? 1;
        long falseValue = field.FalseValue ?? 0;
        long encoded = flag ? trueValue : falseValue;
        return TryWriteInt64(buffer, field, devicePolicy, encoded);
    }

    /// <summary>读出业务编码字符串（支持任意整数位宽与 Ascii/Hex；数字 0 归一化为空串）。</summary>
    public static string ReadCodeString(
        ReadOnlySpan<byte> buffer,
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy = null)
    {
        if (field.DataType is FieldKind.Ascii or FieldKind.Hex)
        {
            string text = ReadText(buffer, field, devicePolicy);
            return text == "0" ? string.Empty : text;
        }

        if (TryReadInt64(buffer, field, devicePolicy, out long num))
        {
            return num == 0 ? string.Empty : num.ToString(CultureInfo.InvariantCulture);
        }

        return string.Empty;
    }

    /// <summary>写入业务编码字符串；Ascii/Hex 原样写入，整数字段支持十进制文本解析。</summary>
    public static bool TryWriteCodeString(
        Span<byte> buffer,
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy,
        string code)
    {
        if (field.DataType == FieldKind.Ascii)
        {
            return TryWriteText(buffer, field, devicePolicy, code, out _);
        }

        if (field.DataType == FieldKind.Hex)
        {
            return string.IsNullOrWhiteSpace(code)
                ? TryClearField(buffer, field)
                : TryWriteText(buffer, field, devicePolicy, code, out _);
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return TryWriteInt64(buffer, field, devicePolicy, 0);
        }

        return long.TryParse(code, CultureInfo.InvariantCulture, out long num)
            && TryWriteInt64(buffer, field, devicePolicy, num);
    }

    public static bool TryClearField(
        Span<byte> buffer,
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy = null)
    {
        if (field.DataType == FieldKind.Bit)
        {
            return TryWriteInt64(buffer, field, devicePolicy, 0);
        }

        int size = field.EffectiveSizeInBytes;
        if (size <= 0)
        {
            return false;
        }

        Span<byte> zeros = size <= 256 ? stackalloc byte[size] : new byte[size];
        zeros.Clear();
        return TryScatterBytes(buffer, field, zeros);
    }

    public static bool IsZeroOrEmpty(
        ReadOnlySpan<byte> buffer,
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy = null)
    {
        if (field.DataType is FieldKind.Ascii or FieldKind.Hex)
        {
            int len = field.EffectiveSizeInBytes;
            if (len <= 0)
            {
                return true;
            }

            Span<byte> temp = len <= 256 ? stackalloc byte[len] : new byte[len];
            if (!TryGatherBytes(buffer, field, temp))
            {
                return false;
            }

            foreach (byte b in temp)
            {
                if (b != 0 && b != (byte)' ')
                {
                    return false;
                }
            }

            return true;
        }

        return TryReadInt64(buffer, field, devicePolicy, out long val) && val == 0;
    }

    private static bool TryWriteChecked(
        Span<byte> buffer,
        ProtocolFieldConfig field,
        ByteOrderPolicy? devicePolicy,
        long value,
        out string error)
    {
        if (!TryWriteInt64(buffer, field, devicePolicy, value))
        {
            error = $"字段 {field.Name} 越界。";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static ushort ReadU16(ReadOnlySpan<byte> raw, FieldByteOrder order) => order switch
    {
        FieldByteOrder.LittleEndian or FieldByteOrder.SwapPairs => BinaryPrimitives.ReadUInt16LittleEndian(raw),
        _ => BinaryPrimitives.ReadUInt16BigEndian(raw),
    };

    private static void WriteU16(Span<byte> raw, ushort value, FieldByteOrder order)
    {
        if (order is FieldByteOrder.LittleEndian or FieldByteOrder.SwapPairs)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(raw, value);
            return;
        }

        BinaryPrimitives.WriteUInt16BigEndian(raw, value);
    }

    private static uint ReadU32(ReadOnlySpan<byte> raw, FieldByteOrder order) => order switch
    {
        FieldByteOrder.LittleEndian => BinaryPrimitives.ReadUInt32LittleEndian(raw),
        FieldByteOrder.SwapPairs => ((uint)raw[1] << 24) | ((uint)raw[0] << 16) | ((uint)raw[3] << 8) | raw[2],
        FieldByteOrder.WordSwap => ((uint)raw[2] << 24) | ((uint)raw[3] << 16) | ((uint)raw[0] << 8) | raw[1],
        _ => BinaryPrimitives.ReadUInt32BigEndian(raw),
    };

    private static void WriteU32(Span<byte> raw, uint value, FieldByteOrder order)
    {
        byte b3 = (byte)(value >> 24);
        byte b2 = (byte)(value >> 16);
        byte b1 = (byte)(value >> 8);
        byte b0 = (byte)value;

        switch (order)
        {
            case FieldByteOrder.LittleEndian:
                raw[0] = b0; raw[1] = b1; raw[2] = b2; raw[3] = b3;
                break;

            case FieldByteOrder.SwapPairs:
                raw[0] = b2; raw[1] = b3; raw[2] = b0; raw[3] = b1;
                break;

            case FieldByteOrder.WordSwap:
                raw[0] = b1; raw[1] = b0; raw[2] = b3; raw[3] = b2;
                break;

            default:
                raw[0] = b3; raw[1] = b2; raw[2] = b1; raw[3] = b0;
                break;
        }
    }

    private static void ApplySequenceOrder(Span<byte> buffer, FieldByteOrder order)
    {
        switch (order)
        {
            case FieldByteOrder.SwapPairs:
                for (int i = 0; i + 1 < buffer.Length; i += 2)
                {
                    (buffer[i], buffer[i + 1]) = (buffer[i + 1], buffer[i]);
                }
                break;

            case FieldByteOrder.LittleEndian:
                buffer.Reverse();
                break;

            case FieldByteOrder.WordSwap:
                for (int i = 0; i + 3 < buffer.Length; i += 4)
                {
                    (buffer[i], buffer[i + 2]) = (buffer[i + 2], buffer[i]);
                    (buffer[i + 1], buffer[i + 3]) = (buffer[i + 3], buffer[i + 1]);
                }
                break;
        }
    }

    private static string DecodeAscii(ReadOnlySpan<byte> buffer)
    {
        int end = buffer.Length;
        while (end > 0 && (buffer[end - 1] == 0 || buffer[end - 1] == (byte)' '))
        {
            end--;
        }

        Span<char> chars = end <= 256 ? stackalloc char[Math.Max(1, end)] : new char[end];
        for (int i = 0; i < end; i++)
        {
            chars[i] = (char)buffer[i];
        }

        return new string(chars[..end]);
    }

    private static bool TryParseHexBytes(string text, int expectedLength, out byte[] bytes)
    {
        bytes = new byte[expectedLength];
        string cleaned = text
            .Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Trim();

        if (cleaned.Length == 0)
        {
            return true;
        }

        if (cleaned.Length % 2 != 0 || cleaned.Length / 2 > expectedLength)
        {
            return false;
        }

        try
        {
            byte[] decoded = Convert.FromHexString(cleaned);
            decoded.CopyTo(bytes, 0);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryParseBoolOrBit(string text, out bool value)
    {
        string trimmed = text.Trim();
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
