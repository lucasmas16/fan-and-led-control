using System.Buffers.Binary;
using System.Text;

namespace FanLed.Lighting;

/// <summary>
/// Decodificação das respostas de configuração do controlador Gigabyte RGB Fusion 2 USB (ITE, 048D:5711),
/// conforme o layout usado pelo OpenRGB (GPL-2.0; aqui só o formato dos dados, sem código copiado):
/// pedido 0x60 → IT8297Report (64 bytes empacotados) e pedido 0x61 → calibração dos canais 3–6 (só no 5711).
/// Lógica pura, sem acesso a hardware.
/// </summary>
public static class Fusion2Report
{
    public const byte ReportId = 0xCC;
    public const int Length = 64;
    public const byte RequestInfo = 0x60;
    public const byte RequestCalibration5711 = 0x61;

    /// <summary>
    /// Nomes prováveis das seis posições de calibração/ARGB, na ordem do firmware (dled[0..5] no OpenRGB).
    /// A correspondência com o conector físico ainda precisa ser confirmada no manual da placa.
    /// </summary>
    public static readonly string[] ArgbPositionNames =
        ["D_LED1 (provável)", "D_LED2 (provável)", "D_LED3 (provável)", "D_LED4 (provável)", "ARGB da placa 1", "ARGB da placa 2"];

    public static Fusion2Info DecodeInfo(ReadOnlySpan<byte> r)
    {
        if (r.Length < Length) throw new ArgumentException($"resposta 0x60 com {r.Length} bytes (esperado ≥ {Length})");
        uint fw = BinaryPrimitives.ReadUInt32LittleEndian(r[4..]);
        int[] maxLeds =
        [
            LedCount(r[8] & 0x0F), LedCount(r[8] >> 4),
            LedCount(r[9] & 0x0F), LedCount(r[9] >> 4),
            LedCount(r[10] & 0x0F), LedCount(r[10] >> 4),
        ];
        var name = Encoding.ASCII.GetString(r.Slice(12, 28));
        int nul = name.IndexOf('\0');
        if (nul >= 0) name = name[..nul];
        uint strip0 = BinaryPrimitives.ReadUInt32LittleEndian(r[44..]);
        uint strip1 = BinaryPrimitives.ReadUInt32LittleEndian(r[48..]);
        uint rgb = BinaryPrimitives.ReadUInt32LittleEndian(r[52..]);
        uint chip = BinaryPrimitives.ReadUInt32LittleEndian(r[56..]);
        return new Fusion2Info(
            ReportIdOk: r[0] == ReportId,
            Product: r[1],
            DeviceNum: r[2],
            StripDetect: r[3],
            FirmwareRaw: fw,
            Firmware: $"{fw & 0xFF}.{(fw >> 8) & 0xFF}.{(fw >> 16) & 0xFF}.{fw >> 24}",
            FirmwareId: (byte)(fw >> 24),
            FirmwareRevision: (byte)((fw >> 16) & 0xFF),
            ArgbMaxLeds: maxLeds,
            SupportFlags: r[11],
            ProductName: name.Trim(),
            ChipId: $"0x{chip:X8}",
            ColorOrders: [ColorOrder(strip0), ColorOrder(strip1), null, null, null, null],
            RgbHeaderColorOrder: ColorOrder(rgb));
    }

    /// <summary>Completa as ordens de cor dos canais 3–6 com a resposta do pedido 0x61.</summary>
    public static Fusion2Info WithCalibration(Fusion2Info info, ReadOnlySpan<byte> r)
    {
        if (r.Length < Length) throw new ArgumentException($"resposta 0x61 com {r.Length} bytes (esperado ≥ {Length})");
        var orders = info.ColorOrders.ToArray();
        for (int i = 0; i < 4; i++) orders[2 + i] = ColorOrder(BinaryPrimitives.ReadUInt32LittleEndian(r[(4 + i * 4)..]));
        return info with { ColorOrders = orders, CalibrationReportIdOk = r[0] == ReportId };
    }

    /// <summary>Tamanho máximo configurado para a fita (não é contagem detectada): 0→32, 1→64, 2→256, 3→512, 4+→1024.</summary>
    public static int LedCount(int code) => code switch { 0 => 32, 1 => 64, 2 => 256, 3 => 512, _ => 1024 };

    /// <summary>Palavra de calibração → ordem dos bytes de cor ("GRB", "RGB"…); 0 = "desligado"; fora do padrão = "inválido".</summary>
    public static string ColorOrder(uint value)
    {
        if (value == 0) return "desligado";
        int b = (int)(value & 0xFF), g = (int)((value >> 8) & 0xFF), r = (int)((value >> 16) & 0xFF), reserved = (int)(value >> 24);
        if (reserved != 0 || r > 2 || g > 2 || b > 2 || r == g || g == b || r == b) return "inválido";
        var c = new char[3];
        c[r] = 'R'; c[g] = 'G'; c[b] = 'B';
        return new string(c);
    }

    public static IEnumerable<string> DescribeSupportFlags(byte flags)
    {
        if ((flags & 0x01) != 0) yield return "iluminação persistente / ARGB Gen2";
        if ((flags & 0x02) != 0) yield return "LampArray (Iluminação dinâmica do Windows)";
        if ((flags & ~0x03) != 0) yield return $"outros bits 0x{flags & ~0x03:X2}";
    }
}

public sealed record Fusion2Info(
    bool ReportIdOk,
    byte Product,
    byte DeviceNum,
    byte StripDetect,
    uint FirmwareRaw,
    string Firmware,
    byte FirmwareId,
    byte FirmwareRevision,
    int[] ArgbMaxLeds,
    byte SupportFlags,
    string ProductName,
    string ChipId,
    string?[] ColorOrders,
    string RgbHeaderColorOrder,
    bool? CalibrationReportIdOk = null)
{
    /// <summary>Condições do OpenRGB para varredura Gen2 (detecção da contagem real de LEDs) no 5711.</summary>
    public bool Gen2Capable => (SupportFlags & 0x01) != 0 && DeviceNum == 0 && StripDetect == 0x01;
}
