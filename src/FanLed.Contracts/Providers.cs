using FanLed.Domain;

namespace FanLed.Contracts;

public enum ProviderState { NotStarted, Ready, Degraded, Unavailable }

public sealed record ProviderStatus(ProviderState State, string Message)
{
    public static ProviderStatus NotStarted { get; } = new(ProviderState.NotStarted, "Não iniciado");
}

/// <summary>
/// Classificação de cada capacidade (plano, seção 6): observada, documentada, candidata ou validada por ensaio.
/// Nesta versão nenhum canal de escrita está validado.
/// </summary>
public enum CapabilityLevel { Observed, Documented, Candidate, Validated }

public sealed record Capability(string Target, string Path, CapabilityLevel Level, bool CanWrite, string Notes);

/// <summary>
/// Provedor de telemetria SOMENTE LEITURA. Nenhum método aqui escreve em hardware.
/// Adaptadores de escrita terão contrato próprio após a qualificação por canal.
/// </summary>
public interface ISensorProvider : IDisposable
{
    string ProviderId { get; }
    string DisplayName { get; }
    ProviderStatus Status { get; }

    /// <summary>Abre o provedor e enumera sensores. Não deve lançar: falhas viram Status.</summary>
    IReadOnlyList<SensorDescriptor> Start();

    /// <summary>Lê os valores atuais. Sensores sem valor retornam Value = null com qualidade explícita.</summary>
    IReadOnlyList<SensorSample> Poll(TimeSpan monotonicNow, DateTimeOffset utcNow);

    IReadOnlyList<Capability> Capabilities { get; }
}
