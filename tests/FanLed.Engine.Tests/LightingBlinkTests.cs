using FanLed.Domain;
using FanLed.Engine;
using Xunit;

namespace FanLed.Engine.Tests;

/// <summary>Faixa de temperatura da paleta (30 °C azul → 80 °C vermelho) e alerta piscante (≥ 85 °C).</summary>
public class LightingBlinkTests
{
    private static LightingSettings Settings(double? blink = 85)
    {
        var s = DefaultProfiles.DefaultLighting();
        s.Mode = LightingMode.ComponentTemperature;
        s.SourceRole = ThermalRole.Cpu;
        s.Ranges[ThermalRole.Cpu] = new TemperatureRange(30, 80);
        s.Brightness = 1;
        s.TransitionSeconds = 0;
        s.BlinkAboveCelsius = blink;
        return s;
    }

    private static ThermalSnapshot Cpu(double t) =>
        ThermalSnapshot.FromValues(TimeSpan.Zero, new Dictionary<ThermalRole, double?> { [ThermalRole.Cpu] = t });

    private static Rgb First(LightingSettings s) => ColorHex.Parse(s.Stops[0].ColorHex);
    private static Rgb Last(LightingSettings s) => ColorHex.Parse(s.Stops[^1].ColorHex);

    [Theory]
    [InlineData(20, 0)]
    [InlineData(30, 0)]
    [InlineData(55, 50)]
    [InlineData(80, 100)]
    [InlineData(95, 100)]
    public void Range_maps_30_to_80_onto_the_palette(double t, double expected)
    {
        var s = Settings();
        var (pos, _) = new ThermalColorMapper(s).ResolvePosition(null, Cpu(t), true);
        Assert.Equal(expected, pos!.Value, 3);
    }

    [Fact]
    public void Below_start_is_blue_and_above_end_is_red()
    {
        var s = Settings();
        var m = new ThermalColorMapper(s);
        Assert.Equal(First(s), m.Frame(null, Cpu(25), TimeSpan.Zero).Color);
        Assert.Equal(Last(s), new ThermalColorMapper(s).Frame(null, Cpu(82), TimeSpan.Zero).Color);
    }

    [Fact]
    public void Blinks_lit_then_off_at_or_above_limit()
    {
        var s = Settings();
        var m = new ThermalColorMapper(s);
        var f1 = m.Frame(null, Cpu(85), TimeSpan.FromSeconds(1));
        var f2 = m.Frame(null, Cpu(86), TimeSpan.FromSeconds(2));
        var f3 = m.Frame(null, Cpu(86), TimeSpan.FromSeconds(3));
        Assert.True(f1.Blink);
        Assert.Equal(Last(s), f1.Color);
        Assert.Equal(new Rgb(0, 0, 0), f2.Color);
        Assert.Equal(Last(s), f3.Color);
        Assert.Contains("piscando", f1.Source);
    }

    [Fact]
    public void Blink_stops_only_two_degrees_below_limit()
    {
        var s = Settings();
        var m = new ThermalColorMapper(s);
        Assert.False(m.Frame(null, Cpu(84.9), TimeSpan.FromSeconds(1)).Blink);
        Assert.True(m.Frame(null, Cpu(85), TimeSpan.FromSeconds(2)).Blink);
        Assert.True(m.Frame(null, Cpu(83.5), TimeSpan.FromSeconds(3)).Blink); // histerese
        var off = m.Frame(null, Cpu(82.9), TimeSpan.FromSeconds(4));
        Assert.False(off.Blink);
        Assert.Equal(Last(s), off.Color); // volta a ficar vermelho fixo
    }

    [Fact]
    public void Missing_reading_keeps_blinking_for_safety()
    {
        var s = Settings();
        var m = new ThermalColorMapper(s);
        Assert.True(m.Frame(null, Cpu(88), TimeSpan.FromSeconds(1)).Blink);
        Assert.True(m.Frame(null, null, TimeSpan.FromSeconds(2)).Blink);
    }

    [Fact]
    public void Disabled_blink_never_blinks()
    {
        var m = new ThermalColorMapper(Settings(blink: null));
        Assert.False(m.Frame(null, Cpu(99), TimeSpan.FromSeconds(1)).Blink);
        Assert.False(m.Frame(null, Cpu(99), TimeSpan.FromSeconds(2)).Blink);
    }

    [Fact]
    public void Validator_rejects_out_of_range_limit()
    {
        var p = DefaultProfiles.All()[0];
        p.Lighting.BlinkAboveCelsius = 20;
        Assert.Contains(ProfileValidator.Validate(p).Errors, e => e.Contains("piscante"));
        p.Lighting.BlinkAboveCelsius = 85;
        Assert.DoesNotContain(ProfileValidator.Validate(p).Errors, e => e.Contains("piscante"));
    }
}

public class LightingColorCorrectionTests
{
    [Fact]
    public void Saturation_one_keeps_palette_and_zero_turns_gray()
    {
        var s = DefaultProfiles.DefaultLighting();
        s.Brightness = 1;
        var c = new Rgb(0x43, 0xA0, 0x47);
        Assert.Equal(c, new ThermalColorMapper(s).Scale(c));
        s.Saturation = 0;
        var g = new ThermalColorMapper(s).Scale(c);
        Assert.True(Math.Abs(g.R - g.G) <= 1 && Math.Abs(g.G - g.B) <= 1);
    }

    [Fact]
    public void More_saturation_pushes_weak_channels_down()
    {
        var s = DefaultProfiles.DefaultLighting();
        s.Brightness = 1;
        s.Saturation = 1.5;
        var c = new ThermalColorMapper(s).Scale(new Rgb(0x43, 0xA0, 0x47));
        Assert.True(c.R < 0x43 && c.B < 0x47 && c.G >= 0xA0);
    }

    [Fact]
    public void Led_correction_darkens_weak_channels_and_keeps_extremes()
    {
        Assert.Equal(new Rgb(0x43, 0xA0, 0x47), ThermalColorMapper.LedCorrect(new Rgb(0x43, 0xA0, 0x47), 1));
        var c = ThermalColorMapper.LedCorrect(new Rgb(0x35, 0xFF, 0x00), 2.2);
        Assert.Equal(255, c.G);
        Assert.Equal(0, c.B);
        Assert.True(c.R < 10); // 0x35 ≈ 21 % → ≈ 3 %
    }

    [Fact]
    public void Supervisor_sends_corrected_color_but_reports_original()
    {
        var sent = new List<Rgb>();
        var output = new CaptureOutput(sent);
        var sup = new FanLed.Control.LightingSupervisor(output, _ => { });
        var settings = new LightingSettings { Effect = LightingEffect.Thermal, LedGamma = 2.2 };
        sup.Step(TimeSpan.Zero, true, settings, new LightingFrame(new Rgb(0x80, 0x80, 0x80), 50, "x", false));
        Assert.Equal(new Rgb(0x80, 0x80, 0x80), sup.LastColor);
        Assert.True(sent[0].R < 0x80);
    }

    private sealed class CaptureOutput(List<Rgb> sent) : FanLed.Control.ILightOutput
    {
        public void TakeControl() { }
        public void Reassert() { }
        public void SetColor(Rgb color) => sent.Add(color);
        public void Release() { }
    }
}
