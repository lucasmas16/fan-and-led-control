using FanLed.Control;
using FanLed.Domain;

namespace FanLed.Engine.Tests;

public class ControlSupervisorTests
{
    private const string Radiator = "/lpc/it8696e/0/control/0";
    private const string Lateral = "/lpc/it8696e/0/control/1";
    private const string Rear = "/lpc/it87952e/0/control/2";
    private const string Pump = "/lpc/it8696e/0/control/4";

    private static ControlConfig On(params string[] groups) => new() { Enabled = true, Groups = [.. groups] };

    private static EngineResult Engine(TimeSpan t, double radiador = 50, double lateral = 45, double traseira = 40,
        bool fallback = false, bool critical = false) =>
        new(t, DateTimeOffset.UtcNow, 1, [],
        [
            Decision("radiador", radiador, fallback, critical),
            Decision("lateral", lateral, false, false),
            Decision("traseira", traseira, false, false),
            Decision("base", 40, false, false),
        ]);

    private static ControlDecision Decision(string id, double output, bool fallback, bool critical) =>
        new(id, id, GroupMode.Simulated, new Dictionary<string, double?>(), "cpu", "CPU", output, output, output, fallback, critical, []);

    private static Dictionary<string, ChannelReading> Readings(params (string id, double? rpm, double? duty)[] r) =>
        r.ToDictionary(x => x.id, x => new ChannelReading(x.rpm, x.duty));

    [Fact]
    public void Nothing_is_written_while_control_is_disabled()
    {
        var s = new ControlSupervisor(new ControlConfig { Enabled = false, Groups = ["radiador", "lateral"] });
        Assert.Empty(s.Step(TimeSpan.FromSeconds(1), Engine(TimeSpan.FromSeconds(1)), 55, Readings()));
        Assert.All(s.Status, c => Assert.Equal(ChannelState.Firmware, c.State));
    }

    [Fact]
    public void Controls_only_enabled_qualified_groups_and_never_the_pump()
    {
        var s = new ControlSupervisor(On("radiador", "lateral", "bomba", "traseira"));
        var cmds = s.Step(TimeSpan.FromSeconds(1), Engine(TimeSpan.FromSeconds(1)), 55, Readings());
        Assert.Contains(cmds, c => c.ControlId == Radiator && c.Duty == 50);
        Assert.Contains(cmds, c => c.ControlId == Lateral && c.Duty == 45);
        Assert.DoesNotContain(cmds, c => c.ControlId == Pump);
        // Traseira tem o GCC como dono: sem confirmação de que ele cedeu, não é escrita.
        Assert.DoesNotContain(cmds, c => c.ControlId == Rear);
        Assert.Contains("GCC", s.Status.Single(c => c.ControlId == Rear).Reason);
    }

    [Fact]
    public void Tach_stuck_on_impossible_rpm_returns_channel_to_firmware()
    {
        var s = new ControlSupervisor(On("radiador"));
        IReadOnlyList<ChannelCommand> cmds = [];
        for (int i = 1; i <= ControlSupervisor.ImplausibleTachCycles; i++)
        {
            cmds = s.Step(TimeSpan.FromSeconds(i), Engine(TimeSpan.FromSeconds(i)), 55, Readings((Radiator, 9000, 50)));
            Assert.DoesNotContain(cmds, c => c.Duty is null); // artefato passageiro é tolerado
        }
        cmds = s.Step(TimeSpan.FromSeconds(40), Engine(TimeSpan.FromSeconds(40)), 55, Readings((Radiator, 9000, 50)));
        Assert.Contains(cmds, c => c.ControlId == Radiator && c.Duty is null);
        Assert.Equal(ChannelState.Faulted, s.Status.Single(c => c.ControlId == Radiator).State);
    }

    [Fact]
    public void External_owner_channel_is_controlled_after_user_confirms_release()
    {
        var cfg = On("traseira");
        cfg.ReleasedByExternalOwner.Add("SYS_FAN4");
        var s = new ControlSupervisor(cfg);
        Assert.Contains(s.Step(TimeSpan.FromSeconds(1), Engine(TimeSpan.FromSeconds(1)), 55, Readings()), c => c.ControlId == Rear && c.Duty == 40);
    }

    [Fact]
    public void Duty_is_clamped_to_channel_minimum_and_overridden_when_hot_or_in_fallback()
    {
        var s = new ControlSupervisor(On("radiador"));
        Assert.Equal(40, s.Step(TimeSpan.FromSeconds(1), Engine(TimeSpan.FromSeconds(1), radiador: 10), 55, Readings()).Single().Duty);
        Assert.Equal(100, s.Step(TimeSpan.FromSeconds(2), Engine(TimeSpan.FromSeconds(2), radiador: 10), 91, Readings((Radiator, 900, 40))).Single().Duty);
        var s2 = new ControlSupervisor(On("radiador"));
        Assert.Equal(100, s2.Step(TimeSpan.FromSeconds(1), Engine(TimeSpan.FromSeconds(1), fallback: true), 55, Readings()).Single().Duty);
    }

    [Fact]
    public void Small_changes_are_not_rewritten()
    {
        var s = new ControlSupervisor(On("radiador"));
        s.Step(TimeSpan.FromSeconds(1), Engine(TimeSpan.FromSeconds(1), radiador: 50), 55, Readings());
        Assert.Empty(s.Step(TimeSpan.FromSeconds(2), Engine(TimeSpan.FromSeconds(2), radiador: 50.4), 55, Readings((Radiator, 1300, 50))));
    }

    [Fact]
    public void Stale_engine_returns_channels_to_firmware()
    {
        var s = new ControlSupervisor(On("radiador"));
        var e = Engine(TimeSpan.FromSeconds(1));
        s.Step(TimeSpan.FromSeconds(1), e, 55, Readings());
        var cmds = s.Step(TimeSpan.FromSeconds(10), e, 55, Readings((Radiator, 1300, 50)));
        Assert.Null(cmds.Single().Duty);
        Assert.Equal(ChannelState.Firmware, s.Status.Single(c => c.ControlId == Radiator).State);
    }

    [Fact]
    public void Stalled_fan_is_released_and_latched_until_faults_are_reset()
    {
        var s = new ControlSupervisor(On("radiador"));
        s.Step(TimeSpan.FromSeconds(0), Engine(TimeSpan.Zero), 55, Readings());
        IReadOnlyList<ChannelCommand> cmds = [];
        for (int i = 1; i <= ControlSupervisor.StallCycles; i++)
            cmds = s.Step(TimeSpan.FromSeconds(i), Engine(TimeSpan.FromSeconds(i)), 55, Readings((Radiator, 0, 50)));
        Assert.Null(cmds.Single().Duty);
        Assert.Equal(ChannelState.Faulted, s.Status.Single(c => c.ControlId == Radiator).State);
        Assert.Empty(s.Step(TimeSpan.FromSeconds(9), Engine(TimeSpan.FromSeconds(9)), 55, Readings((Radiator, 1000, null))));
        s.ResetFaults();
        Assert.Single(s.Step(TimeSpan.FromSeconds(10), Engine(TimeSpan.FromSeconds(10)), 55, Readings((Radiator, 1000, null))));
    }

    [Fact]
    public void Implausible_tach_spike_is_ignored_not_treated_as_stall_or_value()
    {
        var s = new ControlSupervisor(On("lateral"));
        s.Step(TimeSpan.Zero, Engine(TimeSpan.Zero), 55, Readings());
        for (int i = 1; i <= 10; i++)
            Assert.Empty(s.Step(TimeSpan.FromSeconds(i), Engine(TimeSpan.FromSeconds(i)), 55, Readings((Lateral, i % 2 == 0 ? 5400 : 1200, 45))));
        Assert.Equal(ChannelState.Controlled, s.Status.Single(c => c.ControlId == Lateral).State);
    }

    [Fact]
    public void Readback_conflict_releases_the_channel()
    {
        var s = new ControlSupervisor(On("lateral"));
        s.Step(TimeSpan.Zero, Engine(TimeSpan.Zero), 55, Readings());
        IReadOnlyList<ChannelCommand> cmds = [];
        for (int i = 1; i <= ControlSupervisor.ConflictCycles; i++)
            cmds = s.Step(TimeSpan.FromSeconds(i), Engine(TimeSpan.FromSeconds(i)), 55, Readings((Lateral, 1200, 80)));
        Assert.Null(cmds.Single().Duty);
        Assert.Contains("outro programa", s.Status.Single(c => c.ControlId == Lateral).Reason);
    }

    [Fact]
    public void Release_all_and_disabling_return_every_controlled_channel()
    {
        var s = new ControlSupervisor(On("radiador", "lateral"));
        s.Step(TimeSpan.Zero, Engine(TimeSpan.Zero), 55, Readings());
        Assert.Equal(2, s.ReleaseAll("encerramento").Count(c => c.Duty is null));
        s.Step(TimeSpan.FromSeconds(1), Engine(TimeSpan.FromSeconds(1)), 55, Readings());
        s.Reconfigure(new ControlConfig { Enabled = false });
        Assert.Equal(2, s.Step(TimeSpan.FromSeconds(2), Engine(TimeSpan.FromSeconds(2)), 55, Readings((Radiator, 1300, 50), (Lateral, 1200, 45))).Count(c => c.Duty is null));
    }
}
