using System.Text.Json;
using FanLed.Contracts;
using FanLed.Control;
using FanLed.Domain;
using FanLed.Engine;
using FanLed.Hardware.Lhm;
using FanLed.Hardware.Nvidia;
using FanLed.Storage;

namespace FanLed.Service;

/// <summary>
/// Laço de controle a 1 Hz: sensores → motor (mesmo perfil e vínculos do app) → ControlSupervisor → LHM.
/// Toda saída (parada, suspensão, falha, pedido do app) devolve os canais ao firmware.
/// </summary>
public sealed class ControlLoop : IDisposable
{
    private readonly IClock _clock = SystemClock.Instance;
    private readonly object _gate = new();
    private readonly List<ISensorProvider> _providers = [];
    private readonly SensorRegistry _registry = new();
    private readonly ControlSupervisor _supervisor;
    private readonly ServiceLog _log;
    private LhmChannelIo? _io;
    private ThermalEngine? _engine;
    private Profile? _profile;
    private List<SensorBinding> _bindings = [];
    private DateTime _configStamp, _settingsStamp, _profileStamp;
    private volatile bool _paused;
    private volatile string? _sessionChange;
    private DateTimeOffset? _lastCycle;
    private double? _cpuTemp;
    private string _message = "iniciando";
    private string? _loadFailure;
    private DateTime _soakPrunedOn;
    private DateTimeOffset _openedAt;
    private readonly SoakRecorder _soak = new();
    private IReadOnlyList<string> _otherFan = [];
    private long _ticks;
    private readonly LightingOutput _lightOutput;
    private readonly LightingSupervisor _lights;
    private ThermalColorMapper? _mapper;
    private readonly SensorRecovery _recovery = new();

    public ControlLoop(ServiceLog log)
    {
        _log = log;
        _lightOutput = new LightingOutput(_log.Write);
        _supervisor = new ControlSupervisor(new ControlConfig()); // desligado até o control.json ser lido em Open()
        _lights = new LightingSupervisor(_lightOutput, _log.Write);
        // Depois de Open: a RAM só responde com o driver já aberto pelo LHM. As luzes da placa não dependem dele.
        try { Open(); }
        finally { if (_lightOutput.RecoverFromPreviousRun() is { } recovered) _log.Write(recovered); }
    }

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public static string ConfigPath => Path.Combine(AppPaths.Root, ControlConfig.FileName);

    private void Open()
    {
        _openedAt = DateTimeOffset.Now;
        StartProviders();
        _io = new LhmChannelIo();
        _log.Write($"Canais encontrados no LHM: {_io.ChannelCount}/{QualificationPolicy.Channels.Count}" +
                   (_io.Missing.Any() ? $" (faltando: {string.Join(", ", _io.Missing)})" : ""));
        // O LHM captura o "modo original" na primeira escrita. Se um canal que deveria estar no automático do chip
        // já começa em modo software (ex.: sobra de uma execução morta), a devolução não volta ao automático: avisar.
        _io.Update();
        var readings = _io.Read();
        foreach (var c in QualificationPolicy.Channels.Where(c => c.ExternalOwner is null))
            if (readings.TryGetValue(c.ControlId, out var r) && r.DutyRead is double d)
                _log.Write($"ATENÇÃO: {c.Header} começou em modo software ({d:0} %), não no automático do chip. " +
                           "A devolução vai manter esse valor até a BIOS reassumir (reinício).");
        ReloadProfile(force: true);
    }

    /// <summary>Repasse das leituras ao app (sem tomar o _gate: o registro tem trava própria).</summary>
    public SensorFeed Feed(int knownDescriptors = 0)
    {
        var version = _registry.DescriptorsVersion;
        ISensorProvider[] providers;
        try { providers = [.. _providers]; } catch { providers = []; }
        return new SensorFeed(DateTimeOffset.UtcNow, ServiceVersion(),
            knownDescriptors == version ? [] : _registry.Descriptors, _registry.LatestAll(),
            providers.Select(p => new FeedProvider(p.ProviderId, p.DisplayName, p.Status.State.ToString(), p.Status.Message)).ToList(), version);
    }

    private void StartProviders()
    {
        _providers.Add(new NvmlSensorProvider());
        _providers.Add(new LhmSensorProvider(excludeNvidiaGpu: true));
        foreach (var p in _providers) _registry.Register(p.Start());
    }

    /// <summary>
    /// Leitura necessária sumiu (CPU ou grupo em fallback): reabre só os provedores de LEITURA. Os canais de escrita
    /// (LhmChannelIo) ficam como estão, para não perder o modo original capturado; o fallback segue valendo.
    /// </summary>
    private void CheckSensorRecovery(TimeSpan now, EngineResult? result)
    {
        var fallback = result?.Groups.Where(g => g.Mode != GroupMode.MonitorOnly && g.FallbackActive).Select(g => g.GroupName).ToList() ?? [];
        var missing = _cpuTemp is null || fallback.Count > 0;
        switch (_recovery.Step(now, missing))
        {
            case SensorRecoveryAction.Reopen:
                var why = string.Join(", ", (_cpuTemp is null ? new[] { "CPU sem leitura" } : []).Concat(fallback.Select(g => $"{g} em fallback")));
                _log.Write($"Sensores: {why}; reabrindo os provedores de leitura (tentativa {_recovery.Attempts})");
                foreach (var p in _providers) { try { p.Dispose(); } catch { } }
                _providers.Clear();
                try { StartProviders(); }
                catch (Exception ex) { _log.Write("Sensores: falha ao reabrir: " + ex.Message); }
                break;
            case SensorRecoveryAction.Recovered:
                _log.Write("Sensores: leituras de volta depois de reabrir os provedores");
                break;
        }
    }

    private void Close(string reason)
    {
        _lights.Release(reason);
        _lightOutput.Dispose();
        Apply(_supervisor.ReleaseAll(reason));
        WriteSoak(_soak.Flush());
        _io?.Dispose();
        _io = null;
        foreach (var p in _providers) { try { p.Dispose(); } catch { } }
        _providers.Clear();
        _registry.ClearSamples();
    }

    /// <summary>Conteúdo ilegível = controle desligado. Arquivo ocupado lança IOException: quem chama mantém o que já valia.</summary>
    private static ControlConfig LoadConfig()
    {
        try { return File.Exists(ConfigPath) ? Json.Read<ControlConfig>(ConfigPath) ?? new() : new(); }
        catch (JsonException) { return new ControlConfig(); }
    }

    private void ReloadProfile(bool force)
    {
        var settingsStamp = File.Exists(AppPaths.Settings) ? File.GetLastWriteTimeUtc(AppPaths.Settings) : default;
        var profileDir = Directory.Exists(AppPaths.Profiles) ? Directory.GetLastWriteTimeUtc(AppPaths.Profiles) : default;
        var configStamp = File.Exists(ConfigPath) ? File.GetLastWriteTimeUtc(ConfigPath) : default;
        if (!force && settingsStamp == _settingsStamp && profileDir == _profileStamp && configStamp == _configStamp) return;

        // Cada carimbo só é guardado depois de uma leitura bem-sucedida; senão o próximo ciclo tenta de novo.
        string? failure = null;
        if (force || configStamp != _configStamp)
        {
            try
            {
                ApplyConfig(LoadConfig());
                _configStamp = configStamp;
            }
            catch (Exception ex) { failure = "Falha ao ler control.json: " + ex.Message; }
        }
        if (force || settingsStamp != _settingsStamp || profileDir != _profileStamp)
        {
            try
            {
                var settings = new SettingsStore().Load();
                var all = new ProfileStore().LoadAll();
                var profile = all.FirstOrDefault(p => p.Id == settings.ActiveProfileId) ?? _profile ?? all.First();
                if (_profile is null || profile.Id != _profile.Id || profile.Version != _profile.Version)
                {
                    _engine = new ThermalEngine(profile);
                    _mapper = new ThermalColorMapper(profile.Lighting);
                    _log.Write($"Perfil: {profile.Name} v{profile.Version}");
                }
                _profile = profile;
                _bindings = [.. settings.Bindings];
                _settingsStamp = settingsStamp;
                _profileStamp = profileDir;
            }
            catch (Exception ex) { failure = "Falha ao carregar perfil/vínculos: " + ex.Message; }
        }
        if (failure is not null && failure != _loadFailure) _log.Write(failure);
        _loadFailure = failure;
    }

    private void ApplyConfig(ControlConfig cfg)
    {
        _supervisor.Reconfigure(cfg);
        _lightOutput.ConfigureKeyboard(cfg.KeyboardEnabled, cfg.KeyboardBrightness);
        _log.Write($"Configuração: controle {(cfg.Enabled ? "LIGADO" : "desligado")}, grupos [{string.Join(", ", cfg.Groups)}], " +
                   $"cedidos pelo dono externo [{string.Join(", ", cfg.ReleasedByExternalOwner)}], " +
                   $"luzes {(cfg.LightingEnabled ? "LIGADAS" : "com a placa")}, teclado {(cfg.KeyboardEnabled ? "sincronizado" : "com o G HUB")}");
    }

    /// <summary>Um ciclo do laço. Chamado a cada 1 s pelo host.</summary>
    public void Tick()
    {
        lock (_gate)
        {
            if (_paused || _io is null) return;
            try
            {
                ReloadProfile(force: false);
                var now = _clock.Monotonic;
                foreach (var p in _providers) _registry.Ingest(p.Poll(now, _clock.UtcNow));
                var snapshot = _registry.Snapshot(_bindings, _clock);
                var result = _engine?.Evaluate(snapshot);
                var cpu = snapshot.Get(ThermalRole.Cpu);
                _cpuTemp = cpu.Quality == SensorQuality.Valid || cpu.Quality == SensorQuality.MappingUnverified ? cpu.Value : null;

                _io.Update();
                Apply(_supervisor.Step(now, result, _cpuTemp, _io.Read()));
                _lastCycle = DateTimeOffset.Now;
                if (_ticks++ % 10 == 0) CheckOtherFanSoftware();
                WriteSoak(_soak.Add(DateTime.Now, _cpuTemp, _supervisor.Status));
                StepLights(now, result, snapshot);
                CheckSensorRecovery(now, result);
                var controlled = _supervisor.Status.Count(c => c.State == ChannelState.Controlled);
                _message = _supervisor.Config.Enabled ? $"controlando {controlled} conector(es)" : "controle desligado (BIOS no comando)";
            }
            catch (Exception ex)
            {
                _message = "erro no ciclo: " + ex.Message;
                _log.Write(_message);
                Apply(_supervisor.ReleaseAll("erro no ciclo"));
                _lights.Release("erro no ciclo");
            }
        }
    }

    /// <summary>Luzes: isoladas do ciclo térmico — qualquer erro aqui só vira falha de luz.</summary>
    private void StepLights(TimeSpan now, EngineResult? result, ThermalSnapshot snapshot)
    {
        try
        {
            if (Interlocked.Exchange(ref _sessionChange, null) is { } change)
            {
                if (_lights.State == LightState.Controlled) _log.Write($"Luzes: troca de sessão do Windows ({change}); reassumindo a placa");
                _lights.SessionChanged(now);
            }
            var frame = _mapper?.Frame(result, snapshot, now, _profile?.AllowUnverifiedInputs ?? true);
            _lights.Step(now, _supervisor.Config.LightingEnabled, _profile?.Lighting, frame);
        }
        catch (Exception ex) { _log.Write("Luzes: erro no ciclo: " + ex.Message); }
    }

    /// <summary>Avisa (sem fechar nada) quando abre ou fecha um programa que também escreve nas ventoinhas.</summary>
    private void CheckOtherFanSoftware()
    {
        IReadOnlyList<string> now;
        try
        {
            var processes = System.Diagnostics.Process.GetProcesses();
            try { now = FanSoftware.Detect(processes.Select(p => p.ProcessName).ToList()); }
            finally { foreach (var p in processes) p.Dispose(); }
        }
        catch { return; }
        foreach (var name in now.Except(_otherFan))
            _log.Write($"Programa de ventoinha aberto: {name} (pode reescrever os canais controlados)");
        foreach (var name in _otherFan.Except(now))
            _log.Write($"Programa de ventoinha fechado: {name}");
        _otherFan = now;
    }

    private void WriteSoak(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return;
        if (_soakPrunedOn != DateTime.Today) PruneSoak(); // o PC pode ficar semanas ligado
        try
        {
            Directory.CreateDirectory(AppPaths.Logs);
            var day = DateTime.ParseExact(lines[0][..10], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var file = SoakRecorder.FileFor(AppPaths.Logs, day);
            if (!File.Exists(file)) File.WriteAllText(file, SoakRecorder.Header + Environment.NewLine);
            File.AppendAllLines(file, lines);
        }
        catch { }
    }

    /// <summary>Mantém só 14 dias de resumos por minuto.</summary>
    private void PruneSoak()
    {
        _soakPrunedOn = DateTime.Today;
        try
        {
            foreach (var f in Directory.Exists(AppPaths.Logs) ? Directory.GetFiles(AppPaths.Logs, "minuto-*.csv") : [])
                if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-14)) File.Delete(f);
        }
        catch { }
    }

    private void Apply(IReadOnlyList<ChannelCommand> commands)
    {
        foreach (var cmd in commands)
        {
            try
            {
                _io?.Apply(cmd);
                if (cmd.Duty is null) _log.Write($"{cmd.Header}: devolvido ao firmware ({cmd.Reason})");
            }
            catch (Exception ex)
            {
                _log.Write($"{cmd.Header}: falha ao aplicar ({ex.Message})");
                if (cmd.Duty is not null && _supervisor.Fault(cmd.ControlId, "falha ao escrever: " + ex.Message) is { } release)
                    try { _io?.Apply(release); } catch { }
            }
        }
    }

    private static string ServiceVersion() => typeof(ControlLoop).Assembly.GetName().Version?.ToString(3) ?? "?";

    public ControlServiceStatus Status()
    {
        lock (_gate)
        {
            var cfg = _supervisor.Config;
            return new ControlServiceStatus(ControlProtocol.Version, typeof(ControlLoop).Assembly.GetName().Version?.ToString(3) ?? "?",
                StartedAt, _lastCycle, cfg.Enabled, cfg.Groups, _profile?.Name, _cpuTemp,
                _paused ? "pausado (suspensão)" : _message, _supervisor.Status, _otherFan,
                cfg.LightingEnabled, _lights.Message, _lights.LastColor is { } c ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : null, _profile?.Version,
                _lightOutput.KeyboardMessage);
        }
    }

    public string Handle(ControlRequest request)
    {
        lock (_gate)
        {
            switch (request.Command)
            {
                case ControlRequestKind.ReleaseAll:
                    // Pedido do usuário: devolve tudo e desliga a chave geral até nova ordem.
                    var cfg = _supervisor.Config;
                    cfg.Enabled = false;
                    cfg.LightingEnabled = false;
                    _lights.Release("pedido pelo app");
                    try { Json.WriteAtomic(ConfigPath, cfg); } catch (Exception ex) { _log.Write("Falha ao gravar control.json: " + ex.Message); }
                    _supervisor.Reconfigure(cfg);
                    Apply(_supervisor.ReleaseAll("pedido pelo app"));
                    _io?.ReleaseWritten();
                    _log.Write("Pedido do app: todos os canais e as luzes devolvidos ao firmware; controle desligado");
                    _message = "controle desligado (BIOS no comando)";
                    return "ok";
                case ControlRequestKind.Reload:
                    ReloadProfile(force: true);
                    return "ok";
                case ControlRequestKind.ResetFaults:
                    _supervisor.ResetFaults();
                    _log.Write("Falhas reconhecidas pelo app");
                    return "ok";
                default:
                    return "ok";
            }
        }
    }

    /// <summary>Suspensão: devolve tudo ao firmware e para o ciclo (plano, §14).</summary>
    public void Suspend()
    {
        lock (_gate)
        {
            _paused = true;
            _lights.Release("suspensão");
            Apply(_supervisor.ReleaseAll("suspensão"));
            WriteSoak(_soak.Flush());
            _io?.ReleaseWritten();
            _log.Write("Suspensão: canais devolvidos ao firmware");
        }
    }

    /// <summary>Retomada: reabre o hardware, descarta amostras antigas e só volta a escrever com leituras novas.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            // O Windows costuma mandar dois avisos de retomada (automática e por usuário). Sem suspensão pendente e com o
            // hardware reaberto há pouco, o segundo aviso é ignorado para não devolver e reassumir os canais à toa.
            if (!_paused && DateTimeOffset.Now - _openedAt < TimeSpan.FromSeconds(30))
            {
                _log.Write("Retomada: aviso repetido ignorado");
                return;
            }
            Close("retomada: reabrindo o hardware");
            Open();
            _paused = false;
            _log.Write("Retomada: hardware reidentificado");
        }
    }

    /// <summary>Troca de sessão do Windows: só marca o aviso (sem o _gate); o próximo ciclo reassume as luzes.</summary>
    public void SessionChanged(string change) => _sessionChange = change;

    public void ReleaseAll(string reason)
    {
        lock (_gate)
        {
            _lights.Release(reason);
            Apply(_supervisor.ReleaseAll(reason));
            _io?.ReleaseWritten();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            Close("serviço encerrado");
            _log.Write("Serviço encerrado: canais devolvidos ao firmware");
        }
    }
}

/// <summary>Log simples em arquivo (logs/servico.log), separado do histórico do app.</summary>
public sealed class ServiceLog(bool echo)
{
    private readonly object _gate = new();

    public void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
        lock (_gate)
        {
            if (echo) Console.WriteLine(line);
            try
            {
                Directory.CreateDirectory(AppPaths.Logs);
                File.AppendAllText(Path.Combine(AppPaths.Logs, "servico.log"), line + Environment.NewLine);
            }
            catch { }
        }
    }
}
