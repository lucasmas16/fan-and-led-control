using System.Globalization;
using System.Text;

namespace FanLed.Control;

/// <summary>
/// Programas conhecidos por escrever nos registradores de ventoinha da placa. Com um deles aberto, o canal pode ser
/// reescrito por fora (no X870E o GCC reaplica as ventoinhas no logon). O serviço só avisa: não fecha programas (plano, §16).
/// </summary>
public static class FanSoftware
{
    public static readonly IReadOnlyList<string> KnownWriters = ["GCC", "FanControl", "SpeedFan", "ArgusMonitor"];

    public static IReadOnlyList<string> Detect(IEnumerable<string> processNames) =>
        processNames.Where(n => KnownWriters.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Select(n => KnownWriters.First(k => k.Equals(n, StringComparison.OrdinalIgnoreCase)))
            .Distinct().Order().ToList();
}

/// <summary>
/// Resumo por minuto para o soak test (plano, §20), gravado pelo próprio serviço — não depende do app aberto.
/// Uma linha "_sistema" por minuto prova que o serviço estava vivo; canais só aparecem nos minutos em que estiveram
/// controlados ou em falha.
/// </summary>
public sealed class SoakRecorder
{
    public const string Header = "minuto;canal;grupo;amostras;controlado_s;falha_s;cmd_min;cmd_max;rpm_min;rpm_med;rpm_max;cpu_max;cpu_med";

    private sealed class Acc
    {
        public string Group = "";
        public int Samples, Controlled, Faulted;
        public double CmdMin = double.MaxValue, CmdMax = double.MinValue, RpmMin = double.MaxValue, RpmMax = double.MinValue, RpmSum;
        public int RpmCount;
    }

    private DateTime? _minute;
    private readonly Dictionary<string, Acc> _channels = [];
    private int _ticks;
    private double _cpuMax = double.MinValue, _cpuSum;
    private int _cpuCount;

    /// <summary>Acumula um ciclo. Quando o minuto vira, devolve as linhas do minuto anterior (senão, vazio).</summary>
    public IReadOnlyList<string> Add(DateTime localNow, double? cpu, IReadOnlyList<ChannelStatus> channels)
    {
        var minute = new DateTime(localNow.Year, localNow.Month, localNow.Day, localNow.Hour, localNow.Minute, 0, localNow.Kind);
        IReadOnlyList<string> flushed = [];
        if (_minute is DateTime m && minute != m) flushed = Flush();
        _minute = minute;

        _ticks++;
        if (cpu is double c) { _cpuMax = Math.Max(_cpuMax, c); _cpuSum += c; _cpuCount++; }
        foreach (var ch in channels)
        {
            if (ch.State == ChannelState.Firmware && !_channels.ContainsKey(ch.Header)) continue;
            if (!_channels.TryGetValue(ch.Header, out var a)) _channels[ch.Header] = a = new Acc { Group = ch.Group };
            a.Samples++;
            if (ch.State == ChannelState.Controlled) a.Controlled++;
            if (ch.State == ChannelState.Faulted) a.Faulted++;
            if (ch.Commanded is double cmd) { a.CmdMin = Math.Min(a.CmdMin, cmd); a.CmdMax = Math.Max(a.CmdMax, cmd); }
            if (ch.Rpm is double r) { a.RpmMin = Math.Min(a.RpmMin, r); a.RpmMax = Math.Max(a.RpmMax, r); a.RpmSum += r; a.RpmCount++; }
        }
        return flushed;
    }

    /// <summary>Fecha o minuto corrente (ex.: ao encerrar o serviço).</summary>
    public IReadOnlyList<string> Flush()
    {
        if (_minute is not DateTime m || _ticks == 0) return [];
        var ts = m.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        string N(double v) => v is double.MaxValue or double.MinValue ? "" : v.ToString("0.#", CultureInfo.InvariantCulture);
        var cpuMed = _cpuCount > 0 ? _cpuSum / _cpuCount : double.MinValue;
        var lines = new List<string> { $"{ts};_sistema;;{_ticks};;;;;;;;{N(_cpuMax)};{N(cpuMed)}" };
        foreach (var (header, a) in _channels.OrderBy(kv => kv.Key))
            lines.Add($"{ts};{header};{a.Group};{a.Samples};{a.Controlled};{a.Faulted};{N(a.CmdMin)};{N(a.CmdMax)};" +
                      $"{N(a.RpmMin)};{N(a.RpmCount > 0 ? a.RpmSum / a.RpmCount : double.MinValue)};{N(a.RpmMax)};;");
        _channels.Clear();
        _ticks = 0; _cpuMax = double.MinValue; _cpuSum = 0; _cpuCount = 0;
        _minute = null;
        return lines;
    }

    public static string FileFor(string logsDir, DateTime localDay) =>
        Path.Combine(logsDir, $"minuto-{localDay:yyyyMMdd}.csv");
}

/// <summary>Relatório do soak test a partir dos arquivos por minuto e do log do serviço.</summary>
public static class SoakReport
{
    private sealed class Ch
    {
        public string Group = "";
        public int Minutes, ControlledS, FaultedS;
        public double CmdMin = double.MaxValue, CmdMax = double.MinValue, RpmMin = double.MaxValue, RpmMax = double.MinValue, RpmWeighted;
        public int RpmWeight;
    }

    public static string Build(IEnumerable<string> csvLines, IEnumerable<string> logLines, DateTime from, DateTime to)
    {
        var inv = CultureInfo.InvariantCulture;
        var minutes = new SortedSet<DateTime>();
        var channels = new SortedDictionary<string, Ch>();
        double cpuMax = double.MinValue, cpuSum = 0; int cpuN = 0;

        foreach (var line in csvLines)
        {
            var f = line.Split(';');
            if (f.Length < 13 || !DateTime.TryParseExact(f[0], "yyyy-MM-dd HH:mm", inv, DateTimeStyles.None, out var ts)) continue;
            if (ts < from || ts > to) continue;
            double? D(string s) => double.TryParse(s, NumberStyles.Float, inv, out var v) ? v : null;
            if (f[1] == "_sistema")
            {
                minutes.Add(ts);
                if (D(f[11]) is double mx) cpuMax = Math.Max(cpuMax, mx);
                if (D(f[12]) is double md) { cpuSum += md; cpuN++; }
                continue;
            }
            if (!channels.TryGetValue(f[1], out var c)) channels[f[1]] = c = new Ch { Group = f[2] };
            c.Minutes++;
            c.ControlledS += (int)(D(f[4]) ?? 0);
            c.FaultedS += (int)(D(f[5]) ?? 0);
            if (D(f[6]) is double cmin) c.CmdMin = Math.Min(c.CmdMin, cmin);
            if (D(f[7]) is double cmax) c.CmdMax = Math.Max(c.CmdMax, cmax);
            if (D(f[8]) is double rmin) c.RpmMin = Math.Min(c.RpmMin, rmin);
            if (D(f[10]) is double rmax) c.RpmMax = Math.Max(c.RpmMax, rmax);
            if (D(f[9]) is double rmed && D(f[3]) is double n) { c.RpmWeighted += rmed * n; c.RpmWeight += (int)n; }
        }

        // Antes do primeiro resumo não há como saber se o serviço estava ativo: o período começa nele.
        var requestedFrom = from;
        if (minutes.Count > 0 && minutes.Min > from) from = minutes.Min;

        var events = new List<(DateTime Ts, string Msg)>();
        foreach (var line in logLines)
        {
            if (line.Length < 20 || !DateTime.TryParseExact(line[..19], "yyyy-MM-dd HH:mm:ss", inv, DateTimeStyles.None, out var ts)) continue;
            if (ts >= from && ts <= to.AddMinutes(1)) events.Add((ts, line[20..]));
        }

        int Count(string s) => events.Count(e => e.Msg.Contains(s, StringComparison.Ordinal));
        var faults = events.Where(e => e.Msg.Contains("devolvido ao firmware", StringComparison.Ordinal) &&
                                       !IsPlannedRelease(e.Msg)).ToList();
        var attention = events.Where(e => e.Msg.StartsWith("ATENÇÃO", StringComparison.Ordinal) ||
                                          e.Msg.StartsWith("erro no ciclo", StringComparison.Ordinal) ||
                                          e.Msg.StartsWith("Exceção", StringComparison.Ordinal) ||
                                          e.Msg.Contains("falha ao aplicar", StringComparison.Ordinal)).ToList();
        var writers = events.Where(e => e.Msg.StartsWith("Programa de ventoinha aberto", StringComparison.Ordinal)).ToList();

        var total = Math.Max(1, (int)Math.Round((to - from).TotalMinutes));
        var (gapStart, gapLen) = LongestGap(minutes, from, to);

        var sb = new StringBuilder();
        sb.AppendLine($"Fan & LED Control · relatório de estabilidade (soak test) · {from:dd/MM HH:mm} → {to:dd/MM HH:mm}");
        if (from > requestedFrom) sb.AppendLine($"(resumos por minuto só existem a partir de {from:dd/MM HH:mm}; o período começa aí)");
        sb.AppendLine();
        sb.AppendLine($"Serviço com ciclos em {minutes.Count} de {total} minutos ({100.0 * minutes.Count / total:0.#} %)." +
                      (gapLen > 1 ? $" Maior lacuna: {gapLen} min a partir de {gapStart:dd/MM HH:mm}." : ""));
        if (cpuN > 0) sb.AppendLine($"CPU (Tctl/Tdie): média {cpuSum / cpuN:0.0} °C, máxima {cpuMax:0.0} °C.");
        sb.AppendLine($"Inícios do serviço: {Count("Serviço iniciado")} · encerramentos: {Count("Serviço encerrado")} · " +
                      $"suspensões: {Count("Suspensão: canais")} · retomadas: {Count("Retomada: hardware reidentificado")}");
        sb.AppendLine();
        if (channels.Count == 0) sb.AppendLine("Nenhum canal esteve sob controle no período.");
        foreach (var (header, c) in channels)
        {
            string N(double v, string fmt = "0") => v is double.MaxValue or double.MinValue ? "—" : v.ToString(fmt, inv);
            sb.AppendLine($"{header} ({c.Group}): controlado {c.ControlledS / 60.0:0} min, em falha {c.FaultedS / 60.0:0} min; " +
                          $"duty {N(c.CmdMin)}–{N(c.CmdMax)} %; RPM mín {N(c.RpmMin)}, médio " +
                          $"{(c.RpmWeight > 0 ? (c.RpmWeighted / c.RpmWeight).ToString("0", inv) : "—")}, máx {N(c.RpmMax)}");
        }
        sb.AppendLine();
        sb.AppendLine(faults.Count == 0 ? "Devoluções por falha: nenhuma." : $"Devoluções por falha: {faults.Count}");
        foreach (var e in faults) sb.AppendLine($"  {e.Ts:dd/MM HH:mm:ss} {e.Msg}");
        if (attention.Count > 0) { sb.AppendLine($"Avisos e erros: {attention.Count}"); foreach (var e in attention) sb.AppendLine($"  {e.Ts:dd/MM HH:mm:ss} {e.Msg}"); }
        if (writers.Count > 0) { sb.AppendLine("Outros programas de ventoinha abertos:"); foreach (var e in writers) sb.AppendLine($"  {e.Ts:dd/MM HH:mm:ss} {e.Msg}"); }
        sb.AppendLine();
        var ok = faults.Count == 0 && attention.Count == 0 && channels.Values.All(c => c.FaultedS == 0);
        sb.AppendLine(ok
            ? "Resultado: sem falhas no período."
            : "Resultado: ATENÇÃO — houve falhas ou avisos; veja acima antes de ampliar o controle.");
        return sb.ToString();
    }

    /// <summary>Devoluções planejadas (pedido do app, parada, suspensão, retomada) não contam como falha.</summary>
    public static bool IsPlannedRelease(string msg) =>
        msg.Contains("(pedido pelo app)", StringComparison.Ordinal) || msg.Contains("(serviço encerrado)", StringComparison.Ordinal) ||
        msg.Contains("(suspensão)", StringComparison.Ordinal) || msg.Contains("(retomada", StringComparison.Ordinal) ||
        msg.Contains("(controle desligado", StringComparison.Ordinal) || msg.Contains("(serviço reiniciando", StringComparison.Ordinal);

    private static (DateTime Start, int Minutes) LongestGap(SortedSet<DateTime> minutes, DateTime from, DateTime to)
    {
        var best = (Start: from, Minutes: 0);
        var prev = from.AddMinutes(-1);
        foreach (var m in minutes.Append(to.AddMinutes(1)))
        {
            var gap = (int)Math.Round((m - prev).TotalMinutes) - 1;
            if (gap > best.Minutes) best = (prev.AddMinutes(1), gap);
            prev = m;
        }
        return best;
    }
}
