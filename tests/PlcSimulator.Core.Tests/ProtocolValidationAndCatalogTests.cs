using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;

namespace PlcSimulator.Core.Tests;

public class ProtocolValidationAndCatalogTests
{
    [Fact]
    public void BuiltInProtocols_AllPassValidation()
    {
        foreach (ProtocolDefinition builtIn in BuiltInProtocols.All)
        {
            ProtocolValidationResult result = ProtocolValidator.Validate(builtIn);
            Assert.True(result.IsValid, $"{builtIn.Name} errors: {string.Join("; ", result.Errors)}");
        }
    }

    [Fact]
    public void BitSharingAndViewOnlyCoexistence_RulesBehaveAsDesigned()
    {
        // 同字节不同 bit 允许共存，并且可以叠加 IsViewOnly 的整字视图。
        ProtocolDefinition valid = new()
        {
            Name = "BitValid",
            DeviceKind = ProtocolDeviceKind.Conveyor,
            Areas = new()
            {
                ["read"] = new() { MinLengthBytes = 4 },
                ["write"] = new() { MinLengthBytes = 4, SharedWith = "read" },
            },
            Fields =
            [
                new() { Area = "read", Name = "status", ByteOffset = 0, DataType = FieldKind.U16, IsViewOnly = true },
                new() { Area = "read", Name = "loaded", ByteOffset = 0, DataType = FieldKind.Bit, BitContainer = BitContainerKind.U16, BitIndex = 8 },
                new() { Area = "read", Name = "auto", ByteOffset = 0, DataType = FieldKind.Bit, BitContainer = BitContainerKind.U16, BitIndex = 9 },
            ],
        };

        Assert.True(ProtocolValidator.Validate(valid).IsValid);

        IReadOnlyList<ByteOccupancyCell> cells = ProtocolValidator.BuildByteOccupancy(valid, "read");
        Assert.False(cells[0].HasConflict);
        Assert.Equal(3, cells[0].Usages.Count);

        // 同字节同 bit 应拒绝。
        ProtocolDefinition sameBit = valid.Clone("SameBit");
        sameBit.Fields.Add(new()
        {
            Area = "read",
            Name = "duplicate_bit",
            ByteOffset = 0,
            DataType = FieldKind.Bit,
            BitContainer = BitContainerKind.Byte,
            BitIndex = 0, // 与 U16 BE bit 8 同处物理字节 0 的 bit 0
        });
        ProtocolValidationResult sameBitResult = ProtocolValidator.Validate(sameBit);
        Assert.False(sameBitResult.IsValid);
        Assert.True(ProtocolValidator.BuildByteOccupancy(sameBit, "read")[0].HasConflict);

        // 非 ViewOnly 整字与 bit 重叠应拒绝。
        ProtocolDefinition nonViewOverlap = valid.Clone("Overlap");
        nonViewOverlap.Fields[0].IsViewOnly = false;
        Assert.False(ProtocolValidator.Validate(nonViewOverlap).IsValid);
    }

    [Fact]
    public void ByteIndicesValidation_CatchesCountMismatchAndDuplicatesAndNegatives()
    {
        ProtocolDefinition bad = new()
        {
            Name = "BadIndices",
            DeviceKind = ProtocolDeviceKind.Conveyor,
            Areas = new() { ["read"] = new() { MinLengthBytes = 8 } },
            Fields =
            [
                new() { Area = "read", Name = "f1", DataType = FieldKind.U32, ByteIndices = [0, 1] },
                new() { Area = "read", Name = "f2", DataType = FieldKind.U16, ByteIndices = [2, 2] },
                new() { Area = "read", Name = "f3", DataType = FieldKind.U16, ByteIndices = [-1, 3] },
            ],
        };

        ProtocolValidationResult result = ProtocolValidator.Validate(bad);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("不匹配"));
        Assert.Contains(result.Errors, e => e.Contains("重复"));
        Assert.Contains(result.Errors, e => e.Contains("负数"));
    }

    [Fact]
    public void Catalog_EnforcesPriorityAndLibraryCrudRoundTrip()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"plc-proto-cat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // 1. 保存外部库协议并重新加载
            ProtocolDefinition libraryProto = new()
            {
                Name = "CustomConvA",
                DisplayName = "外部库自定义A",
                DeviceKind = ProtocolDeviceKind.Conveyor,
                Areas = new()
                {
                    ["read"] = new() { MinLengthBytes = 8 },
                    ["write"] = new() { MinLengthBytes = 8, SharedWith = "read" },
                },
                Fields =
                [
                    new() { Area = "read", Name = "tasknum", ByteOffset = 0, DataType = FieldKind.U16 },
                    new() { Area = "read", Name = "loaded", ByteOffset = 4, DataType = FieldKind.Bit, BitIndex = 0, TrueValue = 1, FalseValue = 0 },
                ],
                ConveyorSemantics = new ConveyorSemanticsConfig { HandshakeField = null },
            };

            string savedFile = ProtocolCatalog.SaveToLibrary(libraryProto, tempDir);
            Assert.True(File.Exists(savedFile));

            // 同名内联协议应覆盖外部库协议。
            ProtocolDefinition inlineShadow = libraryProto.Clone("CustomConvA");
            inlineShadow.DisplayName = "内联覆盖版本";
            var config = new SimulatorConfig
            {
                ProtocolDirectory = tempDir,
                Protocols = { ["CustomConvA"] = inlineShadow },
            };

            Assert.True(ProtocolCatalog.TryResolve("CustomConvA", config, null, out ProtocolDefinition resolvedInline));
            Assert.Equal("内联覆盖版本", resolvedInline.DisplayName);

            // 无内联时命中外部库。
            var externalOnly = new SimulatorConfig { ProtocolDirectory = tempDir };
            Assert.True(ProtocolCatalog.TryResolve("CustomConvA", externalOnly, null, out ProtocolDefinition resolvedExternal));
            Assert.Equal("外部库自定义A", resolvedExternal.DisplayName);
            Assert.Contains(ProtocolCatalog.ListAll(ProtocolDeviceKind.Conveyor, externalOnly), p => p.Name == "CustomConvA");

            // 外部库也可以覆盖内置同名预设 NTI。
            ProtocolDefinition ntiOverride = BuiltInProtocols.Nti.Clone("NTI");
            ntiOverride.DisplayName = "外部NTI覆盖";
            ProtocolCatalog.SaveToLibrary(ntiOverride, tempDir);
            Assert.True(ProtocolCatalog.TryResolve("NTI", externalOnly, null, out ProtocolDefinition resolvedShadowNti));
            Assert.Equal("外部NTI覆盖", resolvedShadowNti.DisplayName);

            Assert.True(ProtocolCatalog.DeleteFromLibrary(resolvedExternal));
            Assert.False(File.Exists(savedFile));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConfigLoaderValidate_AcceptsConveyorS7AndSrmModbusAndCustomProtocols()
    {
        ProtocolDefinition customCv = new()
        {
            Name = "MiniCv",
            DeviceKind = ProtocolDeviceKind.Conveyor,
            Areas = new()
            {
                ["read"] = new() { MinLengthBytes = 10 },
                ["write"] = new() { MinLengthBytes = 10 },
            },
            Fields =
            [
                new() { Area = "read", Name = "tasknum", ByteOffset = 0, DataType = FieldKind.U32 },
                new() { Area = "read", Name = "loaded", ByteOffset = 4, DataType = FieldKind.Bit, BitIndex = 0, TrueValue = 1, FalseValue = 0 },
                new() { Area = "write", Name = "tasknum", ByteOffset = 0, DataType = FieldKind.U32 },
                new() { Area = "write", Name = "to", ByteOffset = 4, DataType = FieldKind.U16 },
            ],
            ConveyorSemantics = new() { HandshakeField = null },
        };

        var s7ConveyorConfig = new SimulatorConfig
        {
            Protocols = { ["MiniCv"] = customCv },
            Devices =
            [
                new()
                {
                    Id = "cv-s7",
                    Ip = "127.0.0.1",
                    Protocol = "S7",
                    ProtocolType = "MiniCv",
                    S7Conveyor = new() { Port = 102, ReadDbNumber = 10, WriteDbNumber = 11 },
                    Stations = [new() { StationNo = "1001", ByteOffset = 0, LengthBytes = 12 }],
                },
            ],
        };

        ConfigLoadResult cvResult = ConfigLoader.Validate(s7ConveyorConfig);
        Assert.True(cvResult.IsValid, string.Join("; ", cvResult.Errors));

        var modbusSrmConfig = new SimulatorConfig
        {
            Server = new() { Listen = [new() { Ip = "127.0.0.1", Port = 502 }] },
            Devices =
            [
                new()
                {
                    Id = "srm-mb",
                    Ip = "127.0.0.1",
                    Port = 502,
                    SlaveId = 1,
                    Protocol = "Modbus",
                    DeviceType = "Srm",
                    ProtocolType = "SRM",
                    ModbusSrm = new() { CommandByteOffset = 0, StatusByteOffset = 60, AlarmByteOffset = 140 },
                    Srm = new() { ForkCount = 1, StationPoints = { ["P1"] = 2 } },
                },
            ],
        };

        ConfigLoadResult srmResult = ConfigLoader.Validate(modbusSrmConfig);
        Assert.True(srmResult.IsValid, string.Join("; ", srmResult.Errors));

        // 缺少 s7Conveyor / modbusSrm 应报配置错误。
        s7ConveyorConfig.Devices[0].S7Conveyor = null;
        Assert.False(ConfigLoader.Validate(s7ConveyorConfig).IsValid);

        modbusSrmConfig.Devices[0].ModbusSrm = null;
        Assert.False(ConfigLoader.Validate(modbusSrmConfig).IsValid);
    }
}
