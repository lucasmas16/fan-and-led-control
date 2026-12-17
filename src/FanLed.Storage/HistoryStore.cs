using System.Threading.Channels;
using FanLed.Domain;
using FanLed.Engine;
using Microsoft.Data.Sqlite;

namespace FanLed.Storage;

public sealed record HistoryPoint(DateTimeOffset Utc, double? Value);

/// <summary>
/// Histórico em SQLite (WAL, escritor único, lotes). A fila é limitada: se encher, descarta as
/// mais antigas e registra a lacuna — o motor térmico nunca espera pelo disco (plano, seção 19).
/// </summary>
public sealed class HistoryStore : IAsyncDisposable
{
    private abstract record Item(long TsMs);
    private sealed record SampleItem(long TsMs, string SensorId, double? Value, int Quality) : Item(TsMs);
    private sealed record DecisionItem(long TsMs, string GroupId, double? Aggregated, double? Output, string? Dominant, string Limits) : Item(TsMs);
    private sealed record EventItem(long TsMs, string Kind, string Message) : Item(TsMs);

    private readonly Channel<Item> _queue;
    private readonly string _connectionString;
    private readonly Task _writer;
    private readonly CancellationTokenSource _cts = new();
    private readonly TimeSpan _retention;
    private readonly long _maxBytes;
    private long _dropped;
    private DateTime _lastPrune = DateTime.MinValue;

    public HistoryStore(string dbPath, TimeSpan retention, long maxBytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
        _retention = retention;
        _maxBytes = maxBytes;
        _queue = Channel.CreateBounded<Item>(new BoundedChannelOptions(20_000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        }, _ => Interlocked.Increment(ref _dropped));
        Initialize();
        _writer = Task.Run(WriteLoop);
    }

    public long Dropped => Interlocked.Read(ref _dropped);

    private void Initialize()
    {
        using var c = Open();
        Exec(c, "PRAGMA journal_mode=WAL;");
        Exec(c, "PRAGMA synchronous=NORMAL;");
        Exec(c, """
            CREATE TABLE IF NOT EXISTS samples(ts INTEGER NOT NULL, sensor TEXT NOT NULL, value REAL NULL, quality INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_samples_sensor_ts ON samples(sensor, ts);
            CREATE TABLE IF NOT EXISTS decisions(ts INTEGER NOT NULL, grp TEXT NOT NULL, aggregated REAL NULL, output REAL NULL, dominant TEXT NULL, limits TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_decisions_grp_ts ON decisions(grp, ts);
            CREATE TABLE IF NOT EXISTS events(ts INTEGER NOT NULL, kind TEXT NOT NULL, message TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_events_ts ON events(ts);
            """);
    }

    public void Record(IEnumerable<SensorSample> samples)
    {
        foreach (var s in samples)
            _queue.Writer.TryWrite(new SampleItem(s.ObservedAtUtc.ToUnixTimeMilliseconds(), s.SensorId, s.Value, (int)s.Quality));
    }

    public void Record(EngineResult result)
    {
        var ts = result.Utc.ToUnixTimeMilliseconds();
        foreach (var g in result.Groups.Where(g => g.Mode != GroupMode.MonitorOnly))
            _queue.Writer.TryWrite(new DecisionItem(ts, g.GroupId, g.Aggregated, g.Output, g.DominantCurveId, string.Join(" | ", g.ActiveLimits)));
    }

    public void Event(string kind, string message) =>
        _queue.Writer.TryWrite(new EventItem(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), kind, message));

    public IReadOnlyList<HistoryPoint> Query(string sensorId, DateTimeOffset from, DateTimeOffset to)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT ts, value FROM samples WHERE sensor=$s AND ts BETWEEN $a AND $b ORDER BY ts";
        cmd.Parameters.AddWithValue("$s", sensorId);
        cmd.Parameters.AddWithValue("$a", from.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$b", to.ToUnixTimeMilliseconds());
        using var r = cmd.ExecuteReader();
        var list = new List<HistoryPoint>();
        while (r.Read())
            list.Add(new HistoryPoint(DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0)), r.IsDBNull(1) ? null : r.GetDouble(1)));
        return list;
    }

    public IReadOnlyList<(DateTimeOffset Utc, string Kind, string Message)> RecentEvents(int limit = 200)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT ts, kind, message FROM events ORDER BY ts DESC LIMIT $n";
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<(DateTimeOffset, string, string)>();
        while (r.Read()) list.Add((DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0)), r.GetString(1), r.GetString(2)));
        return list;
    }

    /// <summary>Saída calculada (após rampas) de um grupo no intervalo.</summary>
    public IReadOnlyList<HistoryPoint> QueryDecisions(string groupId, DateTimeOffset from, DateTimeOffset to, bool aggregated = false)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT ts, {(aggregated ? "aggregated" : "output")} FROM decisions WHERE grp=$g AND ts BETWEEN $a AND $b ORDER BY ts";
        cmd.Parameters.AddWithValue("$g", groupId);
        cmd.Parameters.AddWithValue("$a", from.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$b", to.ToUnixTimeMilliseconds());
        using var r = cmd.ExecuteReader();
        var list = new List<HistoryPoint>();
        while (r.Read())
            list.Add(new HistoryPoint(DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0)), r.IsDBNull(1) ? null : r.GetDouble(1)));
        return list;
    }

    public IReadOnlyList<(DateTimeOffset Utc, string Kind, string Message)> QueryEvents(DateTimeOffset from, DateTimeOffset to)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT ts, kind, message FROM events WHERE ts BETWEEN $a AND $b ORDER BY ts";
        cmd.Parameters.AddWithValue("$a", from.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$b", to.ToUnixTimeMilliseconds());
        using var r = cmd.ExecuteReader();
        var list = new List<(DateTimeOffset, string, string)>();
        while (r.Read()) list.Add((DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0)), r.GetString(1), r.GetString(2)));
        return list;
    }

    /// <summary>Tamanho atual em disco (banco + WAL).</summary>
    public long SizeBytes
    {
        get
        {
            var db = new SqliteConnectionStringBuilder(_connectionString).DataSource;
            long Len(string f) => File.Exists(f) ? new FileInfo(f).Length : 0;
            return Len(db) + Len(db + "-wal");
        }
    }

    /// <summary>Apaga amostras e decisões (eventos ficam). Ação explícita do usuário.</summary>
    public void ClearTelemetry()
    {
        using var c = Open();
        Exec(c, "DELETE FROM samples; DELETE FROM decisions;");
        Exec(c, "PRAGMA wal_checkpoint(TRUNCATE);");
        Exec(c, "VACUUM;");
    }

    /// <summary>Aguarda a fila atual ser gravada (para testes e encerramento).</summary>
    public async Task FlushAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_queue.Reader.Count > 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
        await Task.Delay(50);
    }

    private async Task WriteLoop()
    {
        var batch = new List<Item>(4096);
        try
        {
            while (await _queue.Reader.WaitToReadAsync(_cts.Token))
            {
                batch.Clear();
                while (batch.Count < 4096 && _queue.Reader.TryRead(out var item)) batch.Add(item);
                try
                {
                    WriteBatch(batch);
                    if (DateTime.UtcNow - _lastPrune > TimeSpan.FromMinutes(10)) Prune();
                }
                catch (SqliteException)
                {
                    // Disco cheio/arquivo bloqueado: perde-se histórico, nunca o controle.
                    Interlocked.Add(ref _dropped, batch.Count);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void WriteBatch(List<Item> batch)
    {
        if (batch.Count == 0) return;
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var s = c.CreateCommand();
        s.CommandText = "INSERT INTO samples(ts,sensor,value,quality) VALUES($t,$s,$v,$q)";
        var st = s.Parameters.Add("$t", SqliteType.Integer); var ss = s.Parameters.Add("$s", SqliteType.Text);
        var sv = s.Parameters.Add("$v", SqliteType.Real); var sq = s.Parameters.Add("$q", SqliteType.Integer);
        using var d = c.CreateCommand();
        d.CommandText = "INSERT INTO decisions(ts,grp,aggregated,output,dominant,limits) VALUES($t,$g,$a,$o,$d,$l)";
        var dt = d.Parameters.Add("$t", SqliteType.Integer); var dg = d.Parameters.Add("$g", SqliteType.Text);
        var da = d.Parameters.Add("$a", SqliteType.Real); var dout = d.Parameters.Add("$o", SqliteType.Real);
        var dd = d.Parameters.Add("$d", SqliteType.Text); var dl = d.Parameters.Add("$l", SqliteType.Text);
        using var e = c.CreateCommand();
        e.CommandText = "INSERT INTO events(ts,kind,message) VALUES($t,$k,$m)";
        var et = e.Parameters.Add("$t", SqliteType.Integer); var ek = e.Parameters.Add("$k", SqliteType.Text);
        var em = e.Parameters.Add("$m", SqliteType.Text);

        foreach (var item in batch)
        {
            switch (item)
            {
                case SampleItem x:
                    st.Value = x.TsMs; ss.Value = x.SensorId; sv.Value = (object?)x.Value ?? DBNull.Value; sq.Value = x.Quality;
                    s.ExecuteNonQuery();
                    break;
                case DecisionItem x:
                    dt.Value = x.TsMs; dg.Value = x.GroupId; da.Value = (object?)x.Aggregated ?? DBNull.Value;
                    dout.Value = (object?)x.Output ?? DBNull.Value; dd.Value = (object?)x.Dominant ?? DBNull.Value; dl.Value = x.Limits;
                    d.ExecuteNonQuery();
                    break;
                case EventItem x:
                    et.Value = x.TsMs; ek.Value = x.Kind; em.Value = x.Message;
                    e.ExecuteNonQuery();
                    break;
            }
        }
        tx.Commit();
    }

    private void Prune()
    {
        _lastPrune = DateTime.UtcNow;
        var cutoff = DateTimeOffset.UtcNow.Subtract(_retention).ToUnixTimeMilliseconds();
        using var c = Open();
        foreach (var table in new[] { "samples", "decisions" })
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"DELETE FROM {table} WHERE ts < $c";
            cmd.Parameters.AddWithValue("$c", cutoff);
            cmd.ExecuteNonQuery();
        }
        // Teto de armazenamento: remove a hora mais antiga até caber.
        var file = new FileInfo(new SqliteConnectionStringBuilder(_connectionString).DataSource);
        for (int i = 0; i < 48 && file.Exists && file.Length > _maxBytes; i++)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM samples WHERE ts < (SELECT MIN(ts) + 3600000 FROM samples)";
            if (cmd.ExecuteNonQuery() == 0) break;
            Exec(c, "PRAGMA wal_checkpoint(TRUNCATE);");
            file.Refresh();
        }
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        try { await _writer.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        _cts.Cancel();
        _cts.Dispose();
    }
}
