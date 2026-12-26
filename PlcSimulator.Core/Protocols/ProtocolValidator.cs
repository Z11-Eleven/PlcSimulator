using PlcSimulator.Core.ByteOrder;

namespace PlcSimulator.Core.Protocols;

public sealed record ProtocolValidationResult(
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings)
{
    public bool IsValid => Errors.Count == 0;
}

public sealed record ByteFieldUsage(
    ProtocolFieldConfig Field,
    bool IsBit,
    int? BitInByte,
    bool IsViewOnly);

public sealed record ByteOccupancyCell(
    int ByteIndex,
    IReadOnlyList<ByteFieldUsage> Usages,
    bool HasConflict,
    string? ConflictReason);

/// <summary>
/// 协议完整性与字节占用校验器：
/// <list type="bullet">
/// <item>按逻辑区独立检查重叠，避免误报读写不对称或共址协议。</item>
/// <item>同字节不同 Bit 允许共享；同 Bit 冲突、非 Bit 与非 ViewOnly 字节重叠报错。</item>
/// </list>
/// </summary>
public static class ProtocolValidator
{
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    public static ProtocolValidationResult Validate(ProtocolDefinition protocol)
    {
        ArgumentNullException.ThrowIfNull(protocol);

        List<string> errors = [];
        List<string> warnings = [];

        if (string.IsNullOrWhiteSpace(protocol.Name))
        {
            errors.Add("协议名称不能为空。");
        }

        if (protocol.Areas.Count == 0)
        {
            errors.Add($"协议 {protocol.Name} 未定义任何逻辑字节区（areas）。");
        }

        foreach ((string areaName, ProtocolAreaConfig area) in protocol.Areas)
        {
            if (area.MinLengthBytes < 0)
            {
                errors.Add($"协议 {protocol.Name} 逻辑区 {areaName} 的 minLengthBytes 不能为负。");
            }

            if (area.PayloadOffset < 0)
            {
                errors.Add($"协议 {protocol.Name} 逻辑区 {areaName} 的 payloadOffset 不能为负。");
            }

            if (area.MaxLengthBytes is int maxLen && maxLen < area.MinLengthBytes)
            {
                errors.Add($"协议 {protocol.Name} 逻辑区 {areaName} 的 maxLengthBytes 小于 minLengthBytes。");
            }

            if (!string.IsNullOrWhiteSpace(area.SharedWith) && !protocol.Areas.ContainsKey(area.SharedWith))
            {
                errors.Add($"协议 {protocol.Name} 逻辑区 {areaName} 的 sharedWith 引用了不存在的区域 \"{area.SharedWith}\"。");
            }
        }

        HashSet<string> fieldKeys = new(StringComparer.OrdinalIgnoreCase);

        foreach (ProtocolFieldConfig field in protocol.Fields)
        {
            string label = string.IsNullOrWhiteSpace(field.Name) ? "(未命名字段)" : field.Name;

            if (string.IsNullOrWhiteSpace(field.Name))
            {
                errors.Add($"协议 {protocol.Name} 存在名称为空的字段。");
            }
            else if (!fieldKeys.Add($"{field.Area}\0{field.Name}"))
            {
                errors.Add($"协议 {protocol.Name} 逻辑区 {field.Area} 中字段 \"{field.Name}\" 重复定义。");
            }

            if (protocol.Areas.Count > 0 && !protocol.Areas.ContainsKey(field.Area))
            {
                errors.Add($"协议 {protocol.Name} 字段 {label} 引用了未定义的逻辑区 \"{field.Area}\"。");
            }

            if (field.DataType is FieldKind.Ascii or FieldKind.Hex)
            {
                int size = field.EffectiveSizeInBytes;
                if (size <= 0)
                {
                    errors.Add($"协议 {protocol.Name} 字段 {field.Area}.{label} 为 {field.DataType} 类型，长度必须大于 0。");
                }
            }

            if (field.ByteIndices is { Count: > 0 } indices)
            {
                int expected = field.EffectiveSizeInBytes;
                if (expected > 0 && indices.Count != expected)
                {
                    errors.Add(
                        $"协议 {protocol.Name} 字段 {field.Area}.{label} 的 byteIndices 长度为 {indices.Count}，"
                        + $"与数据类型 {field.DataType} 所需字节数 {expected} 不匹配。");
                }

                HashSet<int> seen = [];
                foreach (int idx in indices)
                {
                    if (idx < 0)
                    {
                        errors.Add($"协议 {protocol.Name} 字段 {field.Area}.{label} 的 byteIndices 包含负数下标 {idx}。");
                    }
                    else if (!seen.Add(idx))
                    {
                        errors.Add($"协议 {protocol.Name} 字段 {field.Area}.{label} 的 byteIndices 包含重复下标 {idx}。");
                    }
                }
            }
            else if (field.ByteOffset < 0)
            {
                errors.Add($"协议 {protocol.Name} 字段 {field.Area}.{label} 的 byteOffset={field.ByteOffset} 不能为负。");
            }

            if (field.DataType == FieldKind.Bit)
            {
                int maxBit = field.BitContainer switch
                {
                    BitContainerKind.U16 => 15,
                    BitContainerKind.U32 => 31,
                    _ => 7,
                };

                if (field.BitIndex is not int bit || bit < 0 || bit > maxBit)
                {
                    errors.Add(
                        $"协议 {protocol.Name} 位字段 {field.Area}.{label} 的 bitIndex 必须在 0..{maxBit}（容器 {field.BitContainer}）内。");
                }
            }
        }

        // 按逻辑区独立检查字节与位冲突。
        IEnumerable<string> areasToCheck = protocol.Areas.Keys
            .Concat(protocol.Fields.Select(static f => f.Area))
            .Distinct(Comparer);

        foreach (string area in areasToCheck)
        {
            IReadOnlyList<ByteOccupancyCell> occupancy = BuildByteOccupancy(protocol, area);
            foreach (ByteOccupancyCell cell in occupancy)
            {
                if (cell.HasConflict && !string.IsNullOrEmpty(cell.ConflictReason))
                {
                    errors.Add($"协议 {protocol.Name} [{area}] Byte {cell.ByteIndex}：{cell.ConflictReason}");
                }
            }
        }

        ValidateSemantics(protocol, warnings, errors);

        return new ProtocolValidationResult(errors, warnings);
    }

    public static IReadOnlyList<ByteOccupancyCell> BuildByteOccupancy(
        ProtocolDefinition protocol,
        string area,
        ByteOrderPolicy? devicePolicy = null,
        int? minimumDisplayBytes = null)
    {
        ArgumentNullException.ThrowIfNull(protocol);

        List<ProtocolFieldConfig> fields = [.. protocol.GetFields(area)];
        int totalBytes = Math.Max(protocol.GetAreaRequiredBytes(area), minimumDisplayBytes ?? 0);

        Dictionary<int, List<ByteFieldUsage>> byByte = [];

        foreach (ProtocolFieldConfig field in fields)
        {
            if (field.DataType == FieldKind.Bit)
            {
                if (FieldCodec.TryResolvePhysicalBit(field, devicePolicy, out int relByte, out int bitInByte))
                {
                    totalBytes = Math.Max(totalBytes, relByte + 1);
                    AddUsage(byByte, relByte, new ByteFieldUsage(field, IsBit: true, BitInByte: bitInByte, IsViewOnly: field.IsViewOnly));
                }

                continue;
            }

            foreach (int offset in field.ResolvePhysicalByteOffsets())
            {
                if (offset < 0)
                {
                    continue;
                }

                totalBytes = Math.Max(totalBytes, offset + 1);
                AddUsage(byByte, offset, new ByteFieldUsage(field, IsBit: false, BitInByte: null, IsViewOnly: field.IsViewOnly));
            }
        }

        List<ByteOccupancyCell> cells = new(totalBytes);
        for (int b = 0; b < totalBytes; b++)
        {
            if (!byByte.TryGetValue(b, out List<ByteFieldUsage>? usages))
            {
                cells.Add(new ByteOccupancyCell(b, [], HasConflict: false, ConflictReason: null));
                continue;
            }

            string? conflict = DetectConflict(usages);
            cells.Add(new ByteOccupancyCell(b, usages, conflict is not null, conflict));
        }

        return cells;
    }

    private static string? DetectConflict(List<ByteFieldUsage> usages)
    {
        List<ByteFieldUsage> nonViewNonBit = [];
        List<ByteFieldUsage> bitUsages = [];

        foreach (ByteFieldUsage usage in usages)
        {
            if (usage.IsViewOnly)
            {
                continue;
            }

            if (usage.IsBit)
            {
                bitUsages.Add(usage);
            }
            else
            {
                nonViewNonBit.Add(usage);
            }
        }

        if (nonViewNonBit.Count > 1)
        {
            return $"字段 {string.Join("、", nonViewNonBit.Select(static u => u.Field.Name))} 字节重叠";
        }

        if (nonViewNonBit.Count == 1 && bitUsages.Count > 0)
        {
            return $"字节字段 {nonViewNonBit[0].Field.Name} 与位字段 {string.Join("、", bitUsages.Select(static u => u.Field.Name))} 重叠";
        }

        if (bitUsages.Count > 1)
        {
            IEnumerable<IGrouping<int, ByteFieldUsage>> dupBits = bitUsages
                .Where(static u => u.BitInByte.HasValue)
                .GroupBy(static u => u.BitInByte!.Value)
                .Where(static g => g.Count() > 1);

            foreach (IGrouping<int, ByteFieldUsage> group in dupBits)
            {
                return $"bit {group.Key} 被 {string.Join("、", group.Select(static u => u.Field.Name))} 重复占用";
            }
        }

        return null;
    }

    private static void AddUsage(Dictionary<int, List<ByteFieldUsage>> map, int byteIndex, ByteFieldUsage usage)
    {
        if (!map.TryGetValue(byteIndex, out List<ByteFieldUsage>? list))
        {
            list = [];
            map[byteIndex] = list;
        }

        list.Add(usage);
    }

    private static void ValidateSemantics(ProtocolDefinition protocol, List<string> warnings, List<string> errors)
    {
        if (protocol.DeviceKind == ProtocolDeviceKind.Conveyor && protocol.ConveyorSemantics is ConveyorSemanticsConfig conv)
        {
            CheckFieldType(protocol, "write", conv.TaskNumField, allowFallback: true, allowString: true, allowBit: false, warnings, errors);
            CheckFieldType(protocol, "write", conv.ToField, allowFallback: true, allowString: true, allowBit: false, warnings, errors);
            CheckFieldType(protocol, "write", conv.FromField, allowFallback: true, allowString: true, allowBit: false, warnings, errors);
            CheckFieldType(protocol, "write", conv.GoodsTypeField, allowFallback: true, allowString: false, allowBit: false, warnings, errors);
            CheckFieldType(protocol, "read", conv.LoadedField, allowFallback: false, allowString: false, allowBit: true, warnings, errors);
            CheckFieldType(protocol, "read", conv.AutoField, allowFallback: false, allowString: false, allowBit: true, warnings, errors);
            CheckFieldType(protocol, "read", conv.FaultField, allowFallback: false, allowString: false, allowBit: true, warnings, errors);

            if (!string.IsNullOrWhiteSpace(conv.HandshakeField)
                && !protocol.TryGetField("read", conv.HandshakeField, out _)
                && !protocol.TryGetField("write", conv.HandshakeField, out _))
            {
                warnings.Add($"协议 {protocol.Name} 指定的握手字段 \"{conv.HandshakeField}\" 未在字段表中定义，完成任务后将直接复位不等待握手清零。");
            }
        }

        if (protocol.DeviceKind == ProtocolDeviceKind.Srm && protocol.SrmSemantics is SrmSemanticsConfig srm)
        {
            CheckFieldType(protocol, "command", srm.CommandTypeField, allowFallback: false, allowString: false, allowBit: false, warnings, errors);
            CheckFieldType(protocol, "status", srm.StatusReportField, allowFallback: false, allowString: false, allowBit: false, warnings, errors);

            if (!string.IsNullOrWhiteSpace(srm.CommandTypeField) && !protocol.TryGetField("command", srm.CommandTypeField, out _))
            {
                warnings.Add($"协议 {protocol.Name} 未在 command 区映射指令类型字段 \"{srm.CommandTypeField}\"。");
            }

            if (!string.IsNullOrWhiteSpace(srm.StatusReportField) && !protocol.TryGetField("status", srm.StatusReportField, out _))
            {
                warnings.Add($"协议 {protocol.Name} 未在 status 区映射作业状态字段 \"{srm.StatusReportField}\"。");
            }
        }
    }

    private static void CheckFieldType(
        ProtocolDefinition protocol,
        string area,
        string? fieldName,
        bool allowFallback,
        bool allowString,
        bool allowBit,
        List<string> warnings,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return;
        }

        bool found = allowFallback
            ? protocol.TryGetFieldWithFallback(area, fieldName, out ProtocolFieldConfig field, out _)
            : protocol.TryGetField(area, fieldName, out field);

        if (!found)
        {
            return;
        }

        if (field.DataType == FieldKind.Bit && !allowBit)
        {
            errors.Add($"协议 {protocol.Name} 语义字段 {area}.{fieldName} 不能是 Bit 类型。");
        }
        else if (field.DataType is FieldKind.Ascii or FieldKind.Hex && !allowString)
        {
            warnings.Add($"协议 {protocol.Name} 语义字段 {area}.{fieldName} 为文本类型 {field.DataType}，请确认业务需要。");
        }
    }
}
