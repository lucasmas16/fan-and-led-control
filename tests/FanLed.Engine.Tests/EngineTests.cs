using FanLed.Domain;

namespace FanLed.Engine.Tests;

public class EngineTests
{
    private static Dictionary<ThermalRole, double?> Temps(double? cpu, double? gpu, double? mos, double? ram1, double? ram2 = null, double? igpu = 40) => new()
    {
        [ThermalRole.Cpu] = cpu,
        [ThermalRole.Gpu] = gpu,
        [ThermalRole.VrmMos] = mos,
        [ThermalRole.Ram1] = ram1,
        [ThermalRole.Ram2] = ram2 ?? ram1,
        [ThermalRole.IGpu] = igpu,
    };

    private static ControlDecision Lateral(Dictionary<ThermalRole, double?> temps)
    {
        var engine = new ThermalEngine(DefaultProfiles.Balanced());
        return engine.Evaluate(ThermalSnapshot.FromValues(TimeSpan.Zero, temps)).Group("lateral")!;
    }

    [Theory]
    // Seção 8 — "maior demanda válida", antes dos pisos e filtros.
    [InlineData(77, 58, 52, 47, 76.0, "cpu")]
    [InlineData(50, 75, 60, 45, 85.0, "gpu")]
    [InlineData(50, 45, 85, 45, 86.6667, "vrm")]
    [InlineData(50, 45, 50, 65, 80.0, "ram")]
    public void Combines_by_maximum_and_reports_dominant(double cpu, double gpu, double mos, double ram, double expected, string dominant)
    {
        var d = Lateral(Temps(cpu, gpu, mos, ram));
        Assert.Equal(expected, d.Aggregated!.Value, 3);
        Assert.Equal(dominant, d.DominantCurveId);
        Assert.Equal(expected, d.Output!.Value, 3); // primeiro ciclo: sem rampa
    }

    [Fact]
    public void Never_averages_celsius_cold_cpu_hot_gpu()
    {
        var d = Lateral(Temps(35, 80, 40, 35));
        var gpuDemand = new FanCurve(DefaultProfiles.Balanced().FindCurve("gpu")!.Points).Evaluate(80);
        Assert.Equal(gpuDemand, d.Aggregated!.Value, 6);
        Assert.Equal("gpu", d.DominantCurveId);
    }

    [Fact]
    public void Ram_curve_uses_hottest_module()
    {
        var d = Lateral(Temps(40, 35, 40, ram1: 45, ram2: 65));
        Assert.Equal(80, d.Demands["ram"]!.Value, 6);
    }

    [Fact]
    public void Group_floor_is_applied()
    {
        var d = Lateral(Temps(30, 30, 30, 30));
        Assert.Equal(25, d.Aggregated!.Value, 6);
        Assert.Equal(25, d.Output!.Value, 6);
        var radiator = new ThermalEngine(DefaultProfiles.Balanced())
            .Evaluate(ThermalSnapshot.FromValues(TimeSpan.Zero, Temps(30, 30, 30, 30))).Group("radiador")!;
        Assert.Equal(30, radiator.Output!.Value, 6);
        Assert.Contains(radiator.ActiveLimits, l => l.Contains("piso"));
    }

    [Fact]
    public void Missing_critical_sensor_triggers_fallback_never_zero()
    {
        var d = Lateral(Temps(cpu: null, gpu: 40, mos: 40, ram1: 40));
        Assert.True(d.FallbackActive);
        Assert.Equal(100, d.Output!.Value, 6);
        Assert.Null(d.Demands["cpu"]);
    }

    [Fact]
    public void Missing_optional_sensor_is_excluded_not_zero()
    {
        var d = Lateral(Temps(cpu: 77, gpu: 40, mos: null, ram1: null, ram2: null));
        Assert.False(d.FallbackActive);
        Assert.Equal(76, d.Output!.Value, 3);
        Assert.Null(d.Demands["vrm"]);
        Assert.Null(d.Demands["ram"]);
    }

    [Fact]
    public void Critical_temperature_overrides_immediately_ignoring_ramps()
    {
        var profile = DefaultProfiles.Balanced();
        var engine = new ThermalEngine(profile);
        var t = TimeSpan.Zero;
        engine.Evaluate(ThermalSnapshot.FromValues(t, Temps(45, 40, 40, 40)));
        t += TimeSpan.FromSeconds(1);
        var d = engine.Evaluate(ThermalSnapshot.FromValues(t, Temps(92, 40, 40, 40))).Group("radiador")!;
        Assert.True(d.CriticalOverride);
        Assert.Equal(100, d.Output!.Value, 6);
    }

    [Fact]
    public void Critical_temperature_never_lowers_what_the_curve_already_asks()
    {
        var profile = DefaultProfiles.Balanced();
        profile.FindGroup("radiador")!.FallbackDemand = 60;
        var engine = new ThermalEngine(profile);
        var d = engine.Evaluate(ThermalSnapshot.FromValues(TimeSpan.Zero, Temps(95, 40, 40, 40))).Group("radiador")!;
        Assert.True(d.CriticalOverride);
        Assert.True(d.Output > 60, $"saída {d.Output}");
        Assert.Equal(d.Desired!.Value, d.Output!.Value, 6);
    }

    [Fact]
    public void Rise_rate_limits_increase_and_fall_waits_hold_time()
    {
        var engine = new ThermalEngine(DefaultProfiles.Balanced());
        var t = TimeSpan.Zero;
        ControlDecision Step(double cpu)
        {
            var r = engine.Evaluate(ThermalSnapshot.FromValues(t, Temps(cpu, 30, 30, 30))).Group("radiador")!;
            t += TimeSpan.FromSeconds(1);
            return r;
        }

        var first = Step(40);                // 30% (piso)
        Assert.Equal(30, first.Output!.Value, 6);

        // Salto de temperatura: filtro de 2 s e rampa de 20 p.p./s limitam a subida.
        var rising = Step(85);
        Assert.True(rising.Output <= 30 + 20 + 1e-9);

        for (int i = 0; i < 30; i++) Step(85);
        var high = Step(85);
        Assert.Equal(100, high.Output!.Value, 1);

        // Queda: espera 20 s antes de reduzir; depois desce no máximo 2 p.p./s.
        var dropped = Step(40);
        Assert.Equal(100, dropped.Output!.Value, 1);
        Assert.Contains(dropped.ActiveLimits, l => l.Contains("aguardando"));
        // Ciclo da queda + 18 ciclos = 19 s segurando; no 20º segundo a redução começa.
        for (int i = 0; i < 18; i++) Assert.Equal(100, Step(40).Output!.Value, 1);
        var a = Step(40).Output!.Value;
        var b = Step(40).Output!.Value;
        Assert.True(a - b <= 2 + 1e-9);
        Assert.True(b < 100);
    }

    [Fact]
    public void Hysteresis_holds_demand_for_small_drops()
    {
        var profile = DefaultProfiles.Balanced();
        profile.FindCurve("cpu")!.SmoothingSeconds = 0;
        var engine = new ThermalEngine(profile);
        var e1 = engine.Evaluate(ThermalSnapshot.FromValues(TimeSpan.Zero, Temps(70, 30, 30, 30))).Curve("cpu")!;
        var e2 = engine.Evaluate(ThermalSnapshot.FromValues(TimeSpan.FromSeconds(1), Temps(68, 30, 30, 30))).Curve("cpu")!;
        Assert.Equal(e1.Demand!.Value, e2.Demand!.Value, 6);    // queda de 2 °C < banda de 3 °C
        var e3 = engine.Evaluate(ThermalSnapshot.FromValues(TimeSpan.FromSeconds(2), Temps(60, 30, 30, 30))).Curve("cpu")!;
        Assert.Equal(63, e3.EffectiveInput!.Value, 6);           // acompanha com a banda
    }

    [Fact]
    public void Pump_group_is_monitor_only()
    {
        var d = new ThermalEngine(DefaultProfiles.Balanced())
            .Evaluate(ThermalSnapshot.FromValues(TimeSpan.Zero, Temps(60, 50, 50, 40))).Group("bomba")!;
        Assert.Equal(GroupMode.MonitorOnly, d.Mode);
        Assert.Null(d.Output);
    }

    [Fact]
    public void Cold_components_never_dilute_a_hot_one()
    {
        var d = new ThermalEngine(DefaultProfiles.Balanced()).Evaluate(ThermalSnapshot.FromValues(TimeSpan.Zero, Temps(77, 58, 52, 47))).Group("lateral")!;
        Assert.Equal(76, d.Aggregated!.Value, 3); // só a CPU quente: vale a demanda dela, sem média
    }

    [Fact]
    public void Unverified_inputs_are_rejected_when_profile_disallows_them()
    {
        var p = DefaultProfiles.Balanced();
        p.AllowUnverifiedInputs = false;
        var readings = new Dictionary<ThermalRole, RoleReading>
        {
            [ThermalRole.Cpu] = new(ThermalRole.Cpu, 60, SensorQuality.MappingUnverified, "x", TimeSpan.Zero, null),
        };
        var r = new ThermalEngine(p).Evaluate(new ThermalSnapshot(TimeSpan.Zero, DateTimeOffset.UtcNow, readings));
        Assert.Equal(CurveStatus.MissingCritical, r.Curve("cpu")!.Status);
    }

    [Fact]
    public void Simulation_is_deterministic()
    {
        var steps = SimulationRunner.Steady(Temps(77, 58, 52, 47), 60).ToList();
        var a = SimulationRunner.Run(DefaultProfiles.Balanced(), steps).Select(r => r.Group("lateral")!.Output).ToList();
        var b = SimulationRunner.Run(DefaultProfiles.Balanced(), steps).Select(r => r.Group("lateral")!.Output).ToList();
        Assert.Equal(a, b);
    }
}
