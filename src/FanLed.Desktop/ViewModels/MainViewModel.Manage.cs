using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using FanLed.Desktop.Infrastructure;
using FanLed.Desktop.Services;
using FanLed.Domain;
using FanLed.Storage;

namespace FanLed.Desktop.ViewModels;

public sealed class ManagedProfile(Profile p, bool active)
{
    public Profile Profile { get; } = p;
    public string Name { get; } = p.Name;
    public string Description { get; } = p.Description;
    public string Meta { get; } = $"v{p.Version} · {p.Curves.Count} curvas · {p.Groups.Count} grupos";
    public bool Active { get; } = active;
}

public sealed class RoleToggle(MainViewModel owner, ThermalRole role, bool on) : ObservableObject
{
    private bool _on = on;
    public ThermalRole Role { get; } = role;
    public string Label { get; } = ThermalRoles.DisplayName(role);
    public bool On { get => _on; set { if (Set(ref _on, value)) owner.OnWidgetRoleToggled(); } }
}

/// <summary>Páginas Perfis (criar, duplicar, comparar, importar/exportar, validar, reverter) e Configurações.</summary>
public sealed partial class MainViewModel
{
    private ManagedProfile? _managed;
    private Option<string>? _compareTarget;
    private string _renameText = "", _descriptionText = "", _newName = "";

    public ObservableCollection<ManagedProfile> ManagedProfiles { get; } = [];
    public ObservableCollection<string> DiffLines { get; } = [];
    public ObservableCollection<string> ManageValidation { get; } = [];
    public ObservableCollection<Option<string>> CompareTargets { get; } = [];
    public ObservableCollection<RoleToggle> WidgetRoles { get; } = [];

    public ManagedProfile? Managed
    {
        get => _managed;
        set
        {
            if (!Set(ref _managed, value) || value is null) return;
            RenameText = value.Name;
            DescriptionText = value.Description;
            NewName = value.Name + " (cópia)";
            CompareTargets.Clear();
            if (_host.Profiles.LoadPrevious(value.Profile.Id) is { } prev) CompareTargets.Add(new("prev", $"Versão anterior (v{prev.Version})"));
            foreach (var p in ManagedProfiles.Where(p => p.Profile.Id != value.Profile.Id)) CompareTargets.Add(new(p.Profile.Id, p.Name));
            if (DefaultProfiles.All().Any(d => d.Id == value.Profile.Id)) CompareTargets.Add(new("default", "Padrão de fábrica"));
            CompareTarget = CompareTargets.FirstOrDefault();
            ValidateManaged();
        }
    }
    public Option<string>? CompareTarget { get => _compareTarget; set { if (Set(ref _compareTarget, value)) RunCompare(); } }
    public string RenameText { get => _renameText; set => Set(ref _renameText, value); }
    public string DescriptionText { get => _descriptionText; set => Set(ref _descriptionText, value); }
    public string NewName { get => _newName; set => Set(ref _newName, value); }

    public ICommand ActivateManagedCommand { get; private set; } = null!;
    public ICommand EditManagedCommand { get; private set; } = null!;
    public ICommand DuplicateManagedCommand { get; private set; } = null!;
    public ICommand RenameManagedCommand { get; private set; } = null!;
    public ICommand DeleteManagedCommand { get; private set; } = null!;
    public ICommand ExportManagedCommand { get; private set; } = null!;
    public ICommand RevertManagedCommand { get; private set; } = null!;
    public ICommand RestoreDefaultsCommand { get; private set; } = null!;

    // ---------- Configurações ----------
    public LiveViewModel Widget => Live;
    public IReadOnlyList<Option<WidgetLayout>> LayoutOptions { get; } =
        [new(WidgetLayout.Expanded, "Expandido (linhas, gráfico, grupos)"), new(WidgetLayout.Vertical, "Compacto vertical"), new(WidgetLayout.Horizontal, "Compacto horizontal")];
    public bool StartWithWindows
    {
        get => MachineInfo.StartWithWindows;
        set
        {
            try
            {
                if (value && StartElevated)
                    MessageBox.Show("A tarefa elevada já inicia o app no logon; a entrada comum criaria uma segunda tentativa sem elevação.", "Inicialização");
                else MachineInfo.StartWithWindows = value;
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Inicialização", MessageBoxButton.OK, MessageBoxImage.Warning); }
            OnPropertyChanged();
        }
    }
    private bool? _startElevated;
    /// <summary>Tarefa agendada elevada no logon (lê CPU/placa/RAM sem prompt do UAC). Gerenciar exige app elevado.</summary>
    public bool StartElevated
    {
        get => _startElevated ??= ElevatedStartup.IsInstalled();
        set
        {
            try
            {
                if (!_host.Elevated)
                {
                    MessageBox.Show("Criar ou remover a tarefa elevada exige o app elevado. Use 'Reiniciar como administrador' e tente de novo.",
                        "Inicialização elevada", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else if (value)
                {
                    var msg = ElevatedStartup.Install(Environment.ProcessPath!);
                    if (MachineInfo.StartWithWindows) MachineInfo.StartWithWindows = false; // evita duas instâncias no logon
                    MessageBox.Show(msg + Environment.NewLine + Environment.NewLine + "A entrada comum de inicialização (sem elevação) foi desativada.", "Inicialização elevada");
                }
                else ElevatedStartup.Remove();
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Inicialização elevada", MessageBoxButton.OK, MessageBoxImage.Warning); }
            _startElevated = ElevatedStartup.IsInstalled();
            OnPropertyChanged();
            OnPropertyChanged(nameof(StartWithWindows));
            OnPropertyChanged(nameof(StartElevatedText));
        }
    }
    public bool CanManageElevatedStartup => _host.Elevated;
    public string StartElevatedText
    {
        get
        {
            var path = StartElevated ? ElevatedStartup.RegisteredPath() : null;
            if (path is null)
                return _host.Elevated
                    ? "Cria a tarefa \"" + ElevatedStartup.TaskName + "\" no Agendador: inicia elevado no logon, sem prompt do UAC. Recomendado para leitura completa."
                    : "Para criar a tarefa elevada, reinicie o app como administrador. A opção acima (sem elevação) não lê CPU, placa e RAM.";
            var same = string.Equals(Path.GetFullPath(path), Path.GetFullPath(Environment.ProcessPath!), StringComparison.OrdinalIgnoreCase);
            return same ? $"Tarefa ativa: {path}" : $"Tarefa ativa aponta para outro executável: {path}. Ligue de novo para apontar para este.";
        }
    }
    public bool WidgetOnStart
    {
        get => _host.Settings.Widget.Visible;
        set { _host.Settings.Widget.Visible = value; _host.SaveSettings(); OnPropertyChanged(); }
    }
    public bool HistoryEnabled
    {
        get => _host.Settings.HistoryEnabled;
        set { _host.Settings.HistoryEnabled = value; _host.SaveSettings(); OnPropertyChanged(); OnPropertyChanged(nameof(RestartNote)); }
    }
    public int HistoryRetentionHours
    {
        get => _host.Settings.HistoryRetentionHours;
        set { _host.Settings.HistoryRetentionHours = Math.Clamp(value, 1, 168); _host.SaveSettings(); OnPropertyChanged(); OnPropertyChanged(nameof(RestartNote)); }
    }
    public int HistoryMaxMb
    {
        get => (int)(_host.Settings.HistoryMaxBytes / (1024 * 1024));
        set { _host.Settings.HistoryMaxBytes = Math.Clamp(value, 50, 20_000) * 1024L * 1024; _host.SaveSettings(); OnPropertyChanged(); OnPropertyChanged(nameof(RestartNote)); }
    }
    public string RestartNote => "Mudanças de histórico valem na próxima inicialização do app.";
    public string HistorySizeText => _host.History is { } h
        ? $"Uso atual: {h.SizeBytes / 1048576.0:0.0} MB de {HistoryMaxMb} MB · ~{20 * 86400 / 1e6:0.#} mi amostras/dia com 20 sensores a 1 Hz · descartes da fila: {h.Dropped}"
        : "Histórico desativado.";
    public string HotkeyText => "Ctrl + Alt + Shift + F alterna \"cliques atravessam\" no widget (também pelo menu da bandeja).";
    public string VersionText => $"Fan & LED Control {typeof(App).Assembly.GetName().Version?.ToString(3)} · .NET {Environment.Version} · sem conexões externas; atualização manual.";
    public ICommand ClearHistoryCommand { get; private set; } = null!;
    public ICommand OpenLogsCommand { get; private set; } = null!;
    public ICommand ExportDiagnosticsCommand { get; private set; } = null!;

    private void InitManagement()
    {
        ActivateManagedCommand = new RelayCommand(() => { if (_managed is null) return; _host.ApplyProfile(_managed.Profile); RefreshManagedProfiles(); }, _ => _managed is not null);
        EditManagedCommand = new RelayCommand(() => { if (_managed is null) return; LoadDraft(_managed.Profile); NavigateRequested?.Invoke(Pages.Curves); }, _ => _managed is not null);
        DuplicateManagedCommand = new RelayCommand(DuplicateManaged, _ => _managed is not null);
        RenameManagedCommand = new RelayCommand(RenameManaged, _ => _managed is not null);
        DeleteManagedCommand = new RelayCommand(DeleteManaged, _ => _managed is not null && ManagedProfiles.Count > 1);
        ExportManagedCommand = new RelayCommand(() => ExportProfile(_managed?.Profile), _ => _managed is not null);
        RevertManagedCommand = new RelayCommand(RevertManaged, _ => _managed is not null);
        RestoreDefaultsCommand = new RelayCommand(() =>
        {
            var n = _host.Profiles.RestoreMissingDefaults();
            ReloadProfiles(_draft?.Id ?? _host.Profile.Id);
            MessageBox.Show(n == 0 ? "Todos os perfis padrão já existem." : $"{n} perfil(is) padrão recriado(s).", "Perfis");
        });
        ClearHistoryCommand = new RelayCommand(ClearHistory, _ => _host.History is not null);
        OpenLogsCommand = new RelayCommand(() => { Directory.CreateDirectory(AppPaths.Logs); Process.Start(new ProcessStartInfo(AppPaths.Logs) { UseShellExecute = true }); });
        ExportDiagnosticsCommand = new RelayCommand(ExportDiagnostics);
        foreach (var r in ThermalRoles.Temperatures) WidgetRoles.Add(new RoleToggle(this, r, _host.Settings.Widget.VisibleRoles.Contains(r)));
        InitSensorView();
    }

    internal void OnWidgetRoleToggled()
    {
        _host.Settings.Widget.VisibleRoles = WidgetRoles.Where(r => r.On).Select(r => r.Role).ToList();
        _host.SaveSettings();
        Live.ApplyVisibility();
    }

    private void RefreshManagedProfiles()
    {
        var selected = _managed?.Profile.Id ?? _host.Profile.Id;
        ManagedProfiles.Clear();
        foreach (var p in _host.Profiles.LoadAll()) ManagedProfiles.Add(new ManagedProfile(p, p.Id == _host.Profile.Id));
        _managed = null;
        Managed = ManagedProfiles.FirstOrDefault(p => p.Profile.Id == selected) ?? ManagedProfiles.FirstOrDefault();
    }

    private void ValidateManaged()
    {
        ManageValidation.Clear();
        if (_managed is null) return;
        var r = ProfileValidator.Validate(_managed.Profile);
        if (r.IsValid && r.Warnings.Count == 0) ManageValidation.Add("✓ Perfil válido");
        foreach (var e in r.Errors) ManageValidation.Add("✗ " + e);
        foreach (var w in r.Warnings) ManageValidation.Add("⚠ " + w);
    }

    private void RunCompare()
    {
        DiffLines.Clear();
        if (_managed is null || _compareTarget is null) return;
        Profile? other = _compareTarget.Value switch
        {
            "prev" => _host.Profiles.LoadPrevious(_managed.Profile.Id),
            "default" => DefaultProfiles.All().FirstOrDefault(p => p.Id == _managed.Profile.Id),
            var id => _host.Profiles.LoadAll().FirstOrDefault(p => p.Id == id),
        };
        if (other is null) { DiffLines.Add("Perfil de comparação não encontrado."); return; }
        var diff = ProfileDiff.Compare(other, _managed.Profile);
        if (diff.Count == 0) DiffLines.Add("Sem diferenças de comportamento.");
        foreach (var d in diff) DiffLines.Add(d);
    }

    private void DuplicateManaged()
    {
        if (_managed is null || string.IsNullOrWhiteSpace(NewName)) return;
        try
        {
            var copy = _host.Profiles.Duplicate(_managed.Profile, NewName.Trim());
            ReloadProfiles(_draft?.Id ?? copy.Id);
            Managed = ManagedProfiles.FirstOrDefault(p => p.Profile.Id == copy.Id);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Duplicar", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void RenameManaged()
    {
        if (_managed is null || string.IsNullOrWhiteSpace(RenameText)) return;
        var p = ProfileStore.Clone(_managed.Profile);
        p.Name = RenameText.Trim();
        p.Description = DescriptionText.Trim();
        try
        {
            var saved = _host.Profiles.Save(p, _managed.Profile.Version);
            if (_host.Profile.Id == saved.Id) _host.ApplyProfile(saved);
            ReloadProfiles(_draft?.Id ?? saved.Id);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Renomear", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void DeleteManaged()
    {
        if (_managed is null) return;
        if (_managed.Profile.Id == _host.Profile.Id) { MessageBox.Show("Ative outro perfil antes de excluir este.", "Excluir"); return; }
        if (MessageBox.Show($"Excluir o perfil '{_managed.Name}'? Uma cópia fica em profiles\\{_managed.Profile.Id}.json.deleted.", "Excluir perfil",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _host.Profiles.Delete(_managed.Profile.Id);
        _managed = null;
        ReloadProfiles(_host.Profile.Id);
    }

    /// <summary>Reverter = salvar o conteúdo da versão anterior como versão nova (histórico preservado).</summary>
    private void RevertManaged()
    {
        if (_managed is null) return;
        var prev = _host.Profiles.LoadPrevious(_managed.Profile.Id);
        if (prev is null) { MessageBox.Show("Não há versão anterior gravada para este perfil.", "Reverter"); return; }
        var diff = ProfileDiff.Compare(_managed.Profile, prev);
        if (MessageBox.Show($"Reverter '{_managed.Name}' para o conteúdo da v{prev.Version}?\n\n{string.Join("\n", diff.Take(12))}", "Reverter perfil",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            var saved = _host.Profiles.Save(prev, _managed.Profile.Version);
            if (_host.Profile.Id == saved.Id) _host.ApplyProfile(saved);
            ReloadProfiles(_draft?.Id ?? saved.Id);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Reverter", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ClearHistory()
    {
        if (_host.History is null) return;
        if (MessageBox.Show("Apagar todas as amostras e decisões gravadas? Os eventos são mantidos. Não pode ser desfeito.", "Limpar histórico",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            _host.History.ClearTelemetry();
            _host.History.Event("manutencao", "Histórico de telemetria apagado pelo usuário");
            OnPropertyChanged(nameof(HistorySizeText));
            RefreshHistory();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Limpar histórico", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    /// <summary>Diagnóstico local (JSON): provedores, sensores, vínculos e conexões. Nada é enviado para fora.</summary>
    private void ExportDiagnostics()
    {
        var dir = Path.Combine(AppPaths.Root, "reports");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"diagnostico-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        var report = new
        {
            GeneratedAt = DateTimeOffset.Now,
            App = VersionText,
            _host.Elevated,
            Board = MachineInfo.Board,
            Profile = $"{_host.Profile.Name} v{_host.Profile.Version}",
            Providers = Live.State?.Providers,
            Bindings = _host.Settings.Bindings,
            Connections = _host.Settings.Connections,
            Sensors = _host.Registry.Descriptors.Select(d => new { d.SensorId, d.HardwareName, d.OriginalName, d.CandidateName, Kind = d.Kind.ToString(), d.Unit,
                _host.Registry.Latest(d.SensorId)?.Value, Quality = _host.Registry.Latest(d.SensorId)?.Quality.ToString() }),
            HistoryBytes = _host.History?.SizeBytes,
        };
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        }));
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }
}
