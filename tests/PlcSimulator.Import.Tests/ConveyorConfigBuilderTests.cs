using PlcSimulator.Core.Configuration;

namespace PlcSimulator.Import.Tests;

public class ConveyorConfigBuilderTests
{
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public void MixedDbLists_UseOnlyFirstItemForGroupingAndStationRange(bool valueIsRegister, int unit)
    {
        const string csv = """
            stationno,userid,objects,signaltype,value,belong,field1
            1001,127.0.0.1,"50,50,56,71","30,30,16,12","0,0,0,0",1,1
            10021,127.0.0.1,"50,50,56,71,55","30,30,16,12,1440","30,30,16,12,0",1,1
            10022,127.0.0.1,"50,50,56,71,55","30,30,16,12,1440","30,30,16,12,0",1,1
            1003,127.0.0.1,"50,,56,71,","30,30,16,12,","60,,32,24,无",1,1
            """;
        string path = Path.Combine(Path.GetTempPath(), $"conveyor-import-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, csv);
        try
        {
            var config = ConfigBuilder.Build(ImportTable.Load(path), new() { ValueIsRegister = valueIsRegister }, out _);
            var device = Assert.Single(config.Devices);

            Assert.Equal(new[] { "1001", "10021", "10022", "1003" }, device.Stations.Select(s => s.StationNo));
            Assert.Equal(new[] { 0, 30 * unit, 30 * unit, 60 * unit }, device.Stations.Select(s => s.ByteOffset));
            Assert.All(device.Stations, s => Assert.Equal(30 * unit, s.LengthBytes));
            Assert.True(ConfigLoader.Validate(config).IsValid);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
