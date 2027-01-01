using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FanLed.Lighting;

/// <summary>Usages da página HID 0x59 (Lighting and Illumination) usados na leitura.</summary>
public static class LampUsage
{
    public const ushort Page = 0x59;
    public const ushort LampArray = 0x01, AttributesReport = 0x02, LampCount = 0x03, BoundingBoxWidth = 0x04,
        BoundingBoxHeight = 0x05, BoundingBoxDepth = 0x06, LampArrayKind = 0x07, MinUpdateInterval = 0x08;
    public const ushort AttributesRequestReport = 0x20, LampId = 0x21, AttributesResponseReport = 0x22,
        PositionX = 0x23, PositionY = 0x24, PositionZ = 0x25, LampPurposes = 0x26, UpdateLatency = 0x27,
        RedLevelCount = 0x28, GreenLevelCount = 0x29, BlueLevelCount = 0x2A, IntensityLevelCount = 0x2B,
        IsProgrammable = 0x2C, InputBinding = 0x2D;
    public const ushort Red = 0x51, Green = 0x52, Blue = 0x53, Intensity = 0x54, LampUpdateFlags = 0x55,
        RangeUpdateReport = 0x60, LampIdStart = 0x61, LampIdEnd = 0x62, ControlReport = 0x70, AutonomousMode = 0x71;

    public static string Kind(uint k) => k switch
    {
        1 => "teclado", 2 => "mouse", 3 => "controle de jogo", 4 => "periférico", 5 => "cena", 6 => "notificação",
        7 => "gabinete", 8 => "vestível", 9 => "mobília", 10 => "arte", _ => $"desconhecido ({k})",
    };

    public static string Purposes(uint p)
    {
        var names = new List<string>();
        if ((p & 0x01) != 0) names.Add("controle");
        if ((p & 0x02) != 0) names.Add("destaque");
        if ((p & 0x04) != 0) names.Add("marca");
        if ((p & 0x08) != 0) names.Add("estado");
        if ((p & 0x10) != 0) names.Add("iluminação");
        if ((p & 0x20) != 0) names.Add("apresentação");
        if ((p & ~0x3Fu) != 0) names.Add($"0x{p & ~0x3Fu:X}");
        return names.Count == 0 ? "nenhum" : string.Join("+", names);
    }
}

/// <summary>Uma entrada de HIDP_VALUE_CAPS (72 bytes), só com os campos usados.</summary>
public sealed record HidValueCap(ushort UsagePage, byte ReportId, ushort LinkCollection, ushort LinkUsage, ushort LinkUsagePage,
    bool IsRange, ushort BitSize, ushort ReportCount, int LogicalMin, int LogicalMax, ushort Usage, ushort UsageMax)
{
    public const int Size = 72;

    public static HidValueCap Parse(ReadOnlySpan<byte> b) => new(
        UsagePage: BinaryPrimitives.ReadUInt16LittleEndian(b),
        ReportId: b[2],
        LinkCollection: BinaryPrimitives.ReadUInt16LittleEndian(b[6..]),
        LinkUsage: BinaryPrimitives.ReadUInt16LittleEndian(b[8..]),
        LinkUsagePage: BinaryPrimitives.ReadUInt16LittleEndian(b[10..]),
        IsRange: b[12] != 0,
        BitSize: BinaryPrimitives.ReadUInt16LittleEndian(b[18..]),
        ReportCount: BinaryPrimitives.ReadUInt16LittleEndian(b[20..]),
        LogicalMin: BinaryPrimitives.ReadInt32LittleEndian(b[40..]),
        LogicalMax: BinaryPrimitives.ReadInt32LittleEndian(b[44..]),
        Usage: BinaryPrimitives.ReadUInt16LittleEndian(b[56..]),
        UsageMax: BinaryPrimitives.ReadUInt16LittleEndian(b[58..]));

    public bool Covers(ushort usage) => UsagePage == LampUsage.Page && (IsRange ? usage >= Usage && usage <= UsageMax : usage == Usage);
}

public sealed record LampArrayAttributes(uint LampCount, uint WidthUm, uint HeightUm, uint DepthUm, uint Kind, uint MinUpdateIntervalUs);

public sealed record LampInfo(uint LampId, uint XUm, uint YUm, uint ZUm, uint Purposes, uint UpdateLatencyUs,
    uint RedLevels, uint GreenLevels, uint BlueLevels, uint IntensityLevels, bool Programmable, uint InputBinding);

/// <summary>Trecho de LEDs consecutivos com o mesmo propósito; ajuda a separar zonas físicas.</summary>
public sealed record LampRun(uint FirstId, uint LastId, uint Purposes, uint MinX, uint MaxX, uint MinY, uint MaxY, uint MinZ, uint MaxZ)
{
    public int Count => (int)(LastId - FirstId + 1);
}

public static class LampLayout
{
    /// <summary>
    /// Agrupa LEDs consecutivos em trechos: quebra quando o propósito muda ou quando o LED seguinte salta
    /// mais que <paramref name="jumpUm"/> do anterior (fitas diferentes costumam começar em outro ponto).
    /// </summary>
    public static IReadOnlyList<LampRun> Runs(IReadOnlyList<LampInfo> lamps, double jumpUm = 50_000)
    {
        var runs = new List<LampRun>();
        LampRun? cur = null;
        LampInfo? prev = null;
        foreach (var l in lamps.OrderBy(l => l.LampId))
        {
            bool split = cur is null || prev is null || l.Purposes != cur.Purposes || l.LampId != prev.LampId + 1 || Distance(prev, l) > jumpUm;
            if (split)
            {
                if (cur is not null) runs.Add(cur);
                cur = new LampRun(l.LampId, l.LampId, l.Purposes, l.XUm, l.XUm, l.YUm, l.YUm, l.ZUm, l.ZUm);
            }
            else
            {
                cur = cur! with
                {
                    LastId = l.LampId,
                    MinX = Math.Min(cur.MinX, l.XUm), MaxX = Math.Max(cur.MaxX, l.XUm),
                    MinY = Math.Min(cur.MinY, l.YUm), MaxY = Math.Max(cur.MaxY, l.YUm),
                    MinZ = Math.Min(cur.MinZ, l.ZUm), MaxZ = Math.Max(cur.MaxZ, l.ZUm),
                };
            }
            prev = l;
        }
        if (cur is not null) runs.Add(cur);
        return runs;
    }

    private static double Distance(LampInfo a, LampInfo b)
    {
        double dx = (double)a.XUm - b.XUm, dy = (double)a.YUm - b.YUm, dz = (double)a.ZUm - b.ZUm;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}

/// <summary>
/// Acesso a um LampArray HID (página 0x59). As leituras (atributos, pedido de atributos por LED, modo autônomo)
/// não mudam as luzes. As únicas escritas são <see cref="SetAutonomous"/> e <see cref="SetAllLamps"/>, usadas
/// pelo serviço e pelo ensaio supervisionado; o inventário (<c>--rgb</c>) nunca as chama.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LampArrayReader : IDisposable
{
    public const ushort LogitechVendorId = 0x046D;
    private const uint KeyboardKind = 1;
    private const int HidpFeature = 2;
    private const int HidpStatusSuccess = 0x00110000;

    private readonly SafeFileHandle _handle;
    private readonly IntPtr _preparsed;
    private readonly int _featureLength;
    private readonly IReadOnlyList<HidValueCap> _caps;
    public HidCollection Collection { get; }

    private LampArrayReader(SafeFileHandle h, IntPtr preparsed, HidCollection c, IReadOnlyList<HidValueCap> caps)
    { _handle = h; _preparsed = preparsed; Collection = c; _featureLength = c.FeatureLength; _caps = caps; }

    public IReadOnlyList<HidValueCap> FeatureValueCaps => _caps;

    public static LampArrayReader? Open(ushort vendorId, ushort productId, out string message)
    {
        var target = HidInventory.List(vendorId, productId).FirstOrDefault(c => c.UsagePage == LampUsage.Page && c.Usage == LampUsage.LampArray);
        if (target is null) { message = "nenhuma coleção LampArray (0x59/0x01)"; return null; }
        return Open(target, out message);
    }

    /// <summary>
    /// Abre o teclado da Logitech (tipo 1 nos atributos). Não chama <see cref="ReadAutonomous"/>: no G915 X o teclado
    /// deixou de responder logo depois dessa leitura (31/12/2026).
    /// </summary>
    public static LampArrayReader? OpenLogitechKeyboard(out string message)
    {
        message = "teclado não encontrado (desligado ou dormindo?)";
        foreach (var target in HidInventory.LampArrays(LogitechVendorId))
        {
            var dev = Open(target, out var why);
            if (dev is null) { message = why; continue; }
            try { if (dev.ReadAttributes().Kind == KeyboardKind) { message = "ok"; return dev; } }
            catch (Exception ex) { message = ex.Message; }
            dev.Dispose();
        }
        return null;
    }

    private static LampArrayReader? Open(HidCollection target, out string message)
    {
        var h = Native.Open(target.Path, Native.GenericRead | Native.GenericWrite);
        if (h.IsInvalid)
        {
            var err = Marshal.GetLastPInvokeError();
            h.Dispose();
            message = $"não abriu: {new Win32Exception(err).Message} ({err})";
            return null;
        }
        if (!HidD_GetPreparsedData(h, out var pre)) { h.Dispose(); message = "sem descritor"; return null; }
        var caps = ReadValueCaps(pre);
        message = "ok";
        return new LampArrayReader(h, pre, target, caps);
    }

    private static List<HidValueCap> ReadValueCaps(IntPtr pre)
    {
        if (HidP_GetCaps(pre, out var top) != HidpStatusSuccess) return [];
        ushort n = top.NumberFeatureValueCaps;
        if (n == 0) return [];
        var buf = new byte[n * HidValueCap.Size];
        if (HidP_GetValueCaps(HidpFeature, buf, ref n, pre) != HidpStatusSuccess) return [];
        var list = new List<HidValueCap>();
        for (int i = 0; i < n; i++) list.Add(HidValueCap.Parse(buf.AsSpan(i * HidValueCap.Size, HidValueCap.Size)));
        return list;
    }

    private HidValueCap Cap(ushort usage, ushort linkUsage) =>
        _caps.FirstOrDefault(c => c.Covers(usage) && c.LinkUsage == linkUsage)
        ?? throw new InvalidOperationException($"usage 0x{usage:X2} não encontrado no relatório 0x{linkUsage:X2}");

    private byte[] GetFeature(byte reportId)
    {
        var buf = new byte[_featureLength];
        buf[0] = reportId;
        if (!HidD_GetFeature(_handle, buf, buf.Length)) throw new Win32Exception(Marshal.GetLastPInvokeError(), $"leitura do relatório {reportId} falhou");
        return buf;
    }

    private uint Value(byte[] report, HidValueCap cap, ushort usage)
    {
        int st = HidP_GetUsageValue(HidpFeature, LampUsage.Page, cap.LinkCollection, usage, out uint v, _preparsed, report, report.Length);
        if (st != HidpStatusSuccess) throw new InvalidOperationException($"usage 0x{usage:X2}: HidP status 0x{st:X8}");
        return v;
    }

    public LampArrayAttributes ReadAttributes()
    {
        var count = Cap(LampUsage.LampCount, LampUsage.AttributesReport);
        var r = GetFeature(count.ReportId);
        uint V(ushort u) => Value(r, Cap(u, LampUsage.AttributesReport), u);
        return new(V(LampUsage.LampCount), V(LampUsage.BoundingBoxWidth), V(LampUsage.BoundingBoxHeight),
            V(LampUsage.BoundingBoxDepth), V(LampUsage.LampArrayKind), V(LampUsage.MinUpdateInterval));
    }

    /// <summary>Pede e lê os atributos de um LED. O único relatório enviado é o LampAttributesRequestReport.</summary>
    public LampInfo ReadLamp(uint lampId)
    {
        var req = Cap(LampUsage.LampId, LampUsage.AttributesRequestReport);
        var buf = new byte[_featureLength];
        buf[0] = req.ReportId;
        int st = HidP_SetUsageValue(HidpFeature, LampUsage.Page, req.LinkCollection, LampUsage.LampId, lampId, _preparsed, buf, buf.Length);
        if (st != HidpStatusSuccess) throw new InvalidOperationException($"montar pedido do LED {lampId}: HidP status 0x{st:X8}");
        if (!HidD_SetFeature(_handle, buf, buf.Length)) throw new Win32Exception(Marshal.GetLastPInvokeError(), $"pedido do LED {lampId} falhou");

        var resp = Cap(LampUsage.PositionX, LampUsage.AttributesResponseReport);
        var r = GetFeature(resp.ReportId);
        uint V(ushort u) => Value(r, Cap(u, LampUsage.AttributesResponseReport), u);
        return new(V(LampUsage.LampId), V(LampUsage.PositionX), V(LampUsage.PositionY), V(LampUsage.PositionZ),
            V(LampUsage.LampPurposes), V(LampUsage.UpdateLatency), V(LampUsage.RedLevelCount), V(LampUsage.GreenLevelCount),
            V(LampUsage.BlueLevelCount), V(LampUsage.IntensityLevelCount), V(LampUsage.IsProgrammable) != 0, V(LampUsage.InputBinding));
    }

    /// <summary>Lê o AutonomousMode atual (true = a placa controla as próprias luzes).</summary>
    public bool ReadAutonomous()
    {
        var cap = Cap(LampUsage.AutonomousMode, LampUsage.ControlReport);
        return Value(GetFeature(cap.ReportId), cap, LampUsage.AutonomousMode) != 0;
    }

    /// <summary>ESCREVE: liga/desliga o modo autônomo (relatório de controle 0x70).</summary>
    public void SetAutonomous(bool autonomous)
    {
        var cap = Cap(LampUsage.AutonomousMode, LampUsage.ControlReport);
        var buf = NewReport(cap.ReportId);
        Put(buf, cap, LampUsage.AutonomousMode, autonomous ? 1u : 0u);
        SetFeature(buf, "modo autônomo");
    }

    /// <summary>ESCREVE: uma cor para todos os LEDs (range update de 0 a LampCount−1, com "atualização completa").</summary>
    public void SetAllLamps(uint lampCount, byte r, byte g, byte b, byte intensity = 255)
    {
        ushort link = LampUsage.RangeUpdateReport;
        var start = Cap(LampUsage.LampIdStart, link);
        var buf = NewReport(start.ReportId);
        Put(buf, Cap(LampUsage.LampUpdateFlags, link), LampUsage.LampUpdateFlags, 1);
        Put(buf, start, LampUsage.LampIdStart, 0);
        Put(buf, Cap(LampUsage.LampIdEnd, link), LampUsage.LampIdEnd, Math.Max(1, lampCount) - 1);
        Put(buf, Cap(LampUsage.Red, link), LampUsage.Red, r);
        Put(buf, Cap(LampUsage.Green, link), LampUsage.Green, g);
        Put(buf, Cap(LampUsage.Blue, link), LampUsage.Blue, b);
        Put(buf, Cap(LampUsage.Intensity, link), LampUsage.Intensity, intensity);
        SetFeature(buf, "cor");
    }

    private byte[] NewReport(byte reportId) { var b = new byte[_featureLength]; b[0] = reportId; return b; }

    private void Put(byte[] report, HidValueCap cap, ushort usage, uint value)
    {
        int st = HidP_SetUsageValue(HidpFeature, LampUsage.Page, cap.LinkCollection, usage, value, _preparsed, report, report.Length);
        if (st != HidpStatusSuccess) throw new InvalidOperationException($"usage 0x{usage:X2}: HidP status 0x{st:X8}");
    }

    private void SetFeature(byte[] report, string what)
    {
        if (!HidD_SetFeature(_handle, report, report.Length)) throw new Win32Exception(Marshal.GetLastPInvokeError(), $"envio de {what} falhou");
    }

    public void Dispose()
    {
        HidD_FreePreparsedData(_preparsed);
        _handle.Dispose();
    }

    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr data);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr data, out Native.HidpCaps caps);
    [DllImport("hid.dll")] private static extern int HidP_GetValueCaps(int reportType, byte[] caps, ref ushort length, IntPtr data);
    [DllImport("hid.dll")] private static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage, out uint value, IntPtr data, byte[] report, int reportLength);
    [DllImport("hid.dll")] private static extern int HidP_SetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage, uint value, IntPtr data, byte[] report, int reportLength);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buffer, int len);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buffer, int len);
}
