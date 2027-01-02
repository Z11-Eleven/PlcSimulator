using System.Net;
using PlcSimulator.Core.Configuration;

namespace PlcSimulator.Import.Tests;

public class PlcIpUpdateSqlGeneratorTests
{
    private const string SrmHeader = "equipmentnum,RIPADDR,protocoltype,rport,field3,field2,forktype,stationpoint,pickstation,putstation,wdbaddr,rdbaddr,wdblength,rdblength";

    private static string SrmRow(string id, string ip, int port, string protocol = "Socket_NTI")
        => $"{id},{ip},{protocol},{port},测试堆垛机{id},1,3;3,\"P1,2;P2,3;\",P1,P2,80,81,23,171";

    private static ImportTable LoadTempCsv(string csv)
    {
        string path = Path.Combine(Path.GetTempPath(), $"plc-ip-sql-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, csv);
        try
        {
            return ImportTable.Load(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Conveyor_SingleAndMultipleMappings_GeneratesStandardSqlAndRollbackComments()
    {
        PlcIpRewriteEntry[] entries =
        [
            new("192.168.10.20", "127.0.0.2", ["CV-2-192_168_10_20"]),
            new("192.168.10.10", "127.0.0.1", ["CV-1-192_168_10_10"]),
        ];

        PlcIpUpdateSqlResult result = PlcIpUpdateSqlGenerator.Generate(
            ImportDeviceKind.Conveyor,
            entries,
            sourceFileName: "wcs_opcitem.csv",
            configFileName: "simulator.generated.json",
            generatedAt: new DateTimeOffset(2027, 1, 2, 11, 30, 0, TimeSpan.FromHours(8)));

        Assert.True(result.HasChanges);
        Assert.Equal("wcs_opcitem", result.TargetTable);
        Assert.Equal(2, result.Entries.Count);

        // 验证按 OriginalIp Ordinal 稳定排序。
        int firstIdx = result.SqlContent.IndexOf("UPDATE wcs_opcitem SET userid = '127.0.0.1' WHERE userid = '192.168.10.10';", StringComparison.Ordinal);
        int secondIdx = result.SqlContent.IndexOf("UPDATE wcs_opcitem SET userid = '127.0.0.2' WHERE userid = '192.168.10.20';", StringComparison.Ordinal);
        Assert.True(firstIdx >= 0 && secondIdx > firstIdx);

        // 验证末尾注释块回滚 SQL。
        Assert.Contains("-- 回滚 SQL", result.SqlContent, StringComparison.Ordinal);
        Assert.Contains("-- UPDATE wcs_opcitem SET userid = '192.168.10.10' WHERE userid = '127.0.0.1';", result.SqlContent, StringComparison.Ordinal);
        Assert.Contains("-- UPDATE wcs_opcitem SET userid = '192.168.10.20' WHERE userid = '127.0.0.2';", result.SqlContent, StringComparison.Ordinal);

        // 验证无方言专属引号或事务包裹。
        Assert.DoesNotContain("`", result.SqlContent, StringComparison.Ordinal);
        Assert.DoesNotContain("[wcs_opcitem]", result.SqlContent, StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN TRAN", result.SqlContent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("START TRANSACTION", result.SqlContent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("COMMIT", result.SqlContent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Conveyor_EscapesSingleQuotes_FiltersNoOpAndListenLabels()
    {
        PlcIpRewriteEntry[] entries =
        [
            new("127.0.0.1", "127.0.0.1", ["CV-UNCHANGED"]),
            new("10.0.0.'1", "127.0.0.'2", ["监听 10.0.0.'1:502", "CV-1-REAL", "监听 10.0.0.'1:102"]),
        ];

        PlcIpUpdateSqlResult result = PlcIpUpdateSqlGenerator.Generate(
            ImportDeviceKind.Conveyor,
            entries);

        Assert.True(result.HasChanges);
        PlcIpRewriteEntry single = Assert.Single(result.Entries);
        Assert.Equal(["CV-1-REAL"], single.DeviceIds);

        Assert.Contains("UPDATE wcs_opcitem SET userid = '127.0.0.''2' WHERE userid = '10.0.0.''1';", result.SqlContent, StringComparison.Ordinal);
        Assert.Contains("-- UPDATE wcs_opcitem SET userid = '10.0.0.''1' WHERE userid = '127.0.0.''2';", result.SqlContent, StringComparison.Ordinal);
        Assert.Contains("-- 设备：CV-1-REAL", result.SqlContent, StringComparison.Ordinal);
        Assert.DoesNotContain("监听 ", result.SqlContent, StringComparison.Ordinal);
        Assert.DoesNotContain("CV-UNCHANGED", result.SqlContent, StringComparison.Ordinal);
    }

    [Fact]
    public void NoChanges_ReturnsHasChangesFalseAndEmptySql()
    {
        PlcIpUpdateSqlResult empty = PlcIpUpdateSqlGenerator.Generate(ImportDeviceKind.Conveyor, []);
        Assert.False(empty.HasChanges);
        Assert.Equal(string.Empty, empty.SqlContent);
        Assert.Empty(empty.Entries);

        PlcIpUpdateSqlResult unchanged = PlcIpUpdateSqlGenerator.Generate(
            ImportDeviceKind.Srm,
            [new("127.0.0.1", "127.0.0.1", ["SC01"])]);
        Assert.False(unchanged.HasChanges);
        Assert.Equal(string.Empty, unchanged.SqlContent);
        Assert.Empty(unchanged.Entries);
    }

    [Fact]
    public void Srm_UpdatesBothRipaddrAndWipaddr_AndGeneratesRollback()
    {
        PlcIpRewriteEntry[] entries =
        [
            new("192.168.20.11", "127.0.0.1", ["SC01"]),
        ];

        PlcIpUpdateSqlResult result = PlcIpUpdateSqlGenerator.Generate(
            ImportDeviceKind.Srm,
            entries,
            sourceFileName: "wcs_equipmentinfo.csv",
            configFileName: "simulator.srm.s7.generated.json");

        Assert.True(result.HasChanges);
        Assert.Equal("wcs_equipmentinfo", result.TargetTable);
        Assert.Contains("UPDATE wcs_equipmentinfo SET ripaddr = '127.0.0.1', wipaddr = '127.0.0.1' WHERE ripaddr = '192.168.20.11';", result.SqlContent, StringComparison.Ordinal);
        Assert.Contains("-- UPDATE wcs_equipmentinfo SET ripaddr = '192.168.20.11', wipaddr = '192.168.20.11' WHERE ripaddr = '127.0.0.1';", result.SqlContent, StringComparison.Ordinal);
        Assert.Contains("wipaddr", result.SqlContent, StringComparison.Ordinal);
        Assert.DoesNotContain("l_addrip =", result.SqlContent, StringComparison.Ordinal);
        Assert.DoesNotContain("r_addrip =", result.SqlContent, StringComparison.Ordinal);
    }

    [Fact]
    public void Srm_UseLoopbackIps_SameOriginalIpSplitAcrossDevices_AppendsEquipmentNumCondition()
    {
        string csv = string.Join('\n',
            SrmHeader,
            SrmRow("SC01", "192.168.10.50", 2000),
            SrmRow("SC02", "192.168.10.50", 2000));

        ImportTable table = LoadTempCsv(csv);
        var options = new ImportOptions
        {
            DeviceKind = ImportDeviceKind.Srm,
            SrmTransport = "S7",
            UseLoopbackIps = true,
            LoopbackStartIp = "127.0.0.20",
        };

        SimulatorConfig config = ConfigBuilder.Build(table, options, out _, out IReadOnlyList<PlcIpRewriteEntry> rewrites);

        Assert.Equal(2, config.Devices.Count);
        Assert.Equal(2, rewrites.Count);

        PlcIpUpdateSqlResult sql = PlcIpUpdateSqlGenerator.Generate(ImportDeviceKind.Srm, rewrites);

        Assert.True(sql.HasChanges);
        Assert.Contains(
            "UPDATE wcs_equipmentinfo SET ripaddr = '127.0.0.20', wipaddr = '127.0.0.20' WHERE ripaddr = '192.168.10.50' AND equipmentnum = 'SC01';",
            sql.SqlContent,
            StringComparison.Ordinal);
        Assert.Contains(
            "UPDATE wcs_equipmentinfo SET ripaddr = '127.0.0.21', wipaddr = '127.0.0.21' WHERE ripaddr = '192.168.10.50' AND equipmentnum = 'SC02';",
            sql.SqlContent,
            StringComparison.Ordinal);
        Assert.Contains(
            "-- UPDATE wcs_equipmentinfo SET ripaddr = '192.168.10.50', wipaddr = '192.168.10.50' WHERE ripaddr = '127.0.0.20' AND equipmentnum = 'SC01';",
            sql.SqlContent,
            StringComparison.Ordinal);
        Assert.Contains(
            "-- UPDATE wcs_equipmentinfo SET ripaddr = '192.168.10.50', wipaddr = '192.168.10.50' WHERE ripaddr = '127.0.0.21' AND equipmentnum = 'SC02';",
            sql.SqlContent,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Srm_UseLoopbackIps_AllOriginalIpsAlreadyMatchAllocated_ReturnsNoRewrites()
    {
        string csv = string.Join('\n',
            SrmHeader,
            SrmRow("SC01", "127.0.0.1", 2000),
            SrmRow("SC02", "127.0.0.2", 2000));

        ImportTable table = LoadTempCsv(csv);
        var options = new ImportOptions
        {
            DeviceKind = ImportDeviceKind.Srm,
            SrmTransport = "S7",
            UseLoopbackIps = true,
            LoopbackStartIp = "127.0.0.1",
        };

        _ = ConfigBuilder.Build(table, options, out _, out IReadOnlyList<PlcIpRewriteEntry> rewrites);

        Assert.Empty(rewrites);
        PlcIpUpdateSqlResult sql = PlcIpUpdateSqlGenerator.Generate(ImportDeviceKind.Srm, rewrites);
        Assert.False(sql.HasChanges);
    }

    [Fact]
    public void Conveyor_SplitSameOriginalIp_EmitsWarningComment()
    {
        PlcIpRewriteEntry[] entries =
        [
            new("192.168.1.99", "127.0.0.1", ["CV-1"]),
            new("192.168.1.99", "127.0.0.2", ["CV-2"]),
        ];

        PlcIpUpdateSqlResult sql = PlcIpUpdateSqlGenerator.Generate(ImportDeviceKind.Conveyor, entries);

        Assert.True(sql.HasChanges);
        Assert.Contains("-- [警告]", sql.SqlContent, StringComparison.Ordinal);
        Assert.Contains("stationno / belong / field1", sql.SqlContent, StringComparison.Ordinal);

        // 输送机同原 IP 拆分默认注释化，不应出现任何未注释的可执行 UPDATE 语句。
        string[] lines = sql.SqlContent.Split('\n');
        Assert.DoesNotContain(lines, static line => line.TrimStart().StartsWith("UPDATE wcs_opcitem ", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("-- UPDATE wcs_opcitem SET userid = '127.0.0.1' WHERE userid = '192.168.1.99';", sql.SqlContent, StringComparison.Ordinal);
        Assert.Contains("-- UPDATE wcs_opcitem SET userid = '127.0.0.2' WHERE userid = '192.168.1.99';", sql.SqlContent, StringComparison.Ordinal);
    }

    [Fact]
    public void SwapOverlap_EmitsConflictWarning_AndLimitsSrmByEquipmentNum()
    {
        PlcIpRewriteEntry[] srmEntries =
        [
            new("192.168.1.10", "192.168.1.20", ["SC01"]),
            new("192.168.1.20", "192.168.1.10", ["SC02"]),
        ];

        PlcIpUpdateSqlResult srmSql = PlcIpUpdateSqlGenerator.Generate(ImportDeviceKind.Srm, srmEntries);

        Assert.True(srmSql.HasChanges);
        Assert.Contains("-- [冲突]", srmSql.SqlContent, StringComparison.Ordinal);
        Assert.Contains("互换 192.168.1.10 ↔ 192.168.1.20", srmSql.SqlContent, StringComparison.Ordinal);
        Assert.Contains("临时中转 IP", srmSql.SqlContent, StringComparison.Ordinal);
        Assert.Contains(
            "UPDATE wcs_equipmentinfo SET ripaddr = '192.168.1.20', wipaddr = '192.168.1.20' WHERE ripaddr = '192.168.1.10' AND equipmentnum = 'SC01';",
            srmSql.SqlContent,
            StringComparison.Ordinal);
        Assert.Contains(
            "UPDATE wcs_equipmentinfo SET ripaddr = '192.168.1.10', wipaddr = '192.168.1.10' WHERE ripaddr = '192.168.1.20' AND equipmentnum = 'SC02';",
            srmSql.SqlContent,
            StringComparison.Ordinal);

        PlcIpUpdateSqlResult convSql = PlcIpUpdateSqlGenerator.Generate(ImportDeviceKind.Conveyor, srmEntries);
        Assert.Contains("-- [冲突]", convSql.SqlContent, StringComparison.Ordinal);
        Assert.Contains("互换 192.168.1.10 ↔ 192.168.1.20", convSql.SqlContent, StringComparison.Ordinal);
        // 输送机互换重叠正向 UPDATE 必须默认注释化，避免全选执行串改记录。
        string[] convSwapLines = convSql.SqlContent.Split('\n');
        Assert.DoesNotContain(convSwapLines, static line => line.TrimStart().StartsWith("UPDATE wcs_opcitem ", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("-- UPDATE wcs_opcitem SET userid = '192.168.1.20' WHERE userid = '192.168.1.10';", convSql.SqlContent, StringComparison.Ordinal);
        Assert.Contains("-- UPDATE wcs_opcitem SET userid = '192.168.1.10' WHERE userid = '192.168.1.20';", convSql.SqlContent, StringComparison.Ordinal);
    }

    [Fact]
    public void ChainedOverlap_EmitsConflictWarningInHeaderAndBeforeStatements()
    {
        PlcIpRewriteEntry[] entries =
        [
            new("192.168.1.10", "192.168.1.20", ["CV-1"]),
            new("192.168.1.20", "192.168.1.30", ["CV-2"]),
        ];

        PlcIpUpdateSqlResult sql = PlcIpUpdateSqlGenerator.Generate(ImportDeviceKind.Conveyor, entries);

        Assert.True(sql.HasChanges);
        Assert.Contains("链式 192.168.1.10 → 192.168.1.20 → 192.168.1.30", sql.SqlContent, StringComparison.Ordinal);

        int conflictCount = sql.SqlContent.Split("-- [冲突]", StringSplitOptions.None).Length - 1;
        // 头部 3 行警示 + 每条涉及重叠的语句前 1 行警示（共 2 条）
        Assert.True(conflictCount >= 5, $"期望至少 5 处 -- [冲突] 标记，实际 {conflictCount}");
        Assert.Contains("临时中转 IP", sql.SqlContent, StringComparison.Ordinal);
        // 输送机链式重叠正向 UPDATE 必须默认注释化，避免全选执行串改记录。
        string[] convChainLines = sql.SqlContent.Split('\n');
        Assert.DoesNotContain(convChainLines, static line => line.TrimStart().StartsWith("UPDATE wcs_opcitem ", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("-- UPDATE wcs_opcitem SET userid = '192.168.1.20' WHERE userid = '192.168.1.10';", sql.SqlContent, StringComparison.Ordinal);
        Assert.Contains("-- UPDATE wcs_opcitem SET userid = '192.168.1.30' WHERE userid = '192.168.1.20';", sql.SqlContent, StringComparison.Ordinal);
    }

    [Fact]
    public void ConveyorSplitAndOverlap_EmitsBothConflictAndWarningMarkers_AndCommentsOutUpdate()
    {
        PlcIpRewriteEntry[] entries =
        [
            new("192.168.1.10", "192.168.1.20", ["CV-1"]),
            new("192.168.1.10", "192.168.1.30", ["CV-2"]),
            new("192.168.1.20", "192.168.1.40", ["CV-3"]),
        ];

        PlcIpUpdateSqlResult sql = PlcIpUpdateSqlGenerator.Generate(ImportDeviceKind.Conveyor, entries);

        Assert.True(sql.HasChanges);
        Assert.Contains("-- [冲突] 存在链式/互换 IP 重叠", sql.SqlContent, StringComparison.Ordinal);
        Assert.Contains("-- [警告] 原 IP 192.168.1.10 被拆分为多个不同回环 IP", sql.SqlContent, StringComparison.Ordinal);
        string[] lines = sql.SqlContent.Split('\n');
        Assert.DoesNotContain(lines, static line => line.TrimStart().StartsWith("UPDATE wcs_opcitem ", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("-- UPDATE wcs_opcitem SET userid = '192.168.1.20' WHERE userid = '192.168.1.10';", sql.SqlContent, StringComparison.Ordinal);
        Assert.Contains("-- UPDATE wcs_opcitem SET userid = '192.168.1.30' WHERE userid = '192.168.1.10';", sql.SqlContent, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildFinalEntries_ChainsInitialRewriteAndPopupLoopbackRewrite_AndExcludesListenLabels()
    {
        // 模拟阶段 1（如初始映射）把 SC01 从 192.168.1.10 改为不可绑定的 10.10.10.1，
        // 随后阶段 2 弹窗触发 ReplaceUnbindableWithLoopback 把 10.10.10.1 改为 127.0.0.1，
        // 同时 SC02 直接从 192.168.1.20 被阶段 2 改为 127.0.0.2。
        var config = new SimulatorConfig
        {
            Server = new ServerConfig
            {
                Listen =
                [
                    new ListenEndpointConfig { Ip = "10.10.10.1", Port = 502, Enabled = true },
                    new ListenEndpointConfig { Ip = "192.168.1.20", Port = 502, Enabled = true },
                ],
            },
            Devices =
            [
                new DeviceConfig { Id = "SC01", Ip = "10.10.10.1", Enabled = true, DeviceType = "Srm" },
                new DeviceConfig { Id = "SC02", Ip = "192.168.1.20", Enabled = true, DeviceType = "Srm" },
                new DeviceConfig { Id = "SC03", Ip = "127.0.0.9", Enabled = true, DeviceType = "Srm" },
            ],
        };

        PlcIpRewriteEntry[] initialRewrites =
        [
            new("192.168.1.10", "10.10.10.1", ["SC01"]),
            new("127.0.0.9", "127.0.0.9", ["SC03"]),
        ];

        IReadOnlyList<DeviceIpSnapshot> beforeSnapshots = PlcIpUpdateSqlGenerator.CaptureDeviceIps(config);
        HashSet<IPAddress> locals = [IPAddress.Parse("192.168.50.100")];
        IReadOnlyList<LoopbackRewriteInfo> loopbackRewrites = LocalNetworkChecker.ReplaceUnbindableWithLoopback(
            config, "127.0.0.1", locals);

        // 先确认 LocalNetworkChecker 确实混入了 "监听 ..." 标签。
        Assert.Contains(loopbackRewrites[0].DeviceIds, static id => id.StartsWith("监听 ", StringComparison.Ordinal));

        IReadOnlyList<PlcIpRewriteEntry> finalEntries = PlcIpUpdateSqlGenerator.BuildFinalEntries(
            initialRewrites,
            beforeSnapshots,
            config,
            loopbackRewrites);

        Assert.Equal(2, finalEntries.Count);
        Assert.Equal("192.168.1.10", finalEntries[0].OriginalIp);
        Assert.Equal("127.0.0.1", finalEntries[0].NewIp);
        Assert.Equal(["SC01"], finalEntries[0].DeviceIds);

        Assert.Equal("192.168.1.20", finalEntries[1].OriginalIp);
        Assert.Equal("127.0.0.2", finalEntries[1].NewIp);
        Assert.Equal(["SC02"], finalEntries[1].DeviceIds);

        // 同样验证无快照纯合并路径 MergeRewriteEntries 也能正确串联并清洗监听标签。
        IReadOnlyList<PlcIpRewriteEntry> pureMerged = PlcIpUpdateSqlGenerator.MergeRewriteEntries(
            initialRewrites,
            loopbackRewrites);
        Assert.Equal(finalEntries.Count, pureMerged.Count);
        Assert.Equal("192.168.1.10", pureMerged[0].OriginalIp);
        Assert.Equal("127.0.0.1", pureMerged[0].NewIp);
        Assert.Equal(["SC01"], pureMerged[0].DeviceIds);
        Assert.DoesNotContain(pureMerged.SelectMany(static e => e.DeviceIds), static id => id.StartsWith("监听 ", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildFinalEntries_WhenPopupRewritesUnbindableConveyor_ExcludesListenLabels()
    {
        var config = new SimulatorConfig
        {
            Server = new ServerConfig
            {
                Listen = [new ListenEndpointConfig { Ip = "192.22.11.4", Port = 502, Enabled = true }],
            },
            Devices =
            [
                new DeviceConfig { Id = "CV-1-192_22_11_4", Ip = "192.22.11.4", Enabled = true },
                new DeviceConfig { Id = "CV-2-192_22_11_4", Ip = "192.22.11.4", Enabled = true },
            ],
        };

        IReadOnlyList<DeviceIpSnapshot> snapshots = PlcIpUpdateSqlGenerator.CaptureDeviceIps(config);
        HashSet<IPAddress> locals = [IPAddress.Parse("192.168.1.50")];
        IReadOnlyList<LoopbackRewriteInfo> rewrites = LocalNetworkChecker.ReplaceUnbindableWithLoopback(
            config, "127.0.0.1", locals);

        IReadOnlyList<PlcIpRewriteEntry> finalEntries = PlcIpUpdateSqlGenerator.BuildFinalEntries(
            [], snapshots, config, rewrites);

        PlcIpRewriteEntry entry = Assert.Single(finalEntries);
        Assert.Equal("192.22.11.4", entry.OriginalIp);
        Assert.Equal("127.0.0.1", entry.NewIp);
        Assert.Equal(["CV-1-192_22_11_4", "CV-2-192_22_11_4"], entry.DeviceIds);

        PlcIpUpdateSqlResult sql = PlcIpUpdateSqlGenerator.Generate(ImportDeviceKind.Conveyor, finalEntries);
        Assert.Contains("-- 设备：CV-1-192_22_11_4、CV-2-192_22_11_4", sql.SqlContent, StringComparison.Ordinal);
        Assert.DoesNotContain("监听 ", sql.SqlContent, StringComparison.Ordinal);
    }

    [Fact]
    public void GetDefaultSqlOutputPath_UsesSameDirectoryAndBaseName()
    {
        string input = Path.Combine(Path.GetTempPath(), "plc-sim-test", "simulator.srm.s7.generated.json");
        string expected = Path.Combine(Path.GetTempPath(), "plc-sim-test", "simulator.srm.s7.generated.update-plc-ip.sql");

        Assert.Equal(Path.GetFullPath(expected), PlcIpUpdateSqlGenerator.GetDefaultSqlOutputPath(input));
    }
}
