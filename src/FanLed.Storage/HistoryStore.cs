using FanLed.Domain;
using FanLed.Engine;
using Microsoft.Data.Sqlite;

namespace FanLed.Storage;

public sealed record HistoryPoint(DateTimeOffset Utc, double? Value);

/// <summary>
/// Histórico em SQLite. O ciclo térmico só atualiza a memória; uma tarefa de fundo grava um lote por minuto (eventos são
/// gravados na hora). As consultas somam o que está no disco com o que ainda está na memória.
/// </summary>
public sealed class HistoryStore : IAsyncDisposable
{
    private static readonly TimeSpan FlushEvery = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PruneEvery = TimeSpan.FromHours(1);
    /// <summary>Disco indisponível: guarda até isto na memória e tenta de novo; acima, descarta e conta.</summary>
    private const int MaxPending = 50_000;
    private const string GroupPrefix = "g:";

    private sealed record EventRow(long TsMs, string Kind, string Message);

    // _gate protege a memória (rápido, usado pelo ciclo); _db serializa o acesso de escrita ao arquivo.
    private readonly object _gate = new();
    private readonly object _db = new();
    private readonly Dictionary<string, HistoryTrack> _tracks = [];
    private readonly Dictionary<string, long> _ids = [];
    private List<HistoryRow> _pending = [], _writing = [];
    private List<EventRow> _pendingEvents = [], _writingEvents = [];

    private readonly SqliteConnection _connection;
    private readonly string _path;
    private readonly string _connectionString;
    private readonly TimeSpan _retention;
    private readonly long _maxBytes;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _writer;
    private long _dropped;
    private DateTime _nextPrune = DateTime.MinValue;

    public HistoryStore(string dbPath, TimeSpan retention, long maxBytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        _path = dbPath;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
        _retention = retention;
        _maxBytes = maxBytes;
        _connection = Open();
        try
        {
            Exec(_connection, "PRAGMA journal_mode=WAL;");
            Exec(_connection, "PRAGMA synchronous=NORMAL;");
            Exec(_connection, """
                CREATE TABLE IF NOT EXISTS series(id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE);
                CREATE TABLE IF NOT EXISTS points(sid INTEGER NOT NULL, ts INTEGER NOT NULL, v INTEGER NULL, q INTEGER NOT NULL, brk INTEGER NOT NULL,
                    PRIMARY KEY(sid, ts)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS events(ts INTEGER NOT NULL, kind TEXT NOT NULL, message TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS ix_events_ts ON events(ts);
                """);
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
        _writer = Task.Run(WriteLoop);
    }

    public long Dropped => Interlocked.Read(ref _dropped);

    // ---------- Gravação (memória) ----------
    public void Record(IEnumerable<SensorSample> samples)
    {
        lock (_gate)
            foreach (var s in samples)
                Track(s.SensorId).Add(s.ObservedAtUtc.ToUnixTimeSeconds(), s.Value, (int)s.Quality, _pending);
    }

    public void Record(EngineResult result)
    {
        var ts = result.Utc.ToUnixTimeSeconds();
        lock (_gate)
            foreach (var g in result.Groups)
                if (g.Mode != GroupMode.MonitorOnly)
                    Track(GroupPrefix + g.GroupId).Add(ts, g.Output, 0, _pending);
    }

    public void Event(string kind, string message)
    {
        lock (_gate) _pendingEvents.Add(new EventRow(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), kind, message));
        Wake();
    }

    private HistoryTrack Track(string series)
    {
        if (!_tracks.TryGetValue(series, out var t)) _tracks[series] = t = new HistoryTrack(series);
        return t;
    }

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { } // já há um pedido pendente
        catch (ObjectDisposedException) { }
    }

    // ---------- Consultas ----------
    /// <summary>Um ponto por segundo no intervalo (repetição no histórico, exportação e gráfico do widget).</summary>
    public IReadOnlyList<HistoryPoint> Query(string sensorId, DateTimeOffset from, DateTimeOffset to)
    {
        var list = new List<HistoryPoint>();
        foreach (var s in Segments(sensorId, from, to))
            for (var t = s.Start; t < s.End; t++) list.Add(new HistoryPoint(DateTimeOffset.FromUnixTimeSeconds(t), s.Value));
        return list;
    }

    /// <summary>Saída calculada (após rampas) de um grupo no intervalo.</summary>
    public IReadOnlyList<HistoryPoint> QueryDecisions(string groupId, DateTimeOffset from, DateTimeOffset to) =>
        Query(GroupPrefix + groupId, from, to);

    public IReadOnlyList<HistorySegment> DecisionSegments(string groupId, DateTimeOffset from, DateTimeOffset to) =>
        Segments(GroupPrefix + groupId, from, to);

    /// <summary>Trechos de valor constante no intervalo. É a forma leve: 24 h não viram 86.400 pontos.</summary>
    public IReadOnlyList<HistorySegment> Segments(string series, DateTimeOffset from, DateTimeOffset to)
    {
        long a = from.ToUnixTimeSeconds(), b = to.ToUnixTimeSeconds();
        var rows = new SortedDictionary<long, HistoryRow>();
        long? lastSeen;
        // Memória primeiro: o que for gravado entre as duas leituras aparece nas duas, nunca em nenhuma.
        lock (_gate)
        {
            foreach (var r in _writing) if (r.Series == series) rows[r.Ts] = r;
            foreach (var r in _pending) if (r.Series == series) rows[r.Ts] = r;
            lastSeen = _tracks.TryGetValue(series, out var t) && t.Active ? t.LastSeen : null;
        }
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT ts, v, q, brk FROM points WHERE sid=(SELECT id FROM series WHERE name=$s) AND ts BETWEEN $a AND $b";
            cmd.Parameters.AddWithValue("$s", series);
            // A margem alcança a linha que ainda vale no começo do intervalo e a que fecha o trecho no fim.
            cmd.Parameters.AddWithValue("$a", a - HistoryTrack.MaxHoldSeconds);
            cmd.Parameters.AddWithValue("$b", b + HistoryTrack.MaxHoldSeconds);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                rows.TryAdd(r.GetInt64(0), new HistoryRow(series, r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1), r.GetInt32(2), r.GetInt64(3) != 0));
        }
        return HistoryTrack.Expand([.. rows.Values], a, b, lastSeen);
    }

    public IReadOnlyList<(DateTimeOffset Utc, string Kind, string Message)> RecentEvents(int limit = 200) =>
        Events("SELECT ts, kind, message FROM events ORDER BY ts DESC LIMIT $n", limit, long.MinValue, long.MaxValue)
            .OrderByDescending(e => e.TsMs).Take(limit).Select(Public).ToList();

    public IReadOnlyList<(DateTimeOffset Utc, string Kind, string Message)> QueryEvents(DateTimeOffset from, DateTimeOffset to) =>
        Events("SELECT ts, kind, message FROM events WHERE ts BETWEEN $a AND $b ORDER BY ts", 0, from.ToUnixTimeMilliseconds(), to.ToUnixTimeMilliseconds())
            .OrderBy(e => e.TsMs).Select(Public).ToList();

    private static (DateTimeOffset, string, string) Public(EventRow e) => (DateTimeOffset.FromUnixTimeMilliseconds(e.TsMs), e.Kind, e.Message);

    private HashSet<EventRow> Events(string sql, int limit, long a, long b)
    {
        HashSet<EventRow> set;
        lock (_gate) set = [.. _writingEvents.Concat(_pendingEvents).Where(e => e.TsMs >= a && e.TsMs <= b)];
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        if (sql.Contains("$n")) cmd.Parameters.AddWithValue("$n", limit);
        else { cmd.Parameters.AddWithValue("$a", a); cmd.Parameters.AddWithValue("$b", b); }
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(new EventRow(r.GetInt64(0), r.GetString(1), r.GetString(2)));
        return set;
    }

    /// <summary>Tamanho atual em disco (banco + WAL).</summary>
    public long SizeBytes
    {
        get
        {
            static long Len(string f) => File.Exists(f) ? new FileInfo(f).Length : 0;
            return Len(_path) + Len(_path + "-wal");
        }
    }

    /// <summary>Apaga amostras e decisões (eventos ficam). Ação explícita do usuário.</summary>
    public void ClearTelemetry()
    {
        lock (_db)
        {
            lock (_gate) { _pending.Clear(); _writing.Clear(); _tracks.Clear(); }
            Exec(_connection, "DROP TABLE IF EXISTS samples; DROP TABLE IF EXISTS decisions; DELETE FROM points;");
            Exec(_connection, "VACUUM;");
            Exec(_connection, "PRAGMA wal_checkpoint(TRUNCATE);");
        }
    }

    /// <summary>Grava agora o que está na memória (testes e encerramento).</summary>
    public Task FlushAsync() => Task.Run(Flush);

    // ---------- Gravação (disco) ----------
    private async Task WriteLoop()
    {
        try { MigrateLegacy(); }
        catch (OperationCanceledException) { return; }
        catch (SqliteException) { /* disco cheio ou arquivo ocupado: tenta na próxima abertura, sem perder o original */ }
        try
        {
            while (true)
            {
                await _wake.WaitAsync(FlushEvery, _cts.Token);
                Flush();
                if (DateTime.UtcNow >= _nextPrune)
                {
                    _nextPrune = DateTime.UtcNow + PruneEvery;
                    try { Prune(); } catch (SqliteException) { }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Flush()
    {
        lock (_db)
        {
            lock (_gate)
            {
                (_writing, _pending) = (_pending, _writing);
                (_writingEvents, _pendingEvents) = (_pendingEvents, _writingEvents);
            }
            var ok = false;
            try
            {
                if (_writing.Count > 0 || _writingEvents.Count > 0) WriteBatch(_writing, _writingEvents);
                ok = true;
            }
            catch (SqliteException) { _ids.Clear(); } // disco cheio/arquivo bloqueado: tenta de novo no próximo lote
            lock (_gate)
            {
                if (!ok && _writing.Count + _pending.Count <= MaxPending)
                {
                    _pending.InsertRange(0, _writing);
                    _pendingEvents.InsertRange(0, _writingEvents);
                }
                else if (!ok) Interlocked.Add(ref _dropped, _writing.Count + _writingEvents.Count);
                _writing.Clear();
                _writingEvents.Clear();
            }
        }
    }

    private void WriteBatch(List<HistoryRow> rows, List<EventRow> events)
    {
        using var tx = _connection.BeginTransaction();
        InsertRows(tx, rows);
        if (events.Count > 0)
        {
            using var e = _connection.CreateCommand();
            e.Transaction = tx;
            e.CommandText = "INSERT INTO events(ts,kind,message) VALUES($t,$k,$m)";
            var et = e.Parameters.Add("$t", SqliteType.Integer); var ek = e.Parameters.Add("$k", SqliteType.Text); var em = e.Parameters.Add("$m", SqliteType.Text);
            foreach (var x in events) { et.Value = x.TsMs; ek.Value = x.Kind; em.Value = x.Message; e.ExecuteNonQuery(); }
        }
        tx.Commit();
    }

    private void InsertRows(SqliteTransaction tx, List<HistoryRow> rows)
    {
        if (rows.Count == 0) return;
        using var p = _connection.CreateCommand();
        p.Transaction = tx;
        p.CommandText = "INSERT OR REPLACE INTO points(sid,ts,v,q,brk) VALUES($s,$t,$v,$q,$b)";
        var ps = p.Parameters.Add("$s", SqliteType.Integer); var pt = p.Parameters.Add("$t", SqliteType.Integer);
        var pv = p.Parameters.Add("$v", SqliteType.Integer); var pq = p.Parameters.Add("$q", SqliteType.Integer);
        var pb = p.Parameters.Add("$b", SqliteType.Integer);
        foreach (var r in rows)
        {
            ps.Value = SeriesId(tx, r.Series); pt.Value = r.Ts; pv.Value = (object?)r.Tenths ?? DBNull.Value; pq.Value = r.Quality; pb.Value = r.Break ? 1 : 0;
            p.ExecuteNonQuery();
        }
    }

    private long SeriesId(SqliteTransaction tx, string name)
    {
        if (_ids.TryGetValue(name, out var id)) return id;
        using var c = _connection.CreateCommand();
        c.Transaction = tx;
        c.CommandText = "INSERT OR IGNORE INTO series(name) VALUES($n); SELECT id FROM series WHERE name=$n;";
        c.Parameters.AddWithValue("$n", name);
        return _ids[name] = (long)c.ExecuteScalar()!;
    }

    private void Prune()
    {
        lock (_db)
        {
            DeleteBefore(DateTimeOffset.UtcNow.Subtract(_retention).ToUnixTimeSeconds());
            // Teto: conta as páginas em uso, porque apagar linhas não encolhe o arquivo (o SQLite reaproveita o espaço).
            for (int i = 0; i < 1000 && UsedBytes() > _maxBytes; i++)
            {
                if (Scalar("SELECT MIN(ts) FROM points") is not long oldest) break;
                DeleteBefore(oldest + 3600);
            }
            // Só reescreve o arquivo quando ele ficou muito maior que o conteúdo.
            var free = (long)Scalar("PRAGMA freelist_count")! * (long)Scalar("PRAGMA page_size")!;
            if (free > 32L << 20 && free > UsedBytes()) Exec(_connection, "VACUUM;");
        }
    }

    private long UsedBytes() =>
        ((long)Scalar("PRAGMA page_count")! - (long)Scalar("PRAGMA freelist_count")!) * (long)Scalar("PRAGMA page_size")!;

    private void DeleteBefore(long ts)
    {
        using var cmd = _connection.CreateCommand();
        // Por série, para usar a chave (sid, ts) em vez de varrer a tabela.
        cmd.CommandText = "DELETE FROM points WHERE sid=$s AND ts<$t";
        var s = cmd.Parameters.Add("$s", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$t", ts);
        foreach (var id in SeriesIds()) { s.Value = id; cmd.ExecuteNonQuery(); }
    }

    private List<long> SeriesIds()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id FROM series";
        using var r = cmd.ExecuteReader();
        var ids = new List<long>();
        while (r.Read()) ids.Add(r.GetInt64(0));
        return ids;
    }

    /// <summary>
    /// Converte o formato até a versão 1.4 (uma linha por sensor e por segundo). Tudo em uma transação: se o app fechar no
    /// meio, o original continua inteiro e a conversão recomeça na próxima abertura.
    /// </summary>
    private void MigrateLegacy()
    {
        lock (_db)
        {
            if ((long)Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='samples'")! == 0) return;
            var cutoff = DateTimeOffset.UtcNow.Subtract(_retention).ToUnixTimeMilliseconds();
            using (var tx = _connection.BeginTransaction())
            {
                Convert(tx, "SELECT ts, sensor, value, quality FROM samples WHERE ts >= $c AND (sensor LIKE '%/temperature/%' OR sensor LIKE '%/fan/%') ORDER BY rowid", cutoff, "");
                Convert(tx, "SELECT ts, grp, output, 0 FROM decisions WHERE ts >= $c ORDER BY rowid", cutoff, GroupPrefix);
                Exec(_connection, "DROP TABLE samples; DROP TABLE decisions;", tx);
                tx.Commit();
            }
            Exec(_connection, "VACUUM;");
            Exec(_connection, "PRAGMA wal_checkpoint(TRUNCATE);");
        }
    }

    private void Convert(SqliteTransaction tx, string sql, long cutoffMs, string prefix)
    {
        var tracks = new Dictionary<string, HistoryTrack>();
        var rows = new List<HistoryRow>();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$c", cutoffMs);
        using (var r = cmd.ExecuteReader())
        {
            long n = 0;
            while (r.Read())
            {
                if (n++ % 4096 == 0) _cts.Token.ThrowIfCancellationRequested();
                var name = prefix + r.GetString(1);
                if (!tracks.TryGetValue(name, out var t)) tracks[name] = t = new HistoryTrack(name);
                t.Add(r.GetInt64(0) / 1000, r.IsDBNull(2) ? null : r.GetDouble(2), r.GetInt32(3), rows);
            }
        }
        foreach (var t in tracks.Values) t.End(rows);
        InsertRows(tx, rows);
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private object? Scalar(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _writer.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        lock (_gate) foreach (var t in _tracks.Values) t.End(_pending);
        Flush();
        lock (_db) _connection.Dispose();
        _wake.Dispose();
        _cts.Dispose();
    }
}
