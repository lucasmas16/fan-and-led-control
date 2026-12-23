using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using FanLed.Desktop.Infrastructure;
using FanLed.Domain;
using FanLed.Engine;
using FanLed.Storage;

namespace FanLed.Desktop.ViewModels;

/// <summary>Linha da árvore de sensores (seção 12): original/amigável, ID, unidade, qualidade, período, timeout, origem, validação.</summary>
public sealed class SensorRow(SensorDescriptor d, SensorSample? s, string validation)
{
    public string Provider { get; } = d.ProviderId == "nvml" ? "NVML" : "LHM";
    public string Hardware { get; } = d.HardwareName;
    public string Name { get; } = d.OriginalName;
    public string Friendly { get; } = d.CandidateName is null ? "" : d.CandidateName + "?";
    public string Kind { get; } = d.Kind switch
    {
        SensorKind.Temperature => "Temperatura", SensorKind.Fan => "Rotação", SensorKind.Control => "Controle", SensorKind.Load => "Uso",
        SensorKind.Power => "Potência", SensorKind.Clock => "Clock", SensorKind.Voltage => "Tensão", _ => "Outro",
    };
    public string Unit { get; } = d.Unit;
    public string Value { get; } = s?.Value is double v ? $"{v:0.0}" : "—";
    public string Quality { get; } = s is null ? "sem leitura" : Palette.Label(s.Quality) + (s.Reason is null ? "" : $" ({s.Reason})");
    public Brush QualityBrush { get; } = s is null ? Palette.Stale : Palette.For(s.Quality);
    public string Period { get; } = $"{d.ExpectedPeriod.TotalSeconds:0.#} s";
    public string Timeout { get; } = $"{d.MaxAge.TotalSeconds:0} s";
    public string Validation { get; } = validation;
    public string Id { get; } = d.SensorId;
}

public sealed class SensorOption(string? id, string label)
{
    public string? Id { get; } = id;
    public string Label { get; } = label;
    public override string ToString() => Label;
}

public sealed class BindingRow : ObservableObject
{
    private string? _sensorId;
    private bool _verified;
    private string _live = "";
    public required ThermalRole Role { get; init; }
    public string Name => ThermalRoles.DisplayName(Role);
    public Geometry? Icon => Palette.IconFor(Role);
    public Brush RoleBrush => Palette.ForRole(Role);
    public required List<SensorOption> Options { get; init; }
    public string? SensorId { get => _sensorId; set { if (Set(ref _sensorId, value)) Verified = false; } }
    public bool Verified { get => _verified; set => Set(ref _verified, value); }
    public string Live { get => _live; set => Set(ref _live, value); }
    public string Hint => Role switch
    {
        ThermalRole.Cpu => "Prefira Core (Tctl/Tdie).",
        ThermalRole.IGpu => "'GPU VR SoC' é o regulador do SoC, não o núcleo da iGPU.",
        ThermalRole.VrmMos => "Correlacione com carga só na CPU antes de confirmar.",
        ThermalRole.Ram1 or ThermalRole.Ram2 => "Os dois módulos aparecem como 'DIMM 1' no SMBIOS: confirme pelo ID.",
        ThermalRole.Pump => "RPM da bomba A15 (3400 ±10%).",
        _ => "",
    };
}

/// <summary>Ficha de conexão física de um grupo (seção 18), editável na página Hardware e conexões.</summary>
/// <summary>Header extra marcado como parte do mesmo grupo físico.</summary>
public sealed class TachToggle(ConnectionRow owner, string id, string label) : ObservableObject
{
    public string Id { get; } = id;
    public string Label { get; } = label;
    public bool IsChecked
    {
        get => owner.C.ExtraTachSensorIds.Contains(Id);
        set
        {
            owner.C.ExtraTachSensorIds.Remove(Id);
            if (value) owner.C.ExtraTachSensorIds.Add(Id);
            OnPropertyChanged();
        }
    }
}

public sealed class ConnectionRow : ObservableObject
{
    private string _rpmText = "—";
    public required GroupPolicy Group { get; init; }
    public required ChannelConnection C { get; init; }
    public required List<SensorOption> TachOptions { get; init; }
    public string Name => Group.Name;
    public string Detail => $"{Group.FanCount} {(Group.Kind == ChannelKind.Pump ? "bomba" : Group.FanCount == 1 ? "fan" : "fans")} · {Group.Description}";
    public ConnectionController Controller { get => C.Controller; set { C.Controller = value; OnPropertyChanged(); } }
    public string Connector { get => C.Connector; set { C.Connector = value ?? ""; OnPropertyChanged(); } }
    public ConnectionSignal Signal { get => C.Signal; set { C.Signal = value; OnPropertyChanged(); } }
    public string? Tach { get => C.TachSensorId; set { C.TachSensorId = value; OnPropertyChanged(); } }
    public List<TachToggle> ExtraTachs { get; } = [];
    public bool Splitter { get => C.Splitter; set { C.Splitter = value; OnPropertyChanged(); } }
    public MappingState State { get => C.State; set { C.State = value; OnPropertyChanged(); OnPropertyChanged(nameof(StateBrush)); } }
    public Brush StateBrush => C.State switch { MappingState.Confirmed => Palette.Ok, MappingState.Declared => Palette.Unverified, _ => Palette.Stale };
    public string Notes { get => C.Notes; set { C.Notes = value ?? ""; OnPropertyChanged(); } }
    public string RpmText { get => _rpmText; set => Set(ref _rpmText, value); }
}

/// <summary>Header/tach lido no Super I/O: nome candidato, RPM, controle e quem o reivindica.</summary>
public sealed record HeaderRow(string Header, string Original, string Rpm, string Control, string ClaimedBy, string Id);

/// <summary>Páginas Visão geral (mapa), Sensores e Hardware e conexões.</summary>
public sealed partial class MainViewModel
{
    private string _sensorFilter = "";
    private IReadOnlyDictionary<string, Brush> _caseBrushes = new Dictionary<string, Brush>();
    private IReadOnlyDictionary<string, string> _caseLabels = new Dictionary<string, string>();
    private string _setupText = "";
    private bool _setupPending;

    public ObservableCollection<SensorRow> Sensors { get; } = [];
    public ObservableCollection<BindingRow> Bindings { get; } = [];
    public ObservableCollection<ConnectionRow> Connections { get; } = [];
    public ObservableCollection<HeaderRow> Headers { get; } = [];
    public ICommand SuggestBindingsCommand { get; }
    public ICommand SaveBindingsCommand { get; }
    public ICommand SaveConnectionsCommand { get; }
    public IReadOnlyList<Option<ConnectionController>> ControllerOptions { get; } =
        Enum.GetValues<ConnectionController>().Select(c => new Option<ConnectionController>(c, Labels.Controller(c))).ToList();
    public IReadOnlyList<Option<ConnectionSignal>> SignalOptions { get; } =
        Enum.GetValues<ConnectionSignal>().Select(c => new Option<ConnectionSignal>(c, Labels.Signal(c))).ToList();
    public IReadOnlyList<Option<MappingState>> StateOptions { get; } =
        Enum.GetValues<MappingState>().Select(c => new Option<MappingState>(c, Labels.State(c))).ToList();
    /// <summary>Headers da X870E AORUS MASTER e portas do hub/cooler (nomes candidatos).</summary>
    public IReadOnlyList<string> ConnectorOptions { get; } =
        ["", "CPU_FAN", "CPU_OPT", "SYS_FAN1", "SYS_FAN2", "SYS_FAN3", "SYS_FAN4", "SYS_FAN5_PUMP", "SYS_FAN6_PUMP", "Hub MSI EZ120", "Hub MSI EZ120 · via SYS_FAN", "Cabo da bomba A15"];

    public string SensorFilter
    {
        get => _sensorFilter;
        set { if (Set(ref _sensorFilter, value)) CollectionViewSource.GetDefaultView(Sensors).Refresh(); }
    }

    public IReadOnlyDictionary<string, Brush> CaseBrushes { get => _caseBrushes; private set => Set(ref _caseBrushes, value); }
    public IReadOnlyDictionary<string, string> CaseLabels { get => _caseLabels; private set => Set(ref _caseLabels, value); }
    public string SetupText { get => _setupText; private set => Set(ref _setupText, value); }
    public bool SetupPending { get => _setupPending; private set => Set(ref _setupPending, value); }

    public void InitSensorView()
    {
        var view = (ListCollectionView)CollectionViewSource.GetDefaultView(Sensors);
        if (view.GroupDescriptions.Count == 0) view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SensorRow.Hardware)));
        view.Filter = o => o is SensorRow r && (string.IsNullOrWhiteSpace(_sensorFilter)
            || $"{r.Hardware} {r.Name} {r.Friendly} {r.Kind} {r.Validation} {r.Id}".Contains(_sensorFilter, StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshSensors()
    {
        var byId = _host.Settings.Bindings.Where(b => b.SensorId is not null).GroupBy(b => b.SensorId!).ToDictionary(g => g.Key, g => g.ToList());
        string Validation(string id) => byId.TryGetValue(id, out var bs)
            ? string.Join(", ", bs.Select(b => $"{ThermalRoles.DisplayName(b.Role)} · {(b.Verified ? "confirmado" : "não confirmado")}"))
            : _host.Settings.Connections.FirstOrDefault(c => c.Tachs().Contains(id)) is { } c ? $"tach · {_host.Profile.FindGroup(c.GroupId)?.Name ?? c.GroupId}" : "";
        var rows = _host.Registry.Descriptors.Select(d => new SensorRow(d, _host.Registry.Latest(d.SensorId), Validation(d.SensorId))).ToList();
        if (Sensors.Count != rows.Count) { Sensors.Clear(); foreach (var r in rows) Sensors.Add(r); }
        else for (int i = 0; i < rows.Count; i++) Sensors[i] = rows[i];

        foreach (var b in Bindings)
        {
            var s = b.SensorId is null ? null : _host.Registry.Latest(b.SensorId);
            var d = b.SensorId is null ? null : _host.Registry.Descriptor(b.SensorId);
            b.Live = s?.Value is double v && d is not null ? $"{v:0.#} {d.Unit}" : b.SensorId is null ? "" : "sem valor";
        }
    }

    private void BuildBindings()
    {
        Bindings.Clear();
        var descriptors = _host.Registry.Descriptors;
        foreach (var role in Enum.GetValues<ThermalRole>())
        {
            var kind = role == ThermalRole.Pump ? SensorKind.Fan : SensorKind.Temperature;
            var options = new List<SensorOption> { new(null, "— não mapeado —") };
            options.AddRange(descriptors.Where(d => d.Kind == kind).Select(d => new SensorOption(d.SensorId, d.DisplayName)));
            var existing = _host.Settings.Bindings.FirstOrDefault(b => b.Role == role);
            // Vínculo gravado com sensor não enumerado agora (sem elevação): mantém a opção para não apagá-lo ao salvar.
            if (existing?.SensorId is { } sid && options.All(o => o.Id != sid))
                options.Add(new SensorOption(sid, $"{KnownFanHeaders.GetValueOrDefault(sid) ?? sid} (indisponível agora)"));
            var row = new BindingRow { Role = role, Options = options };
            row.SensorId = existing?.SensorId;
            row.Verified = existing?.Verified ?? false;
            Bindings.Add(row);
        }
    }

    private void SuggestBindings()
    {
        var suggested = BindingSuggester.Suggest(_host.Registry.Descriptors, latest: id => _host.Registry.Latest(id)?.Value);
        foreach (var row in Bindings.Where(r => r.SensorId is null))
            row.SensorId = suggested.FirstOrDefault(s => s.Role == row.Role)?.SensorId;
    }

    private void SaveBindings()
    {
        _host.UpdateBindings(Bindings.Select(b => new SensorBinding { Role = b.Role, SensorId = b.SensorId, Verified = b.Verified }));
        MessageBox.Show("Sensores salvos. Os que ainda não foram confirmados aparecem em âmbar.", "Sensores", MessageBoxButton.OK, MessageBoxImage.Information);
        RefreshOverview();
    }

    // ---------- Hardware e conexões ----------
    private void BuildConnections()
    {
        Connections.Clear();
        var fans = _host.Registry.Descriptors.Where(d => d.Kind == SensorKind.Fan && d.ProviderId != "nvml").ToList();
        foreach (var g in _host.Profile.Groups)
        {
            var saved = _host.Settings.Connections.FirstOrDefault(c => c.GroupId == g.Id);
            var copy = saved is null ? new ChannelConnection { GroupId = g.Id } : new ChannelConnection
            {
                GroupId = saved.GroupId, Controller = saved.Controller, Connector = saved.Connector, Signal = saved.Signal,
                TachSensorId = saved.TachSensorId, ExtraTachSensorIds = [.. saved.ExtraTachSensorIds],
                Splitter = saved.Splitter, State = saved.State, Notes = saved.Notes,
            };
            if (saved is null && g.Kind == ChannelKind.Pump)
            {
                // Pré-preenche a bomba com o vínculo de RPM já sugerido (continua "a validar").
                copy.Controller = ConnectionController.CoolerPump;
                copy.TachSensorId = _host.Settings.Bindings.FirstOrDefault(b => b.Role == ThermalRole.Pump)?.SensorId;
                if (copy.TachSensorId is not null) { copy.State = MappingState.Declared; copy.Connector = "CPU_OPT"; }
            }
            var options = new List<SensorOption> { new(null, "— sem leitura de rotação —") };
            options.AddRange(fans.Select(d => new SensorOption(d.SensorId, d.DisplayName)));
            // Tach gravado mas não enumerado agora (ex.: app sem elevação não vê o Super I/O): mantém a opção,
            // senão a lista vazia apagaria o vínculo ao salvar.
            if (copy.TachSensorId is { } saved1 && options.All(o => o.Id != saved1))
                options.Add(new SensorOption(saved1, $"{HeaderName(saved1)} (indisponível agora)"));
            var row = new ConnectionRow { Group = g, C = copy, TachOptions = options };
            if (g.Kind != ChannelKind.Pump)
            {
                var ids = fans.Select(d => d.SensorId).Concat(copy.ExtraTachSensorIds).Distinct();
                row.ExtraTachs.AddRange(ids.Select(id => new TachToggle(row, id,
                    fans.Any(f => f.SensorId == id) ? HeaderName(id) : $"{HeaderName(id)} (indisponível agora)")));
            }
            Connections.Add(row);
        }
        RefreshConnectionsLive();
    }

    // Nome do header pelo mapa da placa; sem descritor (sensor não enumerado), deduz pelo ID do LHM.
    private string HeaderName(string id) => _host.Registry.Descriptor(id)?.CandidateName
        ?? KnownFanHeaders.GetValueOrDefault(id) ?? id;

    // Mesmo mapa candidato da X870 AORUS usado pelo provedor LHM (BoardMaps), indexado pelo ID do tach.
    private static readonly Dictionary<string, string> KnownFanHeaders = new()
    {
        ["/lpc/it8696e/0/fan/0"] = "CPU_FAN", ["/lpc/it8696e/0/fan/1"] = "SYS_FAN1", ["/lpc/it8696e/0/fan/2"] = "SYS_FAN2",
        ["/lpc/it8696e/0/fan/3"] = "SYS_FAN3", ["/lpc/it8696e/0/fan/4"] = "CPU_OPT",
        ["/lpc/it87952e/0/fan/0"] = "SYS_FAN5_PUMP", ["/lpc/it87952e/0/fan/1"] = "SYS_FAN6_PUMP", ["/lpc/it87952e/0/fan/2"] = "SYS_FAN4",
    };

    private void RefreshConnectionsLive()
    {
        foreach (var c in Connections)
        {
            var values = c.C.Tachs().Select(id => _host.Registry.Latest(id)?.Value).ToList();
            var ok = values.OfType<double>().ToList();
            c.RpmText = values.Count == 0 ? "não informado" : ok.Count == 0 ? "sem valor"
                : values.Count == 1 ? $"{ok[0]:N0} RPM" : $"≈{ok.Average():N0} RPM · {ok.Count}/{values.Count}";
        }

        var claims = Connections.SelectMany(c => c.C.Tachs().Select(t => (t, c.Name))).GroupBy(x => x.t)
            .ToDictionary(g => g.Key, g => string.Join(", ", g.Select(x => x.Name).Distinct()));
        var pump = _host.Settings.Bindings.FirstOrDefault(b => b.Role == ThermalRole.Pump)?.SensorId;
        var rows = new List<HeaderRow>();
        foreach (var d in _host.Registry.Descriptors.Where(d => d.Kind == SensorKind.Fan && d.ProviderId != "nvml"))
        {
            var rpm = _host.Registry.Latest(d.SensorId)?.Value;
            var ctrlId = d.SensorId.Replace("/fan/", "/control/");
            var ctrl = _host.Registry.Latest(ctrlId);
            var claimed = claims.GetValueOrDefault(d.SensorId) ?? (d.SensorId == pump ? "Bomba (vínculo de sensor)" : "");
            rows.Add(new HeaderRow(d.CandidateName ?? "?", $"{d.HardwareName} · {d.OriginalName}",
                rpm is double r ? (r < 1 ? "0 (parado/sem fan)" : $"{r:N0}") : "—",
                ctrl?.Value is double cv ? $"{cv:0}%" : ctrl is null ? "—" : "indisponível",
                claimed, d.SensorId));
        }
        if (Headers.Count != rows.Count) { Headers.Clear(); foreach (var r in rows) Headers.Add(r); }
        else for (int i = 0; i < rows.Count; i++) if (Headers[i] != rows[i]) Headers[i] = rows[i];
    }

    private void SaveConnections()
    {
        _host.Settings.Connections = Connections.Select(c => c.C).ToList();
        _host.SaveSettings();
        _host.History?.Event("mapeamento", "Conexões físicas atualizadas");
        BuildConnections();
        RefreshGroupCardTexts();
        RefreshOverview();
        MessageBox.Show("Conexões salvas. A rotação dos grupos aparece no widget e na Visão geral.", "Hardware e conexões",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---------- Visão geral ----------
    private void RefreshOverview()
    {
        var brushes = new Dictionary<string, Brush>();
        var labels = new Dictionary<string, string>();
        foreach (var g in Live.Groups)
        {
            brushes[g.Id] = g.IsPump ? Palette.Accent : g.BarBrush;
            labels[g.Id] = g.IsPump ? $"Bomba\n{Live.Pump.ValueText} RPM" : $"{g.Name.Split(' ')[0]} {g.OutputText}\n{g.RpmText.Replace(" (média)", "")}";
        }
        foreach (var r in Live.Rows)
        {
            if (r.Role == ThermalRole.Gpu) { brushes["gpu"] = r.Current is null ? Palette.Stale : r.RoleBrush; labels["gpu"] = $"GPU {r.ValueText} °C"; }
            if (r.Role == ThermalRole.VrmMos) { brushes["placa"] = r.Current is null ? Palette.Stale : r.RoleBrush; labels["placa"] = $"VRM {r.ValueText} °C"; }
        }
        var ram = Live.Rows.Where(r => r.Role is ThermalRole.Ram1 or ThermalRole.Ram2 && r.Current is not null).Select(r => r.Current!.Value).DefaultIfEmpty().Max();
        brushes["memorias"] = Palette.ForRole(ThermalRole.Ram1);
        labels["memorias"] = ram > 0 ? $"RAM {ram:0.0} °C" : "RAM —";
        if (!Same(brushes, _caseBrushes)) CaseBrushes = brushes;
        if (!Same(labels, _caseLabels)) CaseLabels = labels;

        var confirmed = _host.Settings.Bindings.Count(b => b.SensorId is not null && b.Verified);
        var mapped = _host.Settings.Connections.Count(c => c.State != MappingState.Unmapped);
        var groups = _host.Profile.Groups.Count;
        SetupPending = confirmed < 7 || mapped < groups;
        SetupText = $"Falta terminar a configuração: {confirmed} de 7 sensores confirmados e {mapped} de {groups} conexões informadas.";
    }

    /// <summary>Evita redesenhar o gabinete quando nada mudou.</summary>
    private static bool Same<T>(Dictionary<string, T> a, IReadOnlyDictionary<string, T> b) where T : class =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) &&
            (Equals(v, kv.Value) || (v is SolidColorBrush x && kv.Value is SolidColorBrush y && x.Color == y.Color)));
}
