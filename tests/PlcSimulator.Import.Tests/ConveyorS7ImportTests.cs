using PlcSimulator.Core.Configuration;
using PlcSimulator.Import;

namespace PlcSimulator.Import.Tests;

public class ConveyorS7ImportTests
{
    private static SimulatorConfig Build(string row)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "stationno,userid,objects,value,signaltype,belong,protocolType\n" + row);
            var table = ImportTable.Load(path);
            return ConfigBuilder.Build(table, new() { ConveyorTransport = "S7" }, out _);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void S7_FourPartMappings_UseBytesAndOnePlcForMultipleDbs()
    {
        var config = Build("1001,127.0.0.1,\"201,202,0,203\",\"101,201,0,301\",\"30,28,0,4\",1,NTI_S7\n"
            + "1002,127.0.0.1,\"211,212,0,213\",\"101,201,0,301\",\"30,28,0,4\",2,NTI_S7");
        Assert.True(ConfigLoader.Validate(config).IsValid);
        var device = Assert.Single(config.Devices);
        Assert.Equal("S7", device.Protocol);
        Assert.Equal(102, device.S7!.Port);
        Assert.Empty(config.Server.Listen);
        Assert.Null(device.ReadByteOrderPolicy);
        Assert.Equal(101, device.Stations[0].S7!.Read.ByteOffset);
        Assert.Equal(201, device.Stations[0].S7!.Write.ByteOffset);
        Assert.Equal(28, device.Stations[0].S7!.WriteLength);
        Assert.Equal(301, device.Stations[0].S7!.Alarm!.ByteOffset);
        Assert.NotEqual(device.Stations[0].ByteOffset, device.Stations[1].ByteOffset);
    }

    [Fact]
    public void S7_MissingWriteMapping_ReportsInputError()
    {
        Assert.Throws<InvalidDataException>(() => Build("1001,127.0.0.1,201,0,30,1,NTI_S7"));
    }

    [Fact]
    public void S7_FivePartMappingsAndRobotRows_SkipsRobotAndParsesFirstFourParts()
    {
        string path = Path.GetTempFileName();
        try
        {
            const string csv = """
                stationno,userid,groupname,objects,value,signaltype,belong,protocolType,equipmentType
                1941,127.0.0.1,Convery,"50,50,56,71,55","570,570,304,228,0","30,30,16,12,1440",1,NTI_S7,Convery
                80004,192.22.13.12,Robot,221,0,268,2,NTI_S7,Robot
                80005,192.22.13.12,Robot,201,0,1556,2,NTI_S7,Robot
                """;
            File.WriteAllText(path, csv);
            var config = ConfigBuilder.Build(ImportTable.Load(path), new() { ConveyorTransport = "S7" }, out List<string> notes);

            Assert.True(ConfigLoader.Validate(config).IsValid);
            var device = Assert.Single(config.Devices);
            var station = Assert.Single(device.Stations);
            Assert.Equal("1941", station.StationNo);
            Assert.Equal(50, station.S7!.Read.DbNumber);
            Assert.Equal(50, station.S7!.Write.DbNumber);
            Assert.Equal(71, station.S7!.Alarm!.DbNumber);
            Assert.Contains(notes, n => n.Contains("跳过非输送机设备行 2 条", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
