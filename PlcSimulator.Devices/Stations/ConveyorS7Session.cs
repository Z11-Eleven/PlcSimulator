using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocol;

namespace PlcSimulator.Devices.Stations;

/// <summary>同一 PLC 的多个 DB 映射到现有输送线状态机数据区。</summary>
public sealed class ConveyorS7Session : IS7DeviceSession
{
    private sealed record Region(StationRuntime Station, S7DbRegionConfig Address, int Length, bool Writable, bool Alarm);
    private readonly Region[] _regions;
    private readonly Action<StationRuntime> _clear;

    public ConveyorS7Session(IEnumerable<DeviceRuntime> devices, Action<StationRuntime> clear)
    {
        var items = devices.ToArray();
        DeviceId = string.Join(",", items.Select(d => d.Config.Id));
        _clear = clear;
        _regions = items.SelectMany(d => d.PhysicalStations).SelectMany(s =>
        {
            var map = s.Config.S7!;
            var regions = new List<Region>
            {
                new(s, map.Write, map.WriteLength, true, false),
                new(s, map.Read, s.Config.LengthBytes, false, false),
            };
            if (map.Alarm is not null) { regions.Add(new(s, map.Alarm, map.AlarmLength, false, true)); }
            return regions;
        }).ToArray();
    }

    public string DeviceId { get; }

    public S7AccessResult ReadDb(ushort dbNumber, int byteOffset, Span<byte> destination)
    {
        var regions = _regions.Where(r => r.Address.DbNumber == dbNumber).ToArray();
        if (regions.Length == 0) { return S7AccessResult.ObjectNotFound; }
        if (byteOffset < 0 || (long)byteOffset + destination.Length > regions.Max(r => r.Address.ByteOffset + r.Length))
        { return S7AccessResult.InvalidAddress; }
        destination.Clear();
        foreach (var region in regions)
        {
            int start = Math.Max(byteOffset, region.Address.ByteOffset);
            int end = Math.Min(byteOffset + destination.Length, region.Address.ByteOffset + region.Length);
            if (end <= start || region.Alarm) { continue; }
            var space = region.Writable ? region.Station.Device.WriteSpace : region.Station.Device.Space;
            space.TryReadBytes(region.Station.ByteOffset + start - region.Address.ByteOffset,
                destination.Slice(start - byteOffset, end - start));
        }
        return S7AccessResult.Success;
    }

    public S7AccessResult WriteDb(ushort dbNumber, int byteOffset, ReadOnlySpan<byte> source)
    {
        var regions = _regions.Where(r => r.Address.DbNumber == dbNumber).ToArray();
        if (regions.Length == 0) { return S7AccessResult.ObjectNotFound; }
        if (byteOffset < 0 || (long)byteOffset + source.Length > regions.Max(r => r.Address.ByteOffset + r.Length))
        { return S7AccessResult.InvalidAddress; }
        int requestEnd = byteOffset + source.Length;
        var writes = regions.Where(r => r.Writable && r.Address.ByteOffset < requestEnd
            && byteOffset < r.Address.ByteOffset + r.Length).OrderBy(r => r.Address.ByteOffset).ToArray();
        int covered = byteOffset;
        foreach (var region in writes)
        {
            if (region.Address.ByteOffset > covered) { return S7AccessResult.AccessDenied; }
            covered = Math.Max(covered, region.Address.ByteOffset + region.Length);
        }
        if (covered < byteOffset + source.Length) { return S7AccessResult.AccessDenied; }
        foreach (var region in writes)
        {
            int start = Math.Max(byteOffset, region.Address.ByteOffset);
            int end = Math.Min(byteOffset + source.Length, region.Address.ByteOffset + region.Length);
            int offset = start - region.Address.ByteOffset;
            var station = region.Station;
            station.Device.WriteSpace.TryWriteBytes(station.ByteOffset + offset, source.Slice(start - byteOffset, end - start));
            station.PublishIncomingFields(offset, end - start);
            string? taskFieldName = station.Device.ProtocolDefinition.ConveyorSemantics?.TaskNumField;
            if (!string.IsNullOrWhiteSpace(taskFieldName)
                && station.Device.ProtocolDefinition.TryGetField("write", taskFieldName, out var task)
                && offset <= task.ByteOffset && offset + end - start >= task.MaxEndByteOffset
                && string.IsNullOrEmpty(station.ReadIncomingCode(taskFieldName)))
            {
                _clear(station);
            }
        }
        return S7AccessResult.Success;
    }
}
