using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Hosting;
using PlcSimulator.Hosting.ControlApi;

namespace PlcSimulator.Integration.Tests;

public class LocalControlApiServerTests
{
    private static SimulatorHost CreateTestHost()
    {
        var config = new SimulatorConfig
        {
            Server = new ServerConfig
            {
                Listen = [new ListenEndpointConfig { Ip = "127.0.0.1", Port = 0, Enabled = true }],
            },
            FaultInjection = new FaultInjectionConfig
            {
                Enabled = false,
                Rules =
                [
                    new FaultRuleConfig
                    {
                        Name = "drop-once",
                        Enabled = true,
                        Effect = "SilentDrop",
                    },
                ],
            },
            Devices =
            [
                new DeviceConfig
                {
                    Id = "CV-API",
                    Name = "API测试线",
                    Ip = "127.0.0.1",
                    Port = 0,
                    Protocol = "Modbus",
                    ProtocolType = "NTI",
                    Blocks = [new RegisterBlockConfig { BaseByteOffset = 0, LengthBytes = 64 }],
                    Stations =
                    [
                        new StationConfig { StationNo = "1001", Name = "1001", ByteOffset = 0, LengthBytes = 30 },
                        new StationConfig { StationNo = "1002", Name = "1002", ByteOffset = 30, LengthBytes = 30 },
                    ],
                },
            ],
        };

        return SimulatorHost.Create(config);
    }

    [Fact]
    public async Task ControlApi_DisabledByDefault_DoesNotStartWithoutForceFlag()
    {
        await using SimulatorHost host = CreateTestHost();
        var options = new ControlApiOptions();
        Assert.False(options.Enabled);

        await using var server = new LocalControlApiServer(host, "demo", options);
        await server.StartAsync(portOverride: 0, forceStart: false);

        Assert.False(server.IsRunning);
        Assert.Equal(0, server.BoundPort);
    }

    [Fact]
    public async Task ControlApi_LoopbackEndpoints_WorkEndToEndAndHandleErrors()
    {
        await using SimulatorHost host = CreateTestHost();
        await using var server = new LocalControlApiServer(host, "demo");
        await server.StartAsync(portOverride: 0, forceStart: true);

        Assert.True(server.IsRunning);
        Assert.StartsWith("http://127.0.0.1:", server.BaseUrl, StringComparison.Ordinal);

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };

        // 1. GET /health
        HttpResponseMessage healthResp = await http.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
        using (JsonDocument healthDoc = JsonDocument.Parse(await healthResp.Content.ReadAsStringAsync()))
        {
            Assert.True(healthDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(server.BoundPort, healthDoc.RootElement.GetProperty("boundPort").GetInt32());
        }

        // 2. POST /stations/1001/load
        using var loadContent = new StringContent(
            """{"barcode":"API-BC-01","goodsType":3,"taskCode":"808","toStationNo":"1002"}""",
            Encoding.UTF8,
            "application/json");
        HttpResponseMessage loadResp = await http.PostAsync("/stations/1001/load", loadContent);
        Assert.Equal(HttpStatusCode.OK, loadResp.StatusCode);
        using (JsonDocument loadDoc = JsonDocument.Parse(await loadResp.Content.ReadAsStringAsync()))
        {
            Assert.True(loadDoc.RootElement.GetProperty("loaded").GetBoolean());
            Assert.Equal("API-BC-01", loadDoc.RootElement.GetProperty("barcode").GetString());
        }

        // 3. POST /stations/1002/manual
        using var manualContent = new StringContent("""{"manual":true}""", Encoding.UTF8, "application/json");
        HttpResponseMessage manualResp = await http.PostAsync("/stations/1002/manual", manualContent);
        Assert.Equal(HttpStatusCode.OK, manualResp.StatusCode);
        Assert.True(host.Engine.Find("1002")!.IsManual);

        // 4. POST /faults/toggle（翻转总开关 + 关闭指定规则）
        HttpResponseMessage toggleGlobal = await http.PostAsync("/faults/toggle", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, toggleGlobal.StatusCode);
        Assert.True(host.FaultInjector.GlobalEnabled);

        HttpResponseMessage toggleRule = await http.PostAsync(
            "/faults/toggle",
            new StringContent("""{"ruleName":"drop-once","enabled":false}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, toggleRule.StatusCode);
        Assert.False(host.FaultInjector.Rules[0].RuntimeEnabled);

        // 5. GET /snapshots 校验同步状态
        HttpResponseMessage snapResp = await http.GetAsync("/snapshots");
        Assert.Equal(HttpStatusCode.OK, snapResp.StatusCode);
        string snapJson = await snapResp.Content.ReadAsStringAsync();
        Assert.Contains("API-BC-01", snapJson, StringComparison.Ordinal);
        Assert.Contains("\"globalEnabled\":true", snapJson, StringComparison.Ordinal);

        // 6. 错误路径：404 未知站台、400 非法 JSON、405 错误方法、404 未知路径
        HttpResponseMessage notFoundStation = await http.PostAsync("/stations/9999/load", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NotFound, notFoundStation.StatusCode);

        HttpResponseMessage badJson = await http.PostAsync("/stations/1001/manual", new StringContent("{not-json", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, badJson.StatusCode);

        HttpResponseMessage badMethod = await http.GetAsync("/faults/toggle");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, badMethod.StatusCode);

        HttpResponseMessage unknownPath = await http.GetAsync("/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, unknownPath.StatusCode);

        // 7. 伪造非回环 Host 头返回 403 Forbidden
        using (var rawClient = new TcpClient())
        {
            await rawClient.ConnectAsync(IPAddress.Loopback, server.BoundPort);
            using NetworkStream ns = rawClient.GetStream();
            byte[] rawReq = Encoding.ASCII.GetBytes("GET /health HTTP/1.1\r\nHost: evil.example.com\r\nConnection: close\r\n\r\n");
            await ns.WriteAsync(rawReq);
            byte[] respBuf = new byte[512];
            int n = await ns.ReadAsync(respBuf);
            string respText = Encoding.ASCII.GetString(respBuf, 0, n);
            Assert.Contains("403 Forbidden", respText, StringComparison.Ordinal);
        }

        // 8. StopAsync 优雅停机释放端口
        await server.StopAsync();
        Assert.False(server.IsRunning);
        Assert.Equal(0, server.BoundPort);
    }

    [Fact]
    public async Task ControlApi_HostHeaderValidation_RejectsIpv6PrefixBypassAndEmptyOrMissingHost()
    {
        // NEW-B-01：严格校验 Host 头，杜绝 [::1].evil.com 前缀绕过、畸形端口与空/缺失 Host 放行
        await using SimulatorHost host = CreateTestHost();
        await using var server = new LocalControlApiServer(host, "demo");
        await server.StartAsync(portOverride: 0, forceStart: true);

        static async Task<string> SendRawRequestAsync(int port, string rawHttp)
        {
            using var rawClient = new TcpClient();
            await rawClient.ConnectAsync(IPAddress.Loopback, port);
            using NetworkStream ns = rawClient.GetStream();
            byte[] rawReq = Encoding.ASCII.GetBytes(rawHttp);
            await ns.WriteAsync(rawReq);
            byte[] respBuf = new byte[1024];
            int n = await ns.ReadAsync(respBuf);
            return Encoding.ASCII.GetString(respBuf, 0, n);
        }

        string[] rejectedHosts =
        [
            "[::1].evil.com:18080",
            "[::1].evil.com",
            "[::1]:",
            "[::1]:0",
            "[::1]:65536",
            "[::1]:abc",
            "[::1]:80:80",
            "127.0.0.1.evil.com:18080",
            "localhost.evil.com:18080",
            "localhost:0",
            "localhost:99999",
            "127.0.0.1:abc",
            "::1",
            "",
            "   ",
        ];

        foreach (string badHost in rejectedHosts)
        {
            string resp = await SendRawRequestAsync(
                server.BoundPort,
                $"GET /health HTTP/1.1\r\nHost: {badHost}\r\nConnection: close\r\n\r\n");
            Assert.Contains("403 Forbidden", resp, StringComparison.Ordinal);
        }

        // 完全缺失 Host 头同样返回 403 Forbidden
        string missingHostResp = await SendRawRequestAsync(
            server.BoundPort,
            "GET /health HTTP/1.1\r\nConnection: close\r\n\r\n");
        Assert.Contains("403 Forbidden", missingHostResp, StringComparison.Ordinal);

        // 合法回环 Host（含精确 IPv6 [::1] 及有效端口）均返回 200 OK
        string[] allowedHosts =
        [
            "[::1]",
            $"[::1]:{server.BoundPort}",
            "127.0.0.1",
            $"127.0.0.1:{server.BoundPort}",
            "localhost",
            $"LOCALHOST:{server.BoundPort}",
        ];

        foreach (string goodHost in allowedHosts)
        {
            string resp = await SendRawRequestAsync(
                server.BoundPort,
                $"GET /health HTTP/1.1\r\nHost: {goodHost}\r\nConnection: close\r\n\r\n");
            Assert.Contains("200 OK", resp, StringComparison.Ordinal);
        }
    }
}
