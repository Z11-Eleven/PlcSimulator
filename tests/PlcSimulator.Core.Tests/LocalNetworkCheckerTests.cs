using System.Net;
using System.Net.Sockets;
using PlcSimulator.Core.Configuration;

namespace PlcSimulator.Core.Tests;

public class LocalNetworkCheckerTests
{
    [Fact]
    public void CanBindLocally_AllowsLoopbackAnyAndConfiguredLocalAddresses()
    {
        HashSet<IPAddress> locals = [IPAddress.Parse("192.168.1.50")];

        Assert.True(LocalNetworkChecker.CanBindLocally(IPAddress.Loopback, locals));
        Assert.True(LocalNetworkChecker.CanBindLocally(IPAddress.Parse("127.0.0.2"), locals));
        Assert.True(LocalNetworkChecker.CanBindLocally(IPAddress.Any, locals));
        Assert.True(LocalNetworkChecker.CanBindLocally(IPAddress.Parse("192.168.1.50"), locals));
        Assert.False(LocalNetworkChecker.CanBindLocally(IPAddress.Parse("192.22.11.4"), locals));
    }

    [Fact]
    public void FindUnbindableAddresses_ReportsNonLocalEnabledDevicesAndIgnoresDisabledOrLoopback()
    {
        HashSet<IPAddress> locals = [IPAddress.Parse("192.168.1.50")];
        var config = new SimulatorConfig
        {
            Devices =
            [
                new DeviceConfig { Id = "CV-1", Ip = "192.22.11.4", Enabled = true },
                new DeviceConfig { Id = "CV-2", Ip = "127.0.0.2", Enabled = true },
                new DeviceConfig { Id = "CV-3", Ip = "192.22.11.5", Enabled = false },
                new DeviceConfig { Id = "CV-4", Ip = "192.168.1.50", Enabled = true },
            ],
        };

        IReadOnlyList<UnbindableAddressInfo> unbindable = LocalNetworkChecker.FindUnbindableAddresses(config, locals);

        UnbindableAddressInfo item = Assert.Single(unbindable);
        Assert.Equal("192.22.11.4", item.Ip);
        Assert.Equal(["CV-1"], item.DeviceIds);

        string warning = LocalNetworkChecker.FormatUnbindableWarning(unbindable, locals);
        Assert.Contains("192.22.11.4", warning, StringComparison.Ordinal);
        Assert.Contains("本机网卡无法绑定", warning, StringComparison.Ordinal);
        Assert.Contains("192.168.1.50", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatBindError_ProducesActionableChineseMessages()
    {
        string notAvail = LocalNetworkChecker.FormatBindError(
            "S7",
            IPAddress.Parse("192.22.11.4"),
            102,
            new SocketException((int)SocketError.AddressNotAvailable));

        Assert.Contains("192.22.11.4:102", notAvail, StringComparison.Ordinal);
        Assert.Contains("不在本机网卡上", notAvail, StringComparison.Ordinal);

        string inUse = LocalNetworkChecker.FormatBindError(
            "Modbus",
            IPAddress.Loopback,
            502,
            new SocketException((int)SocketError.AddressAlreadyInUse));

        Assert.Contains("127.0.0.1:502", inUse, StringComparison.Ordinal);
        Assert.Contains("占用", inUse, StringComparison.Ordinal);
    }

    [Fact]
    public void ReplaceUnbindableWithLoopback_RewritesDevicesAndListenEndpointsAvoidingExistingLoopbacks()
    {
        HashSet<IPAddress> locals = [IPAddress.Parse("192.168.1.50")];
        var config = new SimulatorConfig
        {
            Server = new ServerConfig
            {
                Listen =
                [
                    new ListenEndpointConfig { Ip = "127.0.0.1", Port = 502, Enabled = true },
                    new ListenEndpointConfig { Ip = "192.22.11.4", Port = 502, Enabled = true },
                    new ListenEndpointConfig { Ip = "192.22.11.5", Port = 502, Enabled = true },
                ],
            },
            Devices =
            [
                new DeviceConfig { Id = "CV-0", Ip = "127.0.0.1", Enabled = true },
                new DeviceConfig { Id = "CV-1", Ip = "192.22.11.4", Enabled = true },
                new DeviceConfig { Id = "CV-2", Ip = "192.22.11.5", Enabled = true },
                new DeviceConfig { Id = "CV-3", Ip = "192.168.1.50", Enabled = true },
            ],
        };

        IReadOnlyList<LoopbackRewriteInfo> rewrites = LocalNetworkChecker.ReplaceUnbindableWithLoopback(config, "127.0.0.1", locals);

        Assert.Equal(2, rewrites.Count);
        Assert.Equal("192.22.11.4", rewrites[0].OriginalIp);
        Assert.Equal("127.0.0.2", rewrites[0].LoopbackIp);
        Assert.Equal("192.22.11.5", rewrites[1].OriginalIp);
        Assert.Equal("127.0.0.3", rewrites[1].LoopbackIp);

        Assert.Equal("127.0.0.1", config.Devices[0].Ip);
        Assert.Equal("127.0.0.2", config.Devices[1].Ip);
        Assert.Equal("127.0.0.3", config.Devices[2].Ip);
        Assert.Equal("192.168.1.50", config.Devices[3].Ip);
        Assert.Equal(new[] { "127.0.0.1", "127.0.0.2", "127.0.0.3" }, config.Server.Listen.Select(static l => l.Ip));
        Assert.Empty(LocalNetworkChecker.FindUnbindableAddresses(config, locals));
    }
}
