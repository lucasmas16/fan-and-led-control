using FanLed.Engine;

namespace FanLed.Control;

/// <summary>
/// Configuração do controle real (fase 3). Desligado por padrão: nada é escrito enquanto
/// <see cref="Enabled"/> for false ou o grupo não estiver em <see cref="Groups"/>.
/// </summary>
public sealed class ControlConfig
{
    public const string FileName = "control.json";

    /// <summary>Chave geral do controle real.</summary>
    public bool Enabled { get; set; }
    /// <summary>Grupos que o serviço pode controlar (ex.: "radiador", "lateral", "base").</summary>
    public List<string> Groups { get; set; } = [];
    /// <summary>
    /// Headers cujo dono externo (ex.: GCC) o usuário confirmou ter cedido o canal. Sem isso,
    /// canais com <see cref="QualifiableChannel.ExternalOwner"/> ficam com o outro programa.
    /// </summary>
    public List<string> ReleasedByExternalOwner { get; set; } = [];
    /// <summary>CPU (Tctl/Tdie) a partir da qual todos os canais controlados vão a 100 % (plano, §17).</summary>
    public double OverrideCpuCelsius { get; set; } = 90;
    /// <summary>Fase 4: o serviço aplica a cor térmica do perfil nas luzes do gabinete (LampArray da placa).</summary>
    public bool LightingEnabled { get; set; }
    /// <summary>O teclado Logitech recebe a mesma cor do gabinete. Só vale com <see cref="LightingEnabled"/> ligado.</summary>
    public bool KeyboardEnabled { get; set; }
    /// <summary>Brilho só do teclado, de 0 a 1, aplicado sobre a cor do gabinete.</summary>
    public double KeyboardBrightness { get; set; } = 1;
}

/// <summary>Leitura de um canal no ciclo: RPM do tach e duty lido de volta do chip (null = modo automático).</summary>
public sealed record ChannelReading(double? Rpm, double? DutyRead);

public enum ChannelState
{
    /// <summary>Firmware/BIOS (ou o dono externo) no controle; nada é escrito.</summary>
    Firmware,
    /// <summary>Serviço aplicando o duty calculado pelo motor.</summary>
    Controlled,
    /// <summary>Devolvido ao firmware por falha; só volta ao controle depois de <see cref="ControlSupervisor.ResetFaults"/>.</summary>
    Faulted,
}

/// <summary>Comando para o executor: <see cref="Duty"/> null = devolver o canal ao modo original (SetDefault).</summary>
public sealed record ChannelCommand(string ControlId, string Header, double? Duty, string Reason);

public sealed record ChannelStatus(string ControlId, string Header, string Group, ChannelState State,
    double? Commanded, double? DutyRead, double? Rpm, string Reason);

/// <summary>
/// Regras do controle real, sem hardware (testável). A cada ciclo recebe a decisão do motor e as leituras
/// dos canais e devolve os comandos a aplicar. Fallback validado = devolver ao firmware, cuja curva automática
/// foi confirmada nos ensaios; override térmico = 100 %. Plano, §17 e §18.
/// </summary>
public sealed class ControlSupervisor
{
    public const double StallRpm = 200;
    public const double ImplausibleRpm = 4000; // artefato do tach (ex.: devolução em DC) — descartado
    public const int StallCycles = 5;
    public const int MissingTachCycles = 5;
    /// <summary>RPM impossível por este tempo também conta como tach ausente (o artefato da devolução em DC dura poucos ciclos).</summary>
    public const int ImplausibleTachCycles = 30;
    public const int ConflictCycles = 3;
    public static readonly TimeSpan MaxEngineAge = TimeSpan.FromSeconds(5);

    private sealed class Channel(QualifiableChannel def)
    {
        public QualifiableChannel Def { get; } = def;
        public ChannelState State = ChannelState.Firmware;
        public double? Commanded;
        public double? LastDutyRead;
        public double? LastRpm;
        public int Stall, MissingTach, Conflict;
        public string Reason = "firmware no controle";
    }

    private readonly Dictionary<string, Channel> _channels;
    private ControlConfig _config;

    public ControlSupervisor(ControlConfig config, IEnumerable<QualifiableChannel>? channels = null)
    {
        _config = config;
        _channels = (channels ?? QualificationPolicy.Channels).ToDictionary(c => c.ControlId, c => new Channel(c));
    }

    public ControlConfig Config => _config;

    /// <summary>Troca a configuração; canais que deixarem de ser elegíveis são devolvidos no próximo ciclo.</summary>
    public void Reconfigure(ControlConfig config) => _config = config;

    /// <summary>Libera canais travados por falha para que voltem a ser elegíveis.</summary>
    public void ResetFaults()
    {
        foreach (var c in _channels.Values.Where(c => c.State == ChannelState.Faulted))
        {
            c.State = ChannelState.Firmware;
            c.Reason = "falha reconhecida; firmware no controle";
        }
    }

    public bool IsEligible(QualifiableChannel c) =>
        _config.Enabled
        && c.Qualified
        && _config.Groups.Contains(c.Group, StringComparer.OrdinalIgnoreCase)
        && (c.ExternalOwner is null || _config.ReleasedByExternalOwner.Contains(HeaderKey(c), StringComparer.OrdinalIgnoreCase));

    public static string HeaderKey(QualifiableChannel c) => c.Header.Split(' ')[0];

    public IReadOnlyList<ChannelStatus> Status => _channels.Values
        .Select(c => new ChannelStatus(c.Def.ControlId, c.Def.Header, c.Def.Group, c.State, c.Commanded, c.LastDutyRead, c.LastRpm, c.Reason))
        .ToList();

    public IReadOnlyList<ChannelCommand> Step(TimeSpan now, EngineResult? engine, double? cpuTempC,
        IReadOnlyDictionary<string, ChannelReading> readings)
    {
        var commands = new List<ChannelCommand>();
        var engineFresh = engine is not null && now - engine.Monotonic <= MaxEngineAge;
        var hot = cpuTempC is double t && t >= _config.OverrideCpuCelsius;

        foreach (var c in _channels.Values)
        {
            readings.TryGetValue(c.Def.ControlId, out var r);
            var rpm = r?.Rpm is double v && v >= 0 && v < ImplausibleRpm ? v : (double?)null;
            c.LastRpm = rpm;
            c.LastDutyRead = r?.DutyRead;

            if (c.State == ChannelState.Faulted) continue;

            if (!IsEligible(c.Def))
            {
                if (c.State == ChannelState.Controlled) Release(c, commands, "controle desligado para este canal", ChannelState.Firmware);
                else c.Reason = c.Def.ExternalOwner is not null && _config.Enabled && _config.Groups.Contains(c.Def.Group, StringComparer.OrdinalIgnoreCase)
                    ? $"{c.Def.ExternalOwner} controla este header" : "firmware no controle";
                continue;
            }

            // Vigias sobre o comando do ciclo anterior (as leituras são anteriores ao comando deste ciclo).
            if (c.State == ChannelState.Controlled && c.Commanded is double last)
            {
                if (rpm is null) { if (++c.MissingTach >= (r?.Rpm is null ? MissingTachCycles : ImplausibleTachCycles)) { Release(c, commands, "tach indisponível", ChannelState.Faulted); continue; } }
                else c.MissingTach = 0;

                if (rpm is double good && last >= c.Def.MinDuty && good < StallRpm)
                {
                    if (++c.Stall >= StallCycles) { Release(c, commands, $"ventoinha parada ({good:0} RPM com {last:0} %)", ChannelState.Faulted); continue; }
                }
                else if (rpm is not null) c.Stall = 0;

                if (r?.DutyRead is not double read || Math.Abs(read - last) > 2)
                {
                    if (++c.Conflict >= ConflictCycles) { Release(c, commands, "outro programa reescreveu o canal", ChannelState.Faulted); continue; }
                }
                else c.Conflict = 0;
            }

            if (!engineFresh) { if (c.State == ChannelState.Controlled) Release(c, commands, "sem decisão recente do motor", ChannelState.Firmware); else c.Reason = "aguardando o motor"; continue; }
            var decision = engine!.Group(c.Def.Group);
            if (decision?.Output is not double output) { if (c.State == ChannelState.Controlled) Release(c, commands, "grupo sem saída no motor", ChannelState.Firmware); continue; }

            string reason;
            double duty;
            if (hot) { duty = 100; reason = $"CPU ≥ {_config.OverrideCpuCelsius:0} °C: 100 %"; }
            else if (decision.CriticalOverride || decision.FallbackActive) { duty = 100; reason = decision.CriticalOverride ? "limite crítico: 100 %" : "fallback do grupo: 100 %"; }
            else { duty = output; reason = decision.DominantName is null ? "curva do perfil" : $"{decision.DominantName} pede {decision.Aggregated:0.#} %"; }
            duty = Math.Round(Math.Clamp(duty, c.Def.MinDuty, 100));

            if (c.State != ChannelState.Controlled || c.Commanded is not double prev || Math.Abs(prev - duty) >= 1)
            {
                commands.Add(new ChannelCommand(c.Def.ControlId, c.Def.Header, duty, reason));
                if (c.State != ChannelState.Controlled) { c.Stall = c.MissingTach = c.Conflict = 0; }
                c.State = ChannelState.Controlled;
                c.Commanded = duty;
            }
            c.Reason = reason;
        }
        return commands;
    }

    /// <summary>Executor não conseguiu aplicar um comando: devolve o canal e trava até reconhecimento.</summary>
    public ChannelCommand? Fault(string controlId, string reason)
    {
        if (!_channels.TryGetValue(controlId, out var c)) return null;
        var list = new List<ChannelCommand>();
        Release(c, list, reason, ChannelState.Faulted);
        return list.FirstOrDefault() ?? new ChannelCommand(controlId, c.Def.Header, null, reason);
    }

    /// <summary>Encerramento, suspensão ou pedido do usuário: devolve todos os canais ao firmware.</summary>
    public IReadOnlyList<ChannelCommand> ReleaseAll(string reason)
    {
        var list = new List<ChannelCommand>();
        foreach (var c in _channels.Values.Where(c => c.State == ChannelState.Controlled))
            Release(c, list, reason, ChannelState.Firmware);
        return list;
    }

    private static void Release(Channel c, List<ChannelCommand> commands, string reason, ChannelState next)
    {
        if (c.State == ChannelState.Controlled) commands.Add(new ChannelCommand(c.Def.ControlId, c.Def.Header, null, reason));
        c.State = next;
        c.Commanded = null;
        c.Stall = c.MissingTach = c.Conflict = 0;
        c.Reason = reason;
    }
}
