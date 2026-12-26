using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;

namespace PlcSimulator.Import.Tests;

public class CustomProtocolImportTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConveyorS7Import_WithCustomProtocol_RespectsEmbedSettingAndBuildsValidConfig(bool embedCustom)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"plc-imp-cv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            ProtocolDefinition customCv = BuiltInProtocols.Nti.Clone("PlantCustomCv");
            ProtocolCatalog.SaveToLibrary(customCv, tempDir);

            string csv = string.Join('\n',
                "groupname,stationno,userid,field1,port,slaveid,belong,value,signaltype",
                "G1,1001,10.0.0.10,G1,102,1,1,0,15",
                "G1,1002,10.0.0.10,G1,102,1,1,15,15");

            string csvPath = Path.Combine(tempDir, "conveyor.csv");
            File.WriteAllText(csvPath, csv);

            var options = new ImportOptions
            {
                DeviceKind = ImportDeviceKind.Conveyor,
                ConveyorTransport = "S7",
                ProtocolType = "PlantCustomCv",
                ProtocolDirectory = tempDir,
                EmbedCustomProtocol = embedCustom,
                Port = 102,
                S7Conveyor = new S7ConveyorOptionsConfig
                {
                    Port = 102,
                    ReadDbNumber = 20,
                    WriteDbNumber = 21,
                },
            };

            SimulatorConfig config = ConfigBuilder.Build(ImportTable.Load(csvPath), options, out _);

            Assert.Empty(config.Server.Listen);
            var device = Assert.Single(config.Devices);
            Assert.Equal("S7", device.Protocol);
            Assert.Equal("PlantCustomCv", device.ProtocolType);
            Assert.NotNull(device.S7Conveyor);
            Assert.Equal(20, device.S7Conveyor!.ReadDbNumber);
            Assert.Equal(21, device.S7Conveyor.WriteDbNumber);
            Assert.Equal(2, device.Stations.Count);

            if (embedCustom)
            {
                Assert.True(config.Protocols.ContainsKey("PlantCustomCv"));
                Assert.True(ConfigLoader.Validate(config).IsValid);
            }
            else
            {
                Assert.False(config.Protocols.ContainsKey("PlantCustomCv"));
                Assert.True(ConfigLoader.Validate(config, tempDir).IsValid);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SrmModbusImport_WithCustomSrmProtocol_CreatesModbusEndpointsAndValidates()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"plc-imp-srm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            ProtocolDefinition customSrm = BuiltInProtocols.Srm.Clone("CustomSrmProto");
            ProtocolCatalog.SaveToLibrary(customSrm, tempDir);

            string csv = string.Join('\n',
                "equipmentnum,RIPADDR,protocoltype,rport,field3,field2,forktype,stationpoint,pickstation,putstation,wdbaddr,rdbaddr,wdblength,rdblength",
                "SC01,192.168.1.50,Socket_NTI,2000,堆垛机1,1,3;3,\"P1,2;P2,3;\",P1,P2,80,81,23,171",
                "SC01,192.168.1.50,Socket_NTI,4000,堆垛机1,1,3;3,\"P1,2;P2,3;\",P1,P2,80,81,23,171",
                "SC01,192.168.1.50,Socket_NTI,6000,堆垛机1,1,3;3,\"P1,2;P2,3;\",P1,P2,80,81,23,171");

            string csvPath = Path.Combine(tempDir, "srm.csv");
            File.WriteAllText(csvPath, csv);

            var options = new ImportOptions
            {
                DeviceKind = ImportDeviceKind.Srm,
                SrmTransport = "Modbus",
                SrmProtocolType = "CustomSrmProto",
                ProtocolDirectory = tempDir,
                EmbedCustomProtocol = true,
                Port = 502,
                ModbusSrm = new ModbusSrmOptionsConfig
                {
                    CommandByteOffset = 0,
                    StatusByteOffset = 100,
                    AlarmByteOffset = 200,
                },
            };

            SimulatorConfig config = ConfigBuilder.Build(ImportTable.Load(csvPath), options, out _);

            Assert.Single(config.Server.Listen);
            Assert.Equal(502, config.Server.Listen[0].Port);
            var device = Assert.Single(config.Devices);
            Assert.Equal("Modbus", device.Protocol);
            Assert.Equal("CustomSrmProto", device.ProtocolType);
            Assert.NotNull(device.ModbusSrm);
            Assert.Equal(100, device.ModbusSrm!.StatusByteOffset);
            Assert.True(config.Protocols.ContainsKey("CustomSrmProto"));
            Assert.True(ConfigLoader.Validate(config).IsValid);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
