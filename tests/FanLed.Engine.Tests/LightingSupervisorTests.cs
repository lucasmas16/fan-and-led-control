using FanLed.Control;
using FanLed.Domain;
using FanLed.Engine;
using Xunit;

namespace FanLed.Engine.Tests;

public class LightingSupervisorTests
{
    private sealed class FakeOutput : ILightOutput
    {
        public List<string> Calls { get; } = [];
        public bool FailNextColor { get; set; }
        public void TakeControl() => Calls.Add("take");
        public void SetColor(Rgb color)
        {
            if (FailNextColor) { FailNextColor = false; throw new IOException("USB desconectado"); }
            Calls.Add($"color {color.R},{color.G},{color.B}");
        }
        public void Release() => Calls.Add("release");
    }

    private static readonly LightingSettings Thermal = new() { Effect = LightingEffect.Thermal };
    private static LightingFrame Frame(byte r) => new(new Rgb(r, 0, 0), 50, "demanda", NoData: false);
    private static TimeSpan S(double s) => TimeSpan.FromSeconds(s);

    private static (LightingSupervisor sup, FakeOutput output, List<string> log) Create()
    {
        var output = new FakeOutput();
        var log = new List<string>();
        return (new LightingSupervisor(output, log.Add), output, log);
    }

    [Fact]
    public void Disabled_never_writes()
    {
        var (sup, output, _) = Create();
        sup.Step(S(0), enabled: false, Thermal, Frame(200));
        Assert.Empty(output.Calls);
        Assert.Equal(LightState.Board, sup.State);
    }

    [Fact]
    public void Takes_control_once_then_sends_color_every_cycle()
    {
        var (sup, output, _) = Create();
        sup.Step(S(0), true, Thermal, Frame(200));
        sup.Step(S(1), true, Thermal, Frame(210));
        Assert.Equal(["take", "color 200,0,0", "color 210,0,0"], output.Calls);
        Assert.Equal(LightState.Controlled, sup.State);
        Assert.Equal(new Rgb(210, 0, 0), sup.LastColor);
    }

    [Fact]
    public void Disabling_returns_lights_to_board()
    {
        var (sup, output, log) = Create();
        sup.Step(S(0), true, Thermal, Frame(200));
        sup.Step(S(1), false, Thermal, Frame(200));
        Assert.Equal("release", output.Calls[^1]);
        Assert.Equal(LightState.Board, sup.State);
        Assert.Contains(log, l => l.Contains("devolvidas à placa"));
    }

    [Theory]
    [InlineData(LightingEffect.Rainbow)]
    [InlineData(LightingEffect.Breathing)]
    public void Animated_effects_use_the_board_effect(LightingEffect effect)
    {
        var (sup, output, _) = Create();
        sup.Step(S(0), true, Thermal, Frame(200));
        sup.Step(S(1), true, new LightingSettings { Effect = effect }, Frame(200));
        Assert.Equal("release", output.Calls[^1]);
        Assert.Contains("efeito salvo na placa", sup.Message);
    }

    [Fact]
    public void Write_failure_releases_and_retries_after_delay()
    {
        var (sup, output, _) = Create();
        sup.Step(S(0), true, Thermal, Frame(200));
        output.FailNextColor = true;
        sup.Step(S(1), true, Thermal, Frame(200));
        Assert.Equal(LightState.Faulted, sup.State);
        Assert.Equal("release", output.Calls[^1]);

        int before = output.Calls.Count;
        sup.Step(S(10), true, Thermal, Frame(200));
        Assert.Equal(before, output.Calls.Count); // dentro da espera: nada

        sup.Step(S(1) + LightingSupervisor.RetryDelay, true, Thermal, Frame(220));
        Assert.Equal(["take", "color 220,0,0"], output.Calls.Skip(before));
        Assert.Equal(LightState.Controlled, sup.State);
    }

    [Fact]
    public void Release_is_idempotent_and_silent_when_board_owns_lights()
    {
        var (sup, output, _) = Create();
        sup.Release("suspensão");
        Assert.Empty(output.Calls);
        sup.Step(S(0), true, Thermal, Frame(200));
        sup.Release("suspensão");
        sup.Release("serviço encerrado");
        Assert.Single(output.Calls, "release");
    }

    [Fact]
    public void Missing_profile_keeps_board_effect()
    {
        var (sup, output, _) = Create();
        sup.Step(S(0), true, null, null);
        Assert.Empty(output.Calls);
        Assert.Contains("sem perfil", sup.Message);
    }
}
