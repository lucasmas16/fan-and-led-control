using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FanLed.Lighting;

/// <summary>Uma coleção HID (interface) de um dispositivo USB, com as capacidades lidas do descritor.</summary>
public sealed record HidCollection(string Path, ushort VendorId, ushort ProductId, ushort UsagePage, ushort Usage,
    int InputLength, int OutputLength, int FeatureLength, string? Product, string? Error);

/// <summary>
/// Enumeração HID do Windows (hid.dll/setupapi) sem enviar relatórios: abre cada interface sem acesso de
/// leitura/escrita, só para consultar o descritor (usage page, usage, tamanhos).
/// </summary>
[SupportedOSPlatform("windows")]
public static class HidInventory
{
    public static IReadOnlyList<HidCollection> List(ushort vendorId, ushort productId)
    {
        var result = new List<HidCollection>();
        var tag = $"vid_{vendorId:x4}&pid_{productId:x4}";
        foreach (var path in Native.HidInterfacePaths())
        {
            if (!path.Contains(tag, StringComparison.OrdinalIgnoreCase)) continue;
            using var h = Native.Open(path, access: 0);
            if (h.IsInvalid) { result.Add(new(path, vendorId, productId, 0, 0, 0, 0, 0, null, $"não abriu ({Marshal.GetLastPInvokeError()})")); continue; }
            var caps = Native.Caps(h);
            result.Add(caps is { } c
                ? new(path, vendorId, productId, c.UsagePage, c.Usage, c.InputReportByteLength, c.OutputReportByteLength, c.FeatureReportByteLength, Native.Product(h), null)
                : new(path, vendorId, productId, 0, 0, 0, 0, 0, Native.Product(h), "sem descritor"));
        }
        return result;
    }

    /// <summary>
    /// LampArrays de um fabricante pelo VID do próprio dispositivo. Os virtuais (VHF, como os que a Logitech cria para os
    /// teclados sem fio) não trazem VID/PID no caminho, então <see cref="List"/> não os encontra.
    /// </summary>
    public static IReadOnlyList<HidCollection> LampArrays(ushort vendorId)
    {
        var result = new List<HidCollection>();
        foreach (var path in Native.HidInterfacePaths())
        {
            using var h = Native.Open(path, access: 0);
            if (h.IsInvalid || Native.Ids(h) is not { } ids || ids.VendorId != vendorId) continue;
            if (Native.Caps(h) is not { UsagePage: LampUsage.Page, Usage: LampUsage.LampArray } c) continue;
            result.Add(new(path, ids.VendorId, ids.ProductId, c.UsagePage, c.Usage, c.InputReportByteLength, c.OutputReportByteLength,
                c.FeatureReportByteLength, Native.Product(h), null));
        }
        return result;
    }
}

/// <summary>
/// Cliente SOMENTE LEITURA do controlador RGB Fusion 2 USB: só sabe enviar os pedidos de configuração
/// 0x60 e 0x61 (seguidos da leitura do relatório de feature 0xCC). Qualquer outro comando é recusado aqui,
/// antes de chegar ao driver — nada de modo, cor, efeito, reset, contagem de LEDs ou gravação em flash.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Fusion2ReadOnlyClient : IDisposable
{
    public const ushort VendorId = 0x048D;
    public const ushort ProductId = 0x5711;
    public const ushort UsagePage = 0xFF89;
    public const ushort Usage = 0xCC;
    private static readonly byte[] AllowedRequests = [Fusion2Report.RequestInfo, Fusion2Report.RequestCalibration5711];

    private readonly SafeFileHandle _handle;
    public HidCollection Collection { get; }

    private Fusion2ReadOnlyClient(SafeFileHandle handle, HidCollection collection) { _handle = handle; Collection = collection; }

    /// <summary>Abre a coleção de controle (usage page 0xFF89, usage 0xCC); null se não existir.</summary>
    public static Fusion2ReadOnlyClient? Open(out string message)
    {
        var target = HidInventory.List(VendorId, ProductId).FirstOrDefault(c => c.UsagePage == UsagePage && c.Usage == Usage);
        if (target is null) { message = "coleção 0xFF89/0xCC do 048D:5711 não encontrada"; return null; }
        if (target.FeatureLength < Fusion2Report.Length) { message = $"relatório de feature com {target.FeatureLength} bytes (esperado ≥ 64)"; return null; }
        var h = Native.Open(target.Path, Native.GenericRead | Native.GenericWrite);
        if (h.IsInvalid)
        {
            var err = Marshal.GetLastPInvokeError();
            h.Dispose();
            message = $"não abriu para leitura de configuração: {new Win32Exception(err).Message} ({err})";
            return null;
        }
        message = "ok";
        return new Fusion2ReadOnlyClient(h, target);
    }

    /// <summary>Envia o pedido de leitura (0xCC, cmd, 0…) e lê a resposta do relatório de feature 0xCC.</summary>
    public byte[] Query(byte request)
    {
        if (Array.IndexOf(AllowedRequests, request) < 0)
            throw new InvalidOperationException($"Pedido 0x{request:X2} recusado: este cliente só lê a configuração (0x60/0x61).");
        int len = Collection.FeatureLength;
        var req = new byte[len];
        req[0] = Fusion2Report.ReportId;
        req[1] = request;
        if (!Native.HidD_SetFeature(_handle, req, len)) throw new Win32Exception(Marshal.GetLastPInvokeError(), $"pedido 0x{request:X2} falhou");
        var resp = new byte[len];
        resp[0] = Fusion2Report.ReportId;
        if (!Native.HidD_GetFeature(_handle, resp, len)) throw new Win32Exception(Marshal.GetLastPInvokeError(), $"leitura após 0x{request:X2} falhou");
        return resp;
    }

    public void Dispose() => _handle.Dispose();
}

[SupportedOSPlatform("windows")]
internal static class Native
{
    public const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint FileShareRead = 1, FileShareWrite = 2, OpenExisting = 3;
    private const uint DigcfPresent = 0x2, DigcfDeviceInterface = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    public struct HidpCaps
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
            NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
            NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData { public int CbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct HiddAttributes { public int Size; public ushort VendorId, ProductId, VersionNumber; }

    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetAttributes(SafeFileHandle h, ref HiddAttributes attributes);
    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr data);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr data, out HidpCaps caps);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetProductString(SafeFileHandle h, byte[] buffer, int len);
    [DllImport("hid.dll", SetLastError = true)] public static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buffer, int len);
    [DllImport("hid.dll", SetLastError = true)] public static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buffer, int len);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid guid, IntPtr enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid guid, int index, ref SpDeviceInterfaceData data);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref SpDeviceInterfaceData data, IntPtr detail, int size, out int required, IntPtr devInfo);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    public static SafeFileHandle Open(string path, uint access) =>
        CreateFileW(path, access, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);

    public static HidpCaps? Caps(SafeFileHandle h)
    {
        if (!HidD_GetPreparsedData(h, out var data)) return null;
        try { return HidP_GetCaps(data, out var caps) == 0x00110000 ? caps : null; } // HIDP_STATUS_SUCCESS
        finally { HidD_FreePreparsedData(data); }
    }

    public static (ushort VendorId, ushort ProductId)? Ids(SafeFileHandle h)
    {
        var a = new HiddAttributes { Size = Marshal.SizeOf<HiddAttributes>() };
        return HidD_GetAttributes(h, ref a) ? (a.VendorId, a.ProductId) : null;
    }

    public static string? Product(SafeFileHandle h)
    {
        var buf = new byte[256];
        if (!HidD_GetProductString(h, buf, buf.Length)) return null;
        var s = System.Text.Encoding.Unicode.GetString(buf);
        int nul = s.IndexOf('\0');
        return nul >= 0 ? s[..nul] : s;
    }

    public static IEnumerable<string> HidInterfacePaths()
    {
        HidD_GetHidGuid(out var guid);
        var set = SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == new IntPtr(-1)) yield break;
        try
        {
            var data = new SpDeviceInterfaceData { CbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
            for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref data); i++)
            {
                SetupDiGetDeviceInterfaceDetailW(set, ref data, IntPtr.Zero, 0, out int size, IntPtr.Zero);
                if (size <= 0) continue;
                var buf = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6); // cbSize de SP_DEVICE_INTERFACE_DETAIL_DATA_W
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref data, buf, size, out _, IntPtr.Zero)) continue;
                    var path = Marshal.PtrToStringUni(buf + 4);
                    if (!string.IsNullOrEmpty(path)) yield return path;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }
}
