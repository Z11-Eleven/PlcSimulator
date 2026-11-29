using System.Text.Json;
using System.Text.Json.Serialization;

namespace PlcSimulator.Core.Protocols;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProtocolDeviceKind
{
    Conveyor,
    Srm,
    Custom,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FieldByteOrder
{
    /// <summary>未显式指定：若设备配置了旧版 ByteOrderPolicy 且覆盖该字段则按其变换，否则按默认大端处理。</summary>
    Inherit,

    /// <summary>大端（16位 AB，32位 ABCD）。</summary>
    BigEndian,

    /// <summary>小端（16位 BA，32位 DCBA；ASCII 为整体逆序）。</summary>
    LittleEndian,

    /// <summary>每 2 字节反序（16位 BA，32位 BADC；ASCII 成对字节互换，如 WCS 条码交换）。</summary>
    SwapPairs,

    /// <summary>双字节字交换（32位 CDAB）。</summary>
    WordSwap,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BitContainerKind
{
    Byte,
    U16,
    U32,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CommandTriggerMode
{
    /// <summary>收齐有效载荷的全部字节后触发指令（默认，兼容既有 S7 分段写入）。</summary>
    FullPayload,

    /// <summary>写入指定的触发字段（如 commandtype）所在字节后立即触发指令。</summary>
    OnFieldWrite,
}

/// <summary>协议中的一个逻辑字节区（如输送机的 read/write，或堆垛机的 command/status/alarm）。</summary>
public sealed class ProtocolAreaConfig
{
    public int MinLengthBytes { get; set; }

    public int? DefaultLengthBytes { get; set; }

    public int? MaxLengthBytes { get; set; }

    /// <summary>指令帧或写块前导保留字节数（例如 Socket SRM 26 字节指令帧前导为 2）。</summary>
    public int PayloadOffset { get; set; }

    /// <summary>与其他区共用物理字节区（例如输送机 write 默认共用 read）。</summary>
    public string? SharedWith { get; set; }

    public CommandTriggerMode TriggerMode { get; set; } = CommandTriggerMode.FullPayload;

    public string? TriggerField { get; set; } = "commandtype";

    public ProtocolAreaConfig Clone() => new()
    {
        MinLengthBytes = MinLengthBytes,
        DefaultLengthBytes = DefaultLengthBytes,
        MaxLengthBytes = MaxLengthBytes,
        PayloadOffset = PayloadOffset,
        SharedWith = SharedWith,
        TriggerMode = TriggerMode,
        TriggerField = TriggerField,
    };
}

/// <summary>
/// 协议中单个字段到逻辑字节数组（Byte[]）的映射规则。
/// 支持连续切片（ByteOffset + DataType/Length）、离散字节下标（ByteIndices）、
/// 字段级字节序、单字节/字内位寻址以及布尔极性/枚举码值。
/// </summary>
public sealed class ProtocolFieldConfig
{
    public string Area { get; set; } = "read";

    public string Name { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public int ByteOffset { get; set; }

    /// <summary>可选离散物理字节下标列表（例如 [3, 2]）；非空时优先于连续 ByteOffset。</summary>
    public List<int>? ByteIndices { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public FieldKind DataType { get; set; } = FieldKind.U16;

    /// <summary>Ascii / Hex 类型字节长度；其他类型忽略。</summary>
    public int Length { get; set; }

    public FieldByteOrder ByteOrder { get; set; } = FieldByteOrder.Inherit;

    public BitContainerKind BitContainer { get; set; } = BitContainerKind.Byte;

    /// <summary>DataType == Bit 时有效：Byte 容器为 0..7，U16 为 0..15，U32 为 0..31。</summary>
    public int? BitIndex { get; set; }

    /// <summary>组合视图字段（如整字 status），在校验中允许与同字节的 Bit 字段共存。</summary>
    public bool IsViewOnly { get; set; }

    /// <summary>语义标志为真时的数值（如 NTI loaded 为 0，CATL autoManual 为 2）。</summary>
    public long? TrueValue { get; set; }

    /// <summary>语义标志为假时的数值（如 NTI loaded 为 1，CATL autoManual 为 1）。</summary>
    public long? FalseValue { get; set; }

    /// <summary>该字段数据切片的字节数（Bit 字段取决于所属 BitContainer 宽度）。</summary>
    [JsonIgnore]
    public int EffectiveSizeInBytes
    {
        get
        {
            if (DataType == FieldKind.Bit)
            {
                return BitContainer switch
                {
                    BitContainerKind.U16 => 2,
                    BitContainerKind.U32 => 4,
                    _ => 1,
                };
            }

            if (DataType is FieldKind.Ascii or FieldKind.Hex)
            {
                return Length > 0 ? Length : (ByteIndices?.Count ?? 0);
            }

            return DataType switch
            {
                FieldKind.U8 or FieldKind.I8 => 1,
                FieldKind.U16 or FieldKind.I16 => 2,
                FieldKind.U32 or FieldKind.I32 or FieldKind.Float32 => 4,
                _ => 0,
            };
        }
    }

    /// <summary>返回该字段覆盖的物理字节下标序列。</summary>
    public IReadOnlyList<int> ResolvePhysicalByteOffsets()
    {
        if (ByteIndices is { Count: > 0 })
        {
            return ByteIndices;
        }

        int size = EffectiveSizeInBytes;
        if (size <= 0)
        {
            return [];
        }

        int[] offsets = new int[size];
        for (int i = 0; i < size; i++)
        {
            offsets[i] = ByteOffset + i;
        }

        return offsets;
    }

    /// <summary>该字段在物理字节区中覆盖的最大排他上界（maxIndex + 1）。</summary>
    [JsonIgnore]
    public int MaxEndByteOffset
    {
        get
        {
            IReadOnlyList<int> offsets = ResolvePhysicalByteOffsets();
            if (offsets.Count == 0)
            {
                return ByteOffset;
            }

            int max = 0;
            foreach (int offset in offsets)
            {
                if (offset + 1 > max)
                {
                    max = offset + 1;
                }
            }

            return max;
        }
    }

    public FieldDescriptor ToFieldDescriptor()
        => new(Name, ByteIndices is { Count: > 0 } ? ByteIndices[0] : ByteOffset, DataType, EffectiveSizeInBytes);

    public ProtocolFieldConfig Clone() => new()
    {
        Area = Area,
        Name = Name,
        DisplayName = DisplayName,
        ByteOffset = ByteOffset,
        ByteIndices = ByteIndices is null ? null : [.. ByteIndices],
        DataType = DataType,
        Length = Length,
        ByteOrder = ByteOrder,
        BitContainer = BitContainer,
        BitIndex = BitIndex,
        IsViewOnly = IsViewOnly,
        TrueValue = TrueValue,
        FalseValue = FalseValue,
    };
}

/// <summary>输送机状态机使用的逻辑字段映射与握手默认值。</summary>
public sealed class ConveyorSemanticsConfig
{
    public string? HandshakeField { get; set; } = "heartbeat";

    public int DefaultSetValue { get; set; } = 1;

    public int DefaultClearValue { get; set; } = 2;

    public string? LoadedField { get; set; } = "loaded";

    public string? AutoField { get; set; } = "auto";

    public string? FaultField { get; set; } = "fault";

    public string? TaskNumField { get; set; } = "tasknum";

    public string? GoodsTypeField { get; set; } = "goodstype";

    public string? FromField { get; set; } = "from";

    public string? ToField { get; set; } = "to";

    public string? BarcodeField { get; set; } = "barcode";

    public ConveyorSemanticsConfig Clone() => (ConveyorSemanticsConfig)MemberwiseClone();
}

/// <summary>堆垛机状态机使用的指令码、回报状态码、模式位与逻辑字段映射。</summary>
public sealed class SrmSemanticsConfig
{
    // ---- 指令码（WCS -> 堆垛机）----
    public int NoFunc { get; set; } = SrmCommandType.NoFunc;

    public int PosGet { get; set; } = SrmCommandType.PosGet;

    public int Stock { get; set; } = SrmCommandType.Stock;

    public int GetC { get; set; } = SrmCommandType.GetC;

    public int PutC { get; set; } = SrmCommandType.PutC;

    public string AvoidanceTaskNum { get; set; } = SrmCommandType.AvoidanceTaskNum.ToString();

    // ---- 回报状态码（堆垛机 -> WCS）----
    public int Idle { get; set; } = SrmFunctionReport.Idle;

    public int PosGetRunning { get; set; } = SrmFunctionReport.PosGetRunning;

    public int PosGetDone { get; set; } = SrmFunctionReport.PosGetDone;

    public int StockRunning { get; set; } = SrmFunctionReport.StockRunning;

    public int StockDone { get; set; } = SrmFunctionReport.StockDone;

    public int GetPosRunning { get; set; } = SrmFunctionReport.GetPosRunning;

    public int GetDone { get; set; } = SrmFunctionReport.GetDone;

    public int PutPosRunning { get; set; } = SrmFunctionReport.PutPosRunning;

    public int PutDone { get; set; } = SrmFunctionReport.PutDone;

    // ---- 工作模式组合字节值（使用合并 ModeField 时生效）----
    public int ModeAutoBit { get; set; } = SrmFunctionMode.Auto;

    public int ModeManual { get; set; } = SrmFunctionMode.Manual;

    public int ModeReadyBit { get; set; } = SrmFunctionMode.Ready;

    public int ModeStandby { get; set; } = SrmFunctionMode.Standby;

    public int ModeFault { get; set; } = SrmFunctionMode.Fault;

    // ---- 货叉载货掩码（使用合并 ForkStatusField 时生效）----
    public int Fork1LoadedMask { get; set; } = SrmForkStatusBits.Fork1;

    public int Fork2LoadedMask { get; set; } = SrmForkStatusBits.Fork2;

    // ---- 逻辑字段名（指令区 / 状态区），留空或未在 Fields 定义则跳过 ----
    public string? CommandFork1TaskField { get; set; } = "fork1tasknum";

    public string? CommandFork2TaskField { get; set; } = "fork2tasknum";

    public string? CommandTypeField { get; set; } = "commandtype";

    public string? CommandForkNoField { get; set; } = "forkno";

    public string? CommandFork1GoodsTypeField { get; set; } = "fork1goodstype";

    public string? CommandFork2GoodsTypeField { get; set; } = "fork2goodstype";

    public string? CommandActionPointField { get; set; } = "actionpoint";

    public string? CommandAisleField { get; set; } = "aisle";

    public string? CommandRowField { get; set; } = "row";

    public string? CommandColumnField { get; set; } = "column";

    public string? CommandCellField { get; set; } = "cell";

    public string? CommandLevelField { get; set; } = "level";

    public string? CommandDepthField { get; set; } = "depth";

    public string? CommandFireFlagField { get; set; } = "fireflag";

    public string? CommandFace1Field { get; set; } = "face1";

    public string? CommandFace2Field { get; set; } = "face2";

    public string? StatusFork1TaskField { get; set; } = "fork1tasknum";

    public string? StatusFork2TaskField { get; set; } = "fork2tasknum";

    public string? StatusReportField { get; set; } = "report";

    public string? StatusModeField { get; set; } = "mode";

    public string? StatusForkStatusField { get; set; } = "forkstatus";

    public string? StatusActiveForkField { get; set; } = "activefork";

    public string? StatusActionPointField { get; set; } = "actionpoint";

    public string? StatusAisleField { get; set; } = "aisle";

    public string? StatusRowField { get; set; } = "row";

    public string? StatusColumnField { get; set; } = "column";

    public string? StatusCellField { get; set; } = "cell";

    public string? StatusLevelField { get; set; } = "level";

    public string? StatusDepthField { get; set; } = "depth";

    public string? StatusPhotoField { get; set; } = "photo";

    public string? StatusFace1Field { get; set; } = "face1";

    public string? StatusFace2Field { get; set; } = "face2";

    public string? StatusFireField { get; set; } = "fire";

    // ---- 可选独立标志位字段（自定义协议可把模式/货叉状态映射到独立位或字节）----
    public string? StatusModeAutoField { get; set; }

    public string? StatusModeManualField { get; set; }

    public string? StatusModeReadyField { get; set; }

    public string? StatusModeFaultField { get; set; }

    public string? StatusFork1LoadedField { get; set; }

    public string? StatusFork2LoadedField { get; set; }

    public SrmSemanticsConfig Clone() => (SrmSemanticsConfig)MemberwiseClone();
}

/// <summary>
/// 统一协议模板：定义逻辑字节区、每个字段在字节数组中的映射位置与类型，以及状态机语义码表。
/// </summary>
public sealed class ProtocolDefinition
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    public int Version { get; set; } = 1;

    public string Name { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public ProtocolDeviceKind DeviceKind { get; set; } = ProtocolDeviceKind.Conveyor;

    public List<string> Aliases { get; set; } = [];

    [JsonIgnore]
    public bool IsBuiltIn { get; init; }

    [JsonIgnore]
    public string? SourcePath { get; set; }

    public Dictionary<string, ProtocolAreaConfig> Areas { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<ProtocolFieldConfig> Fields { get; set; } = [];

    public ConveyorSemanticsConfig? ConveyorSemantics { get; set; }

    public SrmSemanticsConfig? SrmSemantics { get; set; }

    public bool MatchesName(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        if (string.Equals(Name, candidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (string alias in Aliases)
        {
            if (string.Equals(alias, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public IReadOnlyList<ProtocolFieldConfig> GetFields(string area)
        => [.. Fields.Where(f => string.Equals(f.Area, area, StringComparison.OrdinalIgnoreCase))];

    public bool TryGetField(string area, string fieldName, out ProtocolFieldConfig field)
    {
        foreach (ProtocolFieldConfig candidate in Fields)
        {
            if (string.Equals(candidate.Area, area, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.Name, fieldName, StringComparison.OrdinalIgnoreCase))
            {
                field = candidate;
                return true;
            }
        }

        field = null!;
        return false;
    }

    /// <summary>
    /// 按逻辑区查找字段；若为共享写区且未显式定义独立写区字段，则自动回退到 SharedWith 目标区。
    /// </summary>
    public bool TryGetFieldWithFallback(string area, string fieldName, out ProtocolFieldConfig field, out string resolvedArea)
    {
        if (TryGetField(area, fieldName, out field))
        {
            resolvedArea = area;
            return true;
        }

        if (Areas.TryGetValue(area, out ProtocolAreaConfig? areaConfig)
            && !string.IsNullOrWhiteSpace(areaConfig.SharedWith)
            && GetFields(area).Count == 0
            && TryGetField(areaConfig.SharedWith, fieldName, out field))
        {
            resolvedArea = areaConfig.SharedWith;
            return true;
        }

        resolvedArea = area;
        field = null!;
        return false;
    }

    public ProtocolAreaConfig? GetArea(string area)
        => Areas.TryGetValue(area, out ProtocolAreaConfig? cfg) ? cfg : null;

    public bool IsWriteSharedWithRead()
        => Areas.TryGetValue("write", out ProtocolAreaConfig? writeArea)
            && string.Equals(writeArea.SharedWith, "read", StringComparison.OrdinalIgnoreCase);

    /// <summary>计算某个逻辑区所需的最小字节数（配置下限与字段最大上界取较大值）。</summary>
    public int GetAreaRequiredBytes(string area)
    {
        int required = Areas.TryGetValue(area, out ProtocolAreaConfig? cfg) ? Math.Max(0, cfg.MinLengthBytes) : 0;
        foreach (ProtocolFieldConfig field in Fields)
        {
            if (string.Equals(field.Area, area, StringComparison.OrdinalIgnoreCase))
            {
                required = Math.Max(required, field.MaxEndByteOffset);
            }
        }

        if (cfg is not null && !string.IsNullOrWhiteSpace(cfg.SharedWith) && GetFields(area).Count == 0)
        {
            foreach (ProtocolFieldConfig field in Fields)
            {
                if (string.Equals(field.Area, cfg.SharedWith, StringComparison.OrdinalIgnoreCase))
                {
                    required = Math.Max(required, field.MaxEndByteOffset);
                }
            }
        }

        return required;
    }

    public int GetAreaDefaultBytes(string area)
    {
        int required = GetAreaRequiredBytes(area);
        int configured = Areas.TryGetValue(area, out ProtocolAreaConfig? cfg) && cfg.DefaultLengthBytes is int def
            ? def
            : required;
        return Math.Max(required, configured);
    }

    public ProtocolDefinition Clone(string? newName = null)
    {
        var copy = new ProtocolDefinition
        {
            Version = Version,
            Name = newName ?? Name,
            DisplayName = newName is null ? DisplayName : newName,
            Description = Description,
            DeviceKind = DeviceKind,
            Aliases = newName is null ? [.. Aliases] : [],
            IsBuiltIn = false,
            Areas = new Dictionary<string, ProtocolAreaConfig>(StringComparer.OrdinalIgnoreCase),
            Fields = [.. Fields.Select(static f => f.Clone())],
            ConveyorSemantics = ConveyorSemantics?.Clone(),
            SrmSemantics = SrmSemantics?.Clone(),
        };

        foreach ((string key, ProtocolAreaConfig area) in Areas)
        {
            copy.Areas[key] = area.Clone();
        }

        return copy;
    }

    /// <summary>适配旧的输送机字段表接口。</summary>
    public IProtocolTemplate ToProtocolTemplate()
        => new ProtocolDefinitionTemplateAdapter(this);

    public static ProtocolDefinition FromTemplate(IProtocolTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);

        var def = new ProtocolDefinition
        {
            Name = template.Name,
            DisplayName = template.Name,
            DeviceKind = ProtocolDeviceKind.Conveyor,
            Areas = new Dictionary<string, ProtocolAreaConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["read"] = new() { MinLengthBytes = template.MinBlockBytes },
                ["write"] = new() { MinLengthBytes = template.MinBlockBytes, SharedWith = "read" },
            },
            ConveyorSemantics = new ConveyorSemanticsConfig
            {
                HandshakeField = template.TryGetReadField("heartbeat", out _) ? "heartbeat"
                    : template.TryGetReadField("ack", out _) ? "ack"
                    : null,
            },
        };

        foreach (FieldDescriptor field in template.ReadFields)
        {
            def.Fields.Add(new ProtocolFieldConfig
            {
                Area = "read",
                Name = field.Name,
                DisplayName = field.Name,
                ByteOffset = field.ByteOffset,
                DataType = field.Kind,
                Length = field.Kind is FieldKind.Ascii or FieldKind.Hex ? field.Length : 0,
            });
        }

        foreach (FieldDescriptor field in template.WriteFields)
        {
            def.Fields.Add(new ProtocolFieldConfig
            {
                Area = "write",
                Name = field.Name,
                DisplayName = field.Name,
                ByteOffset = field.ByteOffset,
                DataType = field.Kind,
                Length = field.Kind is FieldKind.Ascii or FieldKind.Hex ? field.Length : 0,
            });
        }

        return def;
    }

    private sealed class ProtocolDefinitionTemplateAdapter : IProtocolTemplate
    {
        private readonly ProtocolDefinition _definition;
        private readonly IReadOnlyList<FieldDescriptor> _readFields;
        private readonly IReadOnlyList<FieldDescriptor> _writeFields;

        public ProtocolDefinitionTemplateAdapter(ProtocolDefinition definition)
        {
            _definition = definition;
            _readFields = [.. definition.GetFields("read").Select(static f => f.ToFieldDescriptor())];

            List<ProtocolFieldConfig> explicitWrite = [.. definition.GetFields("write")];
            if (explicitWrite.Count > 0)
            {
                _writeFields = [.. explicitWrite.Select(static f => f.ToFieldDescriptor())];
            }
            else if (definition.IsWriteSharedWithRead())
            {
                _writeFields = [.. definition.GetFields("read")
                    .Where(static f => !f.IsViewOnly && f.DataType != FieldKind.Bit)
                    .Select(static f => f.ToFieldDescriptor())];
            }
            else
            {
                _writeFields = [];
            }

            int readReq = definition.GetAreaRequiredBytes("read");
            int writeReq = definition.IsWriteSharedWithRead() ? definition.GetAreaRequiredBytes("write") : 0;
            MinBlockBytes = Math.Max(readReq, writeReq);
        }

        public string Name => _definition.Name;

        public IReadOnlyList<FieldDescriptor> ReadFields => _readFields;

        public IReadOnlyList<FieldDescriptor> WriteFields => _writeFields;

        public int MinBlockBytes { get; }

        public bool TryGetReadField(string name, out FieldDescriptor field)
            => LayoutLookup.TryFind(_readFields, name, out field);

        public bool TryGetWriteField(string name, out FieldDescriptor field)
            => LayoutLookup.TryFind(_writeFields, name, out field);
    }
}
