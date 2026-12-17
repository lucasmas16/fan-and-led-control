namespace FanLed.Engine;

/// <summary>Canal de ventoinha que pode entrar no ensaio supervisionado (fase 3, FAN-002).</summary>
/// <param name="Qualified">Ensaio supervisionado aprovado (RPM responde e o canal volta ao modo original).</param>
/// <param name="ExternalOwner">Programa que escreve no canal em modo software (ex.: GCC); o controle contínuo exige que ele ceda.</param>
public sealed record QualifiableChannel(string ControlId, string TachId, string Header, string Group, int MinDuty,
    bool Qualified = false, string? ExternalOwner = null);

/// <summary>
/// Regras do ensaio supervisionado de um canal (plano, §18 "Sequência de ensaio de fans").
/// Lógica pura e testável: o executor (FanLed.Qualify) só escreve o que esta política aprova.
/// </summary>
public static class QualificationPolicy
{
    /// <summary>Temperatura da CPU (Tctl/Tdie) acima da qual o ensaio é abortado e o canal restaurado.</summary>
    public const double AbortCpuTempC = 85;
    /// <summary>RPM abaixo do qual, com duty ≥ mínimo, o canal é considerado parado (stall).</summary>
    public const double StallRpm = 200;
    /// <summary>Segundos seguidos em stall antes de abortar.</summary>
    public const int StallSeconds = 5;
    public const int MaxSteps = 6;
    public const int MaxHoldSeconds = 60;

    /// <summary>
    /// Canais confirmados no mapa físico de 04/12/2026 (radiador, lateral e traseira em PWM; base em DC). A bomba (CPU_OPT, control/4),
    /// o control/5 e o SYS_FAN6_PUMP vazio ficam fora: nunca são escritos por este ensaio.
    /// </summary>
    public static readonly IReadOnlyList<QualifiableChannel> Channels =
    [
        new("/lpc/it8696e/0/control/0", "/lpc/it8696e/0/fan/0", "CPU_FAN", "radiador", 40, Qualified: true),
        new("/lpc/it8696e/0/control/1", "/lpc/it8696e/0/fan/1", "SYS_FAN1 (hub EZ120)", "lateral", 30, Qualified: true),
        new("/lpc/it8696e/0/control/2", "/lpc/it8696e/0/fan/2", "SYS_FAN2", "base", 30, Qualified: true),
        new("/lpc/it8696e/0/control/3", "/lpc/it8696e/0/fan/3", "SYS_FAN3", "base", 30, Qualified: true),
        new("/lpc/it87952e/0/control/0", "/lpc/it87952e/0/fan/0", "SYS_FAN5_PUMP", "base", 30, Qualified: true, ExternalOwner: "GCC"),
        new("/lpc/it87952e/0/control/2", "/lpc/it87952e/0/fan/2", "SYS_FAN4", "traseira", 30, Qualified: true, ExternalOwner: "GCC"),
    ];

    public static readonly IReadOnlySet<string> Forbidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "/lpc/it8696e/0/control/4", // CPU_OPT: bomba do A15, só monitorada
        "/lpc/it8696e/0/control/5",
        "/lpc/it87952e/0/control/1", // SYS_FAN6_PUMP: vazio
    };

    public static QualifiableChannel Resolve(string controlIdOrHeader)
    {
        if (Forbidden.Contains(controlIdOrHeader))
            throw new InvalidOperationException($"{controlIdOrHeader} não pode ser ensaiado (bomba ou canal sem ventoinha confirmada).");
        return Channels.FirstOrDefault(c => c.ControlId.Equals(controlIdOrHeader, StringComparison.OrdinalIgnoreCase)
                                            || c.Header.Split(' ')[0].Equals(controlIdOrHeader, StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException($"{controlIdOrHeader} não está entre os canais confirmados no mapa físico.");
    }

    /// <summary>Valida os degraus de duty: entre o mínimo do canal e 100 %, no máximo <see cref="MaxSteps"/>.</summary>
    public static IReadOnlyList<int> ValidateSteps(QualifiableChannel channel, IEnumerable<int> steps)
    {
        var list = steps.ToList();
        if (list.Count == 0) throw new ArgumentException("Informe ao menos um degrau de duty.");
        if (list.Count > MaxSteps) throw new ArgumentException($"No máximo {MaxSteps} degraus por ensaio.");
        foreach (var s in list)
            if (s < channel.MinDuty || s > 100)
                throw new ArgumentException($"Degrau {s} % fora da faixa permitida para {channel.Header} ({channel.MinDuty}–100 %). O ensaio não procura o ponto de parada.");
        return list;
    }

    public static int ValidateHold(int seconds) =>
        seconds is >= 5 and <= MaxHoldSeconds ? seconds : throw new ArgumentException($"Tempo por degrau deve ficar entre 5 e {MaxHoldSeconds} s.");
}

/// <summary>Vigia de um degrau: decide se o ensaio precisa ser abortado a partir das leituras de cada segundo.</summary>
public sealed class QualificationGuard(QualifiableChannel channel)
{
    private int _stallCount;

    /// <returns>Motivo do aborto, ou null para continuar.</returns>
    public string? Check(double? cpuTempC, double? rpm, double commandedDuty)
    {
        if (cpuTempC is null) return "temperatura da CPU indisponível";
        if (cpuTempC >= QualificationPolicy.AbortCpuTempC) return $"CPU a {cpuTempC:0.0} °C (limite do ensaio {QualificationPolicy.AbortCpuTempC} °C)";
        if (rpm is null) return $"tach de {channel.Header} indisponível";
        if (commandedDuty >= channel.MinDuty && rpm < QualificationPolicy.StallRpm)
        {
            if (++_stallCount >= QualificationPolicy.StallSeconds) return $"{channel.Header} parou ({rpm:0} RPM com {commandedDuty:0} %)";
        }
        else _stallCount = 0;
        return null;
    }
}
