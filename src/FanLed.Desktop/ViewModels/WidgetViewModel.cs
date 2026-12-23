using System.Collections.ObjectModel;
using System.Windows.Media;
using FanLed.Control;
using FanLed.Desktop.Controls;
using FanLed.Desktop.Infrastructure;
using FanLed.Desktop.Services;
using FanLed.Domain;
using FanLed.Engine;
using FanLed.Storage;

namespace FanLed.Desktop.ViewModels;

/// <summary>Célula do widget compacto horizontal (RAM compacta = maior dos dois módulos).</summary>
public sealed class CompactCell : ObservableObject
{
    private string _value = "—";
    private Brush _brush = Palette.Dim;
    private Brush _quality = Palette.Stale;
    public required string Label { get; init; }
    public required ThermalRole[] Roles { get; init; }
    public string Value { get => _value; set => Set(ref _value, value); }
    public Brush ValueBrush { get => _brush; set => Set(ref _brush, value); }
    public Brush QualityBrush { get => _quality; set => Set(ref _quality, value); }
}

/// <summary>Estado compartilhado entre widget e painel, atualizado a 1 Hz.</summary>
public sealed class LiveViewModel : ObservableObject
{
    private readonly MonitoringHost _host;
    /// <summary>Linhas do gráfico do widget. A RAM é o módulo mais quente a cada segundo.</summary>
    private sealed record ChartLine(string Label, ThermalRole[] Roles, Brush Brush)
    {
        public Queue<(DateTimeOffset t, double? v)> Points { get; } = new();
    }
    private readonly ChartLine[] _lines =
    [
        new("CPU", [ThermalRole.Cpu], Palette.ForRole(ThermalRole.Cpu)),
        new("GPU", [ThermalRole.Gpu], Palette.ForRole(ThermalRole.Gpu)),
        new("RAM", [ThermalRole.Ram1, ThermalRole.Ram2], Palette.ForRole(ThermalRole.Ram1)),
        new("VRM", [ThermalRole.VrmMos], Palette.ForRole(ThermalRole.VrmMos)),
    ];
    private string _dominantText = "Aguardando leituras…";
    private string _demandReason = "";
    private double _demandValue;
    private string _demandText = "—";
    private Brush _demandBrush = Palette.Accent;
    private string _profileName = "";
    private Brush _lightBrush = Palette.Stale;
    private string _lightSource = "";
    private string _lightModeText = "LED";
    private double? _lightPosition;
    private Brush _lightGradient = Palette.Stale;
    private string _statusText = "";
    private string _statusKind = "";
    private bool _hasWarning;
    private string _trayText = "Fan & LED Control";
    private string _fansText = "RPM não mapeado";
    private ThermalColorMapper? _mapper;
    private Profile? _mapperProfile;
    private IReadOnlyList<ChartSeries> _chartSeries = [];
    private string _machineSummary = "";
    private int _tick;

    public LiveViewModel(MonitoringHost host)
    {
        _host = host;
        foreach (var role in ThermalRoles.Temperatures)
            Rows.Add(new RoleRowViewModel(role));
        Pump = new RoleRowViewModel(ThermalRole.Pump);
        Cells.Add(new CompactCell { Label = "CPU", Roles = [ThermalRole.Cpu] });
        Cells.Add(new CompactCell { Label = "GPU", Roles = [ThermalRole.Gpu] });
        Cells.Add(new CompactCell { Label = "iGPU", Roles = [ThermalRole.IGpu] });
        Cells.Add(new CompactCell { Label = "RAM", Roles = [ThermalRole.Ram1, ThermalRole.Ram2] });
        Cells.Add(new CompactCell { Label = "MOS", Roles = [ThermalRole.VrmMos] });
        ApplyVisibility();
    }

    public ObservableCollection<RoleRowViewModel> Rows { get; } = [];
    public RoleRowViewModel Pump { get; }
    public ObservableCollection<GroupRowViewModel> Groups { get; } = [];
    public ObservableCollection<ProviderRowViewModel> Providers { get; } = [];
    public ObservableCollection<CompactCell> Cells { get; } = [];
    public IEnumerable<CompactCell> VisibleCells => Cells.Where(c => c.Roles.Any(r => _host.Settings.Widget.VisibleRoles.Contains(r)));
    public IEnumerable<GroupRowViewModel> FanGroups => Groups.Where(g => !g.IsPump);

    public string DominantText { get => _dominantText; private set => Set(ref _dominantText, value); }
    /// <summary>"CPU está determinando a curva".</summary>
    public string DemandReason { get => _demandReason; private set => Set(ref _demandReason, value); }
    public double DemandValue { get => _demandValue; private set => Set(ref _demandValue, value); }
    public string DemandText { get => _demandText; private set => Set(ref _demandText, value); }
    public Brush DemandBrush { get => _demandBrush; private set => Set(ref _demandBrush, value); }
    public string ProfileName { get => _profileName; private set => Set(ref _profileName, value); }
    public Brush LightBrush { get => _lightBrush; private set => Set(ref _lightBrush, value); }
    public string LightSource { get => _lightSource; private set => Set(ref _lightSource, value); }
    public string LightModeText { get => _lightModeText; private set => Set(ref _lightModeText, value); }
    /// <summary>Posição 0–100 da cor atual na paleta (null = sem dados).</summary>
    public double? LightPosition { get => _lightPosition; private set => Set(ref _lightPosition, value); }
    public Brush LightGradient { get => _lightGradient; private set => Set(ref _lightGradient, value); }
    private IReadOnlyList<ColorStop> _lightStops = [];
    public IReadOnlyList<ColorStop> LightStops { get => _lightStops; private set => Set(ref _lightStops, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    /// <summary>Tipo do aviso: evento térmico, hardware/driver, perfil não aplicado, sensor indisponível.</summary>
    public string StatusKind { get => _statusKind; private set => Set(ref _statusKind, value); }
    public bool HasWarning { get => _hasWarning; private set => Set(ref _hasWarning, value); }
    public string TrayText { get => _trayText; private set => Set(ref _trayText, value); }
    public string FansText { get => _fansText; private set => Set(ref _fansText, value); }
    public IReadOnlyList<ChartSeries> ChartSeries { get => _chartSeries; private set => Set(ref _chartSeries, value); }
    public string MachineSummary { get => _machineSummary; private set => Set(ref _machineSummary, value); }
    public HostState? State { get; private set; }

    // ---------- Controle real (serviço) ----------
    private ControlServiceStatus? _control;
    private string _controlText = "Verificando o serviço…", _controlDetail = "";
    private Brush _controlBrush = Palette.Stale;
    /// <summary>Último estado informado pelo serviço; null = serviço não respondeu.</summary>
    public ControlServiceStatus? Control { get => _control; private set => Set(ref _control, value); }
    /// <summary>Quem está mandando nas ventoinhas agora, em uma frase curta.</summary>
    public string ControlText { get => _controlText; private set => Set(ref _controlText, value); }
    public string ControlDetail { get => _controlDetail; private set => Set(ref _controlDetail, value); }
    public Brush ControlBrush { get => _controlBrush; private set => Set(ref _controlBrush, value); }
    private bool _controlProblem;

    /// <summary>O serviço está instalado e ainda iniciando.</summary>
    public bool WaitingService { get; private set; }

    public void SetControl(ControlServiceStatus? s, bool waiting = false)
    {
        Control = s;
        WaitingService = waiting && s is null;
        if (WaitingService)
        {
            _controlProblem = false;
            (ControlText, ControlBrush) = ("Conectando ao serviço…", Palette.Unverified);
            ControlDetail = "O serviço de controle está iniciando. As leituras aparecem em instantes.";
            DemandReason = "";
            return;
        }
        var controlled = s?.Channels.Count(c => c.State == ChannelState.Controlled) ?? 0;
        var faulted = s?.Channels.Where(c => c.State == ChannelState.Faulted).Select(c => c.Header.Split(' ')[0]).ToList() ?? [];
        var lights = s is null ? "" : s.LightingEnabled ? s.LightingMessage is { } m ? $"luzes: {m}" : "luzes pelo serviço" : "luzes com o efeito da placa";
        var stuck = s?.LastCycleAt is DateTimeOffset t && DateTimeOffset.Now - t > TimeSpan.FromSeconds(8);
        _controlProblem = s is null || stuck || faulted.Count > 0;
        (ControlText, ControlBrush) = s switch
        {
            null => ("Serviço parado · BIOS no controle", Palette.Bad),
            _ when stuck => ("Serviço travado", Palette.Bad),
            _ when faulted.Count > 0 => ($"Falha em {string.Join(", ", faulted)}", Palette.Bad),
            { ControlEnabled: false } => ("Ventoinhas com a BIOS", Palette.Stale),
            _ when controlled > 0 => ("Controlando as ventoinhas", Palette.Ok),
            _ => ("Aguardando para assumir as ventoinhas", Palette.Unverified),
        };
        ControlDetail = s switch
        {
            null => "O serviço de controle não respondeu. A BIOS cuida das ventoinhas até ele voltar.",
            _ when stuck => "O ciclo de controle parou de responder. Reinicie o serviço.",
            _ when faulted.Count > 0 => "Esses conectores voltaram para a BIOS por segurança. Veja em Configurações.",
            _ => $"{controlled} de {s.Channels.Count} conectores sob controle · {lights}",
        };
        if (s?.OtherFanSoftware is { Count: > 0 } other)
        {
            _controlProblem = true;
            ControlDetail = $"{string.Join(", ", other)} está aberto e pode disputar as ventoinhas. Feche esse programa.";
            ControlBrush = Palette.Unverified;
        }
    }
    public bool Elevated => _host.Elevated;

    // ---------- Preferências do widget (seção 11) ----------
    private WidgetSettings W => _host.Settings.Widget;
    public WidgetLayout Layout { get => W.Layout; set { if (W.Layout != value) { W.Layout = value; Changed(); OnPropertyChanged(nameof(IsExpanded)); OnPropertyChanged(nameof(IsVertical)); OnPropertyChanged(nameof(IsHorizontal)); } } }
    public bool IsExpanded => W.Layout == WidgetLayout.Expanded;
    public bool IsVertical => W.Layout == WidgetLayout.Vertical;
    public bool IsHorizontal => W.Layout == WidgetLayout.Horizontal;
    public bool Topmost { get => W.Topmost; set { if (W.Topmost != value) { W.Topmost = value; Changed(); } } }
    public double Scale { get => W.Scale; set { var v = Math.Clamp(value, 1, 2.5); if (W.Scale != v) { W.Scale = v; Changed(); } } }
    public double WidgetOpacity { get => W.Opacity; set { var v = Math.Clamp(value, 0.3, 1); if (W.Opacity != v) { W.Opacity = v; Changed(); } } }
    public bool NoTransparency { get => W.NoTransparency; set { if (W.NoTransparency != value) { W.NoTransparency = value; Changed(); OnPropertyChanged(nameof(WidgetBackground)); } } }
    public bool ShowChart { get => W.ShowChart; set { if (W.ShowChart != value) { W.ShowChart = value; Changed(); } } }
    public bool ShowGroups { get => W.ShowGroups; set { if (W.ShowGroups != value) { W.ShowGroups = value; Changed(); } } }
    public int ChartMinutes { get => W.ChartMinutes; set { var v = Math.Clamp(value, 1, 60); if (W.ChartMinutes != v) { W.ChartMinutes = v; Changed(); OnPropertyChanged(nameof(ChartSeconds)); } } }
    public double ChartSeconds => W.ChartMinutes * 60.0;
    public Brush WidgetBackground => W.NoTransparency ? Opaque : Translucent;
    private static readonly Brush Opaque = Frozen(Color.FromRgb(0x14, 0x19, 0x20));
    private static readonly Brush Translucent = Frozen(Color.FromArgb(0xE6, 0x14, 0x19, 0x20));
    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    private void Changed([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        OnPropertyChanged(name);
        _host.SaveSettings();
        WidgetSettingsChanged?.Invoke();
    }

    /// <summary>O widget está na tela: só então o gráfico dele é montado.</summary>
    public bool WidgetActive { get; set; }

    /// <summary>Disparado quando uma preferência do widget muda (o widget reaplica topo/opacidade).</summary>
    public event Action? WidgetSettingsChanged;

    public void ApplyVisibility()
    {
        var visible = W.VisibleRoles;
        foreach (var r in Rows) r.IsVisible = visible.Contains(r.Role);
        OnPropertyChanged(nameof(VisibleCells));
    }

    /// <summary>Pré-carrega o gráfico com os últimos minutos do histórico gravado.</summary>
    public void Prefill()
    {
        if (_host.History is null) return;
        var to = DateTimeOffset.UtcNow;
        var from = to.AddMinutes(-60);
        foreach (var line in _lines)
        {
            try
            {
                var merged = new SortedDictionary<DateTimeOffset, double?>();
                foreach (var b in _host.Settings.Bindings.Where(b => b.SensorId is not null && line.Roles.Contains(b.Role)))
                    foreach (var p in _host.History.Query(b.SensorId!, from, to))
                        merged[p.Utc] = merged.GetValueOrDefault(p.Utc) is double other && !(p.Value > other) ? other : p.Value;
                foreach (var (t, v) in merged) line.Points.Enqueue((t, v));
            }
            catch { /* histórico é opcional */ }
        }
    }

    public void Update(HostState s)
    {
        State = s;
        _tick++;
        var demandByRole = new Dictionary<ThermalRole, double>();
        var criticalByRole = new HashSet<ThermalRole>();
        foreach (var c in s.Engine?.Curves ?? [])
        {
            if (c.InputRole is not ThermalRole role || c.Demand is not double d) continue;
            demandByRole[role] = Math.Max(demandByRole.GetValueOrDefault(role), d);
            if (c.CriticalTriggered) criticalByRole.Add(role);
        }

        foreach (var row in Rows)
        {
            var reading = s.Snapshot.Get(row.Role);
            row.Update(reading, _host.Registry, demandByRole.TryGetValue(row.Role, out var dd) ? dd : null, criticalByRole.Contains(row.Role));
            if (s.WaitingService) row.ShowWaiting();
            if (_tick % 5 == 1 && reading.SensorId is { } sid && _host.Registry.Descriptor(sid) is { } desc) row.Hardware = ShortHardware(desc.HardwareName);
        }
        foreach (var line in _lines)
        {
            line.Points.Enqueue((s.Snapshot.Utc, Rows.Where(r => line.Roles.Contains(r.Role)).Max(r => r.Current)));
            while (line.Points.Count > 0 && line.Points.Peek().t < s.Snapshot.Utc.AddMinutes(-60)) line.Points.Dequeue();
        }
        SetControl(s.Control, s.WaitingService);
        Pump.Update(s.Snapshot.Get(ThermalRole.Pump), _host.Registry);
        UpdateCells();

        if (!ReferenceEquals(_mapperProfile, s.Profile))
        {
            _mapper = new ThermalColorMapper(s.Profile.Lighting);
            _mapperProfile = s.Profile;
            LightGradient = Palette.Gradient(s.Profile.Lighting.Stops);
            LightStops = s.Profile.Lighting.Stops.ToList();
        }

        ProfileName = s.Profile.Name;
        if (s.Engine is not null)
        {
            if (Groups.Count != s.Engine.Groups.Count || Groups.Select(g => g.Id).Except(s.Engine.Groups.Select(g => g.GroupId)).Any())
            {
                Groups.Clear();
                foreach (var g in s.Engine.Groups)
                    Groups.Add(new GroupRowViewModel(g.GroupId, g.GroupName) { IsPump = g.Mode == GroupMode.MonitorOnly && s.Profile.FindGroup(g.GroupId)?.Kind == ChannelKind.Pump });
                OnPropertyChanged(nameof(FanGroups));
            }
            foreach (var g in s.Engine.Groups)
            {
                var row = Groups.First(x => x.Id == g.GroupId);
                row.Update(g, _mapper, s.Control);
                row.UpdateConnection(_host.Settings.Connections.FirstOrDefault(c => c.GroupId == g.GroupId), _host.Registry);
            }

            var top = s.Engine.Groups.Where(g => g.Mode != GroupMode.MonitorOnly && g.Output is not null)
                .OrderByDescending(g => g.Aggregated ?? g.Output).FirstOrDefault();
            DominantText = top switch
            {
                null => "Sem demanda calculada",
                { CriticalOverride: true } => $"Temperatura crítica · {top.GroupName} {top.Output:0}%",
                { FallbackActive: true } => $"Sem sensor · {top.GroupName} {top.Output:0}% por segurança",
                _ => $"Exigindo ventilação: {top.DominantName ?? "—"} · {top.Aggregated:0}%",
            };
            // Mesmo número mostrado nos grupos: a maior velocidade em uso (ou a que a curva pediria, sem o serviço).
            DemandValue = Groups.Where(g => !g.IsPump).Select(g => g.Output).DefaultIfEmpty(0).Max();
            DemandText = top is null ? "—" : $"{DemandValue:0}%";
            DemandReason = top switch
            {
                null => "sem demanda calculada",
                { CriticalOverride: true } => "temperatura crítica: ventilação máxima",
                { FallbackActive: true } => "sensor ausente: ventilação de segurança",
                _ => $"{ShortName(top.DominantName)} está pedindo mais ventilação",
            };
            DemandBrush = top is { CriticalOverride: true } or { FallbackActive: true } ? Palette.Bad
                : _mapper is not null ? Palette.FromRgb(_mapper.PaletteAt(DemandValue)) : Palette.Accent;
        }

        var rpms = Groups.Where(g => !g.IsPump && g.Rpm is not null).Select(g => g.Rpm!.Value).ToList();
        FansText = rpms.Count == 0 ? "RPM não mapeado" : $"{rpms.Average():N0} RPM (média)";

        LightBrush = Palette.FromRgb(s.Light.Color);
        LightPosition = s.Light.Position;
        LightSource = s.Light.Alert ? "Iluminação: ALERTA TÉRMICO" : s.Light.NoData ? "Iluminação: sem dados (cor neutra)" : $"Iluminação: {s.Light.Source}";
        LightModeText = "LED · " + (s.Profile.Lighting.Effect switch
        {
            LightingEffect.Static => "cor fixa",
            LightingEffect.Breathing => "respiração",
            LightingEffect.Rainbow => "arco-íris",
            _ => s.Profile.Lighting.Mode switch
            {
                LightingMode.CombinedDemand => "demanda",
                LightingMode.ComponentTemperature => "temperatura",
                _ => "cor fixa",
            },
        });

        if (Providers.Count != s.Providers.Count || Providers.Zip(s.Providers).Any(p => p.First.Raw != p.Second.State || p.First.Message != p.Second.Message))
        {
            Providers.Clear();
            foreach (var p in s.Providers) Providers.Add(new ProviderRowViewModel(p));
        }

        UpdateStatus(s);
        if (WidgetActive && IsExpanded && ShowChart && (_tick % 2 == 1 || ChartSeries.Count == 0)) BuildChart(s.Snapshot.Utc);

        string T(ThermalRole role) => s.Snapshot.Get(role) is { Value: double v } r && r.IsUsable(true) ? $"{v:0}°" : "—";
        var tray = $"CPU {T(ThermalRole.Cpu)} · GPU {T(ThermalRole.Gpu)} · {s.Profile.Name}";
        TrayText = tray.Length > 63 ? tray[..63] : tray;
        if (_tick % 10 == 1) MachineSummary = BuildMachineSummary();
    }

    /// <summary>Avisos distinguem evento térmico, driver/hardware, perfil não aplicado e sensor indisponível (seção 11).</summary>
    private void UpdateStatus(HostState s)
    {
        if (WaitingService)
        {
            StatusKind = "";
            StatusText = ControlText;
            HasWarning = false;
            return;
        }
        var thermal = s.Engine?.Groups.FirstOrDefault(g => g.CriticalOverride || g.FallbackActive);
        if (thermal is not null)
        {
            StatusKind = "Evento térmico";
            StatusText = thermal.CriticalOverride ? $"{thermal.GroupName}: temperatura crítica, demanda forçada" : $"{thermal.GroupName}: sensor ausente, ventilação de segurança";
            HasWarning = true;
            return;
        }
        var provider = s.Providers.FirstOrDefault(p => p.State != Contracts.ProviderState.Ready);
        if (provider is not null)
        {
            StatusKind = "Hardware/driver";
            StatusText = $"{provider.Name}: {provider.Message}";
            HasWarning = true;
            return;
        }
        if (s.EngineError is not null)
        {
            StatusKind = "Perfil não aplicado";
            StatusText = s.EngineError;
            HasWarning = true;
            return;
        }
        var missing = _host.Settings.Bindings.Where(b => b.SensorId is not null)
            .Select(b => s.Snapshot.Get(b.Role)).Where(r => r.Quality is not (SensorQuality.Valid or SensorQuality.MappingUnverified)).ToList();
        if (missing.Count > 0)
        {
            StatusKind = "Sensor indisponível";
            StatusText = string.Join(", ", missing.Select(r => $"{ThermalRoles.DisplayName(r.Role)} ({Palette.Label(r.Quality)})"));
            HasWarning = true;
            return;
        }
        if (_controlProblem)
        {
            StatusKind = "Controle";
            StatusText = ControlDetail;
            HasWarning = true;
            return;
        }
        StatusKind = "";
        StatusText = ControlText;
        HasWarning = false;
    }

    private void UpdateCells()
    {
        foreach (var cell in Cells)
        {
            var rows = Rows.Where(r => cell.Roles.Contains(r.Role)).ToList();
            var best = rows.Where(r => r.Current is not null).OrderByDescending(r => r.Current).FirstOrDefault();
            cell.Value = best is null ? "—" : $"{best.Current:0} °C";
            cell.ValueBrush = best?.ValueBrush ?? Palette.Dim;
            cell.QualityBrush = best?.QualityBrush ?? rows.FirstOrDefault()?.QualityBrush ?? Palette.Stale;
        }
    }

    private void BuildChart(DateTimeOffset now)
    {
        // Só a janela visível, com no máximo ~300 pontos por linha (máximo de cada intervalo: picos curtos não somem).
        var window = ChartSeconds;
        var bucket = Math.Max(1, (long)(window / 300));
        var list = new List<ChartSeries>();
        foreach (var line in _lines.Where(l => l.Roles.Any(r => W.VisibleRoles.Contains(r))))
        {
            var pts = new List<ChartPoint>();
            long key = long.MinValue;
            DateTimeOffset? previous = null;
            foreach (var (t, v) in line.Points)
            {
                var x = (t - now).TotalSeconds;
                if (x < -window - bucket) continue;
                if (previous is DateTimeOffset p && (t - p).TotalSeconds > 5) pts.Add(new ChartPoint((p - now).TotalSeconds + 1, null));
                previous = t;
                var k = t.ToUnixTimeSeconds() / bucket;
                if (k == key && pts.Count > 0) { if (v is double nv && !(pts[^1].Y >= nv)) pts[^1] = pts[^1] with { Y = nv }; }
                else { pts.Add(new ChartPoint(x, v)); key = k; }
            }
            if (pts.Any(p => p.Y is not null)) list.Add(new ChartSeries(line.Label, line.Brush, pts, "°C"));
        }
        ChartSeries = list;
    }

    private string BuildMachineSummary()
    {
        string? cpu = null, gpu = null;
        foreach (var d in _host.Registry.Descriptors)
        {
            if (cpu is null && d.HardwareId.Contains("cpu", StringComparison.OrdinalIgnoreCase)) cpu = ShortHardware(d.HardwareName);
            if (gpu is null && d.ProviderId == "nvml") gpu = ShortHardware(d.HardwareName);
        }
        var parts = new[] { cpu, gpu, MachineInfo.Board }.Where(x => !string.IsNullOrWhiteSpace(x));
        return string.Join(" · ", parts);
    }

    public static string ShortHardware(string name) => name
        .Replace("NVIDIA GeForce ", "").Replace("AMD Radeon(TM) Graphics", "Radeon (iGPU)").Replace("AMD ", "")
        .Replace("Generic Memory", "DDR5").Trim();

    private static string ShortName(string? dominant) => dominant is null ? "—" : dominant.Split(' ')[0];
}
