using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PlcSimulator.Core.Configuration;

public sealed record UnbindableAddressInfo(string Ip, IReadOnlyList<string> DeviceIds);

public sealed record LoopbackRewriteInfo(string OriginalIp, string LoopbackIp, IReadOnlyList<string> DeviceIds);

/// <summary>
/// 检查配置中的监听 IP 是否可在本机网卡上绑定，并将底层 Socket 绑定错误转换成可读的中文提示。
/// </summary>
public static class LocalNetworkChecker
{
    public static IReadOnlySet<IPAddress> GetLocalUnicastAddresses()
    {
        HashSet<IPAddress> result = [];
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    result.Add(NormalizeAddress(unicast.Address));
                }
            }
        }
        catch (NetworkInformationException)
        {
            // 无法枚举网卡时不阻断后续流程，至少保留回环和通配地址判断。
        }

        return result;
    }

    public static bool CanBindLocally(IPAddress address, IReadOnlySet<IPAddress>? localAddresses = null)
    {
        IPAddress normalized = NormalizeAddress(address);
        if (IPAddress.IsLoopback(normalized)
            || normalized.Equals(IPAddress.Any)
            || normalized.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        IReadOnlySet<IPAddress> locals = localAddresses ?? GetLocalUnicastAddresses();
        return locals.Contains(normalized);
    }

    public static IReadOnlyList<UnbindableAddressInfo> FindUnbindableAddresses(
        SimulatorConfig config,
        IReadOnlySet<IPAddress>? localAddresses = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        IReadOnlySet<IPAddress> locals = localAddresses ?? GetLocalUnicastAddresses();
        Dictionary<string, List<string>> unbindable = new(StringComparer.OrdinalIgnoreCase);

        void Check(string ipText, string owner)
        {
            if (string.IsNullOrWhiteSpace(ipText) || !IPAddress.TryParse(ipText.Trim(), out IPAddress? ip))
            {
                return;
            }

            if (CanBindLocally(ip, locals))
            {
                return;
            }

            string key = ip.ToString();
            if (!unbindable.TryGetValue(key, out List<string>? owners))
            {
                owners = [];
                unbindable[key] = owners;
            }

            if (!string.IsNullOrWhiteSpace(owner) && !owners.Contains(owner, StringComparer.OrdinalIgnoreCase))
            {
                owners.Add(owner);
            }
        }

        foreach (ListenEndpointConfig listen in config.Server.Listen.Where(static l => l.Enabled))
        {
            Check(listen.Ip, $"监听 {listen.Ip}:{listen.Port}");
        }

        foreach (DeviceConfig device in config.Devices.Where(static d => d.Enabled))
        {
            string label = string.IsNullOrWhiteSpace(device.Id) ? device.Ip : device.Id;
            Check(device.Ip, label);
        }

        return [.. unbindable.Select(static kv => new UnbindableAddressInfo(kv.Key, kv.Value))];
    }

    public static string FormatUnbindableWarning(
        IReadOnlyList<UnbindableAddressInfo> unbindable,
        IReadOnlySet<IPAddress>? localAddresses = null)
    {
        if (unbindable.Count == 0)
        {
            return string.Empty;
        }

        IReadOnlySet<IPAddress> locals = localAddresses ?? GetLocalUnicastAddresses();
        string[] localIpv4 =
        [
            .. locals
                .Where(static ip => ip.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(ip)
                    && !IsLinkLocalIpv4(ip))
                .Select(static ip => ip.ToString())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static s => s, StringComparer.Ordinal)
                .Take(4)
        ];

        string items = string.Join(
            "\n",
            unbindable.Select(static u => u.DeviceIds.Count > 0
                ? $"· {u.Ip}（{string.Join("、", u.DeviceIds)}）"
                : $"· {u.Ip}"));

        string localHint = localIpv4.Length > 0
            ? $"当前本机可用 IPv4：{string.Join("、", localIpv4)}，以及 127.0.0.1 / 127.0.0.2 … 回环地址。"
            : "可使用 127.0.0.1 / 127.0.0.2 … 回环地址。";

        return
            "以下监听地址与本机网卡无法绑定（启动服务会失败）：\n"
            + items + "\n\n"
            + "请将配置中的设备 IP 改成本机网卡支持的地址，或在本机网卡中添加上述 IP。\n"
            + localHint;
    }

    public static string FormatBindError(string protocolName, IPAddress address, int port, SocketException ex)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(ex);

        string endpoint = $"{address}:{port}";
        return ex.SocketErrorCode switch
        {
            SocketError.AddressNotAvailable =>
                $"无法监听 {endpoint}（{protocolName}）：该地址不在本机网卡上，无法绑定。"
                + "请将配置中的设备 IP 改成本机网卡支持的地址（如 127.0.0.1 / 127.0.0.2 等回环地址或本机已有 IP），"
                + $"或在本机网卡中添加 {address}。",
            SocketError.AddressAlreadyInUse =>
                $"无法监听 {endpoint}（{protocolName}）：该地址和端口已被其他程序占用。请关闭占用进程，或修改配置中的端口/回环 IP。",
            SocketError.AccessDenied =>
                $"无法监听 {endpoint}（{protocolName}）：权限不足，可能端口受系统限制或需要管理员权限。",
            _ => $"无法监听 {endpoint}（{protocolName}）：{ex.Message}",
        };
    }

    public static IReadOnlyList<LoopbackRewriteInfo> ReplaceUnbindableWithLoopback(
        SimulatorConfig config,
        string startLoopbackIp = "127.0.0.1",
        IReadOnlySet<IPAddress>? localAddresses = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        IReadOnlyList<UnbindableAddressInfo> unbindable = FindUnbindableAddresses(config, localAddresses);
        if (unbindable.Count == 0)
        {
            return [];
        }

        uint nextLoopback = ParseLoopbackStart(startLoopbackIp);

        HashSet<string> usedIps = new(StringComparer.OrdinalIgnoreCase);
        foreach (ListenEndpointConfig listen in config.Server.Listen.Where(static l => l.Enabled))
        {
            if (IPAddress.TryParse(listen.Ip?.Trim(), out IPAddress? ip))
            {
                usedIps.Add(NormalizeAddress(ip).ToString());
            }
        }

        foreach (DeviceConfig device in config.Devices.Where(static d => d.Enabled))
        {
            if (IPAddress.TryParse(device.Ip?.Trim(), out IPAddress? ip))
            {
                usedIps.Add(NormalizeAddress(ip).ToString());
            }
        }

        Dictionary<string, string> mapping = new(StringComparer.OrdinalIgnoreCase);
        List<LoopbackRewriteInfo> rewrites = [];

        foreach (UnbindableAddressInfo item in unbindable)
        {
            string allocated;
            while (true)
            {
                allocated = FormatLoopback(nextLoopback);
                if (nextLoopback >= 0x7FFFFFFEu)
                {
                    throw new InvalidOperationException("可用的 127.x.x.x 回环地址已耗尽。");
                }

                nextLoopback++;
                if (usedIps.Add(allocated))
                {
                    break;
                }
            }

            mapping[item.Ip] = allocated;
            rewrites.Add(new LoopbackRewriteInfo(item.Ip, allocated, item.DeviceIds));
        }

        foreach (ListenEndpointConfig listen in config.Server.Listen.Where(static l => l.Enabled))
        {
            if (IPAddress.TryParse(listen.Ip?.Trim(), out IPAddress? ip)
                && mapping.TryGetValue(NormalizeAddress(ip).ToString(), out string? replacement))
            {
                listen.Ip = replacement;
            }
        }

        foreach (DeviceConfig device in config.Devices.Where(static d => d.Enabled))
        {
            if (IPAddress.TryParse(device.Ip?.Trim(), out IPAddress? ip)
                && mapping.TryGetValue(NormalizeAddress(ip).ToString(), out string? replacement))
            {
                device.Ip = replacement;
            }
        }

        return rewrites;
    }

    private static IPAddress NormalizeAddress(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static uint ParseLoopbackStart(string value)
    {
        string[] parts = value.Trim().Split('.');
        if (parts.Length != 4
            || parts.Any(static p => !byte.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            || byte.Parse(parts[0], CultureInfo.InvariantCulture) != 127)
        {
            throw new InvalidOperationException("起始回环 IP 必须是 127.x.x.x 范围内的完整 IPv4 地址。");
        }

        return BinaryPrimitives.ReadUInt32BigEndian(
            parts.Select(static p => byte.Parse(p, CultureInfo.InvariantCulture)).ToArray());
    }

    private static string FormatLoopback(uint value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new IPAddress(bytes).ToString();
    }

    private static bool IsLinkLocalIpv4(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254;
    }
}
