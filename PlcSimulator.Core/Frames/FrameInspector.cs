using System.Buffers.Binary;
using PlcSimulator.Core.Protocols;

namespace PlcSimulator.Core.Frames;

/// <summary>协议字段级解码树节点。</summary>
public sealed record FrameDecodeNode(
    string Name,
    string Value,
    int ByteOffset,
    int ByteLength,
    IReadOnlyList<FrameDecodeNode> Children);

/// <summary>
/// 纯无状态协议报文解码器：按需解析单条 <see cref="FrameLogEntry"/>，
/// 支持 Modbus TCP、S7comm（TPKT/COTP/S7）与 Socket（堆垛机指令/状态/报警帧），
/// 任何截断或未知帧均安全降级展示，绝不抛出异常。
/// </summary>
public static class FrameInspector
{
    public static IReadOnlyList<FrameDecodeNode> Decode(in FrameLogEntry entry)
    {
        if (entry.Raw is null || entry.Raw.Length == 0)
        {
            return
            [
                Leaf("原始字节", "无原始字节（控制事件或未启用 recordRawFrames）", 0, 0),
            ];
        }

        ReadOnlySpan<byte> raw = entry.Raw;
        string protocol = entry.ProtocolTag;

        try
        {
            return protocol switch
            {
                "Modbus" => DecodeModbus(raw, entry.Direction),
                "S7" => DecodeS7(raw),
                "Socket" => DecodeSocket(raw, entry),
                _ => DecodeFallback(raw, protocol),
            };
        }
        catch (Exception)
        {
            return DecodeFallback(raw, protocol);
        }
    }

    // ---- Modbus ----

    private static IReadOnlyList<FrameDecodeNode> DecodeModbus(ReadOnlySpan<byte> raw, FrameDirection direction)
    {
        List<FrameDecodeNode> roots = [];
        int pduOffset = 0;

        if (FrameLogEntry.HasMbapHeader(raw, direction))
        {
            ushort txId = BinaryPrimitives.ReadUInt16BigEndian(raw[0..2]);
            ushort protoId = BinaryPrimitives.ReadUInt16BigEndian(raw[2..4]);
            ushort length = BinaryPrimitives.ReadUInt16BigEndian(raw[4..6]);
            byte unitId = raw[6];

            roots.Add(new FrameDecodeNode(
                "MBAP 头",
                $"Tx={txId}, Unit={unitId}, Len={length}",
                0,
                7,
                [
                    Leaf("事务 ID (TransactionId)", $"0x{txId:X4} ({txId})", 0, 2),
                    Leaf("协议 ID (ProtocolId)", $"0x{protoId:X4} ({(protoId == 0 ? "Modbus TCP" : "未知")})", 2, 2),
                    Leaf("长度 (Length)", $"{length} 字节（含 UnitId + PDU）", 4, 2),
                    Leaf("站号 (UnitId)", unitId.ToString(), 6, 1),
                ]));

            pduOffset = 7;
        }

        if (pduOffset >= raw.Length)
        {
            return roots.Count > 0 ? roots : DecodeFallback(raw, "Modbus");
        }

        ReadOnlySpan<byte> pdu = raw[pduOffset..];
        byte fc = pdu[0];
        bool isException = (fc & 0x80) != 0;
        byte baseFc = (byte)(fc & 0x7F);
        string fcName = ModbusFunctionName(baseFc);

        List<FrameDecodeNode> pduChildren =
        [
            Leaf("功能码", isException
                ? $"0x{fc:X2}（异常响应，原功能码 0x{baseFc:X2} {fcName}）"
                : $"0x{fc:X2}（{fcName}）", pduOffset, 1),
        ];

        if (isException)
        {
            if (pdu.Length >= 2)
            {
                byte exCode = pdu[1];
                pduChildren.Add(Leaf("异常码", $"0x{exCode:X2}（{ModbusExceptionName(exCode)}）", pduOffset + 1, 1));
            }

            roots.Add(new FrameDecodeNode(
                "Modbus PDU（异常）",
                $"FC=0x{fc:X2} {fcName}",
                pduOffset,
                pdu.Length,
                pduChildren));
            return roots;
        }

        switch (baseFc)
        {
            case 0x01:
            case 0x02:
            case 0x03:
            case 0x04:
                if (direction == FrameDirection.Received && pdu.Length >= 5)
                {
                    ushort startAddr = BinaryPrimitives.ReadUInt16BigEndian(pdu[1..3]);
                    ushort qty = BinaryPrimitives.ReadUInt16BigEndian(pdu[3..5]);
                    string addrHint = baseFc is 0x03 or 0x04
                        ? $"{startAddr}（字节偏移 {startAddr * 2}）"
                        : startAddr.ToString();
                    pduChildren.Add(Leaf("起始地址", addrHint, pduOffset + 1, 2));
                    pduChildren.Add(Leaf("读取数量", qty.ToString(), pduOffset + 3, 2));
                }
                else if (direction == FrameDirection.Sent && pdu.Length >= 2)
                {
                    byte byteCount = pdu[1];
                    pduChildren.Add(Leaf("数据字节数", $"{byteCount} 字节", pduOffset + 1, 1));
                    int dataLen = Math.Min(byteCount, pdu.Length - 2);
                    if (dataLen > 0)
                    {
                        pduChildren.Add(BuildRegisterDataNode(
                            "返回数据",
                            pdu.Slice(2, dataLen),
                            pduOffset + 2,
                            expandRegisters: baseFc is 0x03 or 0x04));
                    }
                }
                break;

            case 0x05:
            case 0x06:
                if (pdu.Length >= 5)
                {
                    ushort addr = BinaryPrimitives.ReadUInt16BigEndian(pdu[1..3]);
                    ushort val = BinaryPrimitives.ReadUInt16BigEndian(pdu[3..5]);
                    pduChildren.Add(Leaf("目标地址", baseFc == 0x06 ? $"{addr}（字节偏移 {addr * 2}）" : addr.ToString(), pduOffset + 1, 2));
                    pduChildren.Add(Leaf("写入值", $"0x{val:X4} ({val})", pduOffset + 3, 2));
                }
                break;

            case 0x0F:
            case 0x10:
                if (direction == FrameDirection.Received && pdu.Length >= 6)
                {
                    ushort startAddr = BinaryPrimitives.ReadUInt16BigEndian(pdu[1..3]);
                    ushort qty = BinaryPrimitives.ReadUInt16BigEndian(pdu[3..5]);
                    byte byteCount = pdu[5];
                    pduChildren.Add(Leaf("起始地址", baseFc == 0x10 ? $"{startAddr}（字节偏移 {startAddr * 2}）" : startAddr.ToString(), pduOffset + 1, 2));
                    pduChildren.Add(Leaf("写入数量", qty.ToString(), pduOffset + 3, 2));
                    pduChildren.Add(Leaf("字节数", $"{byteCount} 字节", pduOffset + 5, 1));

                    int dataLen = Math.Min(byteCount, pdu.Length - 6);
                    if (dataLen > 0)
                    {
                        pduChildren.Add(BuildRegisterDataNode(
                            "写入负载",
                            pdu.Slice(6, dataLen),
                            pduOffset + 6,
                            expandRegisters: baseFc == 0x10));
                    }
                }
                else if (pdu.Length >= 5)
                {
                    ushort startAddr = BinaryPrimitives.ReadUInt16BigEndian(pdu[1..3]);
                    ushort qty = BinaryPrimitives.ReadUInt16BigEndian(pdu[3..5]);
                    pduChildren.Add(Leaf("起始地址", baseFc == 0x10 ? $"{startAddr}（字节偏移 {startAddr * 2}）" : startAddr.ToString(), pduOffset + 1, 2));
                    pduChildren.Add(Leaf("已写数量", qty.ToString(), pduOffset + 3, 2));
                }
                break;

            case 0x17:
                if (direction == FrameDirection.Received && pdu.Length >= 10)
                {
                    ushort readAddr = BinaryPrimitives.ReadUInt16BigEndian(pdu[1..3]);
                    ushort readQty = BinaryPrimitives.ReadUInt16BigEndian(pdu[3..5]);
                    ushort writeAddr = BinaryPrimitives.ReadUInt16BigEndian(pdu[5..7]);
                    ushort writeQty = BinaryPrimitives.ReadUInt16BigEndian(pdu[7..9]);
                    byte byteCount = pdu[9];
                    pduChildren.Add(Leaf("读起始地址", $"{readAddr}（字节偏移 {readAddr * 2}）", pduOffset + 1, 2));
                    pduChildren.Add(Leaf("读寄存器数", readQty.ToString(), pduOffset + 3, 2));
                    pduChildren.Add(Leaf("写起始地址", $"{writeAddr}（字节偏移 {writeAddr * 2}）", pduOffset + 5, 2));
                    pduChildren.Add(Leaf("写寄存器数", writeQty.ToString(), pduOffset + 7, 2));
                    pduChildren.Add(Leaf("写字节数", $"{byteCount} 字节", pduOffset + 9, 1));

                    int dataLen = Math.Min(byteCount, pdu.Length - 10);
                    if (dataLen > 0)
                    {
                        pduChildren.Add(BuildRegisterDataNode("写入负载", pdu.Slice(10, dataLen), pduOffset + 10, expandRegisters: true));
                    }
                }
                else if (direction == FrameDirection.Sent && pdu.Length >= 2)
                {
                    byte byteCount = pdu[1];
                    pduChildren.Add(Leaf("返回字节数", $"{byteCount} 字节", pduOffset + 1, 1));
                    int dataLen = Math.Min(byteCount, pdu.Length - 2);
                    if (dataLen > 0)
                    {
                        pduChildren.Add(BuildRegisterDataNode("返回数据", pdu.Slice(2, dataLen), pduOffset + 2, expandRegisters: true));
                    }
                }
                break;
        }

        roots.Add(new FrameDecodeNode(
            "Modbus PDU",
            $"FC=0x{fc:X2} {fcName}（{pdu.Length} 字节）",
            pduOffset,
            pdu.Length,
            pduChildren));

        return roots;
    }

    private static FrameDecodeNode BuildRegisterDataNode(
        string name,
        ReadOnlySpan<byte> data,
        int baseOffset,
        bool expandRegisters)
    {
        List<FrameDecodeNode> children = [];
        if (expandRegisters && data.Length >= 2)
        {
            int regCount = data.Length / 2;
            int shown = Math.Min(regCount, 16);
            for (int i = 0; i < shown; i++)
            {
                ushort value = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i * 2, 2));
                children.Add(Leaf($"Word[{i}]", $"0x{value:X4} ({value})", baseOffset + i * 2, 2));
            }

            if (regCount > shown)
            {
                children.Add(Leaf("其余寄存器", $"另有 {regCount - shown} 个字未展开（完整字节见左侧 Hex 视图）", baseOffset + shown * 2, data.Length - shown * 2));
            }
        }

        return new FrameDecodeNode(
            name,
            $"{data.Length} 字节 [{HexFormat.ToHex(data, 16)}]",
            baseOffset,
            data.Length,
            children);
    }

    // ---- S7comm ----

    private static IReadOnlyList<FrameDecodeNode> DecodeS7(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 4 || raw[0] != 3 || raw[1] != 0)
        {
            return DecodeFallback(raw, "S7");
        }

        List<FrameDecodeNode> roots = [];
        ushort tpktLen = BinaryPrimitives.ReadUInt16BigEndian(raw[2..4]);
        roots.Add(new FrameDecodeNode(
            "TPKT 头",
            $"版本 {raw[0]}，帧长 {tpktLen} 字节",
            0,
            4,
            [
                Leaf("版本号", raw[0].ToString(), 0, 1),
                Leaf("保留字节", raw[1].ToString(), 1, 1),
                Leaf("报文总长", $"{tpktLen} 字节（实际 {raw.Length} 字节）", 2, 2),
            ]));

        if (raw.Length < 6)
        {
            return roots;
        }

        int cotpLenField = raw[4];
        int cotpTotal = Math.Min(1 + cotpLenField, raw.Length - 4);
        byte cotpType = raw[5];
        string cotpName = cotpType switch
        {
            0xE0 => "CR 连接请求",
            0xD0 => "CC 连接确认",
            0xF0 => "DT 数据传输",
            _ => $"0x{cotpType:X2}",
        };

        List<FrameDecodeNode> cotpChildren =
        [
            Leaf("头长度字段", cotpLenField.ToString(), 4, 1),
            Leaf("PDU 类型", $"0x{cotpType:X2}（{cotpName}）", 5, 1),
        ];

        if (cotpType is 0xE0 or 0xD0 && cotpTotal >= 6)
        {
            ushort dstRef = BinaryPrimitives.ReadUInt16BigEndian(raw.Slice(6, 2));
            ushort srcRef = BinaryPrimitives.ReadUInt16BigEndian(raw.Slice(8, 2));
            cotpChildren.Add(Leaf("目标引用 (DstRef)", $"0x{dstRef:X4}", 6, 2));
            cotpChildren.Add(Leaf("源引用 (SrcRef)", $"0x{srcRef:X4}", 8, 2));
        }
        else if (cotpType == 0xF0 && cotpTotal >= 3)
        {
            byte tpdu = raw[6];
            bool lastUnit = (tpdu & 0x80) != 0;
            cotpChildren.Add(Leaf("TPDU 编号 / EOT", $"0x{tpdu:X2}（末帧={lastUnit}）", 6, 1));
        }

        roots.Add(new FrameDecodeNode("COTP 头", cotpName, 4, cotpTotal, cotpChildren));

        int s7Offset = 4 + cotpTotal;
        if (cotpType != 0xF0 || s7Offset + 10 > raw.Length || raw[s7Offset] != 0x32)
        {
            return roots;
        }

        byte rosctr = raw[s7Offset + 1];
        ushort pduRef = BinaryPrimitives.ReadUInt16BigEndian(raw.Slice(s7Offset + 4, 2));
        ushort paramLen = BinaryPrimitives.ReadUInt16BigEndian(raw.Slice(s7Offset + 6, 2));
        ushort dataLen = BinaryPrimitives.ReadUInt16BigEndian(raw.Slice(s7Offset + 8, 2));
        int headerLen = rosctr is 2 or 3 ? 12 : 10;

        string rosctrName = rosctr switch
        {
            1 => "Job（请求）",
            2 => "Ack（确认）",
            3 => "Ack_Data（应答数据）",
            7 => "Userdata",
            _ => $"0x{rosctr:X2}",
        };

        List<FrameDecodeNode> headerChildren =
        [
            Leaf("协议标识", "0x32 (S7comm)", s7Offset, 1),
            Leaf("消息类型 (ROSCTR)", $"{rosctr} - {rosctrName}", s7Offset + 1, 1),
            Leaf("PDU 引用 (PDU Ref)", pduRef.ToString(), s7Offset + 4, 2),
            Leaf("参数区长度", $"{paramLen} 字节", s7Offset + 6, 2),
            Leaf("数据区长度", $"{dataLen} 字节", s7Offset + 8, 2),
        ];

        if (headerLen == 12 && s7Offset + 12 <= raw.Length)
        {
            byte errClass = raw[s7Offset + 10];
            byte errCode = raw[s7Offset + 11];
            ushort errWord = BinaryPrimitives.ReadUInt16BigEndian(raw.Slice(s7Offset + 10, 2));
            headerChildren.Add(Leaf(
                "错误状态",
                errWord == 0 ? "0x0000（正常）" : $"0x{errWord:X4}（类 0x{errClass:X2} / 码 0x{errCode:X2}）",
                s7Offset + 10,
                2));
        }

        roots.Add(new FrameDecodeNode(
            "S7 Header",
            $"{rosctrName}，Ref={pduRef}，Param={paramLen}B，Data={dataLen}B",
            s7Offset,
            Math.Min(headerLen, raw.Length - s7Offset),
            headerChildren));

        int paramOffset = s7Offset + headerLen;
        int availParamLen = Math.Max(0, Math.Min(paramLen, raw.Length - paramOffset));
        byte s7Function = 0;

        if (availParamLen > 0)
        {
            ReadOnlySpan<byte> param = raw.Slice(paramOffset, availParamLen);
            s7Function = param[0];
            roots.Add(DecodeS7Parameters(param, paramOffset, rosctr));
        }

        int dataOffset = paramOffset + availParamLen;
        int availDataLen = Math.Max(0, Math.Min(dataLen, raw.Length - dataOffset));
        if (availDataLen > 0)
        {
            ReadOnlySpan<byte> data = raw.Slice(dataOffset, availDataLen);
            roots.Add(DecodeS7Data(data, dataOffset, rosctr, s7Function));
        }

        return roots;
    }

    private static FrameDecodeNode DecodeS7Parameters(ReadOnlySpan<byte> param, int offset, byte rosctr)
    {
        byte func = param[0];
        string funcName = func switch
        {
            0xF0 => "Setup Communication（协商 PDU）",
            0x04 => "Read Var（读取变量）",
            0x05 => "Write Var（写入变量）",
            _ => $"0x{func:X2}",
        };

        List<FrameDecodeNode> children = [Leaf("功能码", $"0x{func:X2}（{funcName}）", offset, 1)];

        if (func == 0xF0 && param.Length >= 8)
        {
            ushort amqCalling = BinaryPrimitives.ReadUInt16BigEndian(param[2..4]);
            ushort amqCalled = BinaryPrimitives.ReadUInt16BigEndian(param[4..6]);
            ushort pduLen = BinaryPrimitives.ReadUInt16BigEndian(param[6..8]);
            children.Add(Leaf("Max AmQ Calling", amqCalling.ToString(), offset + 2, 2));
            children.Add(Leaf("Max AmQ Called", amqCalled.ToString(), offset + 4, 2));
            children.Add(Leaf("协商 PDU 长度", $"{pduLen} 字节", offset + 6, 2));
        }
        else if (func is 0x04 or 0x05 && param.Length >= 2)
        {
            int itemCount = param[1];
            children.Add(Leaf("变量项数", itemCount.ToString(), offset + 1, 1));

            if (rosctr == 1)
            {
                for (int i = 0; i < itemCount; i++)
                {
                    int rel = 2 + i * 12;
                    if (rel + 12 > param.Length)
                    {
                        break;
                    }

                    ReadOnlySpan<byte> spec = param.Slice(rel, 12);
                    byte transportSize = spec[3];
                    ushort count = BinaryPrimitives.ReadUInt16BigEndian(spec[4..6]);
                    ushort dbNum = BinaryPrimitives.ReadUInt16BigEndian(spec[6..8]);
                    byte area = spec[8];
                    int bitAddr = (spec[9] << 16) | (spec[10] << 8) | spec[11];
                    int byteAddr = bitAddr / 8;
                    int bitRem = bitAddr % 8;

                    string areaText = area == 0x84 ? $"DB{dbNum}" : $"Area 0x{area:X2}";
                    string addrText = bitRem == 0 ? $"{areaText}.DBB{byteAddr}" : $"{areaText}.DBX{byteAddr}.{bitRem}";
                    string typeText = S7TransportTypeName(transportSize);

                    children.Add(new FrameDecodeNode(
                        $"项 #{i + 1}",
                        $"{addrText}，类型 {typeText}，数量 {count}",
                        offset + rel,
                        12,
                        [
                            Leaf("区域与 DB", $"{areaText}（Area=0x{area:X2}）", offset + rel + 6, 3),
                            Leaf("偏移地址", bitRem == 0 ? $"字节 {byteAddr}（位地址 {bitAddr}）" : $"字节 {byteAddr}.{bitRem}", offset + rel + 9, 3),
                            Leaf("数据类型与数量", $"{typeText}（0x{transportSize:X2}）× {count}", offset + rel + 3, 3),
                        ]));
                }
            }
        }

        return new FrameDecodeNode("S7 Parameter", funcName, offset, param.Length, children);
    }

    private static FrameDecodeNode DecodeS7Data(ReadOnlySpan<byte> data, int offset, byte rosctr, byte s7Function)
    {
        List<FrameDecodeNode> children = [];

        if (rosctr == 3 && s7Function == 0x05)
        {
            for (int i = 0; i < data.Length; i++)
            {
                byte rc = data[i];
                children.Add(Leaf($"写入项 #{i + 1} 返回码", $"0x{rc:X2}（{S7ReturnCodeName(rc)}）", offset + i, 1));
            }

            return new FrameDecodeNode("S7 Data（写入结果）", $"{data.Length} 项", offset, data.Length, children);
        }

        int pos = 0;
        int itemIndex = 0;
        while (pos + 4 <= data.Length)
        {
            itemIndex++;
            byte returnCode = data[pos];
            byte transportSize = data[pos + 1];
            ushort rawLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 2, 2));
            int byteLen = transportSize == 9 ? rawLen : (rawLen + 7) / 8;
            int headerOffset = offset + pos;
            pos += 4;

            int actualLen = Math.Min(byteLen, Math.Max(0, data.Length - pos));
            ReadOnlySpan<byte> payload = actualLen > 0 ? data.Slice(pos, actualLen) : ReadOnlySpan<byte>.Empty;

            List<FrameDecodeNode> itemChildren =
            [
                Leaf("返回码", $"0x{returnCode:X2}（{S7ReturnCodeName(returnCode)}）", headerOffset, 1),
                Leaf("传输编码与长度", $"0x{transportSize:X2}，{actualLen} 字节（线长字段 {rawLen}）", headerOffset + 1, 3),
            ];

            if (actualLen > 0)
            {
                itemChildren.Add(Leaf("字节数据 (Hex)", HexFormat.ToHex(payload, 32), offset + pos, actualLen));
                itemChildren.Add(Leaf("ASCII 预览", HexFormat.ToAscii(payload), offset + pos, actualLen));

                if (actualLen == 2)
                {
                    ushort u16 = BinaryPrimitives.ReadUInt16BigEndian(payload);
                    itemChildren.Add(Leaf("U16 大端值", $"{u16} (0x{u16:X4})", offset + pos, 2));
                }
                else if (actualLen == 4)
                {
                    uint u32 = BinaryPrimitives.ReadUInt32BigEndian(payload);
                    itemChildren.Add(Leaf("U32 大端值", $"{u32} (0x{u32:X8})", offset + pos, 4));
                }
            }

            children.Add(new FrameDecodeNode(
                $"数据项 #{itemIndex}",
                $"状态 {S7ReturnCodeName(returnCode)}，{actualLen} 字节",
                headerOffset,
                4 + actualLen,
                itemChildren));

            pos += actualLen;
            if (actualLen % 2 != 0 && pos < data.Length)
            {
                pos++;
            }
        }

        return new FrameDecodeNode("S7 Data", $"{itemIndex} 项（共 {data.Length} 字节）", offset, data.Length, children);
    }

    // ---- Socket (SRM) ----

    private static IReadOnlyList<FrameDecodeNode> DecodeSocket(ReadOnlySpan<byte> raw, in FrameLogEntry entry)
    {
        string summary = entry.Summary ?? string.Empty;

        if (summary.Contains("报警帧", StringComparison.Ordinal))
        {
            return DecodeSocketAlarm(raw);
        }

        if (summary.Contains("指令帧", StringComparison.Ordinal)
            || (entry.Direction == FrameDirection.Received && raw.Length is SrmLayout.CommandAreaLength or SrmLayout.CommandFrameLength))
        {
            return DecodeSocketCommand(raw);
        }

        if (summary.Contains("状态帧", StringComparison.Ordinal)
            || (entry.Direction == FrameDirection.Sent && raw.Length >= SrmLayout.MinStatusFrameLength))
        {
            return DecodeSocketStatus(raw);
        }

        return DecodeFallback(raw, "Socket");
    }

    private static IReadOnlyList<FrameDecodeNode> DecodeSocketCommand(ReadOnlySpan<byte> raw)
    {
        List<FrameDecodeNode> roots = [];
        int payloadOffset = raw.Length >= SrmLayout.CommandFrameLength ? SrmLayout.CommandPayloadOffset : 0;

        if (payloadOffset > 0)
        {
            roots.Add(Leaf("帧前导字节", HexFormat.ToHex(raw[..payloadOffset]), 0, payloadOffset));
        }

        if (raw.Length < payloadOffset + SrmLayout.CommandAreaLength)
        {
            roots.Add(Leaf("指令负载（截断）", $"仅 {Math.Max(0, raw.Length - payloadOffset)} 字节，期望至少 {SrmLayout.CommandAreaLength} 字节", payloadOffset, Math.Max(0, raw.Length - payloadOffset)));
            return roots;
        }

        ReadOnlySpan<byte> payload = raw.Slice(payloadOffset, SrmLayout.CommandAreaLength);
        ushort fork2Task = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(0, 2));
        ushort fork1Task = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(2, 2));
        byte cmdType = payload[4];
        byte fork1Goods = payload[5];
        byte fork2Goods = payload[6];
        byte forkNo = payload[7];
        byte actionPoint = payload[8];
        byte aisle = payload[9];
        byte row = payload[10];
        byte column = payload[11];
        byte cell = payload[12];
        byte level = payload[13];
        byte depth = payload[14];
        byte fireFlag = payload[19];
        byte face1 = payload[21];
        byte face2 = payload[22];

        List<FrameDecodeNode> fields =
        [
            Leaf("货叉2任务号 (fork2tasknum)", fork2Task.ToString(), payloadOffset + 0, 2),
            Leaf("货叉1任务号 (fork1tasknum)", fork1Task.ToString(), payloadOffset + 2, 2),
            Leaf("指令类型 (commandtype)", $"{cmdType}（{SrmCommandTypeName(cmdType)}）", payloadOffset + 4, 1),
            Leaf("货叉1货型 (fork1goodstype)", fork1Goods.ToString(), payloadOffset + 5, 1),
            Leaf("货叉2货型 (fork2goodstype)", fork2Goods.ToString(), payloadOffset + 6, 1),
            Leaf("货叉号 (forkno)", $"{forkNo}（{SrmForkNoName(forkNo)}）", payloadOffset + 7, 1),
            Leaf("目标位置", $"动作点={actionPoint}, 巷道={aisle}, 排={row}, 列={column}, 货格={cell}, 层={level}, 深={depth}", payloadOffset + 8, 7),
            Leaf("火警标志 (fireflag)", fireFlag.ToString(), payloadOffset + 19, 1),
            Leaf("面1 / 面2 (face1/face2)", $"{face1} / {face2}", payloadOffset + 21, 2),
        ];

        roots.Add(new FrameDecodeNode(
            "堆垛机指令帧",
            $"{SrmCommandTypeName(cmdType)}，叉1任务={fork1Task}，叉2任务={fork2Task}，动作点={actionPoint}",
            payloadOffset,
            SrmLayout.CommandAreaLength,
            fields));

        return roots;
    }

    private static IReadOnlyList<FrameDecodeNode> DecodeSocketStatus(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < SrmLayout.MinStatusFrameLength)
        {
            return DecodeFallback(raw, "Socket");
        }

        ushort fork2Task = BinaryPrimitives.ReadUInt16BigEndian(raw.Slice(2, 2));
        ushort fork1Task = BinaryPrimitives.ReadUInt16BigEndian(raw.Slice(4, 2));
        byte report = raw[6];
        byte mode = raw[7];
        byte forkStatus = raw[8];
        byte activeFork = raw[9];
        byte actionPoint = raw[10];
        byte aisle = raw[11];
        byte row = raw[12];
        byte column = raw[13];
        byte cell = raw[14];
        byte level = raw[15];
        byte depth = raw[16];
        byte photo = raw[18];
        byte face1 = raw[20];
        byte face2 = raw[21];
        byte fire = raw[22];

        List<FrameDecodeNode> fields =
        [
            Leaf("货叉2任务号 (fork2tasknum)", fork2Task.ToString(), 2, 2),
            Leaf("货叉1任务号 (fork1tasknum)", fork1Task.ToString(), 4, 2),
            Leaf("作业状态 (report)", $"{report}（{SrmReportName(report)}）", 6, 1),
            Leaf("工作模式 (mode)", $"0x{mode:X2}（{FormatSrmModeBits(mode)}）", 7, 1),
            Leaf("货叉状态 (forkstatus)", $"0x{forkStatus:X2}（{FormatSrmForkStatus(forkStatus)}）", 8, 1),
            Leaf("当前货叉 (activefork)", $"{activeFork}（{SrmForkNoName(activeFork)}）", 9, 1),
            Leaf("当前位置", $"动作点={actionPoint}, 巷道={aisle}, 排={row}, 列={column}, 货格={cell}, 层={level}, 深={depth}", 10, 7),
            Leaf("载货光电 (photo)", photo.ToString(), 18, 1),
            Leaf("面1 / 面2 (face1/face2)", $"{face1} / {face2}", 20, 2),
            Leaf("火警状态 (fire)", fire == 0 ? "0（正常）" : $"{fire}（火警）", 22, 1),
        ];

        return
        [
            new FrameDecodeNode(
                "堆垛机状态帧",
                $"{SrmReportName(report)}，模式={FormatSrmModeBits(mode)}，叉1任务={fork1Task}，叉2任务={fork2Task}",
                0,
                raw.Length,
                fields),
        ];
    }

    private static IReadOnlyList<FrameDecodeNode> DecodeSocketAlarm(ReadOnlySpan<byte> raw)
    {
        List<FrameDecodeNode> activeNodes = [];
        int totalBits = 0;

        for (int byteIndex = 0; byteIndex < raw.Length; byteIndex++)
        {
            byte value = raw[byteIndex];
            if (value == 0)
            {
                continue;
            }

            List<string> bits = [];
            for (int bit = 0; bit < 8; bit++)
            {
                if ((value & (1 << bit)) != 0)
                {
                    bits.Add($"bit {bit}");
                    totalBits++;
                }
            }

            activeNodes.Add(Leaf($"字节 [{byteIndex}]", $"0x{value:X2} -> {string.Join(", ", bits)}", byteIndex, 1));
        }

        string summary = activeNodes.Count == 0
            ? $"无活跃报警（全零 {raw.Length} 字节）"
            : $"活跃报警字节 {activeNodes.Count} 个，置位共 {totalBits} 位（帧长 {raw.Length} 字节）";

        return
        [
            new FrameDecodeNode("堆垛机报警位图帧", summary, 0, raw.Length, activeNodes),
        ];
    }

    // ---- 兜底与字典 ----

    private static IReadOnlyList<FrameDecodeNode> DecodeFallback(ReadOnlySpan<byte> raw, string protocol)
        =>
        [
            new FrameDecodeNode(
                $"原始报文（{protocol}）",
                $"共 {raw.Length} 字节",
                0,
                raw.Length,
                [
                    Leaf("前导 Hex", HexFormat.ToHex(raw, 32), 0, Math.Min(raw.Length, 32)),
                    Leaf("ASCII 预览", HexFormat.ToAscii(raw[..Math.Min(raw.Length, 64)]), 0, Math.Min(raw.Length, 64)),
                ]),
        ];

    private static FrameDecodeNode Leaf(string name, string value, int offset, int length)
        => new(name, value, offset, length, []);

    private static string ModbusFunctionName(byte fc) => fc switch
    {
        0x01 => "读线圈",
        0x02 => "读离散输入",
        0x03 => "读保持寄存器",
        0x04 => "读输入寄存器",
        0x05 => "写单个线圈",
        0x06 => "写单个寄存器",
        0x0F => "写多个线圈",
        0x10 => "写多个寄存器",
        0x17 => "读写多个寄存器",
        _ => "未知功能码",
    };

    private static string ModbusExceptionName(byte code) => code switch
    {
        0x01 => "非法功能码",
        0x02 => "非法数据地址",
        0x03 => "非法数据值",
        0x04 => "从站设备故障",
        0x05 => "确认",
        0x06 => "从站设备忙",
        _ => "未知异常码",
    };

    private static string S7TransportTypeName(byte type) => type switch
    {
        0x01 => "Bit",
        0x02 => "Byte",
        0x03 => "Char",
        0x04 => "Word",
        0x05 => "Int",
        0x06 => "DWord",
        0x07 => "DInt",
        0x08 => "Real",
        _ => $"Type(0x{type:X2})",
    };

    private static string S7ReturnCodeName(byte code) => code switch
    {
        0xFF => "成功",
        0x03 => "拒绝访问",
        0x05 => "地址越界/非法地址",
        0x06 => "不支持的类型",
        0x0A => "对象不存在",
        0x00 => "保留/未返回",
        _ => $"代码 0x{code:X2}",
    };

    private static string SrmCommandTypeName(byte cmd) => cmd switch
    {
        SrmCommandType.NoFunc => "清除指令",
        SrmCommandType.PosGet => "移动/定位",
        SrmCommandType.Stock => "盘点/探货",
        SrmCommandType.GetC => "取货",
        SrmCommandType.PutC => "放货",
        _ => "未定义指令",
    };

    private static string SrmReportName(byte report) => report switch
    {
        SrmFunctionReport.Idle => "空闲",
        SrmFunctionReport.PosGetRunning => "移动中",
        SrmFunctionReport.PosGetDone => "移动完成",
        SrmFunctionReport.StockRunning => "盘点中",
        SrmFunctionReport.StockDone => "盘点完成",
        SrmFunctionReport.GetPosRunning => "取货定位中",
        SrmFunctionReport.GetDone => "取货完成",
        SrmFunctionReport.PutPosRunning => "放货定位中",
        SrmFunctionReport.PutDone => "放货完成",
        _ => "其他状态",
    };

    private static string SrmForkNoName(byte forkNo) => forkNo switch
    {
        0 => "默认/全部",
        1 => "货叉 1",
        2 => "货叉 2",
        3 => "双货叉",
        _ => forkNo.ToString(),
    };

    private static string FormatSrmModeBits(byte mode)
    {
        List<string> flags = [];
        if ((mode & SrmFunctionMode.Auto) != 0) flags.Add("自动");
        if ((mode & SrmFunctionMode.SemiAuto) != 0) flags.Add("半自动");
        if ((mode & SrmFunctionMode.Manual) != 0) flags.Add("手动");
        if ((mode & SrmFunctionMode.SoftStop) != 0) flags.Add("软停");
        if ((mode & SrmFunctionMode.Ready) != 0) flags.Add("就绪");
        if ((mode & SrmFunctionMode.Fault) != 0) flags.Add("故障");
        return flags.Count == 0 ? "无标志" : string.Join(" + ", flags);
    }

    private static string FormatSrmForkStatus(byte forkStatus)
    {
        List<string> loaded = [];
        if ((forkStatus & SrmForkStatusBits.Fork1) != 0) loaded.Add("货叉1有货");
        if ((forkStatus & SrmForkStatusBits.Fork2) != 0) loaded.Add("货叉2有货");
        return loaded.Count == 0 ? "双叉空载" : string.Join(" / ", loaded);
    }
}
