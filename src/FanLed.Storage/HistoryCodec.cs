namespace FanLed.Storage;

/// <summary>Trecho em que a série manteve o mesmo valor: [Start, End), em segundos Unix. Value null = sem dado.</summary>
public readonly record struct HistorySegment(long Start, long End, double? Value)
{
    public long Seconds => End - Start;
}

/// <summary>Resumo ponderado pelo tempo: 10 min parado em 40 °C pesam 10 min, não um ponto.</summary>
public sealed record HistoryStats(double Min, double Median, double P95, double Max, long ValidSeconds, long MissingSeconds)
{
    public static HistoryStats? From(IEnumerable<HistorySegment> segments)
    {
        var valid = new List<HistorySegment>();
        long missing = 0, total = 0;
        foreach (var s in segments)
        {
            if (s.Value is null) missing += s.Seconds;
            else { valid.Add(s); total += s.Seconds; }
        }
        if (total == 0) return null;
        valid.Sort((a, b) => a.Value!.Value.CompareTo(b.Value!.Value));
        double At(double fraction)
        {
            long acc = 0;
            foreach (var s in valid) { acc += s.Seconds; if (acc >= fraction * total) return s.Value!.Value; }
            return valid[^1].Value!.Value;
        }
        return new HistoryStats(valid[0].Value!.Value, At(0.5), At(0.95), valid[^1].Value!.Value, total, missing);
    }
}

public static class HistoryChart
{
    /// <summary>
    /// Máximo de cada intervalo de <paramref name="bucket"/> segundos (picos curtos não somem). A grade é fixa no relógio,
    /// então um ponto já desenhado não muda de valor quando a janela anda. Lacuna = um ponto null.
    /// </summary>
    public static List<HistoryPoint> Buckets(IReadOnlyList<HistorySegment> segments, int bucket)
    {
        var list = new List<HistoryPoint>();
        long current = long.MinValue;
        double? max = null;
        void Push()
        {
            if (current == long.MinValue || (max is null && list.Count > 0 && list[^1].Value is null)) return;
            list.Add(new HistoryPoint(DateTimeOffset.FromUnixTimeSeconds(current * bucket), max));
        }
        foreach (var s in segments)
            for (var b = s.Start / bucket; b <= (s.End - 1) / bucket; b++)
            {
                if (b != current) { Push(); current = b; max = null; }
                if (s.Value is double v) max = max is double m ? Math.Max(m, v) : v;
            }
        Push();
        return list;
    }
}

/// <summary>Uma linha gravada. Break = houve lacuna antes desta linha, então o valor anterior não se estende até ela.</summary>
internal readonly record struct HistoryRow(string Series, long Ts, long? Tenths, int Quality, bool Break)
{
    public double? Value => Tenths / 10.0;
}

/// <summary>
/// Grava só mudanças: um valor parado gera uma linha por minuto, não uma por segundo. As lacunas (app fechado, suspensão,
/// provedor fora) são marcadas, para que ausência de dado nunca apareça como valor mantido.
/// </summary>
internal sealed class HistoryTrack(string series)
{
    /// <summary>Mesmo sem mudança, grava uma linha a cada minuto.</summary>
    public const int HeartbeatSeconds = 60;
    /// <summary>Folga sobre o intervalo acima ao reconstruir: linhas mais distantes que isso são lacuna.</summary>
    public const int MaxHoldSeconds = HeartbeatSeconds + 15;
    /// <summary>Sem amostra por mais que isso = lacuna.</summary>
    public const int GapSeconds = 5;

    private bool _started;
    private long _writtenTs, _seenTs;
    private long? _tenths;
    private int _quality;

    /// <summary>Último segundo em que o valor gravado foi confirmado por uma amostra.</summary>
    public long LastSeen => _seenTs;
    public bool Active => _started;

    public void Add(long ts, double? value, int quality, List<HistoryRow> output)
    {
        long? tenths = value is double v && double.IsFinite(v) ? (long)Math.Round(v * 10) : null;
        if (_started && ts < _seenTs) _started = false; // relógio do Windows voltou: recomeça a série
        var gap = !_started || ts - _seenTs > GapSeconds;
        if (gap) End(output);
        if (gap || quality != _quality || Changed(tenths) || ts - _writtenTs >= HeartbeatSeconds)
        {
            output.Add(new HistoryRow(series, ts, tenths, quality, gap));
            _writtenTs = ts;
            _tenths = tenths;
            _quality = quality;
        }
        _started = true;
        _seenTs = ts;
    }

    /// <summary>Fecha a série no último segundo visto (encerramento ou lacuna).</summary>
    public void End(List<HistoryRow> output)
    {
        if (_started && _seenTs > _writtenTs) output.Add(new HistoryRow(series, _seenTs, _tenths, _quality, false));
        _started = false;
    }

    // Tolerância pela grandeza: 0,1 abaixo de 100 (°C, %), 1 abaixo de 1000 e 10 acima (o RPM oscila alguns a cada leitura).
    private bool Changed(long? tenths)
    {
        if (tenths is null || _tenths is null) return tenths != _tenths;
        var size = Math.Abs(_tenths.Value);
        return Math.Abs(tenths.Value - _tenths.Value) >= (size >= 10_000 ? 100 : size >= 1_000 ? 10 : 1);
    }

    /// <summary>Reconstrói os trechos dentro de [from, to]. <paramref name="lastSeen"/>: série ainda viva nesta sessão.</summary>
    public static List<HistorySegment> Expand(IReadOnlyList<HistoryRow> rows, long from, long to, long? lastSeen)
    {
        var list = new List<HistorySegment>();
        void Add(long start, long end, double? value)
        {
            start = Math.Max(start, from);
            end = Math.Min(end, to + 1);
            if (end > start) list.Add(new HistorySegment(start, end, value));
        }
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            long end = r.Ts + 1;
            if (i + 1 < rows.Count)
            {
                var next = rows[i + 1];
                if (!next.Break && next.Ts - r.Ts <= MaxHoldSeconds) end = next.Ts;
                Add(r.Ts, end, r.Value);
                Add(end, next.Ts, null);
            }
            else
            {
                if (lastSeen is long seen && seen >= r.Ts && seen - r.Ts <= MaxHoldSeconds) end = seen + 1;
                Add(r.Ts, end, r.Value);
            }
        }
        return list;
    }
}
