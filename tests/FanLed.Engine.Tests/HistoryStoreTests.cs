using FanLed.Domain;
using FanLed.Storage;
using Microsoft.Data.Sqlite;

namespace FanLed.Engine.Tests;

public sealed class HistoryStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fanled-hist-" + Guid.NewGuid().ToString("N"));
    private string Db => Path.Combine(_dir, "history.db");
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private HistoryStore Open(long max = 1L << 30, int hours = 24) => new(Db, TimeSpan.FromHours(hours), max);

    private static SensorSample S(string id, double? v, DateTimeOffset at) =>
        new(id, v, at, TimeSpan.Zero, v is null ? SensorQuality.Unavailable : SensorQuality.Valid, 1);

    private long Rows()
    {
        using var c = new SqliteConnection($"Data Source={Db};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM points";
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task Constant_value_writes_one_row_a_minute_and_reads_back_every_second()
    {
        await using var h = Open();
        var start = Now.AddSeconds(-600);
        for (int i = 0; i < 600; i++) h.Record([S("cpu", 50, start.AddSeconds(i))]);
        await h.FlushAsync();
        Assert.InRange(Rows(), 10, 11);
        var pts = h.Query("cpu", start, start.AddSeconds(599));
        Assert.Equal(600, pts.Count);
        Assert.All(pts, p => Assert.Equal(50, p.Value));
    }

    [Fact]
    public async Task Reads_are_the_same_before_and_after_reaching_the_disk()
    {
        await using var h = Open();
        var start = Now.AddSeconds(-200);
        var expected = Enumerable.Range(0, 200).Select(i => Math.Round(50 + 10 * Math.Sin(i / 9.0), 1)).ToList();
        for (int i = 0; i < 200; i++) h.Record([S("cpu", expected[i], start.AddSeconds(i))]);
        var memory = h.Query("cpu", start, Now);
        await h.FlushAsync();
        var disk = h.Query("cpu", start, Now);
        Assert.Equal(expected, memory.Select(p => p.Value!.Value));
        Assert.Equal(memory, disk);
    }

    [Fact]
    public async Task Gap_is_never_shown_as_a_held_value()
    {
        await using var h = Open();
        var start = Now.AddSeconds(-100);
        for (int i = 0; i < 20; i++) h.Record([S("cpu", 50, start.AddSeconds(i))]);
        for (int i = 50; i < 70; i++) h.Record([S("cpu", 50, start.AddSeconds(i))]);
        var pts = h.Query("cpu", start, Now).ToDictionary(p => (int)(p.Utc - start).TotalSeconds, p => p.Value);
        Assert.Equal(50, pts[19]);
        Assert.Null(pts[20]);
        Assert.Null(pts[49]);
        Assert.Equal(50, pts[50]);
        Assert.False(pts.ContainsKey(70)); // depois da última amostra não há dado
    }

    [Fact]
    public async Task Gap_between_sessions_is_kept_even_when_short()
    {
        var start = Now.AddSeconds(-100);
        await using (var h = Open())
            for (int i = 0; i < 20; i++) h.Record([S("cpu", 50, start.AddSeconds(i))]);
        await using var again = Open();
        for (int i = 40; i < 60; i++) again.Record([S("cpu", 50, start.AddSeconds(i))]);
        var pts = again.Query("cpu", start, Now).ToDictionary(p => (int)(p.Utc - start).TotalSeconds, p => p.Value);
        Assert.Equal(50, pts[19]);
        Assert.Null(pts[30]);
        Assert.Equal(50, pts[40]);
    }

    [Fact]
    public async Task Window_starting_in_the_middle_of_a_held_value_sees_it()
    {
        await using var h = Open();
        var start = Now.AddSeconds(-50);
        for (int i = 0; i < 50; i++) h.Record([S("cpu", 50, start.AddSeconds(i))]);
        await h.FlushAsync();
        Assert.Equal(11, h.Query("cpu", start.AddSeconds(30), start.AddSeconds(40)).Count);
    }

    [Fact]
    public async Task Size_limit_drops_only_the_oldest_hours()
    {
        await using (var h = Open())
        {
            var start = Now.AddHours(-10);
            var rnd = new Random(1);
            for (int i = 0; i < 36_000; i++) h.Record([S("cpu", 40 + rnd.Next(400) / 10.0, start.AddSeconds(i)), S("gpu", 40 + rnd.Next(400) / 10.0, start.AddSeconds(i))]);
        }
        var full = new FileInfo(Db).Length;
        await using var limited = Open(full / 2);
        limited.Event("acorda", "o gravador apaga o excesso depois do primeiro lote");
        IReadOnlyList<HistoryPoint> old = [];
        for (int i = 0; i < 100; i++)
        {
            old = limited.Query("cpu", Now.AddHours(-10), Now.AddHours(-9));
            if (old.All(p => p.Value is null)) break;
            await Task.Delay(50);
        }
        Assert.DoesNotContain(old, p => p.Value is not null);
        Assert.Contains(limited.Query("cpu", Now.AddHours(-3), Now.AddHours(-2)), p => p.Value is not null);
    }

    [Fact]
    public async Task Old_format_is_converted_without_losing_values_or_events()
    {
        Directory.CreateDirectory(_dir);
        var start = Now.AddSeconds(-300);
        using (var c = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE samples(ts INTEGER NOT NULL, sensor TEXT NOT NULL, value REAL NULL, quality INTEGER NOT NULL);
                CREATE TABLE decisions(ts INTEGER NOT NULL, grp TEXT NOT NULL, aggregated REAL NULL, output REAL NULL, dominant TEXT NULL, limits TEXT NOT NULL);
                CREATE TABLE events(ts INTEGER NOT NULL, kind TEXT NOT NULL, message TEXT NOT NULL);
                """;
            cmd.ExecuteNonQuery();
            for (int i = 0; i < 300; i++)
            {
                var ts = start.AddSeconds(i).ToUnixTimeMilliseconds();
                cmd.CommandText = $"INSERT INTO samples VALUES({ts},'/amdcpu/0/temperature/2',{(i < 100 ? "50.0" : "61.5")},0); INSERT INTO decisions VALUES({ts},'base',40,42.0,'cpu','');";
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = $"INSERT INTO events VALUES({start.ToUnixTimeMilliseconds()},'perfil','antigo')";
            cmd.ExecuteNonQuery();
        }
        await using var h = Open();
        IReadOnlyList<HistoryPoint> pts = [];
        for (int i = 0; i < 100 && pts.Count == 0; i++) { await Task.Delay(50); pts = h.Query("/amdcpu/0/temperature/2", start, start.AddSeconds(299)); }
        Assert.Equal(300, pts.Count);
        Assert.Equal(50, pts[99].Value);
        Assert.Equal(61.5, pts[100].Value);
        Assert.Equal(300, h.QueryDecisions("base", start, start.AddSeconds(299)).Count(p => p.Value == 42));
        Assert.Contains(h.RecentEvents(), e => e.Message == "antigo");
    }

    [Fact]
    public async Task Event_is_visible_immediately()
    {
        await using var h = Open();
        h.Event("perfil", "agora");
        Assert.Single(h.RecentEvents(), e => e.Message == "agora");
        await h.FlushAsync();
        Assert.Single(h.RecentEvents(), e => e.Message == "agora");
    }

    [Fact]
    public void Buckets_keep_short_peaks_and_break_on_gaps()
    {
        HistorySegment[] segs = [new(0, 25, 50), new(25, 26, 90), new(26, 40, 50), new(40, 80, null), new(80, 90, 55)];
        var b = HistoryChart.Buckets(segs, 10);
        Assert.Equal([50, 50, 90, 50, null, 55], b.Select(p => p.Value));
    }

    [Fact]
    public void Stats_weigh_by_time()
    {
        var s = HistoryStats.From([new(0, 990, 40), new(990, 1000, 80), new(1000, 1100, null)])!;
        Assert.Equal((40, 40, 40, 80, 1000, 100), (s.Min, s.Median, s.P95, s.Max, s.ValidSeconds, s.MissingSeconds));
    }
}
