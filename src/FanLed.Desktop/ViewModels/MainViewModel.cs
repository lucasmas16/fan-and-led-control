using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using FanLed.Control;
using FanLed.Desktop.Controls;
using FanLed.Desktop.Infrastructure;
using FanLed.Desktop.Services;
using FanLed.Desktop.Views;
using FanLed.Domain;
using FanLed.Engine;
using FanLed.Storage;
using Microsoft.Win32;

namespace FanLed.Desktop.ViewModels;

/// <summary>Índices das páginas da navegação lateral (plano, seção 12).</summary>
public static class Pages
{
    public const int Overview = 0, Curves = 1, Lighting = 2, Profiles = 3, History = 4, Settings = 5, Sensors = 6, Hardware = 7;
}

public sealed class PointRow(MainViewModel owner, int index, CurvePoint p) : ObservableObject
{
    private double _t = p.Temperature, _d = p.Demand;
    public int Index { get; } = index;
    public double Temperature { get => _t; set { if (Set(ref _t, value)) owner.OnPointRowEdited(this); } }
    public double Demand { get => _d; set { if (Set(ref _d, value)) owner.OnPointRowEdited(this); } }
}

/// <summary>Curva dentro do painel "Combinar curvas" do grupo selecionado.</summary>
public sealed class GroupCurveRow(MainViewModel owner, GroupPolicy group, CurveDefinition curve) : ObservableObject
{
    private string _demandText = "—";
    public CurveDefinition Curve { get; } = curve;
    public string Name { get; } = curve.Name;
    public Brush ColorBrush { get; } = Palette.FromHex(curve.ColorHex);
    public bool Included
    {
        get => group.CurveIds.Contains(Curve.Id);
        set
        {
            if (value == Included) return;
            if (value) group.CurveIds.Add(Curve.Id); else group.CurveIds.Remove(Curve.Id);
            OnPropertyChanged();
            owner.DraftEdited();
        }
    }
    public string DemandText { get => _demandText; set => Set(ref _demandText, value); }
}

/// <summary>Cartão de grupo físico na página de curvas.</summary>
public sealed class GroupCardRow(MainViewModel owner, GroupPolicy group) : ObservableObject
{
    private string _demandText = "—";
    private string _curvesText = "";
    private bool _isSelected;
    private string _connectionText = "não mapeado";
    private Brush _connectionBrush = Palette.Stale;
    public GroupPolicy Group { get; } = group;
    public string Name => Group.Name;
    public bool IsPump => Group.Kind == ChannelKind.Pump;
    public bool CanToggle => !IsPump;
    private string _liveText = "";
    /// <summary>O que está acontecendo de verdade agora neste grupo (velocidade aplicada e rotação medida).</summary>
    public string LiveText { get => _liveText; set => Set(ref _liveText, value); }
    /// <summary>Ligado = o perfil controla o grupo; desligado = a BIOS cuida dele neste perfil.</summary>
    public bool Simulated
    {
        get => Group.Mode == GroupMode.Simulated;
        set
        {
            if (IsPump || value == Simulated) return;
            Group.Mode = value ? GroupMode.Simulated : GroupMode.MonitorOnly;
            OnPropertyChanged();
            owner.DraftEdited();
        }
    }
    public string DemandText { get => _demandText; set => Set(ref _demandText, value); }
    public string CurvesText { get => _curvesText; set => Set(ref _curvesText, value); }
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    public string ConnectionText { get => _connectionText; set => Set(ref _connectionText, value); }
    public Brush ConnectionBrush { get => _connectionBrush; set => Set(ref _connectionBrush, value); }
    public ICommand SelectCommand => new RelayCommand(() => owner.SelectedGroup = Group);
}

/// <summary>Etapa do fluxo aplicar: salvo → aceito → lido de volta → RPM respondeu (seção 12).</summary>
public sealed record StageRow(string Glyph, string Text, Brush Brush);

/// <summary>Painel completo (seção 12). Este arquivo: perfis, curvas, grupos e fluxo Simular → Validar → Aplicar.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly MonitoringHost _host;
    private Profile? _draft;
    /// <summary>Como o rascunho está gravado no disco: compara as mudanças sem reler os arquivos a cada arraste.</summary>
    private Profile? _saved;
    private int _draftBaseVersion;
    private int _page = -1;
    private CurveDefinition? _selectedCurve;
    private GroupPolicy? _selectedGroup;
    private string _validationText = "";
    private Brush _validationBrush = Palette.Ok;
    private int _editorRevision;
    private IReadOnlyDictionary<string, double?> _markers = new Dictionary<string, double?>();
    private Profile? _selectedProfileItem;
    private bool _suppressPointEvents;
    private int _seenBindingsVersion;
    private PointRow? _selectedPoint;
    private string _combineOutput = "—";
    private string _combineDominant = "";
    private string _pendingText = "";
    private bool _hasPending;
    private int _historyTestMinutes = 10;
    private DateTime _lastSlowRefresh = DateTime.MinValue;

    public MainViewModel(MonitoringHost host, LiveViewModel live)
    {
        _host = host;
        Live = live;
        ReloadProfiles(host.Profile.Id);
        _seenBindingsVersion = host.BindingsVersion;
        BuildBindings();
        BuildConnections();

        SaveCommand = new RelayCommand(_ => ApplyWithPreview(), _ => _draft is not null);
        RevertCommand = new RelayCommand(_ => LoadDraft(_host.Profiles.LoadAll().FirstOrDefault(p => p.Id == _draft?.Id) ?? _host.Profile), _ => HasPending);
        ResetDefaultCommand = new RelayCommand(ResetToDefault);
        ExportCommand = new RelayCommand(() => ExportProfile(_draft));
        ImportCommand = new RelayCommand(Import);
        SimulateCommand = new RelayCommand(SimulateInHistory);
        ValidateCommand = new RelayCommand(ShowValidation);
        AddPointCommand = new RelayCommand(AddPoint, _ => _selectedCurve is not null);
        RemovePointCommand = new RelayCommand(RemovePoint, _ => _selectedCurve is { Points.Count: > 2 } && _selectedPoint is not null);
        ResetCurveCommand = new RelayCommand(ResetCurve, _ => _selectedCurve is not null);
        SuggestBindingsCommand = new RelayCommand(SuggestBindings);
        SaveBindingsCommand = new RelayCommand(SaveBindings);
        RestartElevatedCommand = new RelayCommand(_ => RestartElevated(), _ => !_host.Elevated);
        RefreshEventsCommand = new RelayCommand(RefreshEvents);
        RefreshHistoryCommand = new RelayCommand(RefreshHistory);
        ExportHistoryCommand = new RelayCommand(ExportHistory);
        ResetPeaksCommand = new RelayCommand(() => { foreach (var r in Live.Rows) r.ResetPeak(); Live.Pump.ResetPeak(); });
        OpenDataFolderCommand = new RelayCommand(() => Process.Start(new ProcessStartInfo(AppPaths.Root) { UseShellExecute = true }));
        GoToCommand = new RelayCommand(p => NavigateRequested?.Invoke(Convert.ToInt32(p)));
        PreviewSweepCommand = new RelayCommand(ToggleSweep);
        SaveConnectionsCommand = new RelayCommand(SaveConnections);
        InitManagement();
        RefreshOverview();
        ApplyControlStatus();
    }

    public LiveViewModel Live { get; }
    public bool Elevated => _host.Elevated;
    /// <summary>Esconde o aviso de administrador quando as leituras vêm do serviço de controle.</summary>
    public bool SensorsComplete => _host.SensorsComplete;
    public string ElevationText => _host.UsingService
        ? "Leituras pelo serviço de controle."
        : _host.Elevated
        ? "O serviço de controle não respondeu. O app está lendo os sensores sozinho, como administrador."
        : "O serviço de controle não respondeu. Sem ele, as temperaturas da CPU, da placa e da RAM só aparecem como administrador.";
    private bool _lastSensorsComplete;
    public string DataFolder => AppPaths.Root;
    public ICommand GoToCommand { get; }
    /// <summary>Pedido de navegação para uma página (a janela troca a aba).</summary>
    public event Action<int>? NavigateRequested;

    // ---------- Perfis e curvas ----------
    public ObservableCollection<Profile> Profiles { get; } = [];
    public Profile? SelectedProfileItem
    {
        get => _selectedProfileItem;
        set
        {
            if (value is null || value.Id == _draft?.Id) { Set(ref _selectedProfileItem, value); return; }
            // Recusou descartar: a lista volta para o perfil que continua em edição.
            if (!ConfirmDiscard()) { Application.Current.Dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(SelectedProfileItem))); return; }
            Set(ref _selectedProfileItem, value);
            LoadDraft(value);
        }
    }

    /// <summary>Pergunta antes de jogar fora alterações ainda não aplicadas. true = pode seguir.</summary>
    public bool ConfirmDiscard() => !HasPending || _draft is null || Confirm(
        $"O perfil \"{_draft.Name}\" tem alterações que ainda não foram aplicadas.\n\nDescartar essas alterações?", "Alterações não aplicadas");

    private static bool Confirm(string text, string title) => (Owner is { } w
        ? MessageBox.Show(w, text, title, MessageBoxButton.YesNo, MessageBoxImage.Question)
        : MessageBox.Show(text, title, MessageBoxButton.YesNo, MessageBoxImage.Question)) == MessageBoxResult.Yes;

    /// <summary>Perfil em uso pelo serviço. Trocar aqui vale na hora.</summary>
    public Profile? ActiveProfile
    {
        get => Profiles.FirstOrDefault(p => p.Id == _host.Profile.Id);
        set { if (value is not null && value.Id != _host.Profile.Id) Activate(value.Id); }
    }

    private void Activate(string id)
    {
        if (_host.Profiles.LoadAll().FirstOrDefault(p => p.Id == id) is not { } p) return;
        _host.ApplyProfile(p);
        OnActiveProfileChanged();
    }

    private string? _seenActiveId;
    private void OnActiveProfileChanged()
    {
        _seenActiveId = _host.Profile.Id;
        if (!HasPending && _draft?.Id != _host.Profile.Id && Profiles.FirstOrDefault(p => p.Id == _host.Profile.Id) is { } p) LoadDraft(p);
        RefreshManagedProfiles();
        OnPropertyChanged(nameof(ActiveProfile));
        UpdatePending();
    }

    /// <summary>Página aberta (-1 = janela minimizada): só ela é recalculada a cada ciclo.</summary>
    public void SetPage(int page)
    {
        if (page == _page) return;
        _page = page;
        SetLightingVisible(page == Pages.Lighting);
        OnPropertyChanged(nameof(ApplyBarVisible));
        if (page == Pages.History) { RefreshEvents(); RefreshHistory(); }
        if (page == Pages.Settings) OnPropertyChanged(nameof(HistorySizeText));
        RefreshPage(slow: true);
    }

    /// <summary>A barra de aplicar fica nas páginas de edição e acompanha o usuário enquanto houver algo pendente.</summary>
    public bool ApplyBarVisible => _page is Pages.Curves or Pages.Lighting || HasPending;
    public Profile? Draft
    {
        get => _draft;
        private set
        {
            Set(ref _draft, value);
            OnPropertyChanged(nameof(DraftCurves)); OnPropertyChanged(nameof(DraftGroups)); OnPropertyChanged(nameof(Lighting));
            OnPropertyChanged(nameof(SimulatedGroups));
        }
    }
    public IEnumerable<CurveDefinition>? DraftCurves => _draft?.Curves;
    public IEnumerable<GroupPolicy>? DraftGroups => _draft?.Groups;
    public IEnumerable<GroupPolicy>? SimulatedGroups => _draft?.Groups.Where(g => g.Kind == ChannelKind.Fan);
    public ObservableCollection<PointRow> Points { get; } = [];
    public ObservableCollection<GroupCurveRow> GroupCurves { get; } = [];
    public ObservableCollection<GroupCardRow> GroupCards { get; } = [];
    public ObservableCollection<StageRow> ApplyStages { get; } = [];

    public CurveDefinition? SelectedCurve
    {
        get => _selectedCurve;
        set { if (Set(ref _selectedCurve, value)) { RebuildPointRows(); OnPropertyChanged(nameof(CurveSettingsEnabled)); } }
    }
    public bool CurveSettingsEnabled => _selectedCurve is not null;
    public PointRow? SelectedPoint { get => _selectedPoint; set => Set(ref _selectedPoint, value); }

    public GroupPolicy? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (!Set(ref _selectedGroup, value)) return;
            OnPropertyChanged(nameof(GroupSettingsEnabled));
            BuildGroupCurves();
            foreach (var c in GroupCards) c.IsSelected = c.Group == value;
            RecomputeDemand();
        }
    }
    public bool GroupSettingsEnabled => _selectedGroup is { Kind: ChannelKind.Fan };
    public string CombineOutput { get => _combineOutput; private set => Set(ref _combineOutput, value); }
    public string CombineDominant { get => _combineDominant; private set => Set(ref _combineDominant, value); }
    public string PendingText { get => _pendingText; private set => Set(ref _pendingText, value); }
    public bool HasPending { get => _hasPending; private set { if (!Set(ref _hasPending, value)) return; OnPropertyChanged(nameof(ApplyBarVisible)); System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }
    public int HistoryTestMinutes { get => _historyTestMinutes; set => Set(ref _historyTestMinutes, Math.Clamp(value, 1, 24 * 60)); }

    public int EditorRevision { get => _editorRevision; set => Set(ref _editorRevision, value); }
    public IReadOnlyDictionary<string, double?> Markers { get => _markers; private set => Set(ref _markers, value); }
    public string ValidationText { get => _validationText; private set => Set(ref _validationText, value); }
    public Brush ValidationBrush { get => _validationBrush; private set => Set(ref _validationBrush, value); }

    public ICommand SaveCommand { get; }
    public ICommand RevertCommand { get; }
    public ICommand ResetDefaultCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand SimulateCommand { get; }
    public ICommand ValidateCommand { get; }
    public ICommand AddPointCommand { get; }
    public ICommand RemovePointCommand { get; }
    public ICommand ResetCurveCommand { get; }

    private void ReloadProfiles(string selectId)
    {
        Profiles.Clear();
        foreach (var p in _host.Profiles.LoadAll()) Profiles.Add(p);
        var pick = Profiles.FirstOrDefault(p => p.Id == selectId) ?? Profiles.FirstOrDefault();
        // Mexer na lista (duplicar, restaurar padrões) não apaga o que está sendo editado.
        if (HasPending && pick is not null && pick.Id == _draft?.Id && pick.Version == _draftBaseVersion)
        {
            _selectedProfileItem = pick;
            OnPropertyChanged(nameof(SelectedProfileItem));
        }
        else if (pick is not null) LoadDraft(pick);
        _seenActiveId = _host.Profile.Id;
        OnPropertyChanged(nameof(ActiveProfile));
        RefreshManagedProfiles();
    }

    private void LoadDraft(Profile p)
    {
        var draft = ProfileStore.Clone(p);
        _draftBaseVersion = p.Version;
        _saved = ProfileStore.Clone(draft);
        ApplyStages.Clear();
        Draft = draft;
        _selectedProfileItem = Profiles.FirstOrDefault(x => x.Id == p.Id);
        OnPropertyChanged(nameof(SelectedProfileItem));
        SelectedCurve = draft.Curves.FirstOrDefault();
        BuildGroupCards();
        _selectedGroup = null;
        SelectedGroup = draft.Groups.FirstOrDefault(g => g.Kind == ChannelKind.Fan);
        NotifyLighting();
        LightingChanged();
        Validate();
        RecomputeDemand();
        UpdatePending();
    }

    private void RebuildPointRows()
    {
        _suppressPointEvents = true;
        Points.Clear();
        if (_selectedCurve is not null)
            for (int i = 0; i < _selectedCurve.Points.Count; i++) Points.Add(new PointRow(this, i, _selectedCurve.Points[i]));
        _suppressPointEvents = false;
    }

    private void BuildGroupCards()
    {
        GroupCards.Clear();
        if (_draft is null) return;
        foreach (var g in _draft.Groups) GroupCards.Add(new GroupCardRow(this, g));
        RefreshGroupCardTexts();
    }

    private void RefreshGroupCardTexts()
    {
        if (_draft is null) return;
        foreach (var c in GroupCards)
        {
            c.CurvesText = c.IsPump ? "sempre com a BIOS" : string.Join(" + ", c.Group.CurveIds.Select(id => _draft.FindCurve(id)?.Name.Split(' ')[0] ?? id));
            var conn = _host.Settings.Connections.FirstOrDefault(x => x.GroupId == c.Group.Id);
            (c.ConnectionText, c.ConnectionBrush) = conn?.State switch
            {
                MappingState.Confirmed => ("", Palette.Ok),
                MappingState.Declared => ("a validar", Palette.Unverified),
                _ => ("não mapeado", Palette.Stale),
            };
            c.IsSelected = c.Group == _selectedGroup;
        }
        RefreshGroupCardLive();
    }

    private void RefreshGroupCardLive()
    {
        foreach (var c in GroupCards)
            if (Live.Groups.FirstOrDefault(g => g.Id == c.Group.Id) is { } g)
                c.LiveText = c.IsPump ? $"{Live.Pump.ValueText} RPM" : $"{g.OutputText} · {g.RpmText}";
    }

    private void BuildGroupCurves()
    {
        GroupCurves.Clear();
        if (_draft is null || _selectedGroup is null) return;
        foreach (var c in _draft.Curves) GroupCurves.Add(new GroupCurveRow(this, _selectedGroup, c));
    }

    internal void OnPointRowEdited(PointRow row)
    {
        if (_suppressPointEvents || _selectedCurve is null || row.Index >= _selectedCurve.Points.Count) return;
        _selectedCurve.Points[row.Index] = new CurvePoint(row.Temperature, row.Demand);
        EditorRevision++;
        DraftEdited();
    }

    /// <summary>Chamado pelo editor gráfico e por campos de configuração.</summary>
    public void DraftEdited()
    {
        ApplyStages.Clear();
        if (_selectedCurve is not null && Points.Count != _selectedCurve.Points.Count) RebuildPointRows();
        else if (_selectedCurve is not null)
        {
            _suppressPointEvents = true;
            for (int i = 0; i < Points.Count; i++)
            {
                Points[i].Temperature = _selectedCurve.Points[i].Temperature;
                Points[i].Demand = _selectedCurve.Points[i].Demand;
            }
            _suppressPointEvents = false;
        }
        RefreshGroupCardTexts();
        Validate();
        RecomputeDemand();
        if (_page == Pages.Lighting) LightingChanged();
        UpdatePending();
    }

    private void UpdatePending()
    {
        if (_draft is null) return;
        var n = _saved is null ? 1 : ProfileDiff.Compare(_saved, _draft).Count;
        HasPending = n > 0;
        PendingText = n > 0 ? $"{(n == 1 ? "1 alteração ainda não aplicada" : $"{n} alterações ainda não aplicadas")} em {_draft.Name}"
            : _draft.Id != _host.Profile.Id ? $"Editando {_draft.Name}. O perfil em uso é {_host.Profile.Name}."
            : $"{_draft.Name} está em uso, sem alterações pendentes";
        OnPropertyChanged(nameof(ApplyText));
    }

    public string ApplyText => HasPending || _draft?.Id == _host.Profile.Id ? "Aplicar" : "Usar este perfil";

    private void Validate()
    {
        if (_draft is null) return;
        var r = ProfileValidator.Validate(_draft);
        ValidationBrush = !r.IsValid ? Palette.Bad : r.Warnings.Count > 0 ? Palette.Unverified : Palette.Ok;
        ValidationText = r.IsValid && r.Warnings.Count == 0 ? "Perfil válido." : r.ToString();
    }

    /// <summary>
    /// O que as curvas em edição pedem com as temperaturas de agora, sem os filtros e rampas acumulados no serviço.
    /// </summary>
    public void RecomputeDemand()
    {
        if (_draft is null) return;
        if (!ProfileValidator.Validate(_draft).IsValid)
        {
            CombineOutput = "—";
            CombineDominant = "corrija os erros do perfil";
            return;
        }

        if (Live.State?.Snapshot is not { } snapshot)
        {
            CombineOutput = "—";
            CombineDominant = "Aguardando as leituras";
            return;
        }
        var result = new ThermalEngine(ProfileStore.Clone(_draft)).Evaluate(snapshot);
        foreach (var g in result.Groups)
        {
            var output = g.Mode == GroupMode.MonitorOnly ? "BIOS" : g.Desired is double d ? $"{d:0.#}%" : "—";
            var card = GroupCards.FirstOrDefault(c => c.Group.Id == g.GroupId);
            if (card is not null) card.DemandText = output;
        }
        foreach (var row in GroupCurves)
        {
            var c = result.Curve(row.Curve.Id);
            row.DemandText = c?.Demand is double d ? $"{d:0}%" : c?.Status == CurveStatus.MissingCritical ? "sem sensor" : "n/d";
        }
        var sel = _selectedGroup is null ? null : result.Group(_selectedGroup.Id);
        CombineOutput = sel is null ? "—" : sel.Mode == GroupMode.MonitorOnly ? "BIOS" : sel.Desired is double o ? $"{o:0}%" : "—";
        CombineDominant = sel switch
        {
            null => "",
            { Mode: GroupMode.MonitorOnly } => "A BIOS mantém o controle deste grupo",
            { CriticalOverride: true } => "Temperatura crítica: ventilação de segurança",
            { FallbackActive: true } => "Sensor ausente: ventilação de segurança",
            { DominantName: { } n } => $"{n.Split(' ')[0]} está mandando na ventilação" + (sel.ActiveLimits.Count > 0 ? $" · {string.Join("; ", sel.ActiveLimits)}" : ""),
            _ => "Nenhuma curva com dados",
        };
        Markers = result.Curves.ToDictionary(c => c.CurveId, c => c.EffectiveInput);
        EditorRevision++;
    }

    // ---------- Editor: barra de ferramentas ----------
    private void AddPoint()
    {
        if (_selectedCurve is null) return;
        var pts = _selectedCurve.Points;
        int at = 1; double gap = -1;
        for (int i = 1; i < pts.Count; i++)
            if (pts[i].Temperature - pts[i - 1].Temperature > gap) { gap = pts[i].Temperature - pts[i - 1].Temperature; at = i; }
        if (pts.Count < 2 || gap < 1) { MessageBox.Show("Não há espaço entre pontos para inserir outro."); return; }
        var a = pts[at - 1]; var b = pts[at];
        pts.Insert(at, new CurvePoint(Math.Round((a.Temperature + b.Temperature), 0) / 2, Math.Round((a.Demand + b.Demand), 0) / 2));
        EditorRevision++;
        DraftEdited();
    }

    private void RemovePoint()
    {
        if (_selectedCurve is null || _selectedPoint is null || _selectedCurve.Points.Count <= 2) return;
        _selectedCurve.Points.RemoveAt(_selectedPoint.Index);
        SelectedPoint = null;
        EditorRevision++;
        DraftEdited();
    }

    private void ResetCurve()
    {
        if (_draft is null || _selectedCurve is null) return;
        var def = DefaultProfiles.All().FirstOrDefault(p => p.Id == _draft.Id)?.FindCurve(_selectedCurve.Id)
                  ?? DefaultProfiles.Balanced().FindCurve(_selectedCurve.Id);
        if (def is null) { MessageBox.Show("Esta curva não tem versão padrão."); return; }
        _selectedCurve.Points = [.. def.Points];
        EditorRevision++;
        DraftEdited();
    }

    // ---------- Simular → Validar → Aplicar (seção 12) ----------
    private List<string> ChannelLines(Profile p)
    {
        var lines = new List<string>();
        foreach (var g in p.Groups)
        {
            var conn = _host.Settings.Connections.FirstOrDefault(c => c.GroupId == g.Id);
            var connText = conn is null || conn.State == MappingState.Unmapped
                ? "conexão não informada"
                : $"{Labels.Controller(conn.Controller)} {conn.Connector} · {Labels.Signal(conn.Signal)} · {(conn.State == MappingState.Confirmed ? "confirmada" : "a validar")}";
            if (g.Mode == GroupMode.MonitorOnly)
            {
                lines.Add($"{g.Name}: a BIOS mantém o controle · {connText}");
                continue;
            }
            var sources = g.CurveIds.Select(id => p.FindCurve(id)).Where(c => c is not null).Select(c =>
            {
                var roles = string.Join("+", c!.Inputs.Select(r =>
                {
                    var b = _host.Settings.Bindings.FirstOrDefault(x => x.Role == r);
                    var state = b?.SensorId is null ? "sem sensor" : b.Verified ? "confirmado" : "não confirmado";
                    return $"{ThermalRoles.DisplayName(r)} ({state})";
                }));
                return $"{c.Name.Split(' ')[0]} ← {roles}";
            });
            lines.Add($"{g.Name}: vale quem pedir mais de [{string.Join("; ", sources)}] · mínimo {g.MinDemand:0}% · sem sensor {g.FallbackDemand:0}% · {connText}");
        }
        return lines;
    }

    private void ShowValidation()
    {
        if (_draft is null) return;
        var r = ProfileValidator.Validate(_draft);
        var sections = new List<ReportSection>
        {
            new(r.IsValid ? "✓ Sem erros" : $"✗ {r.Errors.Count} erro(s) — não pode ser aplicado", r.Errors.Count == 0 ? ["Pontos em ordem, ventilação sempre crescente e mínimos coerentes."] : r.Errors),
        };
        if (r.Warnings.Count > 0) sections.Add(new("Avisos", r.Warnings));
        sections.Add(new("Grupos, sensores e mínimos", ChannelLines(_draft)));
        ReportWindow.Show(Owner, "Validar perfil", $"{_draft.Name} (rascunho sobre v{_draftBaseVersion})", sections);
    }

    private void ApplyWithPreview()
    {
        if (_draft is null) return;
        var r = ProfileValidator.Validate(_draft);
        if (!r.IsValid) { ShowValidation(); return; }
        var saved = _host.Profiles.LoadAll().FirstOrDefault(p => p.Id == _draft.Id);
        var diff = saved is null ? ["Perfil novo"] : ProfileDiff.Compare(saved, _draft);
        var sections = new List<ReportSection>
        {
            new($"Mudanças em relação à v{_draftBaseVersion}", diff.Count == 0 ? ["Nenhuma mudança: aplicar apenas reativa este perfil."] : diff),
            new("Grupos, sensores e mínimos", ChannelLines(_draft)),
            new("O que acontece ao aplicar", [
                "1. O perfil é salvo em uma versão nova. A anterior fica guardada e pode ser recuperada em Perfis.",
                Live.Control is { ControlEnabled: true } ? "2. O serviço passa a usar este perfil nas ventoinhas em cerca de 1 segundo, respeitando a velocidade de subida e descida."
                    : "2. As ventoinhas continuam com a BIOS, porque o controle está desligado ou o serviço não respondeu.",
                Live.Control is { LightingEnabled: true } ? "3. As luzes do gabinete passam a seguir a iluminação deste perfil."
                    : "3. As luzes continuam com o efeito da placa, porque o controle das luzes está desligado."]),
        };
        if (r.Warnings.Count > 0) sections.Add(new("Avisos", r.Warnings));
        if (ReportWindow.Show(Owner, "Aplicar perfil", $"{_draft.Name} → v{_draftBaseVersion + 1}", sections, primary: "Aplicar")) SaveDraft();
    }

    private void SaveDraft()
    {
        if (_draft is null) return;
        try
        {
            var saved = _host.Profiles.Save(_draft, _draftBaseVersion);
            _host.ApplyProfile(saved);
            ReloadProfiles(saved.Id);
            ValidationText = $"Perfil salvo (versão {saved.Version}).";
            ValidationBrush = Palette.Ok;
            _appliedAt = DateTimeOffset.Now;
            RefreshApplyStages();
        }
        catch (ProfileConflictException ex)
        {
            MessageBox.Show(ex.Message + "\nRecarregue o perfil antes de salvar.", "Conflito de versão", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Não foi possível salvar", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>Roda rascunho e perfil ativo sobre o histórico gravado e compara as saídas por grupo.</summary>
    private void SimulateInHistory()
    {
        if (_draft is null) return;
        if (!ProfileValidator.Validate(_draft).IsValid) { ShowValidation(); return; }
        if (_host.History is null) { MessageBox.Show("Histórico desativado nas configurações."); return; }

        var to = DateTimeOffset.UtcNow;
        var from = to.AddMinutes(-HistoryTestMinutes);
        var series = new Dictionary<ThermalRole, IReadOnlyList<HistoryPoint>>();
        foreach (var b in _host.Settings.Bindings.Where(b => b.SensorId is not null && b.Role != ThermalRole.Pump))
            series[b.Role] = _host.History.Query(b.SensorId!, from, to);
        var validCpu = series.TryGetValue(ThermalRole.Cpu, out var cpu) ? cpu.Count(p => p.Value is not null) : 0;
        if (validCpu < 10)
        {
            MessageBox.Show("Histórico insuficiente para o período (menos de 10 amostras válidas de CPU). Deixe o app rodando alguns minutos.", "Simular no histórico");
            return;
        }
        var steps = HistoryReplay.BuildSteps(series, from, to);
        var draftRes = SimulationRunner.Run(ProfileStore.Clone(_draft), steps);
        var activeRes = SimulationRunner.Run(ProfileStore.Clone(_host.Profile), steps);

        var sections = new List<ReportSection>();
        foreach (var g in _draft.Groups.Where(g => g.Mode == GroupMode.Simulated))
        {
            var d = draftRes.Select(x => x.Group(g.Id)?.Output).ToList();
            var a = activeRes.Select(x => x.Group(g.Id)?.Output).ToList();
            var dom = draftRes.Select(x => x.Group(g.Id)?.DominantName?.Split(' ')[0]).Where(x => x is not null)
                .GroupBy(x => x).OrderByDescending(x => x.Count()).Select(x => $"{x.Key} {100.0 * x.Count() / draftRes.Count:0}%");
            var switches = draftRes.Zip(draftRes.Skip(1)).Count(p => p.First.Group(g.Id)?.DominantCurveId != p.Second.Group(g.Id)?.DominantCurveId);
            var atFloor = d.Count(v => v is double x && x <= g.MinDemand + 0.5) * 100.0 / Math.Max(1, d.Count);
            sections.Add(new(g.Name, [
                $"Rascunho: {Stats(d)} · no piso {atFloor:0}% do tempo",
                $"Ativo ({_host.Profile.Name} v{_host.Profile.Version}): {Stats(a)}",
                $"Diferença média: {Mean(d) - Mean(a):+0.0;-0.0;0} p.p. · dominante: {string.Join(", ", dom)} · trocas de dominante: {switches}",
            ]));
        }
        var chartGroup = _selectedGroup is { Mode: GroupMode.Simulated } ? _selectedGroup : _draft.Groups.FirstOrDefault(g => g.Mode == GroupMode.Simulated);
        IReadOnlyList<ChartSeries> chart = [];
        if (chartGroup is not null)
        {
            var n = steps.Count;
            ChartPoint P(int i, double? v) => new(i - n + 1, v);
            chart =
            [
                new ChartSeries($"Rascunho · {chartGroup.Name}", Palette.Accent, draftRes.Select((x, i) => P(i, x.Group(chartGroup.Id)?.Output)).ToList(), "%"),
                new ChartSeries($"Ativo v{_host.Profile.Version}", Palette.Dim, activeRes.Select((x, i) => P(i, x.Group(chartGroup.Id)?.Output)).ToList(), "%"),
            ];
        }
        sections.Add(new("Como ler", [
            "Replay segundo a segundo das temperaturas gravadas, com a suavização, os mínimos e as velocidades de subida e descida de cada perfil.",
            "Lacunas do histórico entram como sensor indisponível (podem acionar a ventilação de segurança), nunca como zero.",
            "Este teste não muda as ventoinhas."]));
        ReportWindow.Show(Owner, "Simular no histórico", $"Últimos {HistoryTestMinutes} min · {steps.Count} passos de 1 s", sections,
            chart: chart, chartSeconds: steps.Count, chartUnit: "%");
    }

    private static double Mean(List<double?> v) => v.Where(x => x.HasValue).Select(x => x!.Value).DefaultIfEmpty(0).Average();
    private static string Stats(List<double?> v)
    {
        var s = v.Where(x => x.HasValue).Select(x => x!.Value).OrderBy(x => x).ToList();
        if (s.Count == 0) return "sem dados";
        return $"média {s.Average():0.0}% · p95 {s[(int)Math.Min(s.Count - 1, Math.Ceiling(s.Count * 0.95) - 1)]:0.0}% · máx {s[^1]:0.0}%";
    }

    private void ResetToDefault()
    {
        if (_draft is null) return;
        var def = DefaultProfiles.All().FirstOrDefault(p => p.Id == _draft.Id);
        if (def is null) { MessageBox.Show("Este perfil não tem versão padrão."); return; }
        def.Version = _draftBaseVersion;
        Draft = def;
        SelectedCurve = def.Curves.FirstOrDefault();
        BuildGroupCards();
        _selectedGroup = null;
        SelectedGroup = def.Groups.FirstOrDefault(g => g.Kind == ChannelKind.Fan);
        NotifyLighting();
        DraftEdited();
    }

    private void ExportProfile(Profile? p)
    {
        if (p is null) return;
        var dlg = new SaveFileDialog { FileName = $"{p.Id}.json", Filter = "Perfil (*.json)|*.json" };
        if (dlg.ShowDialog() == true) _host.Profiles.Export(p, dlg.FileName);
    }

    private void Import()
    {
        if (!ConfirmDiscard()) return;
        var dlg = new OpenFileDialog { Filter = "Perfil (*.json)|*.json" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var p = _host.Profiles.Import(dlg.FileName);
            var existing = _host.Profiles.LoadAll().FirstOrDefault(x => x.Id == p.Id);
            var saved = _host.Profiles.Save(p, existing?.Version ?? 0);
            ReloadProfiles(saved.Id);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Importação recusada", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void RestartElevated()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", Arguments = "--elevated-restart" });
            ((App)Application.Current).Quit();
        }
        catch (System.ComponentModel.Win32Exception) { /* usuário cancelou o UAC */ }
    }

    public ICommand RestartElevatedCommand { get; }

    private static Window? Owner => Application.Current.Windows.OfType<MainWindow>().FirstOrDefault();

    // ---------- Ciclo ----------
    public void OnHostUpdated()
    {
        if (_lastSensorsComplete != _host.SensorsComplete)
        {
            _lastSensorsComplete = _host.SensorsComplete;
            OnPropertyChanged(nameof(SensorsComplete)); OnPropertyChanged(nameof(ElevationText));
        }
        if (_seenBindingsVersion != _host.BindingsVersion) { _seenBindingsVersion = _host.BindingsVersion; BuildBindings(); }
        if (_seenActiveId != _host.Profile.Id) OnActiveProfileChanged(); // trocado pela bandeja
        ApplyControlStatus();
        if (ApplyStages.Count > 0) RefreshApplyStages();
        var slow = DateTime.UtcNow - _lastSlowRefresh > TimeSpan.FromSeconds(1.9);
        if (slow) _lastSlowRefresh = DateTime.UtcNow;
        RefreshPage(slow);
    }

    private void RefreshPage(bool slow)
    {
        switch (_page)
        {
            case Pages.Overview: RefreshOverview(); break;
            case Pages.Curves: RecomputeDemand(); RefreshGroupCardLive(); break;
            case Pages.Lighting: if (slow) LightingChanged(); break;
            case Pages.History: if (HistoryLive) RefreshHistory(onlyIfDue: true); break;
            case Pages.Sensors: if (slow) RefreshSensors(); break;
            case Pages.Hardware: if (slow) RefreshConnectionsLive(); break;
        }
    }

    // ---------- Depois de aplicar: o que já foi confirmado ----------
    private DateTimeOffset _appliedAt;

    private void RefreshApplyStages()
    {
        const string done = "\uE73E", waiting = "\uE823", info = "\uE946";
        var stages = new List<StageRow> { new(done, "Perfil salvo", Palette.Ok) };
        var s = Live.Control;
        if (s is null) stages.Add(new(info, "O serviço não respondeu: a BIOS segue no controle", Palette.Unverified));
        else if (!s.ControlEnabled && !s.LightingEnabled) stages.Add(new(info, "O controle está desligado: ligue na Visão geral", Palette.Unverified));
        else
        {
            var received = s.LastCycleAt > _appliedAt.AddSeconds(1) && (s.ProfileVersion is int v ? v == _host.Profile.Version : true) && s.ProfileName == _host.Profile.Name;
            stages.Add(received ? new(done, "Serviço usando o perfil", Palette.Ok) : new(waiting, "Aguardando o serviço", Palette.Dim));
            var active = s.Channels.Where(c => c.State == ChannelState.Controlled).ToList();
            if (received && active.Count > 0)
                stages.Add(active.All(c => c.Rpm > 0) ? new(done, $"{active.Count} conectores girando sob controle", Palette.Ok) : new(waiting, "Conferindo a rotação", Palette.Dim));
        }
        if (stages.SequenceEqual(ApplyStages)) return;
        ApplyStages.Clear();
        foreach (var x in stages) ApplyStages.Add(x);
    }
}

/// <summary>Rótulos em português para enums de conexão.</summary>
public static class Labels
{
    public static string Controller(ConnectionController c) => c switch
    {
        ConnectionController.MotherboardHeader => "Placa-mãe",
        ConnectionController.MsiEz120 => "Hub MSI EZ120",
        ConnectionController.CoolerPump => "Bomba A15",
        _ => "Desconhecido",
    };
    public static string Signal(ConnectionSignal s) => s switch
    {
        ConnectionSignal.Pwm => "PWM",
        ConnectionSignal.Dc => "DC (tensão)",
        _ => "desconhecido",
    };
    public static string State(MappingState s) => s switch
    {
        MappingState.Confirmed => "Confirmado",
        MappingState.Declared => "Declarado",
        _ => "Não mapeado",
    };
}
