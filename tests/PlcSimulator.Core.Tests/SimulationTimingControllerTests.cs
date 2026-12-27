using PlcSimulator.Core.Timing;

namespace PlcSimulator.Core.Tests;

public class SimulationTimingControllerTests
{
    [Theory]
    [InlineData(SimulationTimeScaleMode.Half, 25.0, 2000)]
    [InlineData(SimulationTimeScaleMode.Normal, 50.0, 1000)]
    [InlineData(SimulationTimeScaleMode.Double, 100.0, 500)]
    [InlineData(SimulationTimeScaleMode.Fast5x, 250.0, 200)]
    [InlineData(SimulationTimeScaleMode.Turbo, 1000.0, 50)]
    public void TimeScaleModes_ComputeEffectiveDeltaAndScaledDelay(
        SimulationTimeScaleMode mode,
        double expectedDeltaMs,
        int expectedScaled1000Ms)
    {
        var controller = new SimulationTimingController();
        controller.SetTimeScale(mode);

        TimeSpan delta = controller.ComputeEffectiveDelta(TimeSpan.FromMilliseconds(50));
        Assert.Equal(expectedDeltaMs, delta.TotalMilliseconds, precision: 3);
        Assert.Equal(expectedScaled1000Ms, controller.ScaleDelayMs(1000));
    }

    [Fact]
    public void ScaleDelayMs_ZeroRemainsZero_AndTurboEnforcesSafeMinimumFloor()
    {
        Assert.Equal(0, SimulationTimingController.ScaleDelayMs(0, SimulationTimeScaleMode.Turbo));
        Assert.Equal(0, SimulationTimingController.ScaleDelayMs(-10, SimulationTimeScaleMode.Normal));
        Assert.Equal(
            SimulationTimingController.MinTurboDelayMs,
            SimulationTimingController.ScaleDelayMs(20, SimulationTimeScaleMode.Turbo));
        Assert.Equal(
            SimulationTimingController.MinTurboDelayMs,
            SimulationTimingController.ScaleDelayMs(1, SimulationTimeScaleMode.Turbo));
    }

    [Fact]
    public void PauseAndSingleStep_OnlyAllowsSteppingWhilePaused()
    {
        var controller = new SimulationTimingController();

        Assert.False(controller.IsPaused);
        Assert.False(controller.RequestSingleStep());
        Assert.False(controller.TryConsumeStep());

        controller.SetPaused(true);
        Assert.True(controller.IsPaused);
        Assert.True(controller.RequestSingleStep(2));
        Assert.Equal(2, controller.Snapshot().PendingSteps);

        Assert.True(controller.TryConsumeStep());
        Assert.True(controller.TryConsumeStep());
        Assert.False(controller.TryConsumeStep());

        Assert.True(controller.RequestSingleStep(3));
        controller.SetPaused(false);
        Assert.Equal(0, controller.Snapshot().PendingSteps);
        Assert.False(controller.TryConsumeStep());
    }

    [Fact]
    public void DelayOverrides_NormalizesNegativesAndResetsToConfigDefaults()
    {
        var controller = new SimulationTimingController();

        Assert.Equal(3000, controller.ResolveActionDelayMs(3000));
        Assert.Equal(500, controller.ResolveTransferDelayMs(500));
        Assert.Equal(1000, controller.ResolveTravelDelayMs(1000));
        Assert.Equal(200, controller.ResolveJitterMs(200));

        controller.SetDelayOverrides(new SimulationDelayOverrides(
            ActionDelayMs: 400,
            TransferDelayMs: -50,
            TravelDelayMs: 250,
            JitterMs: 0));

        SimulationTimingSnapshot snap = controller.Snapshot();
        Assert.True(snap.DelayOverrides.HasAnyOverride);
        Assert.Equal(4, snap.DelayOverrides.ActiveOverrideCount);
        Assert.Equal(400, controller.ResolveActionDelayMs(3000));
        Assert.Equal(0, controller.ResolveTransferDelayMs(500));
        Assert.Equal(250, controller.ResolveTravelDelayMs(1000));
        Assert.Equal(0, controller.ResolveJitterMs(200));

        controller.ResetDelayOverrides();
        Assert.False(controller.DelayOverrides.HasAnyOverride);
        Assert.Equal(3000, controller.ResolveActionDelayMs(3000));
        Assert.Equal(200, controller.ResolveJitterMs(200));

        // NEW-A-04：未设置热调覆写时，静态配置极大值也统一钳位到 MaxDelayMs，防止整型溢出
        Assert.Equal(SimulationTimingController.MaxDelayMs, controller.ResolveActionDelayMs(int.MaxValue));
        Assert.Equal(SimulationTimingController.MaxDelayMs, controller.ResolveTransferDelayMs(int.MaxValue));
        Assert.Equal(SimulationTimingController.MaxDelayMs, controller.ResolveTravelDelayMs(int.MaxValue));
        Assert.Equal(SimulationTimingController.MaxDelayMs, controller.ResolveJitterMs(int.MaxValue));
    }
}
