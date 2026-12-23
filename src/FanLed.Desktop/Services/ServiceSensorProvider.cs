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
    private int _known;

    public string ProviderId => "servico";
    public string DisplayName => "Serviço de controle";
    public ProviderStatus Status { get; private set; } = ProviderStatus.NotStarted;
    public IReadOnlyList<Capability> Capabilities => [];
    /// <summary>Provedores do lado do serviço (LHM, NVML), para a tela de diagnóstico.</summary>
    public IReadOnlyList<FeedProvider> Upstream { get; private set; } = [];

    /// <summary>O serviço reabriu o hardware ou foi reiniciado: a lista de sensores mudou.</summary>
    public event Action<IReadOnlyList<SensorDescriptor>>? DescriptorsChanged;

    /// <summary>O serviço responde ao pedido de leituras (versão 1.4.0 ou mais nova)?</summary>
    public static bool Available() => Request() is { Descriptors.Count: > 0 };

    /// <summary>O serviço está instalado e habilitado neste Windows, mesmo que ainda não responda?</summary>
    public static bool Installed()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\FanLedControl");
            return k?.GetValue("Start") is int start && start != 4; // 4 = desativado
        }
        catch { return false; }
    }

    public IReadOnlyList<SensorDescriptor> Start()
    {
        var feed = Request();
        if (feed is null)
        {
            Status = new(ProviderState.Unavailable, "Serviço de controle não respondeu");
            return [];
        }
        _known = feed.DescriptorsVersion;
        Update(feed);
        return feed.Descriptors;
    }

    public IReadOnlyList<SensorSample> Poll(TimeSpan monotonicNow, DateTimeOffset utcNow)
    {
        var feed = Request(_known);
        if (feed is null)
        {
            Status = new(ProviderState.Unavailable, "Serviço de controle não respondeu");
            return [];
        }
        if (feed.Descriptors.Count > 0 && feed.DescriptorsVersion != _known)
        {
            _known = feed.DescriptorsVersion;
            DescriptorsChanged?.Invoke(feed.Descriptors);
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

    private static SensorFeed? Request(int knownDescriptors = 0)
    {
        // Serviço antigo responde com o estado (sem "Descriptors"): tratado como indisponível.
        var feed = ControlClient.Exchange<SensorFeed>(new ControlRequest(ControlRequestKind.Sensors, knownDescriptors), TimeoutMs);
        return feed?.Descriptors is null || feed.Samples is null ? null : feed;
    }

    public void Dispose() { }
}
