namespace PlcSimulator.Core.Configuration;

public sealed class ConveyorS7StationConfig
{
    public S7DbRegionConfig Read { get; set; } = new();
    public S7DbRegionConfig Write { get; set; } = new();
    public int WriteLength { get; set; } = 30;
    public S7DbRegionConfig? Alarm { get; set; }
    public int AlarmLength { get; set; }
}
