using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using FanLed.Desktop.Controls;
using FanLed.Desktop.Infrastructure;
using FanLed.Domain;
using FanLed.Storage;
using Microsoft.Win32;

namespace FanLed.Desktop.ViewModels;

public sealed class EventRow(DateTimeOffset utc, string kind, string message)
{
    public string Time { get; } = utc.ToLocalTime().ToString("dd/MM HH:mm:ss");
    public string Kind { get; } = kind;
    public string Message { get; } = message;
}

/// <summary>Série selecionável na página Histórico.</summary>
public sealed class HistorySeriesToggle(MainViewModel owner, string key, string label, Brush brush, bool on) : ObservableObject
{
    private bool _on = on;
    public string Key { get; } = key;
    public string Label { get; } = label;
    public Brush Brush { get; } = brush;
    public bool On { get => _on; set { if (Set(ref _on, value)) owner.RefreshHistoryCommand.Execute(null); } }
}

public sealed record SeriesSummary(string Label, Brush Brush, string Text);

/// <summary>Página Histórico (plano, seção 19): séries alinhadas no tempo, eventos sobrepostos e exportação com contexto.</summary>
public sealed partial class MainViewModel
{
    private Option<int> _historyPeriod = null!;
    private IReadOnlyList<ChartSeries> _tempSeries = [], _demandSeries = [], _rpmSeries = [];
    private IReadOnlyList<ChartEvent> _chartEvents = [];
    private DateTimeOffset _historyEnd = DateTimeOffset.UtcNow;
    private bool _historyLive = true;

    public ObservableCollection<EventRow> Events { get; } = [];
    public ObservableCollection<HistorySeriesToggle> HistoryToggles { get; } = [];
    public ObservableCollection<SeriesSummary> HistorySummaries { get; } = [];
    public IReadOnlyList<Option<int>> HistoryPeriods { get; } =
        [new(10, "10 min"), new(30, "30 min"), new(60, "1 h"), new(360, "6 h"), new(1440, "24 h")];
    public Option<int> HistoryPeriod
    {
        get => _historyPeriod;
        set { if (value is not null && Set(ref _historyPeriod, value)) { OnPropertyChanged(nameof(HistorySeconds)); RefreshHistory(); } }
    }
    public double HistorySeconds => (_historyPeriod?.Value ?? 30) * 60.0;
    public DateTimeOffset HistoryEnd { get => _historyEnd; private set => Set(ref _historyEnd, value); }
    public IReadOnlyList<ChartSeries> TempSeries { get => _tempSeries; private set => Set(ref _tempSeries, value); }
    public IReadOnlyList<ChartSeries> DemandSeries { get => _demandSeries; private set => Set(ref _demandSeries, value); }
    public IReadOnlyList<ChartSeries> RpmSeries { get => _rpmSeries; private set => Set(ref _rpmSeries, value); }
    public IReadOnlyList<ChartEvent> ChartEvents { get => _chartEvents; private set => Set(ref _chartEvents, value); }
    /// <summary>Atualiza a cada 2 s enquanto ligado.</summary>
    public bool HistoryLive { get => _historyLive; set => Set(ref _historyLive, value); }
    public ICommand RefreshEventsCommand { get; }
    public ICommand RefreshHistoryCommand { get; }
    public ICommand ExportHistoryCommand { get; }
    public ICommand ResetPeaksCommand { get; }
    public ICommand OpenDataFolderCommand { get; }

    private void EnsureHistoryToggles()
    {
        _historyPeriod ??= HistoryPeriods[1];
        if (HistoryToggles.Count > 0) return;
        foreach (var r in ThermalRoles.Temperatures)
            HistoryToggles.Add(new HistorySeriesToggle(this, "r:" + r, ThermalRoles.DisplayName(r), Palette.ForRole(r), r != ThermalRole.IGpu));
        foreach (var g in _host.Profile.Groups.Where(g => g.Mode == GroupMode.Simulated))
            HistoryToggles.Add(new HistorySeriesToggle(this, "g:" + g.Id, g.Name, GroupBrush(g.Id), g.Id is "radiador" or "lateral"));
        HistoryToggles.Add(new HistorySeriesToggle(this, "pump", "Bomba (RPM)", Palette.Accent, true));
        foreach (var c in _host.Settings.Connections.Where(c => c.GroupId != "bomba"))
            foreach (var t in c.Tachs())
            {
                var header = _host.Registry.Descriptor(t)?.CandidateName ?? t;
                HistoryToggles.Add(new HistorySeriesToggle(this, "t:" + t, $"RPM · {_host.Profile.FindGroup(c.GroupId)?.Name ?? c.GroupId} · {header}", GroupBrush(c.GroupId), false));
            }
    }

    private static Brush GroupBrush(string id) => id switch
    {
        "radiador" => Palette.FromHex("#4FC3F7"),
        "base" => Palette.FromHex("#FFD54F"),
        "lateral" => Palette.FromHex("#81C784"),
        "traseira" => Palette.FromHex("#F06292"),
        _ => Palette.FromHex("#B0BEC5"),
    };

    private void RefreshEvents()
    {
        Events.Clear();
        if (_host.History is null) return;
        foreach (var e in _host.History.RecentEvents()) Events.Add(new EventRow(e.Utc, e.Kind, e.Message));
    }

    private void RefreshHistory()
    {
        EnsureHistoryToggles();
        HistorySummaries.Clear();
        if (_host.History is null)
        {
            TempSeries = DemandSeries = RpmSeries = [];
            HistorySummaries.Add(new("Histórico", Palette.Dim, "desativado nas configurações"));
            return;
        }
        var to = DateTimeOffset.UtcNow;
        var from = to.AddSeconds(-HistorySeconds);
        HistoryEnd = to;
        // Agregação para manter o desenho leve: ~1 ponto a cada (janela/600) s.
        var bucket = Math.Max(1, HistorySeconds / 600);
        List<ChartPoint> Points(IReadOnlyList<HistoryPoint> pts) => Downsample(pts, to, bucket);

        var temps = new List<ChartSeries>(); var demand = new List<ChartSeries>(); var rpm = new List<ChartSeries>();
        foreach (var t in HistoryToggles.Where(t => t.On))
        {
            IReadOnlyList<HistoryPoint>? raw = null;
            string unit = "°C";
            if (t.Key.StartsWith("r:") && Enum.TryParse<ThermalRole>(t.Key[2..], out var role))
            {
                var b = _host.Settings.Bindings.FirstOrDefault(x => x.Role == role);
                if (b?.SensorId is not null) raw = _host.History.Query(b.SensorId, from, to);
                if (raw is not null) temps.Add(new ChartSeries(t.Label, t.Brush, Points(raw), unit));
            }
            else if (t.Key.StartsWith("g:"))
            {
                unit = "%";
                raw = _host.History.QueryDecisions(t.Key[2..], from, to);
                demand.Add(new ChartSeries(t.Label, t.Brush, Points(raw), unit));
            }
            else if (t.Key == "pump" || t.Key.StartsWith("t:"))
            {
                unit = "RPM";
                var id = t.Key == "pump"
                    ? _host.Settings.Bindings.FirstOrDefault(x => x.Role == ThermalRole.Pump)?.SensorId
                    : t.Key[2..];
                if (id is not null) { raw = _host.History.Query(id, from, to); rpm.Add(new ChartSeries(t.Label, t.Brush, Points(raw), unit)); }
            }
            HistorySummaries.Add(new(t.Label, t.Brush, raw is null ? "sem sensor mapeado" : Summary(raw, unit)));
        }
        TempSeries = temps; DemandSeries = demand; RpmSeries = rpm;
        ChartEvents = _host.History.QueryEvents(from, to).Select(e => new ChartEvent((e.Utc - to).TotalSeconds, $"{e.Kind}: {e.Message}")).ToList();
    }

    private static List<ChartPoint> Downsample(IReadOnlyList<HistoryPoint> pts, DateTimeOffset end, double bucket)
    {
        var list = new List<ChartPoint>();
        if (bucket <= 1.01) { foreach (var p in pts) list.Add(new((p.Utc - end).TotalSeconds, p.Value)); return list; }
        foreach (var g in pts.GroupBy(p => Math.Floor((p.Utc - end).TotalSeconds / bucket)))
        {
            var valid = g.Where(p => p.Value is not null).Select(p => p.Value!.Value).ToList();
            list.Add(new(g.Key * bucket, valid.Count == 0 ? null : valid.Max())); // máximo do intervalo: picos curtos não somem
        }
        return list;
    }

    private static string Summary(IReadOnlyList<HistoryPoint> pts, string unit)
    {
        var valid = pts.Where(p => p.Value is not null).Select(p => p.Value!.Value).OrderBy(v => v).ToList();
        if (valid.Count == 0) return $"{pts.Count} amostras, nenhuma válida";
        var gaps = pts.Count - valid.Count;
        var p95 = valid[(int)Math.Min(valid.Count - 1, Math.Ceiling(valid.Count * 0.95) - 1)];
        return $"mín {valid[0]:0.#} · mediana {valid[valid.Count / 2]:0.#} · p95 {p95:0.#} · máx {valid[^1]:0.#} {unit} · {valid.Count} válidas" + (gaps > 0 ? $" · {gaps} sem dados" : "");
    }

    /// <summary>CSV com cabeçalho de contexto (perfil, versão, origem dos sensores, limitações). Lacuna = célula vazia, nunca zero.</summary>
    private void ExportHistory()
    {
        if (_host.History is null) return;
        var dlg = new SaveFileDialog { FileName = $"fanled-historico-{DateTime.Now:yyyyMMdd-HHmm}.csv", Filter = "CSV (*.csv)|*.csv" };
        if (dlg.ShowDialog() != true) return;
        var to = DateTimeOffset.UtcNow;
        var from = to.AddSeconds(-HistorySeconds);
        var cols = new List<(string Name, Dictionary<long, double?> Data)>();
        var sb = new StringBuilder();
        sb.AppendLine($"# Fan & LED Control · exportação de histórico · {DateTimeOffset.Now:dd/MM/yyyy HH:mm:ss zzz}");
        sb.AppendLine($"# Perfil ativo: {_host.Profile.Name} v{_host.Profile.Version} · elevado: {(_host.Elevated ? "sim" : "não")}");
        sb.AppendLine("# Limitações: modo simulação, nenhum comando enviado ao hardware; células vazias = sem dados (nunca zero); horários em UTC.");
        foreach (var b in _host.Settings.Bindings.Where(b => b.SensorId is not null))
        {
            var d = _host.Registry.Descriptor(b.SensorId!);
            sb.AppendLine($"# {ThermalRoles.DisplayName(b.Role)} ← {d?.DisplayName ?? b.SensorId} [{b.SensorId}] · {(b.Verified ? "confirmado" : "não confirmado")}");
            cols.Add(($"{ThermalRoles.DisplayName(b.Role)} ({ThermalRoles.Unit(b.Role)})",
                _host.History.Query(b.SensorId!, from, to).GroupBy(p => p.Utc.ToUnixTimeSeconds()).ToDictionary(g => g.Key, g => g.Last().Value)));
        }
        foreach (var g in _host.Profile.Groups.Where(g => g.Mode == GroupMode.Simulated))
            cols.Add(($"{g.Name} saída (%)", _host.History.QueryDecisions(g.Id, from, to).GroupBy(p => p.Utc.ToUnixTimeSeconds()).ToDictionary(x => x.Key, x => x.Last().Value)));
        var inv = CultureInfo.InvariantCulture;
        sb.AppendLine("utc," + string.Join(",", cols.Select(c => $"\"{c.Name}\"")));
        foreach (var ts in cols.SelectMany(c => c.Data.Keys).Distinct().Order())
        {
            sb.Append(DateTimeOffset.FromUnixTimeSeconds(ts).ToString("yyyy-MM-ddTHH:mm:ssZ", inv));
            foreach (var c in cols) sb.Append(',').Append(c.Data.TryGetValue(ts, out var v) && v is double x ? x.ToString("0.###", inv) : "");
            sb.AppendLine();
        }
        sb.AppendLine("# Eventos");
        foreach (var e in _host.History.QueryEvents(from, to)) sb.AppendLine($"# {e.Utc.ToString("yyyy-MM-ddTHH:mm:ssZ", inv)} [{e.Kind}] {e.Message}");
        File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
        MessageBox.Show($"Exportado: {dlg.FileName}", "Histórico", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
