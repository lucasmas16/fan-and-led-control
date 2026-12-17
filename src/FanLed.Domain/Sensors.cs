namespace FanLed.Domain;

/// <summary>Tipo físico da grandeza medida.</summary>
public enum SensorKind { Temperature, Load, Power, Fan, Control, Clock, Voltage, Other }

/// <summary>
/// Qualidade explícita da telemetria (plano, seção 15). Zero nunca substitui ausência.
/// </summary>
public enum SensorQuality { Valid, Stale, Unavailable, Unsupported, Sleeping, ReadError, MappingUnverified }

/// <summary>Papéis térmicos que o usuário acompanha no widget e usa nas curvas.</summary>
public enum ThermalRole { Cpu, Gpu, IGpu, Ram1, Ram2, VrmMos, Pump }

public static class ThermalRoles
{
    public static readonly ThermalRole[] Temperatures =
        [ThermalRole.Cpu, ThermalRole.Gpu, ThermalRole.IGpu, ThermalRole.Ram1, ThermalRole.Ram2, ThermalRole.VrmMos];

    public static string DisplayName(ThermalRole role) => role switch
    {
        ThermalRole.Cpu => "CPU",
        ThermalRole.Gpu => "GPU",
        ThermalRole.IGpu => "iGPU",
        ThermalRole.Ram1 => "RAM 1",
        ThermalRole.Ram2 => "RAM 2",
        ThermalRole.VrmMos => "VRM MOS",
        ThermalRole.Pump => "Bomba",
        _ => role.ToString(),
    };

    public static string Unit(ThermalRole role) => role == ThermalRole.Pump ? "RPM" : "°C";
}

/// <summary>Descrição estável de um sensor, com origem identificada.</summary>
public sealed record SensorDescriptor(
    string SensorId,
    string HardwareId,
    string ProviderId,
    string HardwareName,
    string OriginalName,
    SensorKind Kind,
    string Unit,
    TimeSpan ExpectedPeriod,
    string? CandidateName = null)
{
    /// <summary>Idade máxima por sensor: max(3 × período, 5 s).</summary>
    public TimeSpan MaxAge => TimeSpan.FromTicks(Math.Max(ExpectedPeriod.Ticks * 3, TimeSpan.FromSeconds(5).Ticks));

    /// <summary>Nome amigável candidato (não confirmado) mantendo o nome original visível.</summary>
    public string DisplayName => CandidateName is null
        ? $"{HardwareName} · {OriginalName}"
        : $"{HardwareName} · {CandidateName}? [{OriginalName}]";
}

/// <summary>Uma leitura. <see cref="Value"/> é null quando não há dado válido.</summary>
public sealed record SensorSample(
    string SensorId,
    double? Value,
    DateTimeOffset ObservedAtUtc,
    TimeSpan ObservedAtMonotonic,
    SensorQuality Quality,
    long Sequence,
    string? Reason = null);

/// <summary>Leitura resolvida para um papel térmico, já com avaliação de idade/mapeamento.</summary>
public sealed record RoleReading(
    ThermalRole Role,
    double? Value,
    SensorQuality Quality,
    string? SensorId,
    TimeSpan? Age,
    string? Reason)
{
    public bool IsUsable(bool allowUnverified) =>
        Value is double v && double.IsFinite(v) &&
        (Quality == SensorQuality.Valid || (allowUnverified && Quality == SensorQuality.MappingUnverified));

    public static RoleReading Missing(ThermalRole role, string reason, SensorQuality quality = SensorQuality.Unavailable) =>
        new(role, null, quality, null, null, reason);
}

/// <summary>Instantâneo coerente das leituras por papel, com o mesmo timestamp.</summary>
public sealed class ThermalSnapshot
{
    public ThermalSnapshot(TimeSpan monotonic, DateTimeOffset utc, IReadOnlyDictionary<ThermalRole, RoleReading> readings)
    {
        Monotonic = monotonic;
        Utc = utc;
        Readings = readings;
    }

    public TimeSpan Monotonic { get; }
    public DateTimeOffset Utc { get; }
    public IReadOnlyDictionary<ThermalRole, RoleReading> Readings { get; }

    public RoleReading Get(ThermalRole role) =>
        Readings.TryGetValue(role, out var r) ? r : RoleReading.Missing(role, "Sem vínculo de sensor");

    /// <summary>Atalho para simulação: valores informados são considerados válidos; null = indisponível.</summary>
    public static ThermalSnapshot FromValues(TimeSpan monotonic, IReadOnlyDictionary<ThermalRole, double?> values)
    {
        var dict = new Dictionary<ThermalRole, RoleReading>();
        foreach (var (role, value) in values)
        {
            dict[role] = value is double v
                ? new RoleReading(role, v, SensorQuality.Valid, $"sim:{role}", TimeSpan.Zero, null)
                : RoleReading.Missing(role, "Simulado como indisponível");
        }
        return new ThermalSnapshot(monotonic, DateTimeOffset.UtcNow, dict);
    }
}
