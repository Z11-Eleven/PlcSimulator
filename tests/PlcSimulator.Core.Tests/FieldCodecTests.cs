using System.Buffers.Binary;
using PlcSimulator.Core.ByteOrder;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Core.Registers;

namespace PlcSimulator.Core.Tests;

public class FieldCodecTests
{
    [Fact]
    public void DiscreteByteIndices_U16AndU32AndAscii_RoundTripAcrossNonContiguousBytes()
    {
        var buffer = new byte[12];

        var u16Field = new ProtocolFieldConfig
        {
            Name = "to",
            DataType = FieldKind.U16,
            ByteIndices = [9, 2],
            ByteOrder = FieldByteOrder.BigEndian,
        };
        Assert.True(FieldCodec.TryWriteInt64(buffer, u16Field, null, 0x1234));
        Assert.Equal(0x12, buffer[9]);
        Assert.Equal(0x34, buffer[2]);
        Assert.True(FieldCodec.TryReadInt64(buffer, u16Field, null, out long u16Val));
        Assert.Equal(0x1234, u16Val);

        var u32Field = new ProtocolFieldConfig
        {
            Name = "tasknum",
            DataType = FieldKind.U32,
            ByteIndices = [11, 8, 5, 0],
            ByteOrder = FieldByteOrder.LittleEndian,
        };
        Assert.True(FieldCodec.TryWriteInt64(buffer, u32Field, null, 0x11223344));
        Assert.Equal(0x44, buffer[11]);
        Assert.Equal(0x33, buffer[8]);
        Assert.Equal(0x22, buffer[5]);
        Assert.Equal(0x11, buffer[0]);
        Assert.True(FieldCodec.TryReadInt64(buffer, u32Field, null, out long u32Val));
        Assert.Equal(0x11223344, u32Val);

        var asciiField = new ProtocolFieldConfig
        {
            Name = "code",
            DataType = FieldKind.Ascii,
            Length = 4,
            ByteIndices = [7, 6, 4, 3],
        };
        Assert.True(FieldCodec.TryWriteText(buffer, asciiField, null, "ABCD", out string err));
        Assert.Equal(string.Empty, err);
        Assert.Equal((byte)'A', buffer[7]);
        Assert.Equal((byte)'D', buffer[3]);
        Assert.Equal("ABCD", FieldCodec.ReadText(buffer, asciiField));
    }

    [Theory]
    [InlineData(FieldByteOrder.BigEndian, 0x11, 0x22, 0x33, 0x44)]
    [InlineData(FieldByteOrder.LittleEndian, 0x44, 0x33, 0x22, 0x11)]
    [InlineData(FieldByteOrder.SwapPairs, 0x22, 0x11, 0x44, 0x33)]
    [InlineData(FieldByteOrder.WordSwap, 0x33, 0x44, 0x11, 0x22)]
    public void FieldByteOrder_U32Variants_EncodeExpectedWireBytes(
        FieldByteOrder order,
        byte b0,
        byte b1,
        byte b2,
        byte b3)
    {
        var buffer = new byte[4];
        var field = new ProtocolFieldConfig
        {
            Name = "val",
            ByteOffset = 0,
            DataType = FieldKind.U32,
            ByteOrder = order,
        };

        Assert.True(FieldCodec.TryWriteInt64(buffer, field, null, 0x11223344));
        Assert.Equal([b0, b1, b2, b3], buffer);
        Assert.True(FieldCodec.TryReadInt64(buffer, field, null, out long readBack));
        Assert.Equal(0x11223344, readBack);
    }

    [Fact]
    public void ExplicitFieldByteOrder_OverridesDeviceByteOrderPolicyWithoutStacking()
    {
        var policy = new ByteOrderPolicy
        {
            Name = "AllLittle",
            WordByteOrder = WordByteOrder.LittleEndian,
            SwapFromByteOffset = 0,
        };

        var explicitBig = new ProtocolFieldConfig
        {
            Name = "explicit_be",
            ByteOffset = 0,
            DataType = FieldKind.U16,
            ByteOrder = FieldByteOrder.BigEndian,
        };
        var inherited = new ProtocolFieldConfig
        {
            Name = "inherited",
            ByteOffset = 2,
            DataType = FieldKind.U16,
            ByteOrder = FieldByteOrder.Inherit,
        };

        var buffer = new byte[4];
        Assert.True(FieldCodec.TryWriteInt64(buffer, explicitBig, policy, 0x1234));
        Assert.True(FieldCodec.TryWriteInt64(buffer, inherited, policy, 0x1234));

        // 显式 BigEndian 不被设备级 LittleEndian 叠加反序；Inherit 按设备策略翻转字节序。
        Assert.Equal(0x12, buffer[0]);
        Assert.Equal(0x34, buffer[1]);
        Assert.Equal(0x34, buffer[2]);
        Assert.Equal(0x12, buffer[3]);
    }

    [Fact]
    public void BitAddressing_SupportsByteU16U32ContainersAndAtomicRegisterModify()
    {
        var buffer = new byte[8];

        var bBit = new ProtocolFieldConfig
        {
            Name = "b5",
            ByteOffset = 0,
            DataType = FieldKind.Bit,
            BitContainer = BitContainerKind.Byte,
            BitIndex = 5,
        };
        var u16BeBit9 = new ProtocolFieldConfig
        {
            Name = "u16_be_9",
            ByteOffset = 2,
            DataType = FieldKind.Bit,
            BitContainer = BitContainerKind.U16,
            BitIndex = 9,
            ByteOrder = FieldByteOrder.BigEndian,
        };
        var u16LeBit9 = new ProtocolFieldConfig
        {
            Name = "u16_le_9",
            ByteOffset = 4,
            DataType = FieldKind.Bit,
            BitContainer = BitContainerKind.U16,
            BitIndex = 9,
            ByteOrder = FieldByteOrder.LittleEndian,
        };

        Assert.True(FieldCodec.TryWriteFlag(buffer, bBit, null, true));
        Assert.True(FieldCodec.TryWriteFlag(buffer, u16BeBit9, null, true));
        Assert.True(FieldCodec.TryWriteFlag(buffer, u16LeBit9, null, true));

        Assert.Equal(1 << 5, buffer[0]);
        Assert.Equal(0x02, buffer[2]);
        Assert.Equal(0x00, buffer[3]);
        Assert.Equal(0x00, buffer[4]);
        Assert.Equal(0x02, buffer[5]);

        // U32 WordSwap bit 20 -> byte slot (3 - 2) ^ 2 = 1 ^ 2 = 3? Let's verify exact U32 value alignment!
        var u32Buffer = new byte[4];
        var u32WordSwap = new ProtocolFieldConfig
        {
            Name = "u32_ws",
            ByteOffset = 0,
            DataType = FieldKind.U32,
            ByteOrder = FieldByteOrder.WordSwap,
        };
        Assert.True(FieldCodec.TryWriteInt64(u32Buffer, u32WordSwap, null, 1L << 20));
        var u32Bit20 = new ProtocolFieldConfig
        {
            Name = "b20",
            ByteOffset = 0,
            DataType = FieldKind.Bit,
            BitContainer = BitContainerKind.U32,
            BitIndex = 20,
            ByteOrder = FieldByteOrder.WordSwap,
        };
        Assert.True(FieldCodec.TryReadFlag(u32Buffer, u32Bit20, null, out bool isBit20Set));
        Assert.True(isBit20Set);

        // DeviceRegisterSpace.TryModifyByte 只改掩码指定位，保留相邻位。
        var space = new DeviceRegisterSpace("dev-1", [new RegisterBlock(string.Empty, 0, 4)]);
        Assert.True(space.TryWriteBytes(0, [0b1010_0101]));
        Assert.True(space.TryModifyByte(0, clearMask: 0b0000_0100, setMask: 0b0000_0010));
        var actual = new byte[1];
        Assert.True(space.TryReadBytes(0, actual));
        Assert.Equal(0b1010_0011, actual[0]);
    }

    [Fact]
    public void PrimitiveAndTextCodecs_I8Float32HexAndInvertedFlags_RoundTrip()
    {
        var buffer = new byte[16];

        var i8Field = new ProtocolFieldConfig { Name = "temp", ByteOffset = 0, DataType = FieldKind.I8 };
        var i32Field = new ProtocolFieldConfig { Name = "signed32", ByteOffset = 2, DataType = FieldKind.I32 };
        var f32Field = new ProtocolFieldConfig { Name = "weight", ByteOffset = 6, DataType = FieldKind.Float32 };
        var hexField = new ProtocolFieldConfig { Name = "rawhex", ByteOffset = 10, DataType = FieldKind.Hex, Length = 4 };
        var invFlag = new ProtocolFieldConfig
        {
            Name = "loaded",
            ByteOffset = 14,
            DataType = FieldKind.Bit,
            BitContainer = BitContainerKind.Byte,
            BitIndex = 0,
            TrueValue = 0,
            FalseValue = 1,
        };

        Assert.True(FieldCodec.TryWriteText(buffer, i8Field, null, "-42", out _));
        Assert.True(FieldCodec.TryWriteText(buffer, i32Field, null, "-987654", out _));
        Assert.True(FieldCodec.TryWriteText(buffer, f32Field, null, "12.5", out _));
        Assert.True(FieldCodec.TryWriteText(buffer, hexField, null, "DE AD BE EF", out _));
        Assert.True(FieldCodec.TryWriteFlag(buffer, invFlag, null, true));

        Assert.Equal("-42", FieldCodec.ReadText(buffer, i8Field));
        Assert.Equal("-987654", FieldCodec.ReadText(buffer, i32Field));
        Assert.Equal("12.5", FieldCodec.ReadText(buffer, f32Field));
        Assert.Equal("DE AD BE EF", FieldCodec.ReadText(buffer, hexField));

        // 反向极性：TrueValue=0 时写 true 对应位值为 0。
        Assert.Equal(0, buffer[14] & 1);
        Assert.True(FieldCodec.TryReadFlag(buffer, invFlag, null, out bool flag));
        Assert.True(flag);

        // CodeString 在整型与 Ascii 之间归一化 "0" 与 ""。
        var u32Task = new ProtocolFieldConfig { Name = "t", ByteOffset = 2, DataType = FieldKind.U32 };
        Assert.True(FieldCodec.TryWriteCodeString(buffer, u32Task, null, "20260001"));
        Assert.Equal("20260001", FieldCodec.ReadCodeString(buffer, u32Task));
        Assert.True(FieldCodec.TryWriteCodeString(buffer, u32Task, null, string.Empty));
        Assert.Equal(string.Empty, FieldCodec.ReadCodeString(buffer, u32Task));
    }

    [Fact]
    public void BuiltInProtocols_MatchLegacySrmAndNtiAndCatlLayouts()
    {
        ProtocolDefinition nti = BuiltInProtocols.Nti;
        Assert.Equal("NTI", nti.Name);
        Assert.Equal(30, nti.GetAreaRequiredBytes("read"));
        Assert.True(nti.TryGetField("read", "status", out ProtocolFieldConfig status));
        Assert.True(status.IsViewOnly);

        ProtocolDefinition catl = BuiltInProtocols.Catl;
        Assert.True(catl.TryGetField("read", "ack", out ProtocolFieldConfig ack));
        Assert.Equal(32, ack.ByteOffset);
        Assert.True(catl.TryGetField("write", "from", out ProtocolFieldConfig catlFrom));
        Assert.Equal(32, catlFrom.ByteOffset);

        ProtocolDefinition srm = BuiltInProtocols.Srm;
        byte[] frame = new byte[SrmLayout.CommandFrameLength];
        SrmFrames.BuildCommandFrame(
            new SrmCommand(0x1234, 0, SrmCommandType.GetC, 1, 2, 1, 3, 5, 1, 1, 1, 1, 2, 0, 0, 0),
            frame);
        Assert.True(SrmFrames.TryParseCommandPayload(srm, frame.AsSpan(2), out SrmRuntimeCommand parsed));
        Assert.Equal(SrmCommandType.GetC, parsed.CommandType);
        Assert.Equal("4660", parsed.Fork1TaskNum);
        Assert.Equal(1, parsed.ForkNo);
        Assert.Equal(5, parsed.Aisle);
        Assert.Equal(2, parsed.Depth);
        Assert.Equal(0x12, frame[4]);
        Assert.Equal(0x34, frame[5]);
        Assert.Equal(SrmCommandType.GetC, frame[6]);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(0, 2)));
    }
}
