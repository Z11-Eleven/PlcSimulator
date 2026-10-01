using PlcSimulator.Core.ByteOrder;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Interactions;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Devices.Stations;

namespace PlcSimulator.Devices.Tests;

public class DeviceHandoffTests
{
    [Theory]
    [InlineData("NTI")]
    [InlineData("CATL")]
    public void Put_CompletionMarker_PreservesFieldsAndWaitsForWcs(string protocol)
    {
        IProtocolTemplate template = protocol == "NTI" ? NtiProtocol.Instance : CatlProtocol.Instance;
        var config = new DeviceConfig
        {
            Id = "CV", Blocks = [new() { BaseByteOffset = 0, LengthBytes = 128 }],
            Stations = [new() { StationNo = "1001", LengthBytes = 60 }],
        };
        var runtime = new DeviceRuntime(config, template, ByteOrderPolicy.Identity, ByteOrderPolicy.Identity);
        StationInitializer.Apply(runtime);
        var station = runtime.Stations[0];
        var machine = new ConveyorStationMachine(station);
        station.WriteOutgoingAscii("barcode", "PALLET");
        station.WriteOutgoingU16("to", 1001);
        if (protocol == "CATL") { station.WriteOutgoingU8("goodstype", 7); }
        else { station.WriteOutgoingU16("goodstype", 7); }
        var request = new DeviceHandoffRequest(Guid.NewGuid(), "SC", 1, "1001", HandoffOperation.Put);
        Assert.Equal(HandoffStatus.Completed, machine.TryHandoff(request).Status);
        for (int i = 0; i < 100; i++) { machine.Tick(TimeSpan.FromMilliseconds(50)); }
        Assert.Equal(StationState.Loaded, machine.State);
        Assert.Equal(1000, machine.Snapshot().TaskNum);
        Assert.Equal("PALLET", station.ReadOutgoingAscii("barcode"));
        Assert.Equal(1001, station.ReadOutgoingU16("to"));
        // 不覆写放货时已存在的目标；等待明确的新任务。
        var taskField = template.WriteFields.Single(f => f.Name == "tasknum");
        var targetField = template.WriteFields.Single(f => f.Name == "to");
        Assert.True(runtime.Space.TryWriteBytes(taskField.ByteOffset, new byte[] { 0x04, 0xD2 }));
        Assert.True(runtime.Space.TryWriteBytes(targetField.ByteOffset, new byte[] { 0x03, 0xEA }));
        machine.Tick(TimeSpan.FromMilliseconds(50));
        Assert.Equal(StationState.Executing, machine.State);
    }

    [Fact]
    public void Ticket_CancelledOrSupersededAttempt_DoesNotMutateStation()
    {
        var ticket = new HandoffTicket(new(Guid.NewGuid(), "SC", 1, "P", HandoffOperation.Pick));
        int count = 0;
        Assert.True(ticket.TrySchedule("old"));
        Assert.True(ticket.TrySchedule("new"));
        Assert.False(ticket.Apply("old", () => { count++; return HandoffResult.Done; }));
        ticket.Cancel();
        Assert.False(ticket.Apply("new", () => { count++; return HandoffResult.Done; }));
        Assert.Equal(0, count);
    }

    [Fact]
    public void Ticket_Committed_CancelDoesNotRollbackOrRepeat()
    {
        var ticket = new HandoffTicket(new(Guid.NewGuid(), "SC", 1, "P", HandoffOperation.Put));
        int count = 0;
        Assert.True(ticket.TrySchedule("run"));
        Assert.True(ticket.Apply("run", () => { count++; return HandoffResult.Done; }));
        ticket.Cancel();
        Assert.Equal(HandoffStatus.Completed, ticket.Result.Status);
        Assert.False(ticket.TrySchedule("run"));
        Assert.False(ticket.Apply("run", () => { count++; return HandoffResult.Done; }));
        Assert.Equal(1, count);
    }
}
