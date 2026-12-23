using System.Security.Principal;
using FanLed.Contracts;
using FanLed.Domain;
using LibreHardwareMonitor.Hardware;

namespace FanLed.Hardware.Lhm;

/// <summary>
/// Telemetria via LibreHardwareMonitor 0.9.6 (CPU, placa/Super I/O, RAM, iGPU).
/// SOMENTE LEITURA: nunca chama ISensor.Control.SetSoftware/SetDefault.
/// Sensores de CPU, Super I/O e SPD exigem execução como administrador e o driver PawnIO.
/// </summary>
public sealed class LhmSensorProvider : ISensorProvider
{
    private readonly bool _excludeNvidia;
    private readonly object _gate = new();
    private Computer? _computer;
    private readonly Dictionary<string, ISensor> _sensors = [];
    private readonly List<Capability> _capabilities = [];
    private long _sequence;
    private bool _cpuTempSeen;
    private int _descriptorCount;
    private PawnIoDiagnostics.Result? _pawnIo;

    /// <param name="excludeNvidiaGpu">Evita dois coletores na mesma GPU quando o NVML está ativo.</param>
    public LhmSensorProvider(bool excludeNvidiaGpu = true) => _excludeNvidia = excludeNvidiaGpu;

    public string ProviderId => "lhm";
    public string DisplayName => "LibreHardwareMonitor 0.9.6";
    public ProviderStatus Status { get; private set; } = ProviderStatus.NotStarted;
    public IReadOnlyList<Capability> Capabilities => _capabilities;

    public static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public IReadOnlyList<SensorDescriptor> Start()
    {
        lock (_gate)
        {
            var descriptors = new List<SensorDescriptor>();
            try
            {
                _computer = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsMemoryEnabled = true,
                    IsMotherboardEnabled = true,
                    // Controladoras USB (ex.: hubs) ficam desligadas: protocolo do EZ120 não qualificado.
                    IsControllerEnabled = false,
                    IsStorageEnabled = false,
                    IsNetworkEnabled = false,
                    IsPsuEnabled = false,
                    IsBatteryEnabled = false,
                    IsPowerMonitorEnabled = false,
                };
                _computer.Open();

                var board = _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Motherboard)?.Name;
                foreach (var hw in Flatten(_computer.Hardware))
                {
                    if (Skip(hw)) continue;
                    try { hw.Update(); } catch { /* registrado como ReadError no Poll */ }
                    _capabilities.Add(new Capability(hw.Name, $"LHM {hw.HardwareType} {hw.Identifier}", CapabilityLevel.Observed, false,
                        $"{hw.Sensors.Length} sensores"));

                    foreach (var s in hw.Sensors)
                    {
                        var kind = Map(s.SensorType);
                        if (kind is null || BoardMaps.IsMetadata(hw, s)) continue;
                        var id = s.Identifier.ToString();
                        _sensors[id] = s;
                        descriptors.Add(new SensorDescriptor(id, hw.Identifier.ToString(), ProviderId, hw.Name, s.Name,
                            kind.Value, Unit(s.SensorType), PeriodFor(hw.HardwareType), BoardMaps.CandidateName(board, hw, s)));

                        if (s.SensorType == SensorType.Control)
                            _capabilities.Add(new Capability($"{hw.Name} · {s.Name}", "LHM Control (Super I/O)", CapabilityLevel.Candidate, false,
                                "Escrita NÃO habilitada: exige mapa físico, PWM/DC e ensaio de restauração (plano, seção 18)."));
                    }
                }

                _descriptorCount = descriptors.Count;
                Status = new ProviderStatus(ProviderState.Ready, $"{descriptors.Count} sensores (aguardando leitura)");
            }
            catch (Exception ex)
            {
                Status = new ProviderStatus(ProviderState.Unavailable, "Falha ao abrir LHM: " + ex.Message);
            }
            return descriptors;
        }
    }

    public IReadOnlyList<SensorSample> Poll(TimeSpan monotonicNow, DateTimeOffset utcNow)
    {
        lock (_gate)
        {
            if (_computer is null) return [];
            var failed = new HashSet<string>();
            foreach (var hw in Flatten(_computer.Hardware))
            {
                if (Skip(hw)) continue;
                try { hw.Update(); }
                catch { failed.Add(hw.Identifier.ToString()); }
            }

            var seq = Interlocked.Increment(ref _sequence);
            var samples = new List<SensorSample>(_sensors.Count);
            foreach (var (id, s) in _sensors)
            {
                if (failed.Count > 0 && failed.Contains(s.Hardware.Identifier.ToString()))
                {
                    samples.Add(new SensorSample(id, null, utcNow, monotonicNow, SensorQuality.ReadError, seq, "Falha ao atualizar o hardware"));
                    continue;
                }
                float? v = s.Value;
                if (v is not float f || !float.IsFinite(f))
                {
                    samples.Add(new SensorSample(id, null, utcNow, monotonicNow, SensorQuality.Unavailable, seq, "Sem valor do LHM"));
                }
                else if (s.SensorType == SensorType.Temperature && f <= 0)
                {
                    // Sem driver/permissão o LHM devolve 0 °C. Zero não substitui ausência (plano, seção 15).
                    samples.Add(new SensorSample(id, null, utcNow, monotonicNow, SensorQuality.Unavailable, seq,
                        "0 °C reportado: leitura sem permissão/driver"));
                }
                else if (s.SensorType == SensorType.Temperature && f > 150)
                {
                    samples.Add(new SensorSample(id, null, utcNow, monotonicNow, SensorQuality.ReadError, seq, $"Valor impossível ({f:0} °C)"));
                }
                else
                {
                    samples.Add(new SensorSample(id, f, utcNow, monotonicNow, SensorQuality.Valid, seq));
                    if (s.SensorType == SensorType.Temperature && s.Hardware.HardwareType == HardwareType.Cpu) _cpuTempSeen = true;
                }
            }
            UpdateStatusAfterPoll();
            return samples;
        }
    }

    private void UpdateStatusAfterPoll()
    {
        if (Status.State == ProviderState.Unavailable) return;
        if (_cpuTempSeen)
        {
            Status = new ProviderStatus(ProviderState.Ready, $"{_descriptorCount} sensores");
            return;
        }
        _pawnIo ??= PawnIoDiagnostics.Inspect();
        var hint = _pawnIo.OfficialInstalled ? "" : " " + _pawnIo.Summary;
        Status = IsElevated()
            ? new ProviderStatus(ProviderState.Degraded, "Elevado, mas sem temperatura de CPU/placa/RAM." + hint)
            : new ProviderStatus(ProviderState.Degraded, "Sem temperatura de CPU/placa/RAM: execute como administrador." + hint);
    }

    private bool Skip(IHardware hw) => _excludeNvidia && hw.HardwareType == HardwareType.GpuNvidia;

    private static IEnumerable<IHardware> Flatten(IEnumerable<IHardware> hardware)
    {
        foreach (var hw in hardware)
        {
            yield return hw;
            foreach (var sub in Flatten(hw.SubHardware)) yield return sub;
        }
    }

    private static SensorKind? Map(SensorType t) => t switch
    {
        SensorType.Temperature => SensorKind.Temperature,
        SensorType.Fan => SensorKind.Fan,
        SensorType.Control => SensorKind.Control,
        SensorType.Load => SensorKind.Load,
        SensorType.Power => SensorKind.Power,
        _ => null,
    };

    private static string Unit(SensorType t) => t switch
    {
        SensorType.Temperature => "°C",
        SensorType.Fan => "RPM",
        SensorType.Control or SensorType.Load => "%",
        SensorType.Power => "W",
        _ => "",
    };

    private static TimeSpan PeriodFor(HardwareType t) => t switch
    {
        HardwareType.Memory => TimeSpan.FromSeconds(2),
        HardwareType.Motherboard or HardwareType.SuperIO => TimeSpan.FromSeconds(1),
        _ => TimeSpan.FromSeconds(1),
    };

    public void Dispose()
    {
        lock (_gate)
        {
            try { _computer?.Close(); } catch { }
            _computer = null;
            _sensors.Clear();
        }
    }
}
