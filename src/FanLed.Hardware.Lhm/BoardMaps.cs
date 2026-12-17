using LibreHardwareMonitor.Hardware;

namespace FanLed.Hardware.Lhm;

/// <summary>
/// Nomes CANDIDATOS para sensores genéricos do Super I/O. O LHM 0.9.6 não tem caso explícito para a
/// X870E AORUS MASTER; usamos o mapa idêntico das irmãs X870E AORUS PRO/XTREME e X870 AORUS ELITE
/// (IT8696E + IT87952E). Na leitura de 04/12/2026 o índice 2 do IT8696E acompanhou o Tctl/Tdie
/// (61 × 61,8 °C), coerente com esse mapa. Continuam "não confirmados" até correlação com carga
/// e comparação com o GCC (plano, seções 6 e 16).
/// </summary>
internal static class BoardMaps
{
    private static readonly Dictionary<(string chip, SensorType type, int index), string> GigabyteX870 = new()
    {
        [("it8696e", SensorType.Temperature, 0)] = "System #1",
        [("it8696e", SensorType.Temperature, 1)] = "PCH",
        [("it8696e", SensorType.Temperature, 2)] = "CPU (socket)",
        [("it8696e", SensorType.Temperature, 3)] = "PCIe x16",
        [("it8696e", SensorType.Temperature, 4)] = "VRM MOS",
        [("it8696e", SensorType.Temperature, 5)] = "External #1",
        [("it8696e", SensorType.Fan, 0)] = "CPU_FAN",
        [("it8696e", SensorType.Fan, 1)] = "SYS_FAN1",
        [("it8696e", SensorType.Fan, 2)] = "SYS_FAN2",
        [("it8696e", SensorType.Fan, 3)] = "SYS_FAN3",
        [("it8696e", SensorType.Fan, 4)] = "CPU_OPT",
        [("it8696e", SensorType.Control, 0)] = "CPU_FAN",
        [("it8696e", SensorType.Control, 1)] = "SYS_FAN1",
        [("it8696e", SensorType.Control, 2)] = "SYS_FAN2",
        [("it8696e", SensorType.Control, 3)] = "SYS_FAN3",
        [("it8696e", SensorType.Control, 4)] = "CPU_OPT",
        [("it87952e", SensorType.Temperature, 0)] = "PCIe x4",
        [("it87952e", SensorType.Temperature, 1)] = "External #2",
        [("it87952e", SensorType.Temperature, 2)] = "System #2",
        [("it87952e", SensorType.Fan, 0)] = "SYS_FAN5_PUMP",
        [("it87952e", SensorType.Fan, 1)] = "SYS_FAN6_PUMP",
        [("it87952e", SensorType.Fan, 2)] = "SYS_FAN4",
        [("it87952e", SensorType.Control, 0)] = "SYS_FAN5_PUMP",
        [("it87952e", SensorType.Control, 1)] = "SYS_FAN6_PUMP",
        [("it87952e", SensorType.Control, 2)] = "SYS_FAN4",
    };

    public static string? CandidateName(string? motherboardName, IHardware hw, ISensor sensor)
    {
        if (hw.HardwareType != HardwareType.SuperIO || motherboardName is null) return null;
        if (!motherboardName.Contains("X870", StringComparison.OrdinalIgnoreCase) ||
            !motherboardName.Contains("AORUS", StringComparison.OrdinalIgnoreCase)) return null;
        var id = hw.Identifier.ToString().ToLowerInvariant();
        var chip = id.Contains("it8696e") ? "it8696e" : id.Contains("it87952e") ? "it87952e" : null;
        return chip is null ? null : GigabyteX870.GetValueOrDefault((chip, sensor.SensorType, sensor.Index));
    }

    /// <summary>Campos do SPD que são limites/resolução, não temperaturas medidas.</summary>
    public static bool IsMetadata(IHardware hw, ISensor s) =>
        hw.HardwareType == HardwareType.Memory && s.SensorType == SensorType.Temperature &&
        (s.Name.Contains("Limit", StringComparison.OrdinalIgnoreCase) || s.Name.Contains("Resolution", StringComparison.OrdinalIgnoreCase));
}
