using System.Globalization;
using System.Text;
using PlcSimulator.Core.Configuration;

namespace PlcSimulator.Import;

/// <summary>单条 PLC IP 变更映射（原始 IP → 最终回环 IP 及关联的真实设备编号）。</summary>
public sealed record PlcIpRewriteEntry(
    string OriginalIp,
    string NewIp,
    IReadOnlyList<string> DeviceIds);

/// <summary>重写前单个启用设备的 IP 快照，用于精确关联真实设备 ID 并剔除监听端点标签。</summary>
public sealed record DeviceIpSnapshot(
    string DeviceId,
    string OriginalIp);

/// <summary>数据库 PLC IP 修改 SQL 的生成结果。</summary>
public sealed record PlcIpUpdateSqlResult(
    bool HasChanges,
    string TargetTable,
    IReadOnlyList<PlcIpRewriteEntry> Entries,
    string SqlContent);

/// <summary>
/// 纯逻辑、零外部依赖的 WCS 数据库 PLC IP 更新 SQL 生成器。
/// <para>
/// 仅生成标准通用 SQL 文本供人工核对后执行，不直连、不修改任何数据库。
/// 输送机对应 <c>wcs_opcitem</c>（更新 <c>userid</c>）；
/// 堆垛机对应 <c>wcs_equipmentinfo</c>（同时更新 <c>ripaddr</c> 与 <c>wipaddr</c>）。
/// </para>
/// </summary>
public static class PlcIpUpdateSqlGenerator
{
    public const string ConveyorTableName = "wcs_opcitem";
    public const string SrmTableName = "wcs_equipmentinfo";

    private const string ListenLabelPrefix = "监听 ";

    /// <summary>根据配置输出路径推导同目录、同前缀的 SQL 输出路径。</summary>
    public static string GetDefaultSqlOutputPath(string configOutputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configOutputPath);

        string fullPath = Path.GetFullPath(configOutputPath);
        string directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        string baseName = Path.GetFileNameWithoutExtension(fullPath);
        return Path.Combine(directory, $"{baseName}.update-plc-ip.sql");
    }

    /// <summary>在调用回环重写前，快照当前配置中所有启用设备的真实设备 ID 与 IP。</summary>
    public static IReadOnlyList<DeviceIpSnapshot> CaptureDeviceIps(SimulatorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        return
        [
            .. config.Devices
                .Where(static d => d.Enabled)
                .Select(static d => new DeviceIpSnapshot(d.Id?.Trim() ?? string.Empty, d.Ip?.Trim() ?? string.Empty))
        ];
    }

    /// <summary>
    /// 将构建阶段的初始 IP 变更（如堆垛机勾选独立回环 IP）与弹窗确认后的回环重写合并为
    /// 「原始 IP → 最终写入配置的 IP」映射，自动过滤无变化项并剔除非设备 ID 的监听标签。
    /// </summary>
    public static IReadOnlyList<PlcIpRewriteEntry> BuildFinalEntries(
        IReadOnlyList<PlcIpRewriteEntry>? initialRewrites,
        IReadOnlyList<DeviceIpSnapshot>? beforeLoopbackSnapshots,
        SimulatorConfig? afterConfig,
        IReadOnlyList<LoopbackRewriteInfo>? loopbackRewrites)
    {
        // 记录构建阶段（如 UseLoopbackIps）各设备对应的最初原始 IP。
        Dictionary<string, string> initialByDeviceId = new(StringComparer.OrdinalIgnoreCase);
        List<PlcIpRewriteEntry> cleanInitial = NormalizeEntries(initialRewrites);
        foreach (PlcIpRewriteEntry entry in cleanInitial)
        {
            foreach (string deviceId in entry.DeviceIds)
            {
                initialByDeviceId.TryAdd(deviceId, entry.OriginalIp);
            }
        }

        List<(string OriginalIp, string NewIp, string? DeviceId)> rawPairs = [];

        if (beforeLoopbackSnapshots is not null && afterConfig is not null)
        {
            List<DeviceConfig> afterDevices = [.. afterConfig.Devices.Where(static d => d.Enabled)];
            if (afterDevices.Count == beforeLoopbackSnapshots.Count)
            {
                for (int i = 0; i < afterDevices.Count; i++)
                {
                    DeviceIpSnapshot before = beforeLoopbackSnapshots[i];
                    DeviceConfig after = afterDevices[i];
                    string deviceId = !string.IsNullOrWhiteSpace(after.Id) ? after.Id.Trim() : before.DeviceId;
                    string preIp = before.OriginalIp;
                    string finalIp = after.Ip?.Trim() ?? string.Empty;

                    string? initOriginalIp = null;
                    bool hadInitialRewrite = !string.IsNullOrWhiteSpace(deviceId)
                        && initialByDeviceId.TryGetValue(deviceId, out initOriginalIp);
                    string trueOriginalIp = hadInitialRewrite && initOriginalIp is not null ? initOriginalIp : preIp;
                    bool hadLoopbackRewrite = !string.Equals(preIp, finalIp, StringComparison.OrdinalIgnoreCase);

                    if ((hadInitialRewrite || hadLoopbackRewrite)
                        && !string.IsNullOrWhiteSpace(trueOriginalIp)
                        && !string.IsNullOrWhiteSpace(finalIp)
                        && !string.Equals(trueOriginalIp, finalIp, StringComparison.OrdinalIgnoreCase))
                    {
                        rawPairs.Add((trueOriginalIp, finalIp, string.IsNullOrWhiteSpace(deviceId) ? null : deviceId));
                    }
                }

                return AggregateAndSort(rawPairs);
            }
        }

        // 回退路径：无快照/配置对照时，直接按 initialRewrites + loopbackRewrites 链式合并。
        return MergeRewriteEntries(cleanInitial, loopbackRewrites);
    }

    /// <summary>纯映射合并：将初始重写与二次回环重写按「原 IP → 中间 IP → 最终 IP」链式合并并去重。</summary>
    public static IReadOnlyList<PlcIpRewriteEntry> MergeRewriteEntries(
        IReadOnlyList<PlcIpRewriteEntry>? initialRewrites,
        IReadOnlyList<LoopbackRewriteInfo>? loopbackRewrites)
    {
        List<PlcIpRewriteEntry> cleanInitial = NormalizeEntries(initialRewrites);
        Dictionary<string, LoopbackRewriteInfo> secondByOriginal = new(StringComparer.OrdinalIgnoreCase);

        if (loopbackRewrites is not null)
        {
            foreach (LoopbackRewriteInfo rewrite in loopbackRewrites)
            {
                string orig = rewrite.OriginalIp?.Trim() ?? string.Empty;
                string next = rewrite.LoopbackIp?.Trim() ?? string.Empty;
                if (orig.Length > 0 && next.Length > 0)
                {
                    secondByOriginal[orig] = rewrite;
                }
            }
        }

        HashSet<string> consumedSecondKeys = new(StringComparer.OrdinalIgnoreCase);
        List<(string OriginalIp, string NewIp, string? DeviceId)> pairs = [];

        foreach (PlcIpRewriteEntry first in cleanInitial)
        {
            string finalIp = first.NewIp;
            IReadOnlyList<string> deviceIds = first.DeviceIds;

            if (secondByOriginal.TryGetValue(first.NewIp, out LoopbackRewriteInfo? chained))
            {
                consumedSecondKeys.Add(first.NewIp);
                finalIp = chained.LoopbackIp.Trim();
                List<string> mergedIds = [.. deviceIds];
                foreach (string id in CleanDeviceIds(chained.DeviceIds))
                {
                    if (!mergedIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                    {
                        mergedIds.Add(id);
                    }
                }
                deviceIds = mergedIds;
            }

            if (string.Equals(first.OriginalIp, finalIp, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (deviceIds.Count == 0)
            {
                pairs.Add((first.OriginalIp, finalIp, null));
            }
            else
            {
                foreach (string id in deviceIds)
                {
                    pairs.Add((first.OriginalIp, finalIp, id));
                }
            }
        }

        if (loopbackRewrites is not null)
        {
            foreach (LoopbackRewriteInfo second in loopbackRewrites)
            {
                string orig = second.OriginalIp?.Trim() ?? string.Empty;
                string next = second.LoopbackIp?.Trim() ?? string.Empty;
                if (orig.Length == 0
                    || next.Length == 0
                    || consumedSecondKeys.Contains(orig)
                    || string.Equals(orig, next, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                List<string> deviceIds = CleanDeviceIds(second.DeviceIds);
                if (deviceIds.Count == 0)
                {
                    pairs.Add((orig, next, null));
                }
                else
                {
                    foreach (string id in deviceIds)
                    {
                        pairs.Add((orig, next, id));
                    }
                }
            }
        }

        return AggregateAndSort(pairs);
    }

    /// <summary>生成标准通用 SQL 脚本（含头部注释、正向 UPDATE 与末尾回滚 SQL 注释块）。</summary>
    public static PlcIpUpdateSqlResult Generate(
        ImportDeviceKind deviceKind,
        IReadOnlyList<PlcIpRewriteEntry>? entries,
        string? sourceFileName = null,
        string? configFileName = null,
        DateTimeOffset? generatedAt = null)
    {
        string targetTable = deviceKind == ImportDeviceKind.Srm ? SrmTableName : ConveyorTableName;
        List<PlcIpRewriteEntry> normalized = NormalizeEntries(entries);

        if (normalized.Count == 0)
        {
            return new PlcIpUpdateSqlResult(
                HasChanges: false,
                TargetTable: targetTable,
                Entries: [],
                SqlContent: string.Empty);
        }

        // 检查是否存在同一个原 IP 被拆分为多个不同新 IP 的冲突场景。
        HashSet<string> splitOriginalIps = new(
            normalized
                .GroupBy(static e => e.OriginalIp, StringComparer.OrdinalIgnoreCase)
                .Where(static g => g.Select(static x => x.NewIp).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                .Select(static g => g.Key),
            StringComparer.OrdinalIgnoreCase);

        // 检查同批变更是否存在链式或互换 IP 重叠（某条 NewIp 等于另一条 OriginalIp）。
        HashSet<string> allOriginalIps = new(normalized.Select(static e => e.OriginalIp), StringComparer.OrdinalIgnoreCase);
        HashSet<string> allNewIps = new(normalized.Select(static e => e.NewIp), StringComparer.OrdinalIgnoreCase);
        HashSet<string> overlappingIps = new(allOriginalIps, StringComparer.OrdinalIgnoreCase);
        overlappingIps.IntersectWith(allNewIps);
        List<string> overlapDescriptions = BuildOverlapDescriptions(normalized);

        DateTimeOffset timestamp = generatedAt ?? DateTimeOffset.Now;
        string kindLabel = deviceKind == ImportDeviceKind.Srm ? "堆垛机" : "输送机";

        var sb = new StringBuilder();
        sb.Append("-- ============================================================================\n");
        sb.Append("-- PLC 模拟器自动生成的数据库 PLC IP 更新脚本（标准通用 SQL）\n");
        sb.Append("-- 生成时间：").Append(timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n');
        if (!string.IsNullOrWhiteSpace(sourceFileName))
        {
            sb.Append("-- 来源文件：").Append(SanitizeComment(sourceFileName)).Append('\n');
        }
        if (!string.IsNullOrWhiteSpace(configFileName))
        {
            sb.Append("-- 目标配置：").Append(SanitizeComment(configFileName)).Append('\n');
        }
        sb.Append("-- 目标表：").Append(targetTable).Append("（").Append(kindLabel).Append("）\n");
        sb.Append("-- 变更条数：").Append(normalized.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("-- 说明：本脚本仅落盘供人工核对，模拟器不会直连或自动修改数据库；请确认条件无误后再执行。\n");
        if (deviceKind == ImportDeviceKind.Srm)
        {
            sb.Append("-- 提醒：本脚本同时更新 ripaddr 与 wipaddr（不修改 l_addrip / r_addrip）；若现场 wipaddr 与 ripaddr 不同，执行前请人工复核。\n");
        }
        if (overlappingIps.Count > 0)
        {
            sb.Append("-- [冲突] 检测到同批变更存在链式/互换 IP 重叠，顺序执行可能串改记录！\n");
            if (overlapDescriptions.Count > 0)
            {
                sb.Append("-- [冲突] 涉及路径：").Append(string.Join("；", overlapDescriptions.Select(SanitizeComment))).Append('\n');
            }
            sb.Append("-- [冲突] 建议人工复核并使用临时中转 IP 分两步执行，或按设备条件（equipmentnum / stationno）分步核对后再执行。\n");
        }
        if (deviceKind != ImportDeviceKind.Srm && splitOriginalIps.Count > 0)
        {
            sb.Append("-- [警告] 输送机存在同原 IP 拆分为多个不同回环 IP 的条目，相关语句已默认注释化；请人工补齐 stationno / belong / field1 条件后再取消注释执行。\n");
        }
        sb.Append("-- ============================================================================\n\n");

        List<string> rollbackLines = [];

        foreach (PlcIpRewriteEntry entry in normalized)
        {
            string oldEscaped = EscapeSqlLiteral(entry.OriginalIp);
            string newEscaped = EscapeSqlLiteral(entry.NewIp);
            bool isSplit = splitOriginalIps.Contains(entry.OriginalIp);
            bool isOverlapTarget = allOriginalIps.Contains(entry.NewIp);
            bool isOverlapSource = allNewIps.Contains(entry.OriginalIp);
            bool isOverlapping = isOverlapTarget || isOverlapSource;

            if (isOverlapping)
            {
                string role = (isOverlapTarget, isOverlapSource) switch
                {
                    (true, true) => $"原 IP {SanitizeComment(entry.OriginalIp)} 与新 IP {SanitizeComment(entry.NewIp)} 均与其他变更重叠",
                    (true, false) => $"新 IP {SanitizeComment(entry.NewIp)} 等于另一条变更的原 IP",
                    _ => $"原 IP {SanitizeComment(entry.OriginalIp)} 等于另一条变更的新 IP",
                };
                sb.Append("-- [冲突] ").Append(role)
                  .Append("，顺序执行可能串改记录，建议人工复核并使用临时中转 IP 或按设备条件分步执行。\n");
            }

            if (deviceKind == ImportDeviceKind.Srm)
            {
                if (isSplit || isOverlapping)
                {
                    if (entry.DeviceIds.Count > 0)
                    {
                        foreach (string deviceId in entry.DeviceIds)
                        {
                            string idEscaped = EscapeSqlLiteral(deviceId);
                            string reason = (isSplit, isOverlapping) switch
                            {
                                (true, true) => "原 IP 被拆分且存在链式/互换重叠，已按 equipmentnum 限定；仍请复核执行顺序或改用临时中转 IP",
                                (true, false) => $"原 IP {SanitizeComment(entry.OriginalIp)} 被拆分为多个回环 IP，已按 equipmentnum 精准限定",
                                _ => "存在链式/互换重叠，已按 equipmentnum 限定；仍请复核执行顺序或改用临时中转 IP，避免同一设备或跨行误改",
                            };
                            sb.Append("-- 设备：").Append(SanitizeComment(deviceId))
                              .Append('（').Append(reason).Append("）\n");
                            sb.Append("UPDATE ").Append(SrmTableName)
                              .Append(" SET ripaddr = '").Append(newEscaped)
                              .Append("', wipaddr = '").Append(newEscaped)
                              .Append("' WHERE ripaddr = '").Append(oldEscaped)
                              .Append("' AND equipmentnum = '").Append(idEscaped).Append("';\n");

                            rollbackLines.Add(
                                $"-- UPDATE {SrmTableName} SET ripaddr = '{oldEscaped}', wipaddr = '{oldEscaped}' WHERE ripaddr = '{newEscaped}' AND equipmentnum = '{idEscaped}';");
                        }
                    }
                    else
                    {
                        sb.Append("-- [警告] 原 IP ").Append(SanitizeComment(entry.OriginalIp))
                          .Append(" 涉及拆分或 IP 重叠但缺少 equipmentnum，请在执行前人工补充 AND equipmentnum = '<设备编号>'。\n");
                        sb.Append("UPDATE ").Append(SrmTableName)
                          .Append(" SET ripaddr = '").Append(newEscaped)
                          .Append("', wipaddr = '").Append(newEscaped)
                          .Append("' WHERE ripaddr = '").Append(oldEscaped).Append("';\n");

                        rollbackLines.Add(
                            $"-- UPDATE {SrmTableName} SET ripaddr = '{oldEscaped}', wipaddr = '{oldEscaped}' WHERE ripaddr = '{newEscaped}';");
                    }
                }
                else
                {
                    AppendDeviceComment(sb, entry.DeviceIds);
                    sb.Append("UPDATE ").Append(SrmTableName)
                      .Append(" SET ripaddr = '").Append(newEscaped)
                      .Append("', wipaddr = '").Append(newEscaped)
                      .Append("' WHERE ripaddr = '").Append(oldEscaped).Append("';\n");

                    rollbackLines.Add(
                        $"-- UPDATE {SrmTableName} SET ripaddr = '{oldEscaped}', wipaddr = '{oldEscaped}' WHERE ripaddr = '{newEscaped}';");
                }
            }
            else
            {
                if (isSplit || isOverlapping)
                {
                    if (isOverlapping)
                    {
                        sb.Append("-- [冲突] 存在链式/互换 IP 重叠，以下语句已默认注释化；请人工使用临时中转 IP 或补充 stationno / belong / field1 条件并确认执行顺序后再取消注释执行。\n");
                    }

                    if (isSplit)
                    {
                        sb.Append("-- [警告] 原 IP ").Append(SanitizeComment(entry.OriginalIp))
                          .Append(" 被拆分为多个不同回环 IP，wcs_opcitem 无单一设备编号列，以下语句已默认注释化；请人工补齐 stationno / belong / field1 条件后再取消注释执行，避免全选执行导致全部行被第一条语句覆盖。\n");
                    }

                    AppendDeviceComment(sb, entry.DeviceIds);
                    sb.Append("-- UPDATE ").Append(ConveyorTableName)
                      .Append(" SET userid = '").Append(newEscaped)
                      .Append("' WHERE userid = '").Append(oldEscaped).Append("';\n");

                    rollbackLines.Add(
                        "-- [提示] 需与上方正向语句补齐相同的 stationno / belong / field1 条件后再执行：");
                    rollbackLines.Add(
                        $"-- UPDATE {ConveyorTableName} SET userid = '{oldEscaped}' WHERE userid = '{newEscaped}';");
                }
                else
                {
                    AppendDeviceComment(sb, entry.DeviceIds);
                    sb.Append("UPDATE ").Append(ConveyorTableName)
                      .Append(" SET userid = '").Append(newEscaped)
                      .Append("' WHERE userid = '").Append(oldEscaped).Append("';\n");

                    rollbackLines.Add(
                        $"-- UPDATE {ConveyorTableName} SET userid = '{oldEscaped}' WHERE userid = '{newEscaped}';");
                }
            }
        }

        sb.Append('\n');
        sb.Append("-- ============================================================================\n");
        sb.Append("-- 回滚 SQL（恢复原 IP，取消注释即可执行）\n");
        sb.Append("-- ============================================================================\n");
        foreach (string line in rollbackLines)
        {
            sb.Append(line).Append('\n');
        }

        return new PlcIpUpdateSqlResult(
            HasChanges: true,
            TargetTable: targetTable,
            Entries: normalized,
            SqlContent: sb.ToString());
    }

    /// <summary>转义 SQL 单引号字面量（' → ''）。</summary>
    public static string EscapeSqlLiteral(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Replace("'", "''", StringComparison.Ordinal);
    }

    private static void AppendDeviceComment(StringBuilder sb, IReadOnlyList<string> deviceIds)
    {
        if (deviceIds.Count > 0)
        {
            sb.Append("-- 设备：").Append(string.Join("、", deviceIds.Select(SanitizeComment))).Append('\n');
        }
    }

    private static List<PlcIpRewriteEntry> NormalizeEntries(IReadOnlyList<PlcIpRewriteEntry>? entries)
    {
        if (entries is null || entries.Count == 0)
        {
            return [];
        }

        List<(string OriginalIp, string NewIp, string? DeviceId)> pairs = [];
        foreach (PlcIpRewriteEntry entry in entries)
        {
            string orig = entry.OriginalIp?.Trim() ?? string.Empty;
            string next = entry.NewIp?.Trim() ?? string.Empty;
            if (orig.Length == 0
                || next.Length == 0
                || string.Equals(orig, next, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            List<string> cleanedIds = CleanDeviceIds(entry.DeviceIds);
            if (cleanedIds.Count == 0)
            {
                pairs.Add((orig, next, null));
            }
            else
            {
                foreach (string id in cleanedIds)
                {
                    pairs.Add((orig, next, id));
                }
            }
        }

        return AggregateAndSort(pairs);
    }

    private static List<PlcIpRewriteEntry> AggregateAndSort(
        IReadOnlyList<(string OriginalIp, string NewIp, string? DeviceId)> pairs)
    {
        if (pairs.Count == 0)
        {
            return [];
        }

        Dictionary<(string OriginalIp, string NewIp), HashSet<string>> grouped = new(PairComparer.Instance);
        foreach ((string orig, string next, string? deviceId) in pairs)
        {
            if (string.IsNullOrWhiteSpace(orig)
                || string.IsNullOrWhiteSpace(next)
                || string.Equals(orig, next, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            (string, string) key = (orig, next);
            if (!grouped.TryGetValue(key, out HashSet<string>? ids))
            {
                ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                grouped[key] = ids;
            }

            if (!string.IsNullOrWhiteSpace(deviceId) && !IsListenLabel(deviceId))
            {
                ids.Add(deviceId.Trim());
            }
        }

        return
        [
            .. grouped
                .OrderBy(static kv => kv.Key.OriginalIp, StringComparer.Ordinal)
                .ThenBy(static kv => kv.Key.NewIp, StringComparer.Ordinal)
                .Select(static kv => new PlcIpRewriteEntry(
                    kv.Key.OriginalIp,
                    kv.Key.NewIp,
                    [.. kv.Value.OrderBy(static id => id, StringComparer.Ordinal)]))
        ];
    }

    private static List<string> CleanDeviceIds(IReadOnlyList<string>? deviceIds)
    {
        if (deviceIds is null || deviceIds.Count == 0)
        {
            return [];
        }

        List<string> result = [];
        foreach (string raw in deviceIds)
        {
            string trimmed = raw?.Trim() ?? string.Empty;
            if (trimmed.Length == 0 || IsListenLabel(trimmed))
            {
                continue;
            }

            if (!result.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(trimmed);
            }
        }

        result.Sort(StringComparer.Ordinal);
        return result;
    }

    private static bool IsListenLabel(string value)
        => value.StartsWith(ListenLabelPrefix, StringComparison.Ordinal);

    private static string SanitizeComment(string value)
        => value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static List<string> BuildOverlapDescriptions(IReadOnlyList<PlcIpRewriteEntry> entries)
    {
        List<string> descriptions = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < entries.Count; i++)
        {
            PlcIpRewriteEntry first = entries[i];
            for (int j = 0; j < entries.Count; j++)
            {
                if (i == j)
                {
                    continue;
                }

                PlcIpRewriteEntry second = entries[j];
                if (!string.Equals(first.NewIp, second.OriginalIp, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool isSwap = string.Equals(second.NewIp, first.OriginalIp, StringComparison.OrdinalIgnoreCase);
                string desc;
                if (isSwap)
                {
                    string a = first.OriginalIp;
                    string b = first.NewIp;
                    if (string.Compare(a, b, StringComparison.OrdinalIgnoreCase) > 0)
                    {
                        (a, b) = (b, a);
                    }

                    desc = $"互换 {a} ↔ {b}";
                }
                else
                {
                    desc = $"链式 {first.OriginalIp} → {first.NewIp} → {second.NewIp}";
                }

                if (seen.Add(desc))
                {
                    descriptions.Add(desc);
                }
            }
        }

        return descriptions;
    }

    private sealed class PairComparer : IEqualityComparer<(string OriginalIp, string NewIp)>
    {
        public static readonly PairComparer Instance = new();

        public bool Equals((string OriginalIp, string NewIp) x, (string OriginalIp, string NewIp) y)
            => string.Equals(x.OriginalIp, y.OriginalIp, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.NewIp, y.NewIp, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string OriginalIp, string NewIp) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.OriginalIp),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.NewIp));
    }
}
