namespace PlcSimulator.Core.Protocols;

/// <summary>单条预置堆垛机报警位定义（相对报警区起始字节的偏移与位索引）。</summary>
public sealed record SrmAlarmDefinition(
    int ByteOffset,
    int BitIndex,
    string Code,
    string Name,
    string Category);

/// <summary>
/// 预置 NTI 常用堆垛机报警位清单，用于报警位图面板快速勾选。
/// 实际报警区（S7 DB70 / Socket 6000 端口 / Modbus 报警区）共支持 0..99 字节（800 位），
/// 未在预置清单中的项目仍可在 UI 中按任意字节偏移与位索引直接注入。
/// </summary>
public static class SrmAlarmCatalog
{
    public static IReadOnlyList<SrmAlarmDefinition> BuiltIn { get; } =
    [
        new(0, 0, "ALM-000", "急停按钮触发", "安全"),
        new(0, 1, "ALM-001", "安全门/光栅被触发", "安全"),
        new(0, 2, "ALM-002", "库区火警联动停机", "安全"),
        new(0, 3, "ALM-003", "松绳/断链保护触发", "安全"),
        new(1, 0, "ALM-010", "行走变频器故障", "驱动"),
        new(1, 1, "ALM-011", "升降变频器故障", "驱动"),
        new(1, 2, "ALM-012", "货叉变频器故障", "驱动"),
        new(1, 3, "ALM-013", "走行超限位保护", "驱动"),
        new(2, 0, "ALM-020", "水平激光测距异常", "定位"),
        new(2, 1, "ALM-021", "垂直认址编码器异常", "定位"),
        new(2, 2, "ALM-022", "货叉左/右伸出超时", "货叉"),
        new(2, 3, "ALM-023", "货叉归中检测失败", "货叉"),
        new(3, 0, "ALM-030", "货物超宽/超高/超重报警", "检测"),
        new(3, 1, "ALM-031", "取货空位（双重空取）", "作业"),
        new(3, 2, "ALM-032", "放货满位（双重入库）", "作业"),
        new(4, 0, "ALM-040", "WCS 通讯心跳超时", "通讯"),
    ];

    public static SrmAlarmDefinition? Find(int byteOffset, int bitIndex)
        => BuiltIn.FirstOrDefault(a => a.ByteOffset == byteOffset && a.BitIndex == bitIndex);
}
