using FanLed.Contracts;
using FanLed.Control;
using FanLed.Domain;
using FanLed.Engine;
using FanLed.Hardware.Lhm;
using FanLed.Hardware.Nvidia;
using FanLed.Storage;

namespace FanLed.Desktop.Services;

public sealed record ProviderInfo(string Id, string Name, ProviderState State, string Message);

/// <summary>Estado publicado para a interface a cada ciclo.</summary>
public sealed record HostState(
    ThermalSnapshot Snapshot,
    EngineResult? Engine,
    LightingFrame Light,
    IReadOnlyList<ProviderInfo> Providers,
    Profile Profile,
    bool Elevated,
    long HistoryDropped,
    string? EngineError,
    double LoopMilliseconds,
    ControlServiceStatus? Control,
    bool WaitingService = false);

/// <summary>
/// Observador: lê sensores, calcula a demanda das curvas a 1 Hz e grava o histórico. NÃO escreve em ventoinhas,
/// bomba ou LEDs: quem escreve é o serviço Windows, que usa o mesmo motor e o mesmo perfil.
/// </summary>
public sealed class MonitoringHost : IAsyncDisposable
{
    private readonly IClock _clock = SystemClock.Instance;
    private readonly List<ISensorProvider> _providers = [];
    private readonly SettingsStore _settingsStore = new();
    private readonly object _gate = new();
    private HistoryStore? _history;
    private ThermalEngine? _engine;
    private ThermalColorMapper? _mapper;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private string? _engineError;
    private bool _suggestedAfterFirstPoll;
    private readonly Dictionary<string, ProviderState> _lastProviderState = [];
    private readonly Dictionary<string, TimeSpan> _unavailableSince = [];
    // Só reabre o que já funcionou nesta sessão: um provedor ausente na máquina não fica reiniciando.
    private readonly HashSet<string> _wasReady = [];
    private volatile bool _paused;
    private volatile bool _restartRequested;
    private string _restartReason = "";

    /// <summary>Provedor indisponível por mais que isso é reaberto (driver reiniciado, dispositivo reconectado).</summary>
    private static readonly TimeSpan ProviderRetry = TimeSpan.FromSeconds(60);

    public MonitoringHost()
    {
        Settings = _settingsStore.Load();
        Profiles = new ProfileStore();
        var all = Profiles.LoadAll();
        Profile = all.FirstOrDefault(p => p.Id == Settings.ActiveProfileId) ?? all.FirstOrDefault() ?? DefaultProfiles.Balanced();
        Elevated = LhmSensorProvider.IsElevated();
    }

    public SensorRegistry Registry { get; } = new();
    public MachineSettings Settings { get; }
    public ProfileStore Profiles { get; }
    public Profile Profile { get; private set; }
    public bool Elevated { get; }
    /// <summary>As leituras vêm do serviço de controle (não precisa de administrador nem de um segundo LHM).</summary>
    public bool UsingService { get; private set; }
    /// <summary>CPU, Super I/O e RAM disponíveis: pelo serviço ou com o app elevado.</summary>
    public bool SensorsComplete => UsingService || WaitingService || Elevated;
    /// <summary>
    /// O serviço está instalado e ainda não respondeu (o app costuma abrir segundos antes dele no logon). Espera em vez de
    /// concluir que ele não existe: sem isso, aparecia um aviso falso pedindo administrador.
    /// </summary>
    public bool WaitingService { get; private set; }
    private static readonly TimeSpan ServiceStartGrace = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ServiceLostAfter = TimeSpan.FromSeconds(25); // o Windows reinicia o serviço 10 s depois de uma queda
    private Func<bool> _serviceAvailable = ServiceSensorProvider.Available;
    private Func<bool> _serviceInstalled = ServiceSensorProvider.Installed;
    private TimeSpan _waitServiceUntil;
    private bool _waitOnRestart;
    private TimeSpan _nextServiceCheck;
    private TimeSpan? _serviceLostAt;
    private TimeSpan _nextControlPoll;
    private ControlServiceStatus? _control;
    public HistoryStore? History => _history;
    public HostState? Last { get; private set; }
    /// <summary>Incrementa quando o host altera vínculos sozinho (sugestões iniciais).</summary>
    public int BindingsVersion { get; private set; }

    public event Action<HostState>? Updated;

    public void Start()
    {
        if (Settings.HistoryEnabled)
        {
            try { _history = new HistoryStore(AppPaths.HistoryDb, TimeSpan.FromHours(Settings.HistoryRetentionHours), Settings.HistoryMaxBytes); }
            catch (Exception ex) { _engineError = "Histórico desativado: " + ex.Message; }
        }
        _history?.Event("inicio", $"Aplicativo iniciado (elevado: {Elevated}, perfil: {Profile.Name} v{Profile.Version})");

        OpenProviders(waitForService: true);

        ApplyProfile(Profile);
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    /// <summary>
    /// Prefere as leituras do serviço de controle; sem serviço, abre o LHM e o NVML no próprio app (CPU, Super I/O e
    /// RAM só com administrador). Nunca roda dois LHM ao mesmo tempo quando o serviço está ativo.
    /// </summary>
    private void OpenProviders(bool waitForService)
    {
        _serviceLostAt = null;
        UsingService = _serviceAvailable();
        WaitingService = !UsingService && waitForService && _serviceInstalled();
        if (WaitingService)
        {
            _waitServiceUntil = _clock.Monotonic + ServiceStartGrace;
            _history?.Event("provedor", "Esperando o serviço de controle iniciar");
            return;
        }
        if (UsingService)
        {
            var service = new ServiceSensorProvider();
            service.DescriptorsChanged += Registry.Register;
            _providers.Add(service);
        }
        else
        {
            _providers.Add(new NvmlSensorProvider());
            _providers.Add(new LhmSensorProvider(excludeNvidiaGpu: true));
        }
        foreach (var p in _providers) Registry.Register(p.Start());
        _history?.Event("provedor", UsingService ? "Leituras pelo serviço de controle" : "Leituras locais (serviço de controle não respondeu)");
    }

    /// <summary>Troca de origem: serviço caiu há mais de 25 s → leitura local; serviço voltou → leitura pelo serviço.</summary>
    private void CheckServiceSource(TimeSpan now)
    {
        if (UsingService)
        {
            var down = _providers.FirstOrDefault()?.Status.State == ProviderState.Unavailable;
            if (!down) { _serviceLostAt = null; return; }
            _serviceLostAt ??= now;
            if (now - _serviceLostAt > ServiceLostAfter) RequestRestart("serviço de controle parou de responder", waitForService: false);
        }
        else if (now >= _nextServiceCheck)
        {
            _nextServiceCheck = now + TimeSpan.FromSeconds(10);
            if (_serviceAvailable()) RequestRestart("serviço de controle disponível");
        }
    }

    /// <summary>Suspensão do Windows: o ciclo para e nada é gravado até o retorno.</summary>
    public void Suspend()
    {
        _paused = true;
        _history?.Event("energia", "Suspensão: ciclo pausado");
    }

    /// <summary>Retorno da suspensão: amostras antigas são descartadas, provedores reabertos e o hardware reidentificado (§19).</summary>
    public void Resume()
    {
        RequestRestart("retorno da suspensão");
        _paused = false;
    }

    public void RequestRestart(string reason, bool waitForService = true)
    {
        _restartReason = reason;
        _waitOnRestart = waitForService;
        _restartRequested = true;
    }

    // Roda na thread do ciclo, então não disputa os provedores com Poll.
    private void RestartProviders()
    {
        foreach (var p in _providers) { try { p.Dispose(); } catch { } }
        _providers.Clear();
        _lastProviderState.Clear();
        _unavailableSince.Clear();
        Registry.ClearSamples();
        OpenProviders(_waitOnRestart);
        lock (_gate)
        {
            // Filtros, histerese e rampas recomeçam: o estado anterior à pausa não vale mais.
            try { _engine = new ThermalEngine(Profile); } catch (Exception ex) { _engineError = ex.Message; }
        }
        _history?.Event("energia", $"Provedores reabertos ({_restartReason}); amostras antigas descartadas");
    }

    public void ApplyProfile(Profile profile)
    {
        lock (_gate)
        {
            try
            {
                _engine = new ThermalEngine(profile);
                _mapper = new ThermalColorMapper(profile.Lighting);
                Profile = profile;
                _engineError = null;
                if (Settings.ActiveProfileId != profile.Id)
                {
                    Settings.ActiveProfileId = profile.Id;
                    SaveSettings();
                }
                _history?.Event("perfil", $"Perfil ativo: {profile.Name} v{profile.Version}");
            }
            catch (Exception ex)
            {
                _engineError = ex.Message;
            }
        }
    }

    public void UpdateBindings(IEnumerable<SensorBinding> bindings)
    {
        lock (_gate)
        {
            Settings.Bindings = bindings.Select(b => new SensorBinding { Role = b.Role, SensorId = b.SensorId, Verified = b.Verified }).ToList();
            SaveSettings();
        }
        _history?.Event("mapeamento", "Vínculos de sensores atualizados");
    }

    /// <summary>
    /// Após a primeira leitura (valores disponíveis), sugere vínculos só para papéis vazios.
    /// Vínculos existentes, confirmados ou não, são preservados. Sugestões nascem não confirmadas.
    /// </summary>
    private void FillEmptyBindings()
    {
        lock (_gate)
        {
            var before = Settings.Bindings.Count(b => b.SensorId is not null);
            var merged = BindingSuggester.Suggest(Registry.Descriptors, Settings.Bindings, id => Registry.Latest(id)?.Value);
            if (merged.Count(b => b.SensorId is not null) <= before) return; // só grava quando um papel vazio ganhou sugestão
            Settings.Bindings = merged;
            BindingsVersion++;
            SaveSettings();
        }
        _history?.Event("mapeamento", "Sugestões (não confirmadas) aplicadas a papéis vazios");
    }

    public void SaveSettings()
    {
        try { _settingsStore.Save(Settings); } catch { /* configuração é best-effort; nunca derruba o laço */ }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            try { Tick(); }
            catch (Exception ex) { _engineError = "Falha no ciclo: " + ex.Message; }
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private void Tick()
    {
        if (_paused) return;
        if (_restartRequested)
        {
            _restartRequested = false;
            RestartProviders();
        }
        var started = _clock.Monotonic;
        var now = _clock.Monotonic;
        var utc = _clock.UtcNow;

        if (WaitingService)
        {
            // Nada é calculado nem gravado na espera: sem leituras, o motor registraria uma falsa ventilação de segurança.
            if (_serviceAvailable() || now >= _waitServiceUntil) OpenProviders(waitForService: false);
            if (WaitingService)
            {
                var waiting = new HostState(Registry.Snapshot(Settings.Bindings, _clock), null, new LightingFrame(new Rgb(64, 64, 64), null, "sem dados", true),
                    [], Profile, Elevated, _history?.Dropped ?? 0, _engineError, 0, null, WaitingService: true);
                Last = waiting;
                Updated?.Invoke(waiting);
                return;
            }
        }

        foreach (var p in _providers)
        {
            IReadOnlyList<SensorSample> samples;
            try { samples = p.Poll(now, utc); }
            catch (Exception ex) { samples = []; _history?.Event("provedor", $"{p.ProviderId}: {ex.Message}"); }
            Registry.Ingest(samples);
            _history?.Record(samples.Where(s => Registry.Descriptor(s.SensorId)?.Kind is SensorKind.Temperature or SensorKind.Fan));

            if (!_lastProviderState.TryGetValue(p.ProviderId, out var prev) || prev != p.Status.State)
            {
                _lastProviderState[p.ProviderId] = p.Status.State;
                _history?.Event("provedor", $"{p.DisplayName}: {p.Status.State} — {p.Status.Message}");
            }

            if (p.Status.State == ProviderState.Ready) _wasReady.Add(p.ProviderId);
            if (p.Status.State == ProviderState.Unavailable && _wasReady.Contains(p.ProviderId))
            {
                if (!_unavailableSince.TryGetValue(p.ProviderId, out var since)) _unavailableSince[p.ProviderId] = now;
                else if (now - since > ProviderRetry) { _unavailableSince.Remove(p.ProviderId); RequestRestart($"{p.DisplayName} indisponível"); }
            }
            else _unavailableSince.Remove(p.ProviderId);
        }

        CheckServiceSource(now);

        if (!_suggestedAfterFirstPoll)
        {
            _suggestedAfterFirstPoll = true;
            FillEmptyBindings();
        }

        ThermalEngine? engine; ThermalColorMapper? mapper; Profile profile; List<SensorBinding> bindings;
        lock (_gate) { engine = _engine; mapper = _mapper; profile = Profile; bindings = [.. Settings.Bindings]; }

        var snapshot = Registry.Snapshot(bindings, _clock);
        EngineResult? result = null;
        try
        {
            result = engine?.Evaluate(snapshot);
            if (result is not null) _history?.Record(result);
        }
        catch (Exception ex) { _engineError = "Motor: " + ex.Message; }

        var light = mapper?.Frame(result, snapshot, now, profile.AllowUnverifiedInputs)
                    ?? new LightingFrame(new Rgb(64, 64, 64), null, "sem perfil", true);

        if (now >= _nextControlPoll)
        {
            _control = ControlClient.Send(ControlRequestKind.Status, UsingService ? 600 : 100);
            // Sem resposta, tenta com menos frequência; respondendo, o estado não pode envelhecer (pareceria serviço travado).
            _nextControlPoll = now + (UsingService || _control is not null ? TimeSpan.FromSeconds(1.5) : TimeSpan.FromSeconds(10));
        }

        var state = new HostState(snapshot, result, light,
            _providers.Select(p => new ProviderInfo(p.ProviderId, p.DisplayName, p.Status.State, p.Status.Message)).ToList(),
            profile, Elevated, _history?.Dropped ?? 0, _engineError, (_clock.Monotonic - started).TotalMilliseconds, _control);
        Last = state;
        Updated?.Invoke(state);
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        if (_loop is not null) { try { await _loop; } catch (OperationCanceledException) { } }
        _history?.Event("fim", "Aplicativo encerrado");
        foreach (var p in _providers) p.Dispose();
        if (_history is not null) await _history.DisposeAsync();
        SaveSettings();
    }
}
