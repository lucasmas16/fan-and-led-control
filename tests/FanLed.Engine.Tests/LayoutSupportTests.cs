using FanLed.Domain;
using FanLed.Storage;

namespace FanLed.Engine.Tests;

public class ProfileDiffTests
{
    [Fact]
    public void Identical_profiles_have_no_differences()
    {
        Assert.Empty(ProfileDiff.Compare(DefaultProfiles.Balanced(), DefaultProfiles.Balanced()));
    }

    [Fact]
    public void Lists_point_floor_and_lighting_changes()
    {
        var a = DefaultProfiles.Balanced();
        var b = DefaultProfiles.Balanced();
        b.FindCurve("cpu")!.Points[2] = new CurvePoint(65, 55);
        b.FindGroup("base")!.MinDemand = 35;
        b.Lighting.Effect = LightingEffect.Breathing;
        var d = ProfileDiff.Compare(a, b);
        Assert.Contains(d, x => x.StartsWith("Curva CPU") && x.Contains("65→55"));
        Assert.Contains(d, x => x.Contains("Base") && x.Contains("piso 30 → 35"));
        Assert.Contains(d, x => x.Contains("efeito Thermal → Breathing"));
    }
}

public class HistoryReplayTests
{
    [Fact]
    public void Gaps_become_null_and_values_hold_within_max_age()
    {
        var t0 = DateTimeOffset.FromUnixTimeSeconds(1_000_000);
        var series = new Dictionary<ThermalRole, IReadOnlyList<HistoryPoint>>
        {
            [ThermalRole.Cpu] = [new(t0, 60), new(t0.AddSeconds(1), 61), new(t0.AddSeconds(20), 70)],
        };
        var steps = HistoryReplay.BuildSteps(series, t0, t0.AddSeconds(20));
        Assert.Equal(21, steps.Count);
        Assert.Equal(61, steps[3].Values[ThermalRole.Cpu]);    // 2 s depois: ainda válido
        Assert.Null(steps[10].Values[ThermalRole.Cpu]);        // 9 s sem amostra: lacuna, não zero
        Assert.Equal(70, steps[20].Values[ThermalRole.Cpu]);
    }

    [Fact]
    public void Replay_runs_through_engine()
    {
        var t0 = DateTimeOffset.FromUnixTimeSeconds(2_000_000);
        var cpu = Enumerable.Range(0, 30).Select(i => new HistoryPoint(t0.AddSeconds(i), 77.0)).ToList();
        var series = new Dictionary<ThermalRole, IReadOnlyList<HistoryPoint>>
        {
            [ThermalRole.Cpu] = cpu,
            [ThermalRole.Gpu] = cpu.Select(p => p with { Value = 58 }).ToList(),
            [ThermalRole.VrmMos] = cpu.Select(p => p with { Value = 52 }).ToList(),
            [ThermalRole.Ram1] = cpu.Select(p => p with { Value = 47 }).ToList(),
            [ThermalRole.Ram2] = cpu.Select(p => p with { Value = 47 }).ToList(),
        };
        var results = SimulationRunner.Run(DefaultProfiles.Balanced(), HistoryReplay.BuildSteps(series, t0, t0.AddSeconds(29)));
        Assert.Equal(76, results[^1].Group("radiador")!.Output!.Value, 1);
    }
}

public class LightingEffectTests
{
    private static EngineResult Alert()
    {
        var p = DefaultProfiles.Balanced();
        var snap = ThermalSnapshot.FromValues(TimeSpan.Zero, new Dictionary<ThermalRole, double?>
        {
            [ThermalRole.Cpu] = 95, [ThermalRole.Gpu] = 50, [ThermalRole.VrmMos] = 50, [ThermalRole.Ram1] = 40, [ThermalRole.Ram2] = 40,
        });
        return new ThermalEngine(p).Evaluate(snap);
    }

    [Fact]
    public void Critical_alert_overrides_aesthetics_when_enabled()
    {
        var s = DefaultProfiles.DefaultLighting();
        var engine = Alert();
        var frame = new ThermalColorMapper(s).Frame(engine, null, TimeSpan.Zero);
        Assert.True(frame.Alert);
        s.CriticalAlertPriority = false;
        Assert.False(new ThermalColorMapper(s).Frame(engine, null, TimeSpan.Zero).Alert);
    }

    [Fact]
    public void Per_zone_ram_uses_hottest_module()
    {
        var s = DefaultProfiles.DefaultLighting();
        s.Effect = LightingEffect.PerZone;
        var m = new ThermalColorMapper(s);
        var snap = ThermalSnapshot.FromValues(TimeSpan.Zero, new Dictionary<ThermalRole, double?>
        {
            [ThermalRole.Ram1] = 40, [ThermalRole.Ram2] = 63,
        });
        var zone = s.Zones.Single(z => z.Id == "memorias");
        var (_, src, noData) = m.ZoneColor(zone, null, snap, true);
        Assert.False(noData);
        Assert.Contains("80%", src); // (63-35)/35
    }

    [Fact]
    public void Static_and_breathing_never_report_no_data()
    {
        var s = DefaultProfiles.DefaultLighting();
        s.Effect = LightingEffect.Breathing;
        var f = new ThermalColorMapper(s).Frame(null, null, TimeSpan.Zero);
        Assert.False(f.NoData);
        Assert.True(LightingEffects.BreathingFactor(0) < 0.25);
        Assert.True(LightingEffects.BreathingFactor(LightingEffects.BreathingPeriod / 2) > 0.95);
    }

    [Fact]
    public void Color_names_are_readable()
    {
        Assert.Equal("vermelho", LightingEffects.Name(new Rgb(229, 57, 53)));
        Assert.Equal("azul", LightingEffects.Name(new Rgb(30, 136, 229)));
        Assert.Equal("âmbar", LightingEffects.Name(new Rgb(255, 160, 0)));
    }
}

[Collection("storage")]
public sealed class ProfileManagementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fanled-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _previous = AppPaths.Root;

    public ProfileManagementTests() => AppPaths.Root = _root;

    public void Dispose()
    {
        AppPaths.Root = _previous;
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void Duplicate_creates_new_id_and_delete_removes_it()
    {
        var store = new ProfileStore();
        var src = store.LoadAll().Single(p => p.Id == "equilibrado");
        var copy = store.Duplicate(src, "Meu Perfil Ação");
        Assert.Equal("meu-perfil-acao", copy.Id);
        Assert.Equal(1, copy.Version);
        Assert.Equal(5, store.LoadAll().Count);
        store.Delete(copy.Id);
        Assert.Equal(4, store.LoadAll().Count);
    }

    [Fact]
    public void Previous_version_is_available_after_save()
    {
        var store = new ProfileStore();
        var p = store.LoadAll().Single(x => x.Id == "equilibrado");
        var edited = ProfileStore.Clone(p);
        edited.FindGroup("base")!.MinDemand = 40;
        store.Save(edited, p.Version);
        var prev = store.LoadPrevious("equilibrado");
        Assert.NotNull(prev);
        Assert.Equal(30, prev!.FindGroup("base")!.MinDemand);
    }

    [Fact]
    public void Legacy_compact_widget_migrates_to_vertical_layout()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(AppPaths.Settings, """{ "SchemaVersion": 1, "Widget": { "Compact": true, "Scale": 9 } }""");
        var s = new SettingsStore().Load();
        Assert.Equal(WidgetLayout.Vertical, s.Widget.Layout);
        Assert.Equal(2.5, s.Widget.Scale);
    }
}

public class RegistryResumeTests
{
    [Fact]
    public void ClearSamples_drops_readings_but_keeps_descriptors()
    {
        var reg = new FanLed.Engine.SensorRegistry();
        var now = DateTimeOffset.UtcNow;
        reg.Ingest([new SensorSample("cpu", 60, now, TimeSpan.Zero, SensorQuality.Valid, 1)]);
        Assert.NotNull(reg.Latest("cpu"));
        reg.ClearSamples();
        Assert.Null(reg.Latest("cpu")); // retorno de suspensão: nada antigo é reaproveitado
    }
}

public class ChannelConnectionTests
{
    [Fact]
    public void Tachs_lists_main_first_without_duplicates()
    {
        var c = new ChannelConnection { TachSensorId = "/lpc/it8696e/0/fan/2", ExtraTachSensorIds = ["/lpc/it8696e/0/fan/3", "/lpc/it8696e/0/fan/2", "/lpc/it87952e/0/fan/0"] };
        Assert.Equal(["/lpc/it8696e/0/fan/2", "/lpc/it8696e/0/fan/3", "/lpc/it87952e/0/fan/0"], c.Tachs().ToArray());
        Assert.Empty(new ChannelConnection().Tachs());
    }

    [Fact]
    public void Extra_tachs_survive_json_roundtrip()
    {
        var c = new ChannelConnection { GroupId = "base", ExtraTachSensorIds = ["a", "b"] };
        var back = System.Text.Json.JsonSerializer.Deserialize<ChannelConnection>(System.Text.Json.JsonSerializer.Serialize(c))!;
        Assert.Equal(["a", "b"], back.ExtraTachSensorIds);
        // configurações antigas, sem o campo, continuam válidas
        Assert.Empty(System.Text.Json.JsonSerializer.Deserialize<ChannelConnection>("{\"GroupId\":\"base\"}")!.ExtraTachSensorIds);
    }
}
