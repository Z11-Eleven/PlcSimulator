using System.Text;
using System.Text.Json;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Import;

Console.OutputEncoding = Encoding.UTF8;

if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
{
    PrintUsage();
    return 0;
}

var options = new ImportOptions();
List<string> positional = [];

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--device-kind" when i + 1 < args.Length:
            options.DeviceKind = args[++i].ToLowerInvariant() switch
            {
                "conveyor" => ImportDeviceKind.Conveyor,
                "srm" => ImportDeviceKind.Srm,
                _ => throw new ArgumentException("--device-kind 只能为 conveyor 或 srm。"),
            };
            break;
        case "--conveyor-transport" when i + 1 < args.Length:
            options.ConveyorTransport = args[++i].Equals("S7", StringComparison.OrdinalIgnoreCase) ? "S7"
                : args[i].Equals("Modbus", StringComparison.OrdinalIgnoreCase) ? "Modbus"
                : throw new ArgumentException("--conveyor-transport 只能为 Modbus 或 S7。");
            break;
        case "--transport" when i + 1 < args.Length:
            string transport = args[++i];
            if (transport.Equals("S7", StringComparison.OrdinalIgnoreCase))
            {
                options.ConveyorTransport = "S7";
                options.SrmTransport = "S7";
            }
            else if (transport.Equals("Modbus", StringComparison.OrdinalIgnoreCase))
            {
                options.ConveyorTransport = "Modbus";
                options.SrmTransport = "Modbus";
            }
            else if (transport.Equals("Socket", StringComparison.OrdinalIgnoreCase))
            {
                options.SrmTransport = "Socket";
            }
            else
            {
                throw new ArgumentException("--transport 只能为 Socket、S7 或 Modbus。");
            }
            break;
        case "--loopback-ips": options.UseLoopbackIps = true; break;
        case "--enable-device-interaction": options.EnableDeviceInteraction = true; break;
        case "--loopback-start-ip" when i + 1 < args.Length:
            options.LoopbackStartIp = args[++i];
            break;
        case "--travel-delay" when i + 1 < args.Length: options.TravelDelayMs = int.Parse(args[++i]); break;
        case "--command-db" when i + 1 < args.Length:
            options.SrmCommandDbOverride = int.Parse(args[++i]);
            options.S7.Command.DbNumber = options.SrmCommandDbOverride.Value;
            break;
        case "--status-db" when i + 1 < args.Length:
            options.SrmStatusDbOverride = int.Parse(args[++i]);
            options.S7.Status.DbNumber = options.SrmStatusDbOverride.Value;
            break;
        case "--alarm-db" when i + 1 < args.Length: options.S7.Alarm.DbNumber = int.Parse(args[++i]); break;
        case "--read-db" when i + 1 < args.Length: options.S7Conveyor.ReadDbNumber = int.Parse(args[++i]); break;
        case "--write-db" when i + 1 < args.Length: options.S7Conveyor.WriteDbNumber = int.Parse(args[++i]); break;
        case "--status-length" when i + 1 < args.Length: options.S7.StatusLength = int.Parse(args[++i]); break;
        case "--alarm-length" when i + 1 < args.Length: options.S7.AlarmLength = int.Parse(args[++i]); break;
        case "--command-payload-offset" when i + 1 < args.Length: options.S7.CommandPayloadOffset = int.Parse(args[++i]); break;
        case "--srm-protocol" when i + 1 < args.Length: options.SrmProtocolType = args[++i]; break;
        case "--protocol-dir" when i + 1 < args.Length: options.ProtocolDirectory = args[++i]; break;
        case "--no-embed-protocol": options.EmbedCustomProtocol = false; break;
        case "--output" or "-o" when i + 1 < args.Length:
            options.OutputPath = args[++i];
            break;

        case "--ip" when i + 1 < args.Length:
            options.IpOverride = args[++i];
            break;

        case "--port" when i + 1 < args.Length:
            options.Port = int.Parse(args[++i]);
            options.S7.Port = options.Port;
            options.S7Conveyor.Port = options.Port;
            break;

        case "--protocol-type" when i + 1 < args.Length:
            options.ProtocolType = args[++i];
            break;

        case "--delay" when i + 1 < args.Length:
            options.ActionDelayMs = int.Parse(args[++i]);
            break;

        case "--jitter" when i + 1 < args.Length:
            options.JitterMs = int.Parse(args[++i]);
            break;

        case "--value-is-byte":
            options.ValueIsRegister = false;
            break;

        case "--value-is-register":
            options.ValueIsRegister = true;
            break;

        default:
            positional.Add(args[i]);
            break;
    }
}

if (positional.Count > 0)
{
    options.InputPath = positional[0];
}

if (string.IsNullOrWhiteSpace(options.InputPath))
{
    Console.Error.WriteLine("缺少输入文件。");
    Console.Error.WriteLine();
    PrintUsage();
    return 1;
}

if (!File.Exists(options.InputPath))
{
    Console.Error.WriteLine($"找不到输入文件：{Path.GetFullPath(options.InputPath)}");
    return 1;
}

options.OutputPath = string.IsNullOrWhiteSpace(options.OutputPath)
    ? "config/simulator.generated.json"
    : options.OutputPath;

try
{
    ImportTable table = ImportTable.Load(options.InputPath);
    Console.WriteLine($"已读取 {Path.GetFullPath(options.InputPath)}，{table.Rows.Count} 行。");

    SimulatorConfig config = ConfigBuilder.Build(table, options, out List<string> notes);
    ConfigLoadResult validation = ConfigLoader.Validate(config, options.ProtocolDirectory);
    if (!validation.IsValid)
    {
        throw new InvalidDataException(string.Join("；", validation.Errors));
    }

    string json = JsonSerializer.Serialize(config, ConfigLoader.SerializerOptions);

    // 不带 BOM：ConfigLoader 能读，但别的 JSON 工具对 BOM 支持不一。
    if (Path.GetFullPath(options.OutputPath).Equals(Path.GetFullPath(options.InputPath), StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidDataException("输出路径不能与输入文件相同。");
    }
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.OutputPath))!);
    File.WriteAllText(options.OutputPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

    foreach (string note in notes)
    {
        Console.WriteLine(note);
    }

    Console.WriteLine();
    Console.WriteLine($"已生成 {Path.GetFullPath(options.OutputPath)}");
    if (options.DeviceKind == ImportDeviceKind.Conveyor)
    {
        Console.WriteLine($"value/signaltype 单位：{(options.ConveyorTransport != "S7" && options.ValueIsRegister ? "寄存器（字节偏移 = value × 2）" : "字节")}");
    }

    foreach (DeviceConfig device in config.Devices)
    {
        if (device.Srm is not null)
        {
            Console.WriteLine($"  {device.Id}  {device.Ip}  {device.Protocol}  货叉 {device.Srm.ForkCount} 个  动作点 {device.Srm.StationPoints.Count} 个");
            continue;
        }
        int maxEnd = device.Stations.Count == 0
            ? 0
            : device.Stations.Max(static s => s.ByteOffset + s.LengthBytes);

        Console.WriteLine(
            $"  {device.Id}  IP {device.Ip}  站台 {device.Stations.Count} 个  "
            + $"块 [0, {device.Blocks[0].LengthBytes}) 字节（站台最大到 {maxEnd}）");
    }

    IReadOnlyList<UnbindableAddressInfo> unbindable = LocalNetworkChecker.FindUnbindableAddresses(config);
    if (unbindable.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine("[警告] " + LocalNetworkChecker.FormatUnbindableWarning(unbindable));
    }

    Console.WriteLine();
    Console.WriteLine("建议接着执行：");
    Console.WriteLine($"  dotnet run --project PlcSimulator.Cli -- check {options.OutputPath}");

    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"生成失败：{ex.Message}");
    return 1;
}

static void PrintUsage()
{
    Console.WriteLine("由输送机点位表或堆垛机设备表生成模拟器配置");
    Console.WriteLine();
    Console.WriteLine("用法：");
    Console.WriteLine("  import <输入.csv | 输入.xlsx> [选项]");
    Console.WriteLine();
    Console.WriteLine("选项：");
    Console.WriteLine("      --device-kind <conveyor|srm>  设备类型，默认 conveyor");
    Console.WriteLine("      --conveyor-transport <Modbus|S7>  输送机通讯方式，默认 Modbus");
    Console.WriteLine("      --transport <Socket|S7|Modbus>   通讯方式（堆垛机默认 Socket；输送机支持 Modbus/S7）");
    Console.WriteLine("      --srm-protocol <协议>            堆垛机对接协议，默认 SRM");
    Console.WriteLine("      --loopback-ips               每台堆垛机分配独立回环 IP");
    Console.WriteLine("      --loopback-start-ip <IP>     回环起始地址，默认 127.0.0.1，需配合 --loopback-ips");
    Console.WriteLine("      --travel-delay <ms>          堆垛机行走延时，默认 1000");
    Console.WriteLine("      --command-db / --status-db / --alarm-db <编号>  堆垛机 S7 映射，默认 60/61/70");
    Console.WriteLine("      --read-db / --write-db <编号>                   输送机 S7 映射，默认 100");
    Console.WriteLine("      --status-length / --alarm-length <字节数>  默认 74/100");
    Console.WriteLine("      --command-payload-offset <0|2>  指令布局，默认 2（26 字节）");
    Console.WriteLine("      --protocol-dir <目录>        外部协议库搜索目录");
    Console.WriteLine("      --no-embed-protocol          不把自定义协议内嵌进生成配置");
    Console.WriteLine("  -o, --output <路径>      输出配置路径，默认 config/simulator.generated.json");
    Console.WriteLine("      --ip <IP>            覆盖设备 IP（默认用数据库 userid 字段）");
    Console.WriteLine("      --port <端口>        设备端口，默认 502");
    Console.WriteLine("      --protocol-type <协议>  对接协议（决定各字段的字节偏移），默认 NTI");
    Console.WriteLine("      --delay <ms>         模拟动作延时，默认 3000");
    Console.WriteLine("      --jitter <ms>        动作抖动，默认 200");
    Console.WriteLine("      --enable-device-interaction  堆垛机启用站台交接（默认关闭）");
    Console.WriteLine("      --value-is-byte      把 value/signaltype 当字节解释");
    Console.WriteLine("      --value-is-register  把 value/signaltype 当寄存器解释（默认）");
    Console.WriteLine();
    Console.WriteLine("输入格式：");
    Console.WriteLine("  数据库表 wcs_opcitem 的导出：.xlsx 工作簿或 CSV（逗号分隔）都可以，读第一个工作表。");
    Console.WriteLine("  至少需要 stationno、userid、value、signaltype 四列。");
    Console.WriteLine("  S7 输送机还需 objects；objects/value/signaltype 按读、写、扫码、报警四组解析，地址单位为字节。");
    Console.WriteLine("  堆垛机使用 wcs_equipmentinfo 导出，至少需要 equipmentnum、RIPADDR、protocoltype、stationpoint。");
    Console.WriteLine("  Socket 同一设备需包含 rport=2000/4000/6000；原 S7 需有 wdbaddr/rdbaddr。");
}
