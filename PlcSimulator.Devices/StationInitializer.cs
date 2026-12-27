using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;

namespace PlcSimulator.Devices;

/// <summary>
/// 把配置里的初值写进寄存器数据区，完全由协议定义的语义与字段映射驱动。
/// </summary>
public static class StationInitializer
{
    public static void Apply(DeviceRuntime device)
    {
        foreach (StationRuntime station in device.Stations)
        {
            Apply(device, station);
        }
    }

    public static void Apply(DeviceRuntime device, StationRuntime station)
    {
        InitialValuesConfig initial = station.Simulation.Initial;
        ConveyorSemanticsConfig sem = device.ProtocolDefinition.ConveyorSemantics ?? new ConveyorSemanticsConfig();

        // 先彻底清空 read 与 write 两侧任务字段，并在站台级 S7 下清零触发命令字（解决复位后残留重跑）。
        station.ClearTaskFields();
        if (station.Config.S7 is not null
            && device.Config.S7Conveyor is null
            && !ReferenceEquals(device.WriteSpace, device.Space))
        {
            station.WriteS7Command(0);
        }

        if (initial.TaskNum != 0)
        {
            station.TryWriteOutgoingCode(sem.TaskNumField, initial.TaskNum.ToString());
        }

        station.TryWriteOutgoingInt64(sem.GoodsTypeField, initial.GoodsType);

        if (initial.FromStation != 0)
        {
            station.TryWriteOutgoingCode(sem.FromField, initial.FromStation.ToString());
        }

        if (initial.ToStation != 0)
        {
            station.TryWriteOutgoingCode(sem.ToField, initial.ToStation.ToString());
        }

        station.TryWriteOutgoingText(sem.BarcodeField, initial.Barcode);
        station.TryWriteOutgoingInt64(sem.HandshakeField, initial.Heartbeat);

        station.WriteOutgoingFlag(sem.LoadedField, initial.Loaded);
        station.WriteOutgoingFlag(sem.AutoField, initial.Auto);
        station.WriteOutgoingFlag(sem.FaultField, initial.Fault);
    }

    /// <summary>解析该协议模板所使用的握手字段名（若未定义则返回 null）。</summary>
    public static string? ResolveHandshakeFieldName(IProtocolTemplate protocol)
    {
        if (protocol.TryGetReadField("heartbeat", out _))
        {
            return "heartbeat";
        }

        return protocol.TryGetReadField("ack", out _) ? "ack" : null;
    }

    /// <summary>解析协议定义所配置的握手字段名（需在 read 或 write 区存在）。</summary>
    public static string? ResolveHandshakeFieldName(ProtocolDefinition protocol)
    {
        ArgumentNullException.ThrowIfNull(protocol);

        string? configured = protocol.ConveyorSemantics?.HandshakeField;
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        if (protocol.TryGetField("read", configured, out _) || protocol.TryGetField("write", configured, out _))
        {
            return configured;
        }

        return null;
    }
}
