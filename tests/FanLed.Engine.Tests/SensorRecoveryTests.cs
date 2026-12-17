using FanLed.Control;
using Xunit;

namespace FanLed.Engine.Tests;

public class SensorRecoveryTests
{
    private static TimeSpan S(double s) => TimeSpan.FromSeconds(s);

    [Fact]
    public void Healthy_data_never_reopens()
    {
        var r = new SensorRecovery();
        for (int t = 0; t < 600; t++) Assert.Equal(SensorRecoveryAction.None, r.Step(S(t), dataMissing: false));
    }

    [Fact]
    public void Waits_grace_before_first_reopen()
    {
        var r = new SensorRecovery();
        Assert.Equal(SensorRecoveryAction.None, r.Step(S(100), true));
        Assert.Equal(SensorRecoveryAction.None, r.Step(S(114), true));
        Assert.Equal(SensorRecoveryAction.Reopen, r.Step(S(115), true));
        Assert.Equal(1, r.Attempts);
    }

    [Fact]
    public void Short_glitch_inside_grace_is_ignored()
    {
        var r = new SensorRecovery();
        r.Step(S(0), true);
        Assert.Equal(SensorRecoveryAction.None, r.Step(S(10), false));
        Assert.Equal(SensorRecoveryAction.None, r.Step(S(20), true)); // novo prazo a partir daqui
        Assert.Equal(SensorRecoveryAction.Reopen, r.Step(S(35), true));
    }

    [Fact]
    public void Retries_with_growing_backoff_capped_at_five_minutes()
    {
        var r = new SensorRecovery();
        var reopens = new List<double>();
        for (int t = 0; t <= 1200; t++)
            if (r.Step(S(t), true) == SensorRecoveryAction.Reopen) reopens.Add(t);
        Assert.Equal([15, 75, 195, 495, 795, 1095], reopens);
    }

    [Fact]
    public void Reports_recovery_once_and_resets()
    {
        var r = new SensorRecovery();
        r.Step(S(0), true);
        r.Step(S(15), true);
        Assert.Equal(SensorRecoveryAction.Recovered, r.Step(S(20), false));
        Assert.Equal(0, r.Attempts);
        Assert.Equal(SensorRecoveryAction.None, r.Step(S(21), false));
        r.Step(S(30), true);
        Assert.Equal(SensorRecoveryAction.Reopen, r.Step(S(45), true)); // volta a usar a carência curta
    }
}
