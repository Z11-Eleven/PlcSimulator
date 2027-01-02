namespace PlcSimulator.Import.Tests;

public class ConfigOutputPathsTests
{
    [Fact]
    public void DefaultConfigDirectory_UsesAppBaseDirectoryConfigSubfolder()
    {
        string expected = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "config"));

        Assert.Equal(expected, ConfigOutputPaths.DefaultConfigDirectory);
        Assert.True(Path.IsPathFullyQualified(ConfigOutputPaths.DefaultConfigDirectory));
    }

    [Fact]
    public void GetDefaultOutputPath_ReturnsExpectedFileNamesUnderAppBaseDirectoryConfig()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "plc-sim-app-base");
        string expectedConfigDir = Path.GetFullPath(Path.Combine(baseDir, "config"));

        Assert.Equal(
            Path.Combine(expectedConfigDir, "simulator.generated.json"),
            ConfigOutputPaths.GetDefaultOutputPath(isSrm: false, transport: "Modbus", appBaseDirectory: baseDir));
        Assert.Equal(
            Path.Combine(expectedConfigDir, "simulator.srm.s7.generated.json"),
            ConfigOutputPaths.GetDefaultOutputPath(isSrm: true, transport: "S7", appBaseDirectory: baseDir));
        Assert.Equal(
            Path.Combine(expectedConfigDir, "simulator.srm.socket.generated.json"),
            ConfigOutputPaths.GetDefaultOutputPath(isSrm: true, transport: "Socket", appBaseDirectory: baseDir));
        Assert.Equal(
            Path.Combine(expectedConfigDir, "simulator.srm.generated.json"),
            ConfigOutputPaths.GetDefaultOutputPath(isSrm: true, transport: " ", appBaseDirectory: baseDir));
    }

    [Fact]
    public void GetDefaultOutputPathForSource_PlacesOutputInAppConfigDirectory()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "plc-sim-app-base");
        string source = Path.Combine(Path.GetTempPath(), "downloads", "wcs_opcitem_export.xlsx");

        string result = ConfigOutputPaths.GetDefaultOutputPathForSource(source, baseDir);

        Assert.Equal(
            Path.GetFullPath(Path.Combine(baseDir, "config", "wcs_opcitem_export.simulator.json")),
            result);
    }

    [Fact]
    public void ResolveOutputPath_HandlesEmptyRelativeAndAbsolutePaths()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "plc-sim-app-base");
        string absolute = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "custom-dir", "my.json"));

        Assert.Equal(
            Path.GetFullPath(Path.Combine(baseDir, "config", "simulator.generated.json")),
            ConfigOutputPaths.ResolveOutputPath("   ", isSrm: false, transport: null, appBaseDirectory: baseDir));
        Assert.Equal(
            Path.GetFullPath(Path.Combine(baseDir, "config", "custom.json")),
            ConfigOutputPaths.ResolveOutputPath(@"config\custom.json", isSrm: false, transport: null, appBaseDirectory: baseDir));
        Assert.Equal(
            absolute,
            ConfigOutputPaths.ResolveOutputPath(absolute, isSrm: false, transport: null, appBaseDirectory: baseDir));
    }

    [Fact]
    public void SqlOutputPath_FollowsDefaultGeneratedJsonIntoAppConfigDirectory()
    {
        string jsonPath = ConfigOutputPaths.GetDefaultOutputPath(isSrm: false);
        string sqlPath = PlcIpUpdateSqlGenerator.GetDefaultSqlOutputPath(jsonPath);

        Assert.Equal(ConfigOutputPaths.DefaultConfigDirectory, Path.GetDirectoryName(jsonPath));
        Assert.Equal(ConfigOutputPaths.DefaultConfigDirectory, Path.GetDirectoryName(sqlPath));
        Assert.Equal("simulator.generated.update-plc-ip.sql", Path.GetFileName(sqlPath));
    }

    [Fact]
    public void ShouldReuseSavedOutputPath_RejectsRelativeAndMissingDirectories()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"plc-sim-reuse-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.False(ConfigOutputPaths.ShouldReuseSavedOutputPath(null));
            Assert.False(ConfigOutputPaths.ShouldReuseSavedOutputPath("   "));
            Assert.False(ConfigOutputPaths.ShouldReuseSavedOutputPath(@"config\simulator.generated.json"));
            Assert.False(ConfigOutputPaths.ShouldReuseSavedOutputPath(@"\config\simulator.generated.json"));
            Assert.False(ConfigOutputPaths.ShouldReuseSavedOutputPath(Path.Combine(tempDir, "missing", "a.json")));
            Assert.True(ConfigOutputPaths.ShouldReuseSavedOutputPath(Path.Combine(tempDir, "a.json")));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
