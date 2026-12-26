using System.Buffers.Binary;
using PlcSimulator.Core.Frames;
using PlcSimulator.Core.Protocols;

namespace PlcSimulator.Core.Tests;

public class FrameInspectorTests
{
    private static FrameLogEntry Entry(
        FrameDirection direction,
        string summary,
        byte[]? raw,
        string connectionId = "127.0.0.1:502 #1",
        string deviceId = "DEV-1")
        => new(DateTime.UnixEpoch, connectionId, deviceId, direction, summary, raw, 1.25);

    private static IEnumerable<FrameDecodeNode> Flatten(IEnumerable<FrameDecodeNode> nodes)
    {
        foreach (FrameDecodeNode node in nodes)
        {
            yield return node;
            foreach (FrameDecodeNode child in Flatten(node.Children))
            {
                yield return child;
            }
        }
    }

    [Fact]
    public void Modbus_ReadRequestPdu_DecodesAddressAndQuantityAndIsNotWrite()
    {
        byte[] pdu = [0x03, 0x00, 0x0A, 0x00, 0x0F];
        FrameLogEntry entry = Entry(FrameDirection.Received, "FC=0x03 addr=10 qty=15", pdu);

        Assert.Equal("Modbus", entry.ProtocolTag);
        Assert.False(entry.IsWriteFrame);
        Assert.False(entry.IsFaultOrError);

        IReadOnlyList<FrameDecodeNode> roots = FrameInspector.Decode(in entry);
        FrameDecodeNode pduNode = Assert.Single(roots);
        Assert.Equal("Modbus PDU", pduNode.Name);
        Assert.Equal(0, pduNode.ByteOffset);
        Assert.Equal(5, pduNode.ByteLength);

        var all = Flatten(roots).ToList();
        Assert.Contains(all, n => n.Name == "起始地址" && n.Value.Contains("10", StringComparison.Ordinal) && n.ByteOffset == 1);
        Assert.Contains(all, n => n.Name == "读取数量" && n.Value == "15" && n.ByteOffset == 3);
    }

    [Fact]
    public void Modbus_WriteMultipleRegisters_DecodesWordsAndMarksWrite()
    {
        byte[] pdu = [0x10, 0x00, 0x05, 0x00, 0x02, 0x04, 0x04, 0xD2, 0x00, 0x2A];
        FrameLogEntry entry = Entry(FrameDirection.Received, "FC=0x10 addr=5 qty=2", pdu);

        Assert.True(entry.IsWriteFrame);

        var all = Flatten(FrameInspector.Decode(in entry)).ToList();
        Assert.Contains(all, n => n.Name == "Word[0]" && n.Value.Contains("1234", StringComparison.Ordinal) && n.ByteOffset == 6);
        Assert.Contains(all, n => n.Name == "Word[1]" && n.Value.Contains("42", StringComparison.Ordinal) && n.ByteOffset == 8);
    }

    [Fact]
    public void Modbus_ExceptionResponseWithMbap_SplitsMbapAndFlagsError()
    {
        // MBAP(Tx=7, Proto=0, Len=3, Unit=1) + Exception PDU(0x83, 0x02)
        byte[] frame = [0x00, 0x07, 0x00, 0x00, 0x00, 0x03, 0x01, 0x83, 0x02];
        FrameLogEntry entry = Entry(FrameDirection.Sent, "FC=0x03 异常响应 0x02", frame);

        Assert.True(entry.IsFaultOrError);
        Assert.False(entry.IsWriteFrame);

        IReadOnlyList<FrameDecodeNode> roots = FrameInspector.Decode(in entry);
        Assert.Equal(2, roots.Count);
        Assert.Equal("MBAP 头", roots[0].Name);
        Assert.Equal(7, roots[0].ByteLength);
        Assert.Equal("Modbus PDU（异常）", roots[1].Name);
        Assert.Equal(7, roots[1].ByteOffset);

        var all = Flatten(roots).ToList();
        Assert.Contains(all, n => n.Name == "异常码" && n.Value.Contains("非法数据地址", StringComparison.Ordinal));
    }

    [Fact]
    public void S7_CotpConnectionRequest_DecodesTpktAndCotp()
    {
        byte[] cr = Convert.FromHexString("0300001611E00000000100C1020100C2020101C0010A");
        FrameLogEntry entry = Entry(FrameDirection.Received, "[S7] COTP 连接请求（22 字节）", cr, "s7-1", "SC01");

        Assert.Equal("S7", entry.ProtocolTag);
        Assert.False(entry.IsWriteFrame);
        Assert.False(entry.IsFaultOrError);

        IReadOnlyList<FrameDecodeNode> roots = FrameInspector.Decode(in entry);
        Assert.Equal(2, roots.Count);
        Assert.Equal("TPKT 头", roots[0].Name);
        Assert.Equal("COTP 头", roots[1].Name);
        Assert.Contains("CR 连接请求", roots[1].Value, StringComparison.Ordinal);
    }

    [Fact]
    public void S7_SetupCommReadWriteAndErrorAck_DecodeStructureAndFlags()
    {
        // 1. Setup Communication (0xF0)
        byte[] setup =
        [
            0x03, 0x00, 0x00, 0x19, 0x02, 0xF0, 0x80,
            0x32, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x08, 0x00, 0x00,
            0xF0, 0x00, 0x00, 0x01, 0x00, 0x01, 0x03, 0xC0,
        ];
        FrameLogEntry setupEntry = Entry(FrameDirection.Received, "[S7] 协商 PDU（25 字节）", setup, "s7-1", "SC01");
        var setupAll = Flatten(FrameInspector.Decode(in setupEntry)).ToList();
        Assert.Contains(setupAll, n => n.Name == "协商 PDU 长度" && n.Value.Contains("960", StringComparison.Ordinal));

        // 2. Read Var DB61.DBB0 23 bytes
        byte[] readJob =
        [
            0x03, 0x00, 0x00, 0x1F, 0x02, 0xF0, 0x80,
            0x32, 0x01, 0x00, 0x00, 0x00, 0x02, 0x00, 0x0E, 0x00, 0x00,
            0x04, 0x01,
            0x12, 0x0A, 0x10, 0x02, 0x00, 0x17, 0x00, 0x3D, 0x84, 0x00, 0x00, 0x00,
        ];
        FrameLogEntry readEntry = Entry(FrameDirection.Received, "[S7] 读取 DB61.0，类型 2，数量 23（31 字节）", readJob, "s7-1", "SC01");
        Assert.False(readEntry.IsWriteFrame);
        var readAll = Flatten(FrameInspector.Decode(in readEntry)).ToList();
        Assert.Contains(readAll, n => n.Name == "项 #1" && n.Value.Contains("DB61.DBB0", StringComparison.Ordinal));

        // 3. Write Var DB60.DBB2 2 bytes = 0x03E8 (1000)
        byte[] writeJob =
        [
            0x03, 0x00, 0x00, 0x25, 0x02, 0xF0, 0x80,
            0x32, 0x01, 0x00, 0x00, 0x00, 0x03, 0x00, 0x0E, 0x00, 0x06,
            0x05, 0x01,
            0x12, 0x0A, 0x10, 0x02, 0x00, 0x02, 0x00, 0x3C, 0x84, 0x00, 0x00, 0x10,
            0x00, 0x04, 0x00, 0x10, 0x03, 0xE8,
        ];
        FrameLogEntry writeEntry = Entry(FrameDirection.Received, "[S7] 写入 DB60.2，类型 2，数量 2（37 字节）", writeJob, "s7-1", "SC01");
        Assert.True(writeEntry.IsWriteFrame);
        var writeAll = Flatten(FrameInspector.Decode(in writeEntry)).ToList();
        Assert.Contains(writeAll, n => n.Name == "项 #1" && n.Value.Contains("DB60.DBB2", StringComparison.Ordinal));
        Assert.Contains(writeAll, n => n.Name == "U16 大端值" && n.Value.Contains("1000", StringComparison.Ordinal));

        // 4. Error Ack_Data (error 0x8500)
        byte[] errAck =
        [
            0x03, 0x00, 0x00, 0x13, 0x02, 0xF0, 0x80,
            0x32, 0x03, 0x00, 0x00, 0x00, 0x03, 0x00, 0x00, 0x00, 0x00, 0x85, 0x00,
        ];
        FrameLogEntry errEntry = Entry(FrameDirection.Sent, "[S7] 写入 DB60.2 应答：错误 0x8500（19 字节）", errAck, "s7-1", "SC01");
        Assert.True(errEntry.IsFaultOrError);
        var errAll = Flatten(FrameInspector.Decode(in errEntry)).ToList();
        Assert.Contains(errAll, n => n.Name == "错误状态" && n.Value.Contains("0x8500", StringComparison.Ordinal));
    }

    [Fact]
    public void Socket_SrmCommandStatusAndAlarmFrames_DecodeExpectedFields()
    {
        // Command frame (26 bytes)
        byte[] cmdBytes = new byte[SrmLayout.CommandFrameLength];
        var cmd = new SrmCommand(
            Fork1TaskNum: 1234,
            Fork2TaskNum: 5678,
            CommandType: SrmCommandType.GetC,
            ForkNo: 1,
            Fork1GoodsType: 2,
            Fork2GoodsType: 0,
            ActionPoint: 3,
            Aisle: 1,
            Row: 2,
            Column: 5,
            Cell: 1,
            Level: 4,
            Depth: 1,
            FireFlag: 0,
            Face1: 0,
            Face2: 0);
        SrmFrames.BuildCommandFrame(cmd, cmdBytes);

        FrameLogEntry cmdEntry = Entry(FrameDirection.Received, "指令帧 26 字节", cmdBytes, "127.0.0.1:2000 #1", "SC01");
        Assert.Equal("Socket", cmdEntry.ProtocolTag);
        Assert.True(cmdEntry.IsWriteFrame);
        var cmdAll = Flatten(FrameInspector.Decode(in cmdEntry)).ToList();
        Assert.Contains(cmdAll, n => n.Name.Contains("fork1tasknum", StringComparison.Ordinal) && n.Value == "1234");
        Assert.Contains(cmdAll, n => n.Name.Contains("commandtype", StringComparison.Ordinal) && n.Value.Contains("取货", StringComparison.Ordinal));

        // Status frame (74 bytes)
        byte[] statusBytes = new byte[SrmLayout.DefaultStatusFrameLength];
        BinaryPrimitives.WriteUInt16BigEndian(statusBytes.AsSpan(4, 2), 1234);
        statusBytes[6] = SrmFunctionReport.GetDone;
        statusBytes[7] = SrmFunctionMode.Standby;
        statusBytes[8] = SrmForkStatusBits.Fork1;
        statusBytes[10] = 3;
        statusBytes[22] = 1;

        FrameLogEntry statusEntry = Entry(FrameDirection.Sent, "状态帧 74 字节", statusBytes, "127.0.0.1:4000 #2", "SC01");
        Assert.False(statusEntry.IsWriteFrame);
        var statusAll = Flatten(FrameInspector.Decode(in statusEntry)).ToList();
        Assert.Contains(statusAll, n => n.Name.Contains("report", StringComparison.Ordinal) && n.Value.Contains("取货完成", StringComparison.Ordinal));
        Assert.Contains(statusAll, n => n.Name.Contains("mode", StringComparison.Ordinal) && n.Value.Contains("自动 + 就绪", StringComparison.Ordinal));
        Assert.Contains(statusAll, n => n.Name.Contains("fire", StringComparison.Ordinal) && n.Value.Contains("火警", StringComparison.Ordinal));

        // Alarm frame (100 bytes with active bits)
        byte[] alarmBytes = new byte[SrmLayout.DefaultAlarmFrameLength];
        alarmBytes[2] = 0b0000_1001; // bit 0 & bit 3
        alarmBytes[99] = 0b1000_0000; // bit 7

        FrameLogEntry alarmEntry = Entry(FrameDirection.Sent, "报警帧 100 字节", alarmBytes, "127.0.0.1:6000 #3", "SC01");
        IReadOnlyList<FrameDecodeNode> alarmRoots = FrameInspector.Decode(in alarmEntry);
        FrameDecodeNode alarmRoot = Assert.Single(alarmRoots);
        Assert.Equal(2, alarmRoot.Children.Count);
        Assert.Contains("bit 0, bit 3", alarmRoot.Children[0].Value, StringComparison.Ordinal);
        Assert.Contains("bit 7", alarmRoot.Children[1].Value, StringComparison.Ordinal);

        // All-zero alarm frame
        FrameLogEntry zeroAlarmEntry = Entry(FrameDirection.Sent, "报警帧 100 字节", new byte[100], "127.0.0.1:6000 #3", "SC01");
        FrameDecodeNode zeroRoot = Assert.Single(FrameInspector.Decode(in zeroAlarmEntry));
        Assert.Empty(zeroRoot.Children);
        Assert.Contains("无活跃报警", zeroRoot.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedOrEmptyFrames_FallBackSafelyWithoutThrowing()
    {
        FrameLogEntry emptyEntry = Entry(FrameDirection.Received, "连接关闭", null);
        Assert.NotEmpty(FrameInspector.Decode(in emptyEntry));

        FrameLogEntry unknownEntry = Entry(FrameDirection.Received, "未知原始流", [0xDE, 0xAD, 0xBE, 0xEF]);
        FrameDecodeNode root = Assert.Single(FrameInspector.Decode(in unknownEntry));
        Assert.Contains("4 字节", root.Value, StringComparison.Ordinal);

        FrameLogEntry truncatedS7 = Entry(FrameDirection.Received, "[S7] 截断帧", [0x03, 0x00, 0x00], "s7-1", "SC01");
        Assert.NotEmpty(FrameInspector.Decode(in truncatedS7));
    }
}
