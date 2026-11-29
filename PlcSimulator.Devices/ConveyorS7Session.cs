using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocol;

namespace PlcSimulator.Devices;

/// <summary>
/// 输送机设备的 S7comm DB 会话：将配置的读/写 DB 字节区间映射到输送机数据区。
/// </summary>
public sealed class ConveyorS7Session : IS7DeviceSession
{
    private readonly DeviceRuntime _device;
    private readonly S7ConveyorOptionsConfig _options;
    private readonly int _readSpanLength;
    private readonly int _writeSpanLength;
    private readonly Action<int, byte[]>? _onBytesWritten;

    public ConveyorS7Session(DeviceRuntime device, Action<int, byte[]>? onBytesWritten = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        _device = device;
        _options = device.Config.S7Conveyor
            ?? throw new InvalidDataException($"设备 {device.Config.Id} 是 S7 输送机，但缺少 s7Conveyor 配置。");
        _onBytesWritten = onBytesWritten;

        _readSpanLength = ComputeSpanLength(_device.Space);
        _writeSpanLength = ComputeSpanLength(_device.WriteSpace);
    }

    public string DeviceId => _device.Config.Id;

    public S7AccessResult ReadDb(ushort dbNumber, int byteOffset, Span<byte> destination)
    {
        if (destination.Length <= 0 || byteOffset < 0)
        {
            return S7AccessResult.InvalidAddress;
        }

        if (DeviceRuntime.IsSharedS7Region(_options))
        {
            if (dbNumber != _options.ReadDbNumber)
            {
                return S7AccessResult.ObjectNotFound;
            }

            int spaceOffset = byteOffset - _options.ReadDbByteOffset;
            if (spaceOffset < 0 || spaceOffset + destination.Length > _readSpanLength)
            {
                return S7AccessResult.InvalidAddress;
            }

            _device.Space.TryReadBytes(spaceOffset, destination);
            return S7AccessResult.Success;
        }

        if (dbNumber == _options.ReadDbNumber && MatchesRange(byteOffset, destination.Length, _options.ReadDbByteOffset, _readSpanLength))
        {
            _device.Space.TryReadBytes(byteOffset - _options.ReadDbByteOffset, destination);
            return S7AccessResult.Success;
        }

        if (dbNumber == _options.EffectiveWriteDbNumber && MatchesRange(byteOffset, destination.Length, _options.WriteDbByteOffset, _writeSpanLength))
        {
            _device.WriteSpace.TryReadBytes(byteOffset - _options.WriteDbByteOffset, destination);
            return S7AccessResult.Success;
        }

        bool knownDb = dbNumber == _options.ReadDbNumber || dbNumber == _options.EffectiveWriteDbNumber;
        return knownDb ? S7AccessResult.InvalidAddress : S7AccessResult.ObjectNotFound;
    }

    public S7AccessResult WriteDb(ushort dbNumber, int byteOffset, ReadOnlySpan<byte> source)
    {
        if (source.Length <= 0 || byteOffset < 0)
        {
            return S7AccessResult.InvalidAddress;
        }

        if (DeviceRuntime.IsSharedS7Region(_options))
        {
            if (dbNumber != _options.ReadDbNumber)
            {
                return S7AccessResult.ObjectNotFound;
            }

            int spaceOffset = byteOffset - _options.ReadDbByteOffset;
            if (spaceOffset < 0 || spaceOffset + source.Length > _readSpanLength)
            {
                return S7AccessResult.InvalidAddress;
            }

            if (!_device.Space.TryWriteBytes(spaceOffset, source))
            {
                return S7AccessResult.InvalidAddress;
            }

            _onBytesWritten?.Invoke(spaceOffset, source.ToArray());
            return S7AccessResult.Success;
        }

        if (dbNumber == _options.EffectiveWriteDbNumber && MatchesRange(byteOffset, source.Length, _options.WriteDbByteOffset, _writeSpanLength))
        {
            int writeOffset = byteOffset - _options.WriteDbByteOffset;
            if (!_device.WriteSpace.TryWriteBytes(writeOffset, source))
            {
                return S7AccessResult.InvalidAddress;
            }

            _onBytesWritten?.Invoke(writeOffset, source.ToArray());
            return S7AccessResult.Success;
        }

        if (dbNumber == _options.ReadDbNumber && MatchesRange(byteOffset, source.Length, _options.ReadDbByteOffset, _readSpanLength))
        {
            return S7AccessResult.AccessDenied;
        }

        bool knownDb = dbNumber == _options.ReadDbNumber || dbNumber == _options.EffectiveWriteDbNumber;
        return knownDb ? S7AccessResult.InvalidAddress : S7AccessResult.ObjectNotFound;
    }

    private static bool MatchesRange(int byteOffset, int length, int regionStart, int regionLength)
        => byteOffset >= regionStart && (byteOffset - regionStart) + length <= regionLength;

    private static int ComputeSpanLength(Core.Registers.DeviceRegisterSpace space)
    {
        int maxEnd = 0;
        foreach ((int _, int end) in space.ConfiguredByteRanges)
        {
            maxEnd = Math.Max(maxEnd, end);
        }

        return Math.Max(1, maxEnd);
    }
}
