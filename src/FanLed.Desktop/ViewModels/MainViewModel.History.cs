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

/// <summary>Linha do resumo do período. Textos prontos para exibição ("—" = sem dados).</summary>
public sealed record SeriesSummary(string Label, Brush Brush, string Min, string Median, string P95, string Max, string Missing);

/// <summary>Página Histórico (plano, seção 19): séries alinhadas no tempo, eventos sobrepostos e exportação com contexto.</summary>
public sealed partial class MainViewModel
{
    private Option<int> _historyPeriod = null!;
    private IReadOnlyList<ChartSeries> _tempSeries = [], _demandSeries = [], _rpmSeries = [];
    private IReadOnlyList<ChartEvent> _chartEvents = [];
    private DateTimeOffset _historyEnd = DateTimeOffset.UtcNow;
    private bool _historyLive = true, _historyBusy, _historyAgain;
    private DateTime _historyNext;

    public ObservableCollection<EventRow> Events { get; } = [];
    public ObservableCollection<HistorySeriesToggle> HistoryToggles { get; } = [];
    public IEnumerable<HistorySeriesToggle> TempToggles => HistoryToggles.Where(t => t.Key.StartsWith("r:"));
    public IEnumerable<HistorySeriesToggle> DemandToggles => HistoryToggles.Where(t => t.Key.StartsWith("g:"));
    public IEnumerable<HistorySeriesToggle> RpmToggles => HistoryToggles.Where(t => t.Key == "pump" || t.Key.StartsWith("t:"));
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
    /// <summary>Acompanha o tempo real enquanto ligado, no ritmo em que surge um ponto novo no gráfico.</summary>
    public bool HistoryLive { get => _historyLive; set { if (Set(ref _historyLive, value) && value) RefreshHistory(); } }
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
        HistoryToggles.Add(new HistorySeriesToggle(this, "pump", "Bomba", Palette.Accent, true));
        foreach (var c in _host.Settings.Connections.Where(c => c.GroupId != "bomba"))
            foreach (var t in c.Tachs())
            {
                var header = _host.Registry.Descriptor(t)?.CandidateName ?? t;
                HistoryToggles.Add(new HistorySeriesToggle(this, "t:" + t, $"{(_host.Profile.FindGroup(c.GroupId)?.Name ?? c.GroupId).Split(' ')[0]} · {header}", GroupBrush(c.GroupId), false));
                OnPropertyChanged(nameof(HistoryPeriod));
        OnPropertyChanged(nameof(TempToggles)); OnPropertyChanged(nameof(DemandToggles)); OnPropertyChanged(nameof(RpmToggles));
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

    private sealed record HistoryRequest(HistorySeriesToggle Toggle, string Unit, string? Series, bool Group);
    private sealed record HistoryResult(HistoryRequest Request, List<ChartPoint> Points, HistoryStats? Stats);

    /// <summary>Lê e resume o período fora da thread da interface. Só com a página aberta.</summary>
    private void RefreshHistory() => RefreshHistory(onlyIfDue: false);

    private async void RefreshHistory(bool onlyIfDue)
    {
        if (_page != Pages.History) return;
        EnsureHistoryToggles();
        if (onlyIfDue && DateTime.UtcNow < _historyNext) return;
        if (_historyBusy) { _historyAgain |= !onlyIfDue; return; }
        if (_host.History is not { } store)
        {
            TempSeries = DemandSeries = RpmSeries = [];
            HistorySummaries.Clear();
            HistorySummaries.Add(new("Gravação desligada nas Configurações", Palette.Dim, "", "", "", "", ""));
            return;
        }

        var seconds = HistorySeconds;
        var to = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var from = to.AddSeconds(-seconds);
        var bucket = (int)Math.Max(1, seconds / 600); // ~600 pontos por linha, qualquer que seja o período
        var requests = HistoryToggles.Where(t => t.On).Select(t => t.Key switch
        {
            "pump" => new HistoryRequest(t, "RPM", BoundSensor(ThermalRole.Pump), false),
            ['t', ':', .. var id] => new HistoryRequest(t, "RPM", id, false),
            ['g', ':', .. var id] => new HistoryRequest(t, "%", id, true),
            ['r', ':', .. var role] => new HistoryRequest(t, "°C", BoundSensor(Enum.Parse<ThermalRole>(role)), false),
            _ => new HistoryRequest(t, "", null, false),
        }).ToList();

        _historyBusy = true;
        try
        {
            var (results, events) = await Task.Run(() =>
            {
                var list = requests.Select(r =>
                {
                    IReadOnlyList<HistorySegment> segments = r.Series is null ? []
                        : r.Group ? store.DecisionSegments(r.Series, from, to) : store.Segments(r.Series, from, to);
                    var points = HistoryChart.Buckets(segments, bucket).Select(p => new ChartPoint((p.Utc - to).TotalSeconds, p.Value)).ToList();
                    return new HistoryResult(r, points, HistoryStats.From(segments));
                }).ToList();
                var ev = store.QueryEvents(from, to).Select(e => new ChartEvent((e.Utc - to).TotalSeconds, $"{e.Kind}: {e.Message}")).ToList();
                return (list, ev);
            });
            if (seconds != HistorySeconds) { _historyAgain = true; return; }
            HistoryEnd = to;
            List<ChartSeries> Of(string unit) => results.Where(r => r.Request.Unit == unit && r.Points.Count > 0)
                .Select(r => new ChartSeries(r.Request.Toggle.Label, r.Request.Toggle.Brush, r.Points, unit)).ToList();
            TempSeries = Of("°C"); DemandSeries = Of("%"); RpmSeries = Of("RPM");
            ChartEvents = events;
            var summaries = results.Select(Summary).ToList();
            if (!summaries.SequenceEqual(HistorySummaries))
            {
                HistorySummaries.Clear();
                foreach (var s in summaries) HistorySummaries.Add(s);
            }
        }
        catch (Exception ex)
        {
            HistorySummaries.Clear();
            HistorySummaries.Add(new("Não foi possível ler o histórico: " + ex.Message, Palette.Bad, "", "", "", "", ""));
        }
        finally
        {
            _historyBusy = false;
            _historyNext = DateTime.UtcNow.AddSeconds(Math.Clamp(bucket, 2, 60));
        }
        if (_historyAgain) { _historyAgain = false; RefreshHistory(); }
    }

    private string? BoundSensor(ThermalRole role) => _host.Settings.Bindings.FirstOrDefault(b => b.Role == role)?.SensorId;

    private static SeriesSummary Summary(HistoryResult r)
    {
        var (label, brush) = (r.Request.Toggle.Label, r.Request.Toggle.Brush);
        if (r.Stats is not { } s) return new(label, brush, "—", "—", "—", "—", r.Request.Series is null ? "sem sensor escolhido" : "sem dados no período");
        string F(double v) => r.Request.Unit == "RPM" ? $"{v:N0}" : r.Request.Unit == "%" ? $"{v:0}%" : $"{v:0.0}°";
        return new(label, brush, F(s.Min), F(s.Median), F(s.P95), F(s.Max), s.MissingSeconds < 60 ? "" : $"{Duration(s.MissingSeconds)} sem dados");
    }

    private static string Duration(long seconds) => seconds < 3600 ? $"{seconds / 60} min" : $"{seconds / 3600} h {seconds % 3600 / 60:00} min";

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
        sb.AppendLine("# Saída (%) = velocidade calculada pelo perfil; células vazias = sem dados (nunca zero); horários em UTC.");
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
