using FanLed.Domain;

namespace FanLed.Engine.Tests;

public class ValidatorTests
{
    [Fact]
    public void Default_profiles_are_valid()
    {
        foreach (var p in DefaultProfiles.All())
        {
            var r = ProfileValidator.Validate(p);
            Assert.True(r.IsValid, p.Name + ": " + r);
        }
    }

    [Fact]
    public void Pump_cannot_stop_or_have_zero_floor()
    {
        var p = DefaultProfiles.Balanced();
        var pump = p.FindGroup("bomba")!;
        pump.StopAllowed = true;
        pump.MinDemand = 0;
        var r = ProfileValidator.Validate(p);
        Assert.Contains(r.Errors, e => e.Contains("parada"));
        Assert.Contains(r.Errors, e => e.Contains("piso"));
    }

    [Fact]
    public void Group_referencing_unknown_curve_is_rejected()
    {
        var p = DefaultProfiles.Balanced();
        p.FindGroup("base")!.CurveIds.Add("inexistente");
        Assert.False(ProfileValidator.Validate(p).IsValid);
        Assert.Throws<ArgumentException>(() => new ThermalEngine(p));
    }
}

public class FilterTests
{
    [Fact]
    public void Exponential_filter_follows_alpha_formula()
    {
        var f = new ExponentialFilter();
        f.Update(40, TimeSpan.Zero, 2);
        var v = f.Update(80, TimeSpan.FromSeconds(1), 2);
        Assert.Equal(40 + (1 - Math.Exp(-0.5)) * 40, v, 9);
    }

    [Fact]
    public void Rate_limiter_force_resets_hold()
    {
        var r = new RateLimiter();
        r.Step(30, TimeSpan.Zero, 20, 2, 20, out _);
        r.Force(100, TimeSpan.FromSeconds(1));
        var v = r.Step(30, TimeSpan.FromSeconds(2), 20, 2, 20, out var holding);
        Assert.Equal(100, v);
        Assert.True(holding);
    }
}

public class RegistryTests
{
    private static readonly SensorDescriptor Cpu = new("/amdcpu/0/temperature/2", "/amdcpu/0", "lhm", "AMD Ryzen 5 9600X",
        "Core (Tctl/Tdie)", SensorKind.Temperature, "°C", TimeSpan.FromSeconds(1));

    [Fact]
    public void Stale_sample_is_marked_stale()
    {
        var reg = new SensorRegistry();
        reg.Register([Cpu]);
        reg.Ingest([new SensorSample(Cpu.SensorId, 60, DateTimeOffset.UtcNow, TimeSpan.Zero, SensorQuality.Valid, 1)]);
        var fresh = reg.Resolve(ThermalRole.Cpu, Cpu.SensorId, true, TimeSpan.FromSeconds(2));
        var stale = reg.Resolve(ThermalRole.Cpu, Cpu.SensorId, true, TimeSpan.FromSeconds(10));
        Assert.Equal(SensorQuality.Valid, fresh.Quality);
        Assert.Equal(SensorQuality.Stale, stale.Quality);
        Assert.False(stale.IsUsable(true));
    }

    [Fact]
    public void Null_value_is_not_zero()
    {
        var reg = new SensorRegistry();
        reg.Register([Cpu]);
        reg.Ingest([new SensorSample(Cpu.SensorId, null, DateTimeOffset.UtcNow, TimeSpan.Zero, SensorQuality.Unavailable, 1, "driver")]);
        var r = reg.Resolve(ThermalRole.Cpu, Cpu.SensorId, true, TimeSpan.Zero);
        Assert.Null(r.Value);
        Assert.Equal(SensorQuality.Unavailable, r.Quality);
    }

    [Fact]
    public void Unverified_binding_is_flagged()
    {
        var reg = new SensorRegistry();
        reg.Register([Cpu]);
        reg.Ingest([new SensorSample(Cpu.SensorId, 60, DateTimeOffset.UtcNow, TimeSpan.Zero, SensorQuality.Valid, 1)]);
        Assert.Equal(SensorQuality.MappingUnverified, reg.Resolve(ThermalRole.Cpu, Cpu.SensorId, false, TimeSpan.Zero).Quality);
    }

    [Fact]
    public void Suggester_maps_tctl_and_never_generic_temperature_to_vrm()
    {
        SensorDescriptor generic = new("/lpc/it8696e/0/temperature/4", "/lpc/it8696e/0", "lhm", "IT8696E", "Temperature #5",
            SensorKind.Temperature, "°C", TimeSpan.FromSeconds(1));
        var b = BindingSuggester.Suggest([Cpu, generic]);
        Assert.Contains(b, x => x.Role == ThermalRole.Cpu && x.SensorId == Cpu.SensorId && !x.Verified);
        Assert.DoesNotContain(b, x => x.Role == ThermalRole.VrmMos);
    }
}

public class MachineMapTests
{
    private static SensorDescriptor T(string id, string hw, string name, string? candidate = null) =>
        new(id, hw, "lhm", hw, name, SensorKind.Temperature, "°C", TimeSpan.FromSeconds(1), candidate);
    private static SensorDescriptor F(string id, string name, string? candidate = null) =>
        new(id, "/lpc/x/0", "lhm", "ITE", name, SensorKind.Fan, "RPM", TimeSpan.FromSeconds(1), candidate);

    [Fact]
    public void Ram_uses_one_dimm_sensor_per_module()
    {
        var b = BindingSuggester.Suggest([
            T("/memory/dimm/1/temperature/0", "/memory/dimm/1", "DIMM #1"),
            T("/memory/dimm/1/temperature/1", "/memory/dimm/1", "Temperature Sensor Resolution"),
            T("/memory/dimm/3/temperature/0", "/memory/dimm/3", "DIMM #3"),
        ]);
        Assert.Equal("/memory/dimm/1/temperature/0", b.Single(x => x.Role == ThermalRole.Ram1).SensorId);
        Assert.Equal("/memory/dimm/3/temperature/0", b.Single(x => x.Role == ThermalRole.Ram2).SensorId);
    }

    [Fact]
    public void Vrm_uses_board_candidate_name()
    {
        var b = BindingSuggester.Suggest([T("/lpc/it8696e/0/temperature/4", "/lpc/it8696e/0", "Temperature #5", "VRM MOS")]);
        Assert.Contains(b, x => x.Role == ThermalRole.VrmMos && !x.Verified);
    }

    [Fact]
    public void Pump_prefers_a15_rpm_range_over_name()
    {
        var values = new Dictionary<string, double?> { ["a"] = 1433, ["b"] = 0, ["c"] = 3184 };
        var b = BindingSuggester.Suggest([F("a", "Fan #1", "SYS_FAN5_PUMP"), F("b", "Fan #2", "SYS_FAN6_PUMP"), F("c", "Fan #5", "CPU_OPT")],
            latest: id => values[id]);
        Assert.Equal("c", b.Single(x => x.Role == ThermalRole.Pump).SensorId);
    }

    [Fact]
    public void Existing_bindings_are_preserved()
    {
        var existing = new[] { new SensorBinding { Role = ThermalRole.Ram1, SensorId = "/memory/dimm/3/temperature/0", Verified = true } };
        var b = BindingSuggester.Suggest([
            T("/memory/dimm/1/temperature/0", "/memory/dimm/1", "DIMM #1"),
            T("/memory/dimm/3/temperature/0", "/memory/dimm/3", "DIMM #3"),
        ], existing);
        Assert.True(b.Single(x => x.Role == ThermalRole.Ram1).Verified);
    }

    [Fact]
    public void Confirmed_binding_survives_session_without_that_sensor()
    {
        // Sem elevação o Super I/O não é enumerado: a bomba confirmada não pode virar sugestão nova "não confirmada".
        var existing = new[] { new SensorBinding { Role = ThermalRole.Pump, SensorId = "/lpc/it8696e/0/fan/4", Verified = true } };
        var b = BindingSuggester.Suggest([T("/memory/dimm/1/temperature/0", "/memory/dimm/1", "DIMM #1")], existing);
        var pump = b.Single(x => x.Role == ThermalRole.Pump);
        Assert.Equal("/lpc/it8696e/0/fan/4", pump.SensorId);
        Assert.True(pump.Verified);
    }
}

public class LightingTests
{
    [Fact]
    public void No_data_shows_neutral_color_not_cold()
    {
        var s = DefaultProfiles.DefaultLighting();
        var m = new ThermalColorMapper(s);
        Assert.Equal(ColorHex.Parse(s.NoDataColorHex), m.ColorAt(null));
    }

    [Fact]
    public void Low_and_high_demand_map_to_blue_and_red_family()
    {
        var s = DefaultProfiles.DefaultLighting();
        s.Brightness = 1;
        var m = new ThermalColorMapper(s);
        var low = m.ColorAt(0);
        var high = m.ColorAt(100);
        Assert.True(low.B > low.R);
        Assert.True(high.R > high.B);
    }

    [Fact]
    public void Profiles_with_retired_modes_still_open_in_the_equivalent_mode()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(DefaultProfiles.Balanced(), FanLed.Storage.Json.Options)
            .Replace("\"Effect\": \"Thermal\"", "\"Effect\": \"PerZone\", \"Zones\": [{ \"Id\": \"gpu\", \"SourceRole\": \"Gpu\" }]")
            .Replace("\"Mode\": \"CombinedDemand\"", "\"Mode\": \"NormalizedMargin\"")
            .Replace("\"MinDemand\"", "\"Aggregation\": \"WeightedAverage\", \"Weights\": { \"cpu\": 1 }, \"MinDemand\"");
        Assert.Contains("PerZone", json);
        Assert.Contains("NormalizedMargin", json);
        Assert.Contains("WeightedAverage", json);

        var p = System.Text.Json.JsonSerializer.Deserialize<Profile>(json, FanLed.Storage.Json.Options)!;
        Assert.Equal(LightingEffect.Thermal, p.Lighting.Effect);
        Assert.Equal(LightingMode.ComponentTemperature, p.Lighting.Mode);
        Assert.True(ProfileValidator.Validate(p).IsValid);
        Assert.Equal(DefaultProfiles.Balanced().Groups.Count, p.Groups.Count);
        Assert.DoesNotContain("PerZone", System.Text.Json.JsonSerializer.Serialize(p, FanLed.Storage.Json.Options));
    }

    [Theory]
    [InlineData("\"Inventado\"")]
    [InlineData("7")]
    public void Unknown_lighting_modes_are_still_refused(string value) =>
        Assert.Throws<System.Text.Json.JsonException>(() =>
            System.Text.Json.JsonSerializer.Deserialize<LightingSettings>($"{{ \"Mode\": {value} }}", FanLed.Storage.Json.Options));
}

public class QualificationPolicyTests
{
    [Theory]
    [InlineData("/lpc/it8696e/0/control/4")] // bomba CPU_OPT
    [InlineData("/lpc/it87952e/0/control/1")] // SYS_FAN6 vazio
    [InlineData("CPU_OPT")]
    [InlineData("/lpc/it8696e/0/control/9")]
    public void Pump_and_unknown_channels_are_refused(string id) =>
        Assert.Throws<InvalidOperationException>(() => QualificationPolicy.Resolve(id));

    [Fact]
    public void Resolves_by_header_and_keeps_tach_on_same_chip()
    {
        var c = QualificationPolicy.Resolve("SYS_FAN1");
        Assert.Equal("/lpc/it8696e/0/control/1", c.ControlId);
        Assert.Equal("/lpc/it8696e/0/fan/1", c.TachId);
        Assert.Equal("lateral", c.Group);
    }

    [Fact]
    public void Steps_below_channel_minimum_or_above_100_are_rejected()
    {
        var radiator = QualificationPolicy.Resolve("CPU_FAN");
        Assert.Throws<ArgumentException>(() => QualificationPolicy.ValidateSteps(radiator, [70, 35]));
        Assert.Throws<ArgumentException>(() => QualificationPolicy.ValidateSteps(radiator, [101]));
        Assert.Throws<ArgumentException>(() => QualificationPolicy.ValidateSteps(radiator, []));
        Assert.Equal([70, 40], QualificationPolicy.ValidateSteps(radiator, [70, 40]));
    }

    [Fact]
    public void Guard_aborts_on_hot_cpu_missing_data_and_sustained_stall()
    {
        var g = new QualificationGuard(QualificationPolicy.Resolve("SYS_FAN3"));
        Assert.Null(g.Check(60, 900, 50));
        Assert.NotNull(g.Check(85, 900, 50));
        Assert.NotNull(g.Check(null, 900, 50));
        Assert.NotNull(g.Check(60, null, 50));
        for (int i = 0; i < QualificationPolicy.StallSeconds - 1; i++) Assert.Null(g.Check(60, 0, 50));
        Assert.NotNull(g.Check(60, 0, 50));
    }
}
