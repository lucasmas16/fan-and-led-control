using System.Windows.Media;
using FanLed.Control;
using FanLed.Desktop.Infrastructure;
using FanLed.Desktop.Services;
using FanLed.Domain;
using FanLed.Engine;

namespace FanLed.Desktop.ViewModels;

public static class Palette
{
    public static readonly Brush Ok = Freeze(new SolidColorBrush(Color.FromRgb(0x4C, 0xC9, 0x7A)));
    public static readonly Brush Unverified = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xB1, 0x3A)));
    public static readonly Brush Stale = Freeze(new SolidColorBrush(Color.FromRgb(0x7A, 0x84, 0x94)));
    public static readonly Brush Bad = Freeze(new SolidColorBrush(Color.FromRgb(0xE5, 0x57, 0x4F)));
    public static readonly Brush Text = Freeze(new SolidColorBrush(Color.FromRgb(0xE6, 0xEA, 0xF0)));
    public static readonly Brush Dim = Freeze(new SolidColorBrush(Color.FromRgb(0x9A, 0xA6, 0xB8)));

    public static readonly Brush Accent = Freeze(new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)));

    public static Brush FromRgb(Rgb c) => Freeze(new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B)));

    /// <summary>Cor fixa de cada papel, igual à cor da curva correspondente no perfil padrão.</summary>
    public static Brush ForRole(ThermalRole role) => role switch
    {
        ThermalRole.Cpu => RoleCpu,
        ThermalRole.Gpu => RoleGpu,
        ThermalRole.IGpu => RoleIGpu,
        ThermalRole.Ram1 => RoleRam1,
        ThermalRole.Ram2 => RoleRam2,
        ThermalRole.VrmMos => RoleVrm,
        _ => Accent,
    };
    private static readonly Brush RoleCpu = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x70, 0x43)));
    private static readonly Brush RoleGpu = Freeze(new SolidColorBrush(Color.FromRgb(0x66, 0xBB, 0x6A)));
    private static readonly Brush RoleIGpu = Freeze(new SolidColorBrush(Color.FromRgb(0x90, 0xA4, 0xAE)));
    private static readonly Brush RoleRam1 = Freeze(new SolidColorBrush(Color.FromRgb(0x42, 0xA5, 0xF5)));
    private static readonly Brush RoleRam2 = Freeze(new SolidColorBrush(Color.FromRgb(0x26, 0xC6, 0xDA)));
    private static readonly Brush RoleVrm = Freeze(new SolidColorBrush(Color.FromRgb(0xC0, 0x6C, 0xD0)));

    public static Geometry? IconFor(ThermalRole role) => System.Windows.Application.Current?.TryFindResource(role switch
    {
        ThermalRole.Cpu => "IconCpu",
        ThermalRole.Gpu => "IconGpu",
        ThermalRole.IGpu => "IconChip",
        ThermalRole.Ram1 or ThermalRole.Ram2 => "IconRam",
        ThermalRole.VrmMos => "IconBolt",
        _ => "IconDrop",
    }) as Geometry;

    public static Geometry? Icon(string key) => System.Windows.Application.Current?.TryFindResource(key) as Geometry;

    /// <summary>Gradiente horizontal das paradas de cor (sem brilho), para barras de prévia.</summary>
    public static Brush Gradient(IEnumerable<ColorStop> stops)
    {
        var col = new GradientStopCollection();
        foreach (var s in stops)
            if (ColorHex.TryParse(s.ColorHex, out var c)) col.Add(new GradientStop(Color.FromRgb(c.R, c.G, c.B), s.Position / 100));
        var b = new LinearGradientBrush(col, 0);
        b.Freeze();
        return b;
    }
    public static Brush FromHex(string hex) => ColorHex.TryParse(hex, out var c) ? FromRgb(c) : Text;

    public static Brush For(SensorQuality q) => q switch
    {
        SensorQuality.Valid => Ok,
        SensorQuality.MappingUnverified => Unverified,
        SensorQuality.Stale or SensorQuality.Sleeping => Stale,
        _ => Bad,
    };

    public static string Label(SensorQuality q) => q switch
    {
        SensorQuality.Valid => "válido",
        SensorQuality.MappingUnverified => "vínculo não confirmado",
        SensorQuality.Stale => "leitura antiga",
        SensorQuality.Unavailable => "indisponível",
        SensorQuality.Unsupported => "não suportado",
        SensorQuality.Sleeping => "em repouso",
        SensorQuality.ReadError => "erro de leitura",
        _ => q.ToString(),
    };

    private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
}

/// <summary>Linha térmica: valor atual, tendência, pico da sessão, estado e origem.</summary>
public sealed class RoleRowViewModel(ThermalRole role) : ObservableObject
{
    private const int HistoryLength = 90;
    private readonly Queue<double?> _history = new();
    private double? _peak;
    private string _valueText = "—";
    private string _peakText = "";
    private string _qualityText = "";
    private Brush _qualityBrush = Palette.Stale;
    private Brush _valueBrush = Palette.Dim;
    private string _tooltip = "";
    private IReadOnlyList<double?> _values = [];
    private bool _isVisible = true;

    private string _hardware = "";
    private double? _current;

    public ThermalRole Role { get; } = role;
    public string Name { get; } = ThermalRoles.DisplayName(role);
    public string Unit { get; } = ThermalRoles.Unit(role);
    public Geometry? Icon { get; } = Palette.IconFor(role);
    public Brush RoleBrush { get; } = Palette.ForRole(role);
    /// <summary>Modelo do hardware de origem (ex.: "Ryzen 5 9600X"), quando conhecido.</summary>
    public string Hardware { get => _hardware; set { if (Set(ref _hardware, value)) OnPropertyChanged(nameof(Label)); } }
    public string Label => string.IsNullOrEmpty(_hardware) ? Name : $"{Name} · {_hardware}";
    /// <summary>Valor utilizável atual (null = sem dado válido).</summary>
    public double? Current { get => _current; private set => Set(ref _current, value); }
    public string ValueText { get => _valueText; private set => Set(ref _valueText, value); }
    public string PeakText { get => _peakText; private set => Set(ref _peakText, value); }
    public string QualityText { get => _qualityText; private set => Set(ref _qualityText, value); }
    public Brush QualityBrush { get => _qualityBrush; private set => Set(ref _qualityBrush, value); }
    public Brush ValueBrush { get => _valueBrush; private set => Set(ref _valueBrush, value); }
    public string Tooltip { get => _tooltip; private set => Set(ref _tooltip, value); }
    public IReadOnlyList<double?> Values { get => _values; private set => Set(ref _values, value); }
    public bool IsVisible { get => _isVisible; set => Set(ref _isVisible, value); }

    public void Update(RoleReading r, SensorRegistry registry, double? demand = null, bool critical = false)
    {
        var shown = r.Quality is SensorQuality.Valid or SensorQuality.MappingUnverified ? r.Value : null;
        Current = shown;
        _history.Enqueue(shown);
        while (_history.Count > HistoryLength) _history.Dequeue();
        Values = _history.ToArray();

        if (shown is double v)
        {
            _peak = _peak is null ? v : Math.Max(_peak.Value, v);
            ValueText = Unit == "RPM" ? $"{v:N0}" : $"{v:0.0}";
            // Valor em destaque quando a curva do componente pede muita ventilação (não é "defeito").
            ValueBrush = critical || demand >= 90 ? Palette.Bad : demand >= 70 ? Palette.Unverified : Palette.Text;
        }
        else
        {
            ValueText = r.Quality == SensorQuality.Stale && r.Value is double old ? $"{old:0.0}" : "—";
            ValueBrush = Palette.Dim;
        }
        PeakText = _peak is double p ? (Unit == "RPM" ? $"pico {p:N0}" : $"pico {p:0.0}") : "";
        QualityBrush = Palette.For(r.Quality);
        QualityText = Palette.Label(r.Quality);

        var d = r.SensorId is null ? null : registry.Descriptor(r.SensorId);
        var lines = new List<string> { $"{Name}: {QualityText}" };
        if (d is not null)
        {
            lines.Add($"Origem: {d.HardwareName} · {d.OriginalName}");
            lines.Add($"Provedor: {d.ProviderId} · ID: {d.SensorId}");
        }
        else if (r.SensorId is not null) lines.Add($"ID: {r.SensorId}");
        if (r.Age is TimeSpan age) lines.Add($"Idade da leitura: {age.TotalSeconds:0.0} s");
        if (demand is double dd) lines.Add($"Demanda da curva: {dd:0}%");
        if (r.Reason is not null) lines.Add(r.Reason);
        Tooltip = string.Join(Environment.NewLine, lines);
    }

    /// <summary>O serviço ainda está iniciando: falta de leitura aqui não é defeito do sensor.</summary>
    public void ShowWaiting()
    {
        QualityBrush = Palette.Stale;
        QualityText = "aguardando";
        Tooltip = $"{Name}: aguardando o serviço de controle iniciar";
    }

    public void ResetPeak() { _peak = null; PeakText = ""; }
}

public sealed class GroupRowViewModel(string id, string name) : ObservableObject
{
    private string _rpmText = "RPM não mapeado";
    private string _connectionText = "";
    private Brush _connectionBrush = Palette.Stale;
    private double? _rpm;
    private double _output;
    private string _outputText = "—";
    private string _detail = "";
    private string _explanation = "";
    private Brush _barBrush = Palette.Ok;

    public string Id { get; } = id;
    public string Name { get; } = name;
    public double Output { get => _output; private set => Set(ref _output, value); }
    public string OutputText { get => _outputText; private set => Set(ref _outputText, value); }
    public string Detail { get => _detail; private set => Set(ref _detail, value); }
    public string Explanation { get => _explanation; private set => Set(ref _explanation, value); }
    public Brush BarBrush { get => _barBrush; private set => Set(ref _barBrush, value); }
    public string RpmText { get => _rpmText; private set => Set(ref _rpmText, value); }
    public double? Rpm { get => _rpm; private set => Set(ref _rpm, value); }
    public string ConnectionText { get => _connectionText; private set => Set(ref _connectionText, value); }
    public Brush ConnectionBrush { get => _connectionBrush; private set => Set(ref _connectionBrush, value); }
    public bool IsPump { get; set; }

    /// <summary>RPM medido do tach mapeado na aba Hardware e conexões; nunca 0 quando não há sensor.</summary>
    public void UpdateConnection(Storage.ChannelConnection? c, SensorRegistry registry)
    {
        var tachs = c?.Tachs().ToList() ?? [];
        var valid = tachs.Select(id => registry.Latest(id)).Where(s => s is { Quality: SensorQuality.Valid, Value: double }).Select(s => s!.Value!.Value).ToList();
        double? rpm = valid.Count > 0 ? valid.Average() : null;
        Rpm = rpm;
        RpmText = tachs.Count == 0 ? "RPM não mapeado"
            : rpm is not double r ? "RPM não disponível"
            : tachs.Count == 1 ? $"{r:N0} RPM"
            : valid.Count == tachs.Count ? $"{r:N0} RPM (média)" : $"{r:N0} RPM ({valid.Count} de {tachs.Count})";
        (ConnectionText, ConnectionBrush) = c?.State switch
        {
            Storage.MappingState.Confirmed => ("confirmado", Palette.Ok),
            Storage.MappingState.Declared => ("a validar", Palette.Unverified),
            _ => ("não mapeado", Palette.Stale),
        };
    }

    /// <summary>
    /// Com o serviço no controle, mostra a velocidade realmente aplicada; sem ele, o que a curva pediria.
    /// </summary>
    public void Update(ControlDecision d, ThermalColorMapper? colors, ControlServiceStatus? service)
    {
        Explanation = d.Explain();
        if (d.Mode == GroupMode.MonitorOnly)
        {
            Output = 0;
            OutputText = "BIOS";
            Detail = "a BIOS mantém o controle";
            return;
        }
        var channels = service?.Channels.Where(c => string.Equals(c.Group, d.GroupId, StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
        var applied = channels.Where(c => c.State == ChannelState.Controlled && c.Commanded is not null).Select(c => c.Commanded!.Value).ToList();
        var faulted = channels.Any(c => c.State == ChannelState.Faulted);
        var shown = applied.Count > 0 ? applied.Max() : d.Output;
        Output = shown ?? 0;
        OutputText = shown is double o ? $"{o:0}%" : "—";
        var asks = d.CriticalOverride ? "temperatura crítica"
            : d.FallbackActive ? "sensor ausente: ventilação de segurança"
            : d.DominantName is not null ? $"{d.DominantName.Split(' ')[0]} pede {d.Aggregated:0}%" : "";
        Detail = faulted ? "falha: voltou para a BIOS" : applied.Count > 0 ? asks : (asks.Length > 0 ? asks + " · " : "") + "BIOS no controle";
        BarBrush = faulted || d.CriticalOverride || d.FallbackActive ? Palette.Bad
            : applied.Count == 0 ? Palette.Stale
            : colors is not null ? Palette.FromRgb(colors.PaletteAt(shown)) : Palette.Ok;
    }
}

public sealed class ProviderRowViewModel(ProviderInfo info)
{
    public string Name { get; } = info.Name;
    public string State { get; } = info.State switch
    {
        Contracts.ProviderState.Ready => "funcionando",
        Contracts.ProviderState.Degraded => "com restrições",
        _ => "sem leitura",
    };
    /// <summary>Estado original, para saber se a linha mudou.</summary>
    public Contracts.ProviderState Raw { get; } = info.State;
    public string Message { get; } = info.Message;
    public Brush Brush { get; } = info.State switch
    {
        Contracts.ProviderState.Ready => Palette.Ok,
        Contracts.ProviderState.Degraded => Palette.Unverified,
        _ => Palette.Bad,
    };
}
