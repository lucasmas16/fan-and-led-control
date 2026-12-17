using FanLed.Domain;
using FanLed.Storage;

namespace FanLed.Engine.Tests;

[Collection("storage")]
public sealed class StorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fanled-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _previous = AppPaths.Root;

    public StorageTests() => AppPaths.Root = _root;

    public void Dispose()
    {
        AppPaths.Root = _previous;
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void Seeds_defaults_and_round_trips_profiles()
    {
        var store = new ProfileStore();
        var all = store.LoadAll();
        Assert.Equal(4, all.Count);
        var balanced = all.Single(p => p.Id == "equilibrado");
        Assert.Equal(76, new FanCurve(balanced.FindCurve("cpu")!.Points).Evaluate(77), 6);
        Assert.Equal(ThermalRole.Ram2, balanced.FindCurve("ram")!.Inputs[1]);
    }

    private sealed class Boom { public int Value => throw new InvalidOperationException("falha simulada"); }

    [Fact]
    public void Failed_atomic_write_keeps_original_and_leaves_no_tmp()
    {
        var path = Path.Combine(_root, "atomico.json");
        Json.WriteAtomic(path, new { Ok = 1 });
        var original = File.ReadAllText(path);
        Assert.ThrowsAny<Exception>(() => Json.WriteAtomic(path, new Boom()));
        Assert.Equal(original, File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Save_increments_version_and_rejects_stale_writer()
    {
        var store = new ProfileStore();
        var p = store.LoadAll().Single(x => x.Id == "equilibrado");
        var saved = store.Save(p, p.Version);
        Assert.Equal(p.Version + 1, saved.Version);
        Assert.Throws<ProfileConflictException>(() => store.Save(p, p.Version));
    }

    [Fact]
    public void Invalid_profile_is_not_saved()
    {
        var store = new ProfileStore();
        var p = store.LoadAll().First();
        p.Curves[0].Points.Clear();
        Assert.Throws<InvalidOperationException>(() => store.Save(p, p.Version));
    }

    [Fact]
    public void Settings_round_trip()
    {
        var s = new SettingsStore();
        var m = new MachineSettings { ActiveProfileId = "jogo" };
        m.Bindings.Add(new SensorBinding { Role = ThermalRole.Cpu, SensorId = "/amdcpu/0/temperature/2", Verified = true });
        s.Save(m);
        var back = s.Load();
        Assert.Equal("jogo", back.ActiveProfileId);
        Assert.True(back.Bindings.Single().Verified);
    }

    [Fact]
    public async Task History_writes_and_queries_null_as_null()
    {
        await using var h = new HistoryStore(AppPaths.HistoryDb, TimeSpan.FromHours(1), 1L << 30);
        var now = DateTimeOffset.UtcNow;
        h.Record([
            new SensorSample("cpu", 60, now, TimeSpan.Zero, SensorQuality.Valid, 1),
            new SensorSample("cpu", null, now.AddSeconds(1), TimeSpan.FromSeconds(1), SensorQuality.Unavailable, 2),
        ]);
        h.Event("teste", "ok");
        await h.FlushAsync();
        var pts = h.Query("cpu", now.AddSeconds(-5), now.AddSeconds(5));
        Assert.Equal(2, pts.Count);
        Assert.Equal(60, pts[0].Value);
        Assert.Null(pts[1].Value);
        Assert.Contains(h.RecentEvents(), e => e.Kind == "teste");
    }
}
