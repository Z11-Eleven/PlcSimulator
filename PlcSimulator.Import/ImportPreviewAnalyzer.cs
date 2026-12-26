using System.Net;
using PlcSimulator.Core.Configuration;

namespace PlcSimulator.Import;

internal readonly record struct ImportSkippedSummary(int Count, IReadOnlyList<string> Reasons);

/// <summary>导入预检摘要结果（只读，不落盘）。</summary>
public sealed record ImportPreviewResult(
    bool Succeeded,
    int TotalRows,
    int DeviceCount,
    int StationCount,
    int SkippedRowCount,
    IReadOnlyList<string> SkippedReasons,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Notes,
    IReadOnlyList<UnbindableAddressInfo> UnbindableAddresses,
    IReadOnlyList<string> Errors,
    ImportDeviceKind? SuggestedDeviceKind = null)
{
    public bool HasWarnings => Warnings.Count > 0 || UnbindableAddresses.Count > 0;
}

/// <summary>
/// 轻量只读导入预检服务。
/// 100% 复用 <see cref="ImportTable.Load"/>、<see cref="ConfigBuilder"/>、<see cref="ConfigLoader.Validate"/>
/// 与 <see cref="LocalNetworkChecker.FindUnbindableAddresses"/>，确保预检与正式生成结果完全一致。
/// </summary>
public static class ImportPreviewAnalyzer
{
    /// <summary>根据表头猜测导出表更可能属于输送机点位表还是堆垛机设备表。</summary>
    public static ImportDeviceKind? DetectSuggestedDeviceKind(ImportTable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        bool looksLikeSrm = table.IndexOf("equipmentnum") >= 0 && table.IndexOf("RIPADDR") >= 0;
        bool looksLikeConveyor = table.IndexOf("stationno") >= 0 && table.IndexOf("userid") >= 0;

        return (looksLikeConveyor, looksLikeSrm) switch
        {
            (true, false) => ImportDeviceKind.Conveyor,
            (false, true) => ImportDeviceKind.Srm,
            _ => null,
        };
    }

    public static ImportPreviewResult AnalyzeFile(
        string inputPath,
        ImportOptions options,
        IReadOnlySet<IPAddress>? localAddresses = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            return EmptyFailure("请先选择导出文件（.xlsx 或 .csv）。");
        }

        if (!File.Exists(inputPath))
        {
            return EmptyFailure($"找不到文件：{Path.GetFullPath(inputPath)}");
        }

        ImportTable table;
        try
        {
            table = ImportTable.Load(inputPath);
        }
        catch (Exception ex)
        {
            return EmptyFailure($"读取导出文件失败：{ex.Message}");
        }

        return AnalyzeTable(table, options, localAddresses);
    }

    public static ImportPreviewResult AnalyzeTable(
        ImportTable table,
        ImportOptions options,
        IReadOnlySet<IPAddress>? localAddresses = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(options);

        int totalRows = table.Rows.Count;
        ImportDeviceKind? suggested = DetectSuggestedDeviceKind(table);

        SimulatorConfig config;
        List<string> notes;
        ImportSkippedSummary skipped;

        try
        {
            config = ConfigBuilder.BuildInternal(table, options, out notes, out skipped);
        }
        catch (Exception ex)
        {
            return new ImportPreviewResult(
                Succeeded: false,
                TotalRows: totalRows,
                DeviceCount: 0,
                StationCount: 0,
                SkippedRowCount: 0,
                SkippedReasons: [],
                Warnings: [],
                Notes: [],
                UnbindableAddresses: [],
                Errors: [ex.Message],
                SuggestedDeviceKind: suggested);
        }

        string? protocolBaseDir = !string.IsNullOrWhiteSpace(options.ProtocolDirectory)
            ? options.ProtocolDirectory
            : string.IsNullOrWhiteSpace(options.OutputPath)
                ? null
                : Path.GetDirectoryName(Path.GetFullPath(options.OutputPath));

        ConfigLoadResult validation = ConfigLoader.Validate(config, protocolBaseDir);
        IReadOnlyList<UnbindableAddressInfo> unbindable = LocalNetworkChecker.FindUnbindableAddresses(config, localAddresses);

        int deviceCount = config.Devices.Count;
        int stationCount = config.Devices.Sum(static d => d.Stations.Count);

        List<string> warnings = [];
        foreach (string note in notes)
        {
            if (note.StartsWith("警告：", StringComparison.Ordinal)
                || note.Contains("未完整提供", StringComparison.Ordinal)
                || note.Contains("未映射动作点", StringComparison.Ordinal))
            {
                warnings.Add(note);
            }
        }

        if (unbindable.Count > 0)
        {
            string ips = string.Join("、", unbindable.Select(static u =>
                u.DeviceIds.Count > 0 ? $"{u.Ip}({string.Join("/", u.DeviceIds)})" : u.Ip));
            warnings.Add($"检测到 {unbindable.Count} 个不可绑定本机网卡的 IP：{ips}");
        }

        if (!validation.IsValid)
        {
            return new ImportPreviewResult(
                Succeeded: false,
                TotalRows: totalRows,
                DeviceCount: deviceCount,
                StationCount: stationCount,
                SkippedRowCount: skipped.Count,
                SkippedReasons: skipped.Reasons,
                Warnings: warnings,
                Notes: notes,
                UnbindableAddresses: unbindable,
                Errors: validation.Errors,
                SuggestedDeviceKind: suggested);
        }

        return new ImportPreviewResult(
            Succeeded: true,
            TotalRows: totalRows,
            DeviceCount: deviceCount,
            StationCount: stationCount,
            SkippedRowCount: skipped.Count,
            SkippedReasons: skipped.Reasons,
            Warnings: warnings,
            Notes: notes,
            UnbindableAddresses: unbindable,
            Errors: [],
            SuggestedDeviceKind: suggested);
    }

    private static ImportPreviewResult EmptyFailure(string error)
        => new(
            Succeeded: false,
            TotalRows: 0,
            DeviceCount: 0,
            StationCount: 0,
            SkippedRowCount: 0,
            SkippedReasons: [],
            Warnings: [],
            Notes: [],
            UnbindableAddresses: [],
            Errors: [error]);
}
