using System.Text.Json;
using FanLed.Domain;
using System.Text.Json.Serialization;

namespace FanLed.Control;

/// <summary>
/// Protocolo local entre o app e o serviço de controle: uma linha JSON por pedido e por resposta,
/// num pipe nomeado com ACL restrita (SYSTEM e Administradores: total; usuário interativo: leitura/escrita).
/// Só operações de alto nível (plano, §14): estado, devolver tudo ao firmware, recarregar a configuração.
/// </summary>
public static class ControlProtocol
{
    public const string PipeName = "FanLedControl.Control";
    public const int Version = 1;

    public static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        PropertyNameCaseInsensitive = true,
    };
}

public enum ControlRequestKind { Status, ReleaseAll, Reload, ResetFaults, Sensors }

/// <summary>
/// Leituras do serviço repassadas ao app (pedido <see cref="ControlRequestKind.Sensors"/>): o serviço roda como
/// SYSTEM e lê CPU, Super I/O e RAM; o app não precisa de administrador nem abre um segundo LHM no mesmo driver.
/// </summary>
public sealed record SensorFeed(
    DateTimeOffset Utc,
    string ServiceVersion,
    IReadOnlyList<SensorDescriptor> Descriptors,
    IReadOnlyList<SensorSample> Samples,
    IReadOnlyList<FeedProvider> Providers,
    int DescriptorsVersion = 0);

public sealed record FeedProvider(string Id, string Name, string State, string Message);

/// <param name="KnownDescriptors">Versão da lista de sensores que o app já tem: se for a atual, a resposta traz a lista vazia.</param>
public sealed record ControlRequest(ControlRequestKind Command, int KnownDescriptors = 0);

public sealed record ControlServiceStatus(
    int ProtocolVersion,
    string ServiceVersion,
    DateTimeOffset StartedAt,
    DateTimeOffset? LastCycleAt,
    bool ControlEnabled,
    IReadOnlyList<string> Groups,
    string? ProfileName,
    double? CpuTempC,
    string Message,
    IReadOnlyList<ChannelStatus> Channels,
    IReadOnlyList<string>? OtherFanSoftware = null,
    bool LightingEnabled = false,
    string? LightingMessage = null,
    string? LightingColorHex = null,
    int? ProfileVersion = null,
    string? KeyboardMessage = null);
