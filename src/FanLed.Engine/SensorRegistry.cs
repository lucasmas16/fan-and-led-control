using System.Text.RegularExpressions;
using FanLed.Domain;

namespace FanLed.Engine;

/// <summary>
/// Cadastro de sensores e últimas amostras. Constrói snapshots por papel, aplicando idade
/// máxima por sensor e o estado do vínculo (confirmado ou não).
/// </summary>
public sealed class SensorRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, SensorDescriptor> _descriptors = [];
    private readonly Dictionary<string, SensorSample> _latest = [];
    private IReadOnlyList<SensorDescriptor>? _sorted;

    /// <summary>Muda a cada cadastro; permite repassar a lista de sensores só quando ela muda.</summary>
    public int DescriptorsVersion { get; private set; } = Random.Shared.Next(1, int.MaxValue / 2);

    public void Register(IEnumerable<SensorDescriptor> descriptors)
    {
        lock (_gate)
        {
            foreach (var d in descriptors) _descriptors[d.SensorId] = d;
            _sorted = null;
            DescriptorsVersion++;
        }
    }

    public void Ingest(IEnumerable<SensorSample> samples)
    {
        lock (_gate)
            foreach (var s in samples) _latest[s.SensorId] = s;
    }

    /// <summary>Descarta todas as amostras (retorno de suspensão): nenhuma leitura antiga é reutilizada.</summary>
    public void ClearSamples()
    {
        lock (_gate) _latest.Clear();
    }

    public IReadOnlyList<SensorDescriptor> Descriptors
    {
        get { lock (_gate) return _sorted ??= _descriptors.Values.OrderBy(d => d.ProviderId).ThenBy(d => d.HardwareName).ThenBy(d => d.OriginalName).ToList(); }
    }

    public SensorDescriptor? Descriptor(string id)
    {
        lock (_gate) return _descriptors.GetValueOrDefault(id);
    }

    public SensorSample? Latest(string id)
    {
        lock (_gate) return _latest.GetValueOrDefault(id);
    }

    /// <summary>Última amostra de cada sensor (repasse do serviço ao app).</summary>
    public IReadOnlyList<SensorSample> LatestAll()
    {
        lock (_gate) return [.. _latest.Values];
    }

    /// <summary>Avalia a amostra atual de um sensor no instante <paramref name="now"/>.</summary>
    public RoleReading Resolve(ThermalRole role, string? sensorId, bool verified, TimeSpan now)
    {
        if (string.IsNullOrEmpty(sensorId))
            return RoleReading.Missing(role, "Sensor não mapeado");

        SensorDescriptor? d;
        SensorSample? s;
        lock (_gate)
        {
            d = _descriptors.GetValueOrDefault(sensorId);
            s = _latest.GetValueOrDefault(sensorId);
        }
        if (d is null) return RoleReading.Missing(role, "Sensor vinculado não encontrado nesta inicialização") with { SensorId = sensorId };
        if (s is null) return RoleReading.Missing(role, "Aguardando primeira leitura") with { SensorId = sensorId };

        var age = now - s.ObservedAtMonotonic;
        if (s.Quality != SensorQuality.Valid || s.Value is null)
            return new RoleReading(role, null, s.Quality, sensorId, age, s.Reason ?? "Sem valor do provedor");
        if (age > d.MaxAge)
            return new RoleReading(role, s.Value, SensorQuality.Stale, sensorId, age, $"Leitura com {age.TotalSeconds:0} s (máx. {d.MaxAge.TotalSeconds:0} s)");

        var quality = verified ? SensorQuality.Valid : SensorQuality.MappingUnverified;
        return new RoleReading(role, s.Value, quality, sensorId, age, verified ? null : "Vínculo não confirmado");
    }

    public ThermalSnapshot Snapshot(IEnumerable<SensorBinding> bindings, IClock clock)
    {
        var now = clock.Monotonic;
        var dict = new Dictionary<ThermalRole, RoleReading>();
        foreach (var b in bindings)
            dict[b.Role] = Resolve(b.Role, b.SensorId, b.Verified, now);
        foreach (var role in Enum.GetValues<ThermalRole>())
            dict.TryAdd(role, RoleReading.Missing(role, "Sensor não mapeado"));
        return new ThermalSnapshot(now, clock.UtcNow, dict);
    }
}

/// <summary>
/// Sugere vínculos por nome para facilitar o assistente inicial. Toda sugestão nasce NÃO confirmada.
/// VRM MOS nunca é sugerido a partir de "Temperature #n" genérico (plano, seção 6).
/// </summary>
public static partial class BindingSuggester
{
    /// <param name="latest">Valor atual por sensor (opcional), usado para reconhecer a bomba pela rotação.</param>
    public static List<SensorBinding> Suggest(IEnumerable<SensorDescriptor> descriptors, IEnumerable<SensorBinding>? existing = null,
        Func<string, double?>? latest = null)
    {
        var temps = descriptors.Where(d => d.Kind == SensorKind.Temperature).ToList();
        var fans = descriptors.Where(d => d.Kind == SensorKind.Fan).ToList();
        // Vínculos existentes são identidade física: ficam mesmo se o sensor não foi enumerado nesta sessão
        // (ex.: app sem elevação não vê o Super I/O). Sensor ausente vira "indisponível", nunca "desvinculado" (§15).
        var result = (existing ?? []).Where(b => b.SensorId is not null)
            .GroupBy(b => b.Role).ToDictionary(g => g.Key, g => g.First());

        void TrySet(ThermalRole role, SensorDescriptor? d)
        {
            if (d is not null && !result.ContainsKey(role))
                result[role] = new SensorBinding { Role = role, SensorId = d.SensorId, Verified = false };
        }

        TrySet(ThermalRole.Cpu,
            temps.FirstOrDefault(d => d.HardwareId.Contains("amdcpu", StringComparison.OrdinalIgnoreCase) && d.OriginalName.Contains("Tctl", StringComparison.OrdinalIgnoreCase))
            ?? temps.FirstOrDefault(d => d.HardwareId.Contains("cpu", StringComparison.OrdinalIgnoreCase) && d.OriginalName.Contains("Package", StringComparison.OrdinalIgnoreCase)));

        TrySet(ThermalRole.Gpu,
            temps.FirstOrDefault(d => d.ProviderId == "nvml" && d.OriginalName.Contains("GPU", StringComparison.OrdinalIgnoreCase))
            ?? temps.FirstOrDefault(d => d.HardwareId.Contains("gpu-nvidia", StringComparison.OrdinalIgnoreCase) && d.OriginalName.Equals("GPU Core", StringComparison.OrdinalIgnoreCase)));

        // "GPU VR SoC" é o regulador do SoC, não o núcleo gráfico: não sugerir como iGPU.
        TrySet(ThermalRole.IGpu,
            temps.FirstOrDefault(d => d.HardwareId.Contains("gpu-amd", StringComparison.OrdinalIgnoreCase)
                && d.OriginalName.Contains("Core", StringComparison.OrdinalIgnoreCase)
                && !d.OriginalName.Contains("VR", StringComparison.OrdinalIgnoreCase)));

        // Um sensor "DIMM #n" por módulo, de hardwares distintos (o SMBIOS repete "DIMM 1" nos dois).
        var dimms = temps
            .Where(d => DimmRegex().IsMatch(d.OriginalName))
            .GroupBy(d => d.HardwareId)
            .Select(g => g.First())
            .OrderBy(d => d.HardwareId, StringComparer.Ordinal)
            .ToList();
        if (dimms.Count > 0) TrySet(ThermalRole.Ram1, dimms[0]);
        if (dimms.Count > 1) TrySet(ThermalRole.Ram2, dimms[1]);

        static bool Named(SensorDescriptor d, string text) =>
            d.OriginalName.Contains(text, StringComparison.OrdinalIgnoreCase) ||
            (d.CandidateName?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false);

        TrySet(ThermalRole.VrmMos, temps.FirstOrDefault(d => Named(d, "VRM") || Named(d, "MOS")));

        // Bomba: preferir a rotação compatível com a bomba do A15 (3400 RPM ±10%); só depois o nome.
        TrySet(ThermalRole.Pump,
            fans.FirstOrDefault(d => latest?.Invoke(d.SensorId) is double rpm && rpm >= PumpRpmMin && rpm <= PumpRpmMax)
            ?? fans.FirstOrDefault(d => Named(d, "Pump") && (latest is null || latest(d.SensorId) is > 0)));

        return result.Values.OrderBy(b => b.Role).ToList();
    }

    /// <summary>Faixa nominal da bomba MSI MAG CORELIQUID A15 360 (3400 RPM ±10%).</summary>
    public const double PumpRpmMin = 3060, PumpRpmMax = 3740;

    [GeneratedRegex(@"^DIMM\s*#?\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex DimmRegex();
}
