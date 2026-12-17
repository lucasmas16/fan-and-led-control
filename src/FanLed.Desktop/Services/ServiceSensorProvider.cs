using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using FanLed.Contracts;
using FanLed.Control;
using FanLed.Domain;

namespace FanLed.Desktop.Services;

/// <summary>
/// Leituras vindas do serviço de controle (que roda como SYSTEM): CPU, Super I/O, RAM e NVML sem o app precisar
/// de administrador, e sem um segundo LibreHardwareMonitor disputando o driver com o serviço. Somente leitura.
/// </summary>
public sealed class ServiceSensorProvider : ISensorProvider
{
    private const int TimeoutMs = 800;
    private IReadOnlyList<SensorDescriptor> _descriptors = [];

    public string ProviderId => "servico";
    public string DisplayName => "Serviço de controle";
    public ProviderStatus Status { get; private set; } = ProviderStatus.NotStarted;
    public IReadOnlyList<Capability> Capabilities => [];
    /// <summary>Provedores do lado do serviço (LHM, NVML), para a tela de diagnóstico.</summary>
    public IReadOnlyList<FeedProvider> Upstream { get; private set; } = [];

    /// <summary>O serviço responde ao pedido de leituras (versão 1.4.0 ou mais nova)?</summary>
    public static bool Available() => Request() is { Descriptors.Count: > 0 };

    public IReadOnlyList<SensorDescriptor> Start()
    {
        var feed = Request();
        if (feed is null)
        {
            Status = new(ProviderState.Unavailable, "Serviço de controle não respondeu");
            return [];
        }
        _descriptors = feed.Descriptors;
        Update(feed);
        return _descriptors;
    }

    public IReadOnlyList<SensorSample> Poll(TimeSpan monotonicNow, DateTimeOffset utcNow)
    {
        var feed = Request();
        if (feed is null)
        {
            Status = new(ProviderState.Unavailable, "Serviço de controle não respondeu");
            return [];
        }
        Update(feed);
        // O relógio monotônico do serviço é de outro processo: a idade de cada amostra é recalculada pelo UTC
        // do próprio serviço e projetada no relógio do app, para a checagem de leitura antiga continuar valendo.
        return feed.Samples.Select(s =>
        {
            var age = feed.Utc - s.ObservedAtUtc;
            if (age < TimeSpan.Zero) age = TimeSpan.Zero;
            return s with { ObservedAtMonotonic = monotonicNow - age, ObservedAtUtc = utcNow - age };
        }).ToList();
    }

    private void Update(SensorFeed feed)
    {
        Upstream = feed.Providers;
        var ready = feed.Providers.All(p => p.State == nameof(ProviderState.Ready));
        var summary = string.Join(" · ", feed.Providers.Select(p => $"{p.Name}: {p.Message}"));
        Status = new(ready ? ProviderState.Ready : ProviderState.Degraded, $"serviço {feed.ServiceVersion} · {summary}");
    }

    private static SensorFeed? Request()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", ControlProtocol.PipeName, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(TimeoutMs);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            writer.WriteLine(JsonSerializer.Serialize(new ControlRequest(ControlRequestKind.Sensors), ControlProtocol.Json));
            var line = reader.ReadLine();
            if (line is null) return null;
            // Serviço antigo responde com o estado (sem "Descriptors"): tratado como indisponível.
            var feed = JsonSerializer.Deserialize<SensorFeed>(line, ControlProtocol.Json);
            return feed?.Descriptors is null || feed.Samples is null ? null : feed;
        }
        catch { return null; }
    }

    public void Dispose() { }
}
