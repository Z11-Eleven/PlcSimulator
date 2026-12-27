using System.Net;
using PlcSimulator.Core.Configuration;

namespace PlcSimulator.Import.Tests;

public class ImportPreviewAnalyzerTests
{
    private const string SrmHeader =
        "equipmentnum,RIPADDR,protocoltype,rport,field3,field2,forktype,stationpoint,pickstation,putstation,wdbaddr,rdbaddr,wdblength,rdblength";

    private static string SrmRow(string id, int port, string ip = "127.0.0.1", string protocol = "Socket_NTI")
        => $"{id},{ip},{protocol},{port},测试堆垛机,1,3;3,\"P1,2;P2,3;\",P1,P2,80,81,23,171";

    private static ImportPreviewResult AnalyzeCsv(
        string csv,
        ImportOptions options,
        IReadOnlySet<IPAddress>? localAddresses = null)
    {
        string path = Path.Combine(Path.GetTempPath(), $"preview-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, csv);
        try
        {
            return ImportPreviewAnalyzer.AnalyzeFile(path, options, localAddresses);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ConveyorModbus_ReportsCountsSkippedReasonsAndNonConveyorFilter()
    {
        const string csv = """
            stationno,userid,objects,signaltype,value,belong,field1,equipmentType,groupname
            1001,127.0.0.1,50,15,0,1,1,Convery,LineA
            1002,127.0.0.1,50,15,15,1,1,Conveyor,LineA
            2001,127.0.0.1,50,15,30,1,1,AGV,LineA
            2002,127.0.0.1,50,15,45,1,1,,Robot
            1003,127.0.0.1,50,15,60,0,1,Convery,LineA
            ,127.0.0.1,50,15,75,1,1,Convery,LineA
            """;

        ImportPreviewResult result = AnalyzeCsv(
            csv,
            new ImportOptions { DeviceKind = ImportDeviceKind.Conveyor, ConveyorTransport = "Modbus" },
            localAddresses: new HashSet<IPAddress> { IPAddress.Loopback });

        Assert.True(result.Succeeded);
        Assert.Equal(6, result.TotalRows);
        Assert.Equal(1, result.DeviceCount);
        Assert.Equal(2, result.StationCount);
        Assert.Equal(4, result.SkippedRowCount);
        Assert.Contains(result.SkippedReasons, r => r.Contains("非输送机", StringComparison.Ordinal));
        Assert.Contains(result.SkippedReasons, r => r.Contains("belong=0", StringComparison.Ordinal));
        Assert.Contains(result.SkippedReasons, r => r.Contains("stationno 为空", StringComparison.Ordinal));
        Assert.Empty(result.UnbindableAddresses);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void ConveyorS7_StationLevelAndDeviceLevelModes_BothPreviewSuccessfully()
    {
        const string stationS7Csv = """
            stationno,userid,objects,signaltype,value,belong,field1
            1001,127.0.0.1,"50,51,56,71","30,28,16,12","0,0,0,0",1,1
            1002,127.0.0.1,"50,51,56,71","30,28,16,12","30,28,16,12",1,1
            """;

        ImportPreviewResult stationMode = AnalyzeCsv(
            stationS7Csv,
            new ImportOptions { DeviceKind = ImportDeviceKind.Conveyor, ConveyorTransport = "S7", ValueIsRegister = false },
            localAddresses: new HashSet<IPAddress> { IPAddress.Loopback });

        Assert.True(stationMode.Succeeded);
        Assert.Equal(1, stationMode.DeviceCount);
        Assert.Equal(2, stationMode.StationCount);

        const string deviceS7Csv = """
            stationno,userid,signaltype,value,belong,field1
            1001,127.0.0.1,30,0,1,1
            1002,127.0.0.1,30,30,1,1
            """;

        ImportPreviewResult deviceMode = AnalyzeCsv(
            deviceS7Csv,
            new ImportOptions
            {
                DeviceKind = ImportDeviceKind.Conveyor,
                ConveyorTransport = "S7",
                ValueIsRegister = false,
                S7Conveyor = new S7ConveyorOptionsConfig { Port = 102, ReadDbNumber = 10, ReadDbByteOffset = 0 },
            },
            localAddresses: new HashSet<IPAddress> { IPAddress.Loopback });

        Assert.True(deviceMode.Succeeded);
        Assert.Equal(1, deviceMode.DeviceCount);
        Assert.Equal(2, deviceMode.StationCount);
    }

    [Fact]
    public void UnbindableIp_IsReportedInPreviewWarningsAndDetails()
    {
        const string csv = """
            stationno,userid,signaltype,value,belong,field1
            1001,10.99.88.77,15,0,1,1
            """;

        ImportPreviewResult result = AnalyzeCsv(
            csv,
            new ImportOptions { DeviceKind = ImportDeviceKind.Conveyor, ConveyorTransport = "Modbus" },
            localAddresses: new HashSet<IPAddress> { IPAddress.Loopback });

        Assert.True(result.Succeeded);
        Assert.True(result.HasWarnings);
        UnbindableAddressInfo info = Assert.Single(result.UnbindableAddresses);
        Assert.Equal("10.99.88.77", info.Ip);
        Assert.Contains(result.Warnings, w => w.Contains("10.99.88.77", StringComparison.Ordinal));
    }

    [Fact]
    public void SrmSocket_MergesThreePortRowsAndTracksSkippedUnsupportedProtocol()
    {
        string csv = string.Join(
            '\n',
            SrmHeader,
            SrmRow("SC01", 2000),
            SrmRow("SC01", 4000),
            SrmRow("SC01", 6000),
            SrmRow("OTHER1", 5000, protocol: "CUSTOM_UNKNOWN"));

        ImportPreviewResult result = AnalyzeCsv(
            csv,
            new ImportOptions { DeviceKind = ImportDeviceKind.Srm, SrmTransport = "Socket" },
            localAddresses: new HashSet<IPAddress> { IPAddress.Loopback });

        Assert.True(result.Succeeded);
        Assert.Equal(4, result.TotalRows);
        Assert.Equal(1, result.DeviceCount);
        Assert.Equal(0, result.StationCount);
        Assert.Equal(1, result.SkippedRowCount);
        Assert.Contains(result.SkippedReasons, r => r.Contains("OTHER1", StringComparison.Ordinal));
    }

    [Fact]
    public void MismatchedDeviceKind_SuggestsExpectedKindOnFailure()
    {
        string csv = string.Join('\n', SrmHeader, SrmRow("SC01", 2000), SrmRow("SC01", 4000), SrmRow("SC01", 6000));

        ImportPreviewResult result = AnalyzeCsv(
            csv,
            new ImportOptions { DeviceKind = ImportDeviceKind.Conveyor, ConveyorTransport = "Modbus" });

        Assert.False(result.Succeeded);
        Assert.Equal(ImportDeviceKind.Srm, result.SuggestedDeviceKind);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void MissingFile_ReturnsFailureWithoutThrowing()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"does-not-exist-{Guid.NewGuid():N}.csv");
        ImportPreviewResult result = ImportPreviewAnalyzer.AnalyzeFile(missing, new ImportOptions());

        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, e => e.Contains("找不到文件", StringComparison.Ordinal));
    }

    [Fact]
    public void ConveyorS7_MissingSegmentInStationDbMapping_AlwaysFailsEvenWhenReadDbNumberIsOne()
    {
        const string brokenStationS7Csv = """
            stationno,userid,objects,signaltype,value,belong,field1
            1001,127.0.0.1,"50,51,56,71","30,28,16,12","0,0,0,0",1,1
            1002,127.0.0.1,"50,51","30,28","30,28",1,1
            """;

        ImportPreviewResult result = AnalyzeCsv(
            brokenStationS7Csv,
            new ImportOptions
            {
                DeviceKind = ImportDeviceKind.Conveyor,
                ConveyorTransport = "S7",
                ValueIsRegister = false,
                S7Conveyor = new S7ConveyorOptionsConfig { Port = 102, ReadDbNumber = 1 },
            },
            localAddresses: new HashSet<IPAddress> { IPAddress.Loopback });

        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, e => e.Contains("1002", StringComparison.Ordinal) && e.Contains("四个", StringComparison.Ordinal));
    }

    [Fact]
    public void ConveyorS7_MixedFourSegmentAndSingleSegmentRow_FailsEvenWhenReadDbNumberIsOne()
    {
        // NEW-P3-01：混合 1 行 4 段 + 1 行 1 段（无逗号）且显式 ReadDbNumber=1 仍强制报错不降级
        const string mixedCsv = """
            stationno,userid,objects,signaltype,value,belong,field1
            1001,127.0.0.1,"50,51,56,71","30,28,16,12","0,0,0,0",1,1
            1002,127.0.0.1,50,30,30,1,1
            """;

        ImportPreviewResult result = AnalyzeCsv(
            mixedCsv,
            new ImportOptions
            {
                DeviceKind = ImportDeviceKind.Conveyor,
                ConveyorTransport = "S7",
                ValueIsRegister = false,
                S7Conveyor = new S7ConveyorOptionsConfig { Port = 102, ReadDbNumber = 1 },
            },
            localAddresses: new HashSet<IPAddress> { IPAddress.Loopback });

        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, e => e.Contains("1002", StringComparison.Ordinal) && e.Contains("四个", StringComparison.Ordinal));
    }
}
