namespace PlcSimulator.Core.Events;

/// <summary>
/// 线程安全的有界环形事件缓冲。
/// 默认容量 5000，单调递增 <see cref="SimulatorEvent.Sequence"/>，支持增量拉取与快照读取。
/// </summary>
public sealed class RingBufferEventLog
{
    private readonly SimulatorEvent[] _buffer;
    private readonly Lock _sync = new();
    private int _next;
    private int _count;
    private long _lastSequence;

    public RingBufferEventLog(int capacity = 5000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _buffer = new SimulatorEvent[capacity];
    }

    public event EventHandler<SimulatorEvent>? EventAdded;

    public int Capacity => _buffer.Length;

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _count;
            }
        }
    }

    /// <summary>最近写入的事件序列号（单调递增，清空后不回退以避免增量游标失步）。</summary>
    public long LastSequence
    {
        get
        {
            lock (_sync)
            {
                return _lastSequence;
            }
        }
    }

    public SimulatorEvent Add(
        SimulatorEventCategory category,
        SimulatorEventLevel level,
        string? deviceId,
        string? stationNo,
        string summary,
        string? detail = null,
        DateTimeOffset? timestamp = null)
    {
        DateTimeOffset ts = timestamp ?? DateTimeOffset.Now;
        string normalizedDevice = deviceId ?? string.Empty;
        string normalizedStation = stationNo ?? string.Empty;
        string normalizedSummary = summary ?? string.Empty;
        string normalizedDetail = string.IsNullOrWhiteSpace(detail) ? normalizedSummary : detail;

        SimulatorEvent entry;
        lock (_sync)
        {
            long sequence = ++_lastSequence;
            entry = new SimulatorEvent(
                sequence,
                ts,
                category,
                level,
                normalizedDevice,
                normalizedStation,
                normalizedSummary,
                normalizedDetail);

            _buffer[_next] = entry;
            _next = (_next + 1) % _buffer.Length;
            if (_count < _buffer.Length)
            {
                _count++;
            }
        }

        EventAdded?.Invoke(this, entry);
        return entry;
    }

    /// <summary>
    /// 增量拉取 <paramref name="lastSequence"/> 之后的新事件，最多返回 <paramref name="maxItems"/> 条。
    /// 若旧事件已被环形覆盖，则从当前缓冲中最旧条目起连续读取。
    /// </summary>
    public SimulatorEvent[] TakeSince(long lastSequence, int maxItems, out long nextSequence)
    {
        if (maxItems <= 0)
        {
            nextSequence = lastSequence;
            return [];
        }

        lock (_sync)
        {
            if (_count == 0)
            {
                nextSequence = Math.Max(lastSequence, _lastSequence);
                return [];
            }

            long oldestSequence = _lastSequence - _count + 1;
            long firstTarget = Math.Max(lastSequence + 1, oldestSequence);
            if (firstTarget > _lastSequence)
            {
                nextSequence = _lastSequence;
                return [];
            }

            int take = (int)Math.Min(_lastSequence - firstTarget + 1, maxItems);
            int oldestIndex = (_next - _count + _buffer.Length) % _buffer.Length;
            int offsetFromOldest = (int)(firstTarget - oldestSequence);
            int startIndex = (oldestIndex + offsetFromOldest) % _buffer.Length;

            SimulatorEvent[] result = new SimulatorEvent[take];
            for (int i = 0; i < take; i++)
            {
                result[i] = _buffer[(startIndex + i) % _buffer.Length];
            }

            nextSequence = result[^1].Sequence;
            return result;
        }
    }

    /// <summary>按时间顺序（最旧在前）返回当前全部事件的只读快照。</summary>
    public SimulatorEvent[] Snapshot()
    {
        lock (_sync)
        {
            if (_count == 0)
            {
                return [];
            }

            int oldestIndex = (_next - _count + _buffer.Length) % _buffer.Length;
            SimulatorEvent[] result = new SimulatorEvent[_count];
            for (int i = 0; i < _count; i++)
            {
                result[i] = _buffer[(oldestIndex + i) % _buffer.Length];
            }

            return result;
        }
    }

    /// <summary>清空当前缓冲中的全部事件记录（保留序列号单调递增，确保增量拉取游标连续）。</summary>
    public void Clear()
    {
        lock (_sync)
        {
            Array.Clear(_buffer);
            _next = 0;
            _count = 0;
        }
    }
}
