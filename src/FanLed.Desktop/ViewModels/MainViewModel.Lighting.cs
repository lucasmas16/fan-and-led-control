using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FanLed.Desktop.Infrastructure;
using FanLed.Domain;
using FanLed.Engine;
using FanLed.Storage;

namespace FanLed.Desktop.ViewModels;

public sealed record Option<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Zona candidata de iluminação: fonte (efeito por componente), estado e prévia.</summary>
public sealed class ZoneRow(MainViewModel owner, LightingZone zone, string iconKey) : ObservableObject
{
    private Brush _preview = Palette.Stale;
    private string _sourceText = "";
    public LightingZone Zone { get; } = zone;
    public string Name => Zone.Name;
    public string Description => Zone.Description;
    public Geometry? Icon { get; } = Palette.Icon(iconKey);
    public Brush Preview { get => _preview; set => Set(ref _preview, value); }
    public string SourceText { get => _sourceText; set => Set(ref _sourceText, value); }
    public IReadOnlyList<Option<ThermalRole?>> SourceOptions { get; } =
        [new(null, "Cor global"), .. ThermalRoles.Temperatures.Where(r => r != ThermalRole.Ram2).Select(r => new Option<ThermalRole?>(r, r == ThermalRole.Ram1 ? "RAM (mais quente)" : ThermalRoles.DisplayName(r)))];
    public ThermalRole? Source
    {
        get => Zone.SourceRole is ThermalRole.Ram2 ? ThermalRole.Ram1 : Zone.SourceRole;
        set { if (Zone.SourceRole != value) { Zone.SourceRole = value; OnPropertyChanged(); owner.DraftEdited(); } }
    }
}

/// <summary>Página Iluminação (plano, seção 10): modo, fonte, predefinições, zonas e prévia virtual.</summary>
public sealed partial class MainViewModel
{
    private Brush _lightPreview = Palette.Stale;
    private Brush _paletteGradient = Palette.Stale;
    private string _lightPreviewText = "";
    private double? _palettePosition;
    private string _paletteLabel = "";
    private int _paletteRevision;
    private IReadOnlyDictionary<string, Brush> _lightCaseBrushes = new Dictionary<string, Brush>();
    private DispatcherTimer? _animTimer;
    private readonly Stopwatch _animClock = Stopwatch.StartNew();
    private bool _sweeping;
    private double _sweepStart;
    private Rgb _globalBase = new(64, 64, 64);
    private readonly Dictionary<string, Rgb> _zoneBase = [];
    private bool _lightingVisible;
    private bool _previewBlink;

    public LightingSettings? Lighting => _draft?.Lighting;
    public ObservableCollection<ZoneRow> Zones { get; } = [];
    public IReadOnlyList<Option<LightingMode>> LightingModeOptions { get; } =
    [
        new(LightingMode.CombinedDemand, "Demanda combinada · luz segue a curva"),
        new(LightingMode.ComponentTemperature, "Temperatura de um componente"),
        new(LightingMode.NormalizedMargin, "Margem térmica normalizada"),
    ];
    public IReadOnlyList<ThermalRole> TemperatureRoles { get; } = ThermalRoles.Temperatures;
    public IReadOnlyList<Option<double>> TransitionOptions { get; } =
        [new(0, "Imediata"), new(2, "2 s"), new(3, "3 s"), new(4, "4 s"), new(5, "5 s"), new(8, "8 s")];
    public IReadOnlyList<Option<string>> NoDataOptions { get; } = [new("#404040", "Neutro (cinza)"), new("#000000", "Apagado")];

    public LightingMode SelectedLightingMode
    {
        get => Lighting?.Mode is LightingMode m && m != LightingMode.Static ? m : LightingMode.CombinedDemand;
        set
        {
            if (Lighting is null || Lighting.Mode == value) return;
            Lighting.Mode = value;
            OnPropertyChanged(); OnPropertyChanged(nameof(SourceOptions)); OnPropertyChanged(nameof(SelectedSource));
            NotifyRangeAndBlink();
            DraftEdited();
        }
    }

    /// <summary>Fonte conforme o modo: grupo (demanda), componente (temperatura) ou todos (margem).</summary>
    public IReadOnlyList<Option<string>> SourceOptions => SelectedLightingMode switch
    {
        LightingMode.CombinedDemand => (_draft?.Groups.Where(g => g.Kind == ChannelKind.Fan) ?? []).Select(g => new Option<string>("g:" + g.Id, $"Maior demanda · {g.Name}")).ToList(),
        LightingMode.ComponentTemperature => ThermalRoles.Temperatures.Select(r => new Option<string>("r:" + r, ThermalRoles.DisplayName(r))).ToList(),
        _ => [new Option<string>("all", "Componente mais próximo do limite")],
    };

    public string? SelectedSource
    {
        get => Lighting is null ? null : SelectedLightingMode switch
        {
            LightingMode.CombinedDemand => "g:" + Lighting.SourceGroupId,
            LightingMode.ComponentTemperature => "r:" + Lighting.SourceRole,
            _ => "all",
        };
        set
        {
            if (Lighting is null || value is null) return;
            if (value.StartsWith("g:")) Lighting.SourceGroupId = value[2..];
            else if (value.StartsWith("r:") && Enum.TryParse<ThermalRole>(value[2..], out var r)) Lighting.SourceRole = r;
            OnPropertyChanged();
            NotifyRangeAndBlink();
            DraftEdited();
        }
    }

    public LightingEffect SelectedEffect
    {
        get => Lighting?.Mode == LightingMode.Static && Lighting.Effect == LightingEffect.Thermal ? LightingEffect.Static : Lighting?.Effect ?? LightingEffect.Thermal;
        set
        {
            if (Lighting is null || SelectedEffect == value) return;
            Lighting.Effect = value;
            if (Lighting.Mode == LightingMode.Static) Lighting.Mode = LightingMode.CombinedDemand;
            OnPropertyChanged(); OnPropertyChanged(nameof(UsesStaticColor)); OnPropertyChanged(nameof(UsesThermalSource)); OnPropertyChanged(nameof(IsPerZone));
            DraftEdited();
        }
    }
    public bool UsesStaticColor => SelectedEffect is LightingEffect.Static or LightingEffect.Breathing;
    public bool UsesThermalSource => SelectedEffect is LightingEffect.Thermal;
    public bool IsPerZone => SelectedEffect == LightingEffect.PerZone;

    public double Brightness
    {
        get => Lighting?.Brightness ?? 0.8;
        set { if (Lighting is null) return; Lighting.Brightness = Math.Clamp(value, 0, 1); OnPropertyChanged(); DraftEdited(); }
    }
    public double Gamma
    {
        get => Lighting?.Gamma ?? 2.2;
        set { if (Lighting is null) return; Lighting.Gamma = value; OnPropertyChanged(); DraftEdited(); }
    }
    public double Saturation
    {
        get => Lighting?.Saturation ?? 1;
        set { if (Lighting is null) return; Lighting.Saturation = Math.Round(Math.Clamp(value, 0, 2), 2); OnPropertyChanged(); DraftEdited(); }
    }
    public double LedGamma
    {
        get => Lighting?.LedGamma ?? 1;
        set { if (Lighting is null) return; Lighting.LedGamma = Math.Round(Math.Clamp(value, 1, 3), 1); OnPropertyChanged(); DraftEdited(); }
    }
    public double Transition
    {
        get => Lighting?.TransitionSeconds ?? 3;
        set { if (Lighting is null) return; Lighting.TransitionSeconds = value; OnPropertyChanged(); DraftEdited(); }
    }
    public bool CriticalAlert
    {
        get => Lighting?.CriticalAlertPriority ?? true;
        set { if (Lighting is null) return; Lighting.CriticalAlertPriority = value; OnPropertyChanged(); DraftEdited(); }
    }
    /// <summary>Faixa de temperatura da paleta (modo "temperatura de um componente"): início = primeira cor, fim = última.</summary>
    public bool ShowsTemperatureRange => SelectedLightingMode == LightingMode.ComponentTemperature;
    public string RangeRoleName => ThermalRoles.DisplayName(Lighting?.SourceRole ?? ThermalRole.Cpu);
    public double RangeLow
    {
        get => CurrentRange()?.Low ?? 0;
        set { if (EnsureRange() is { } r && value != r.Low) { r.Low = Math.Round(value); OnPropertyChanged(); DraftEdited(); } }
    }
    public double RangeHigh
    {
        get => CurrentRange()?.High ?? 0;
        set { if (EnsureRange() is { } r && value != r.High) { r.High = Math.Round(value); OnPropertyChanged(); DraftEdited(); } }
    }
    private TemperatureRange? CurrentRange() => Lighting?.Ranges.GetValueOrDefault(Lighting.SourceRole);
    private TemperatureRange? EnsureRange()
    {
        if (Lighting is null) return null;
        if (!Lighting.Ranges.TryGetValue(Lighting.SourceRole, out var r))
            Lighting.Ranges[Lighting.SourceRole] = r = new TemperatureRange(40, 90);
        return r;
    }

    /// <summary>Alerta piscante: acima do limite (temperatura do componente de origem) a cor pisca.</summary>
    public bool BlinkEnabled
    {
        get => Lighting?.BlinkAboveCelsius is not null;
        set
        {
            if (Lighting is null || value == BlinkEnabled) return;
            Lighting.BlinkAboveCelsius = value ? 85 : null;
            OnPropertyChanged(); OnPropertyChanged(nameof(BlinkAbove));
            DraftEdited();
        }
    }
    public double BlinkAbove
    {
        get => Lighting?.BlinkAboveCelsius ?? 85;
        set { if (Lighting?.BlinkAboveCelsius is null || value == Lighting.BlinkAboveCelsius) return; Lighting.BlinkAboveCelsius = Math.Round(value); OnPropertyChanged(); DraftEdited(); }
    }
    public string BlinkLabel => $"Piscar em alerta acima de (°C, {RangeRoleName})";
    public string PaletteTitle => SelectedLightingMode switch
    {
        LightingMode.ComponentTemperature => $"Cor pela temperatura · {RangeRoleName}",
        LightingMode.NormalizedMargin => "Cor pela margem térmica",
        _ => "Cor por demanda de ventilação",
    };

    private void NotifyRangeAndBlink()
    {
        foreach (var n in new[] { nameof(Saturation), nameof(LedGamma), nameof(ShowsTemperatureRange), nameof(RangeHint), nameof(ShowsRangeHint), nameof(RangeRoleName), nameof(RangeLow), nameof(RangeHigh),
                     nameof(BlinkEnabled), nameof(BlinkAbove), nameof(BlinkLabel), nameof(PaletteTitle) })
            OnPropertyChanged(n);
    }

    public string StaticColor
    {
        get => Lighting?.StaticColorHex ?? "#00BCD4";
        set { if (Lighting is null || !ColorHex.TryParse(value, out _)) return; Lighting.StaticColorHex = value.ToUpperInvariant(); OnPropertyChanged(); OnPropertyChanged(nameof(StaticColorBrush)); DraftEdited(); }
    }
    public Brush StaticColorBrush => Palette.FromHex(StaticColor);
    public IReadOnlyList<string> Swatches { get; } = ["#00BCD4", "#1E88E5", "#7C4DFF", "#E040FB", "#43A047", "#FDD835", "#FFA000", "#FFFFFF"];
    public ICommand PickSwatchCommand => new RelayCommand(p => StaticColor = p as string ?? StaticColor);
    public string NoDataColor
    {
        get => Lighting?.NoDataColorHex ?? "#404040";
        set { if (Lighting is null) return; Lighting.NoDataColorHex = value; OnPropertyChanged(); DraftEdited(); }
    }

    public Brush LightPreview { get => _lightPreview; private set => Set(ref _lightPreview, value); }
    public Brush PaletteGradient { get => _paletteGradient; private set => Set(ref _paletteGradient, value); }
    public string LightPreviewText { get => _lightPreviewText; private set => Set(ref _lightPreviewText, value); }
    public double? PalettePosition { get => _palettePosition; private set => Set(ref _palettePosition, value); }
    public string PaletteLabel { get => _paletteLabel; private set => Set(ref _paletteLabel, value); }
    public int PaletteRevision { get => _paletteRevision; private set => Set(ref _paletteRevision, value); }
    public IReadOnlyDictionary<string, Brush> LightCaseBrushes { get => _lightCaseBrushes; private set => Set(ref _lightCaseBrushes, value); }
    public bool Sweeping { get => _sweeping; private set { if (Set(ref _sweeping, value)) OnPropertyChanged(nameof(SweepText)); } }
    public string SweepText => _sweeping ? "Parar prévia" : "Pré-visualizar";
    public ICommand PreviewSweepCommand { get; }

    /// <summary>Explica por que a faixa em °C não aparece (ela só existe no modo "Temperatura de um componente").</summary>
    public string RangeHint => ShowsTemperatureRange ? ""
        : $"A faixa em °C (início azul, fim vermelho) só aparece no modo \"Temperatura de um componente\", escolhido no topo desta página. " +
          $"No modo atual a cor segue {(SelectedLightingMode == LightingMode.CombinedDemand ? "a demanda de ventilação" : "a margem térmica")} em %. " +
          "A iluminação é salva por perfil.";
    public bool ShowsRangeHint => !ShowsTemperatureRange;

    private ICommand? _copyLightingCommand;
    public ICommand CopyLightingCommand => _copyLightingCommand ??= new RelayCommand(CopyLightingToOtherProfiles);

    /// <summary>Copia a iluminação deste perfil (inclusive alterações ainda não salvas) para todos os outros perfis.</summary>
    private void CopyLightingToOtherProfiles()
    {
        if (_draft is null) return;
        var others = _host.Profiles.LoadAll().Where(p => p.Id != _draft.Id).ToList();
        if (others.Count == 0) return;
        var ok = System.Windows.MessageBox.Show(Owner!,
            $"Copiar a iluminação de \"{_draft.Name}\" (modo, faixa, cores, brilho, saturação, correção dos LEDs e alerta) para: " +
            $"{string.Join(", ", others.Select(p => p.Name))}?\n\nAs curvas e os grupos de ventoinhas desses perfis não mudam. " +
            "Alterações de iluminação ainda não salvas neste perfil também vão junto.",
            "Iluminação", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (ok != System.Windows.MessageBoxResult.Yes) return;

        var done = new List<string>();
        var failed = new List<string>();
        foreach (var p in others)
        {
            try
            {
                p.Lighting = ProfileStore.Clone(_draft).Lighting;
                var saved = _host.Profiles.Save(p, p.Version);
                if (saved.Id == _host.Profile.Id) _host.ApplyProfile(saved);
                var i = Profiles.ToList().FindIndex(x => x.Id == saved.Id);
                if (i >= 0) Profiles[i] = saved;
                done.Add($"{saved.Name} v{saved.Version}");
            }
            catch (Exception ex) { failed.Add($"{p.Name}: {ex.Message}"); }
        }
        RefreshManagedProfiles();
        System.Windows.MessageBox.Show(Owner!,
            (done.Count > 0 ? "Iluminação copiada para: " + string.Join(", ", done) + "." : "") +
            (failed.Count > 0 ? "\n\nNão foi possível copiar:\n" + string.Join("\n", failed) : ""),
            "Iluminação");
    }

    private void BuildZones()
    {
        Zones.Clear();
        if (_draft is null) return;
        foreach (var z in _draft.Lighting.Zones)
            Zones.Add(new ZoneRow(this, z, z.Id switch { "gabinete" => "IconFan", "memorias" => "IconRam", "placa" => "IconBoard", "gpu" => "IconGpu", "a15" => "IconDrop", _ => "IconLayers" }));
        OnPropertyChanged(nameof(SelectedLightingMode)); OnPropertyChanged(nameof(SourceOptions)); OnPropertyChanged(nameof(SelectedSource));
        OnPropertyChanged(nameof(SelectedEffect)); OnPropertyChanged(nameof(UsesStaticColor)); OnPropertyChanged(nameof(UsesThermalSource)); OnPropertyChanged(nameof(IsPerZone));
        OnPropertyChanged(nameof(Brightness)); OnPropertyChanged(nameof(Gamma)); OnPropertyChanged(nameof(Transition)); OnPropertyChanged(nameof(CriticalAlert));
        OnPropertyChanged(nameof(StaticColor)); OnPropertyChanged(nameof(StaticColorBrush)); OnPropertyChanged(nameof(NoDataColor));
        NotifyRangeAndBlink();
    }

    /// <summary>A página de iluminação está visível: anima a prévia (15 Hz) só nesse caso.</summary>
    public void SetLightingVisible(bool visible)
    {
        _lightingVisible = visible;
        if (visible)
        {
            _animTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(66), DispatcherPriority.Render, (_, _) => AnimateFrame(), Dispatcher.CurrentDispatcher);
            _animTimer.Start();
            LightingChanged();
        }
        else
        {
            _animTimer?.Stop();
            Sweeping = false;
        }
    }

    private void ToggleSweep()
    {
        Sweeping = !Sweeping;
        _sweepStart = _animClock.Elapsed.TotalSeconds;
        LightingChanged();
    }

    public void LightingChanged()
    {
        if (_draft is null) return;
        var l = _draft.Lighting;
        PaletteGradient = Palette.Gradient(l.Stops);
        if (!ProfileValidator.Validate(_draft).IsValid) return;

        var mapper = new ThermalColorMapper(l);
        var snapshot = Live.State?.Snapshot;
        EngineResult? engine = snapshot is null ? null : new ThermalEngine(ProfileStore.Clone(_draft)).Evaluate(snapshot);
        var (pos, src) = mapper.ResolvePosition(engine, snapshot, _draft.AllowUnverifiedInputs);
        if (_sweeping) { pos = SweepPosition(); src = "prévia: varredura 0–100%"; }
        var alert = !_sweeping && l.CriticalAlertPriority && ThermalColorMapper.HasThermalAlert(engine);
        _globalBase = alert ? mapper.Scale(ColorHex.Parse(l.AlertColorHex)) : mapper.ColorAt(pos);
        _previewBlink = !_sweeping && mapper.UpdateBlink(snapshot, _draft.AllowUnverifiedInputs);

        _zoneBase.Clear();
        foreach (var z in Zones)
        {
            var (c, zsrc, noData) = _sweeping ? (mapper.ColorAt(pos), src, false) : mapper.ZoneColor(z.Zone, engine, snapshot, _draft.AllowUnverifiedInputs);
            if (_sweeping && l.Effect == LightingEffect.PerZone) c = mapper.PaletteAt(pos);
            _zoneBase[z.Zone.Id] = c;
            z.SourceText = noData ? zsrc + " → sem dados" : zsrc;
        }

        var shown = mapper.DependsOnTelemetry || l.Effect == LightingEffect.PerZone ? pos : null;
        PalettePosition = shown;
        PaletteLabel = shown is double p ? $"{p:0}% · {LightingEffects.Name(mapper.PaletteAt(p))}" : "";
        PaletteRevision++;
        var tempText = l.Mode == LightingMode.ComponentTemperature && mapper.AlertTemperature(snapshot, _draft.AllowUnverifiedInputs) is double tc
            ? $" ({tc:0} °C)" : "";
        if (shown is double ps && tempText != "") PaletteLabel = $"{tempText.Trim(' ', '(', ')')} · {LightingEffects.Name(mapper.PaletteAt(ps))}";
        LightPreviewText = _previewBlink ? $"ALERTA: acima de {l.BlinkAboveCelsius:0} °C, a cor pisca{tempText}"
            : alert ? "Alerta térmico ativo: cor de alerta sobrepõe a estética"
            : l.Effect == LightingEffect.Rainbow ? "Arco-íris: ciclo contínuo (no hardware, usar o efeito interno do dispositivo)"
            : l.Effect == LightingEffect.Breathing ? $"Respiração lenta ({LightingEffects.BreathingPeriod:0} s) com a cor fixa"
            : l.Effect == LightingEffect.PerZone ? "Por componente: cada zona segue a própria fonte"
            : pos is double pp ? $"{src}{tempText}: {pp:0}% → {LightingEffects.Name(_globalBase)}" : $"{src} → sem dados (cor neutra)";
        if (!_lightingVisible) AnimateFrame();
    }

    private double SweepPosition() => (_animClock.Elapsed.TotalSeconds - _sweepStart) % 10 / 10 * 100;

    private void AnimateFrame()
    {
        if (_draft is null) return;
        var l = _draft.Lighting;
        var mapper = new ThermalColorMapper(l);
        var t = _animClock.Elapsed.TotalSeconds;
        if (_sweeping && _lightingVisible && (int)(t * 15) % 3 == 0) LightingChanged();

        var blinkOff = _previewBlink && (int)t % 2 == 1;
        Rgb Anim(Rgb c, int i) => blinkOff ? new Rgb(0, 0, 0) : LightingEffects.Animate(l.Effect, c, t, i, mapper);
        var global = Anim(_globalBase, 0);
        LightPreview = Palette.FromRgb(global);
        var map = new Dictionary<string, Brush>();
        int idx = 0;
        foreach (var z in Zones)
        {
            var baseColor = _zoneBase.TryGetValue(z.Zone.Id, out var zc) ? zc : _globalBase;
            var brush = Palette.FromRgb(Anim(baseColor, idx++));
            z.Preview = brush;
            map[z.Zone.Id] = brush;
        }
        LightCaseBrushes = map;
    }
}
