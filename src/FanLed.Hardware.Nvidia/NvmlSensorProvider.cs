using System.Runtime.InteropServices;
using System.Text;
using FanLed.Contracts;
using FanLed.Domain;

namespace FanLed.Hardware.Nvidia;

/// <summary>
/// Telemetria da GPU NVIDIA via NVML, sem iniciar nvidia-smi a cada segundo (plano, seção 16).
/// SOMENTE LEITURA. O percentual de fan reportado é comando do firmware, não RPM.
/// </summary>
public sealed class NvmlSensorProvider : ISensorProvider
{
    private const int Success = 0;
    private const int NotSupported = 3;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NoArg();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetCount(out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetHandle(uint index, out IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetString(IntPtr device, byte[] buffer, uint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetTemp(IntPtr device, int sensor, out uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetUInt(IntPtr device, out uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetUtil(IntPtr device, out Utilization value);

    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization { public uint Gpu; public uint Memory; }

    private sealed record Device(IntPtr Handle, string Uuid, string Name);

    private IntPtr _lib;
    private NoArg? _shutdown;
    private GetTemp? _temp;
    private GetUInt? _power, _fan;
    private GetUtil? _util;
    private readonly List<Device> _devices = [];
    private readonly List<Capability> _capabilities = [];
    private long _sequence;

    public string ProviderId => "nvml";
    public string DisplayName => "NVIDIA NVML";
    public ProviderStatus Status { get; private set; } = ProviderStatus.NotStarted;
    public IReadOnlyList<Capability> Capabilities => _capabilities;

    public IReadOnlyList<SensorDescriptor> Start()
    {
        var descriptors = new List<SensorDescriptor>();
        try
        {
            if (!TryLoad())
            {
                Status = new ProviderStatus(ProviderState.Unavailable, "nvml.dll não encontrado (driver NVIDIA ausente?)");
                return descriptors;
            }

            var init = Get<NoArg>("nvmlInit_v2");
            var count = Get<GetCount>("nvmlDeviceGetCount_v2");
            var handle = Get<GetHandle>("nvmlDeviceGetHandleByIndex_v2");
            var name = Get<GetString>("nvmlDeviceGetName");
            var uuid = Get<GetString>("nvmlDeviceGetUUID");
            _shutdown = Get<NoArg>("nvmlShutdown");
            _temp = Get<GetTemp>("nvmlDeviceGetTemperature");
            _power = Get<GetUInt>("nvmlDeviceGetPowerUsage");
            _fan = Get<GetUInt>("nvmlDeviceGetFanSpeed");
            _util = Get<GetUtil>("nvmlDeviceGetUtilizationRates");

            var rc = init();
            if (rc != Success)
            {
                Status = new ProviderStatus(ProviderState.Unavailable, $"nvmlInit falhou (código {rc})");
                return descriptors;
            }

            count(out var n);
            for (uint i = 0; i < n; i++)
            {
                if (handle(i, out var dev) != Success) continue;
                var devName = ReadString(name, dev) ?? $"GPU {i}";
                var devUuid = ReadString(uuid, dev) ?? $"index-{i}";
                _devices.Add(new Device(dev, devUuid, devName));
                var hwId = $"nvml/{devUuid}";
                var period = TimeSpan.FromSeconds(1);
                descriptors.Add(new(Id(devUuid, "temperature/gpu"), hwId, ProviderId, devName, "GPU Core", SensorKind.Temperature, "°C", period));
                descriptors.Add(new(Id(devUuid, "load/gpu"), hwId, ProviderId, devName, "Uso GPU", SensorKind.Load, "%", period));
                descriptors.Add(new(Id(devUuid, "power/board"), hwId, ProviderId, devName, "Potência", SensorKind.Power, "W", period));
                descriptors.Add(new(Id(devUuid, "control/fan"), hwId, ProviderId, devName, "Fan (comando do firmware)", SensorKind.Control, "%", period));
                _capabilities.Add(new Capability(devName, "NVML leitura", CapabilityLevel.Observed, false,
                    "Temperatura, uso, potência e % de fan. Controle de fans da GPU fica com o firmware."));
            }

            Status = _devices.Count > 0
                ? new ProviderStatus(ProviderState.Ready, $"{_devices.Count} GPU(s)")
                : new ProviderStatus(ProviderState.Unavailable, "Nenhuma GPU NVIDIA enumerada");
        }
        catch (Exception ex)
        {
            Status = new ProviderStatus(ProviderState.Unavailable, "Falha no NVML: " + ex.Message);
        }
        return descriptors;
    }

    public IReadOnlyList<SensorSample> Poll(TimeSpan monotonicNow, DateTimeOffset utcNow)
    {
        if (_devices.Count == 0 || _temp is null) return [];
        var seq = Interlocked.Increment(ref _sequence);
        var list = new List<SensorSample>(_devices.Count * 4);
        foreach (var d in _devices)
        {
            list.Add(Sample(Id(d.Uuid, "temperature/gpu"), _temp(d.Handle, 0, out var t), t, 1.0));
            list.Add(Sample(Id(d.Uuid, "power/board"), _power!(d.Handle, out var p), p, 0.001));
            list.Add(Sample(Id(d.Uuid, "control/fan"), _fan!(d.Handle, out var f), f, 1.0));
            var rc = _util!(d.Handle, out var u);
            list.Add(Sample(Id(d.Uuid, "load/gpu"), rc, u.Gpu, 1.0));
        }
        return list;

        SensorSample Sample(string id, int rc, uint raw, double scale) => rc switch
        {
            Success => new SensorSample(id, raw * scale, utcNow, monotonicNow, SensorQuality.Valid, seq),
            NotSupported => new SensorSample(id, null, utcNow, monotonicNow, SensorQuality.Unsupported, seq, "NVML: não suportado"),
            _ => new SensorSample(id, null, utcNow, monotonicNow, SensorQuality.ReadError, seq, $"NVML: código {rc}"),
        };
    }

    private static string Id(string uuid, string suffix) => $"nvml/{uuid}/{suffix}";

    private bool TryLoad()
    {
        string[] candidates =
        [
            "nvml.dll",
            Path.Combine(Environment.SystemDirectory, "nvml.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll"),
        ];
        foreach (var c in candidates)
            if (NativeLibrary.TryLoad(c, out _lib)) return true;
        return false;
    }

    private T Get<T>(string export) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_lib, export));

    private static string? ReadString(GetString fn, IntPtr dev)
    {
        var buf = new byte[96];
        if (fn(dev, buf, (uint)buf.Length) != Success) return null;
        var len = Array.IndexOf(buf, (byte)0);
        return Encoding.UTF8.GetString(buf, 0, len < 0 ? buf.Length : len);
    }

    public void Dispose()
    {
        try { if (_devices.Count > 0) _shutdown?.Invoke(); } catch { }
        _devices.Clear();
        if (_lib != IntPtr.Zero) { NativeLibrary.Free(_lib); _lib = IntPtr.Zero; }
    }
}
