using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using FanLed.Lighting;

/// <summary>
/// Fase 4, RGB-001: inventário de iluminação SOMENTE LEITURA. Lista as coleções HID dos controladores
/// conhecidos e lê a configuração do RGB Fusion 2 da placa (pedidos 0x60/0x61). Não muda cor, modo nem efeito.
/// </summary>
internal static class RgbInventory
{
    private static readonly (ushort vid, ushort pid, string name)[] Known =
    [
        (0x048D, 0x5711, "Gigabyte RGB Fusion 2 USB (placa)"),
        (0x0DB0, 0x1F1E, "MSI MPG EZ120 ARGB (hub)"),
    ];

    private static readonly string[] OtherRgbSoftware =
        ["OpenRGB", "GCC", "RGBFusion", "Mystic_Light_Service", "MSI.CentralServer", "SignalRgb", "iCUE", "NZXT CAM"];

    public static int Run(string? outPath)
    {
        Console.WriteLine($"Fan & LED Control · inventário de iluminação (somente leitura) · {DateTimeOffset.Now:dd/MM/yyyy HH:mm:ss}");
        Console.WriteLine();

        var running = Process.GetProcesses().Select(p => p.ProcessName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var others = OtherRgbSoftware.Where(running.Contains).ToList();
        Console.WriteLine("Programas de iluminação em execução: " + (others.Count == 0 ? "nenhum" : string.Join(", ", others)));
        Console.WriteLine();

        var collections = new List<object>();
        foreach (var (vid, pid, name) in Known)
        {
            var list = HidInventory.List(vid, pid);
            Console.WriteLine($"== {name} · {vid:X4}:{pid:X4} · {list.Count} coleção(ões) HID");
            foreach (var c in list)
            {
                Console.WriteLine($"   usage page 0x{c.UsagePage:X4}, usage 0x{c.Usage:X2} · entrada {c.InputLength} · saída {c.OutputLength} · feature {c.FeatureLength}" +
                                  $"{(c.Product is null ? "" : $" · \"{c.Product}\"")}{(c.Error is null ? "" : $" · {c.Error}")}");
                collections.Add(new { Device = name, c.UsagePage, c.Usage, c.InputLength, c.OutputLength, c.FeatureLength, c.Product, c.Error });
            }
            Console.WriteLine();
        }

        Fusion2Info? info = null;
        string fusionStatus;
        string? raw60 = null, raw61 = null;
        var sent = new List<string>();
        using (var client = Fusion2ReadOnlyClient.Open(out var msg))
        {
            if (client is null) fusionStatus = msg;
            else
            {
                try
                {
                    sent.Add("0xCC 0x60 (ler configuração)");
                    var r60 = client.Query(Fusion2Report.RequestInfo);
                    raw60 = Convert.ToHexString(r60);
                    info = Fusion2Report.DecodeInfo(r60);
                    sent.Add("0xCC 0x61 (ler calibração)");
                    var r61 = client.Query(Fusion2Report.RequestCalibration5711);
                    raw61 = Convert.ToHexString(r61);
                    info = Fusion2Report.WithCalibration(info, r61);
                    fusionStatus = "ok";
                }
                catch (Exception ex) { fusionStatus = ex.Message; }
            }
        }

        Console.WriteLine("== Configuração do RGB Fusion 2 (pedidos 0x60/0x61)");
        if (info is null) Console.WriteLine("   não lida: " + fusionStatus);
        else
        {
            Console.WriteLine($"   produto: \"{info.ProductName}\" · firmware {info.Firmware} (id 0x{info.FirmwareId:X2}, revisão 0x{info.FirmwareRevision:X2}) · chip {info.ChipId}");
            Console.WriteLine($"   resposta começa com 0xCC: {(info.ReportIdOk ? "sim" : "NÃO — layout pode estar deslocado")}" +
                              $"{(info.CalibrationReportIdOk == false ? " · calibração NÃO começa com 0xCC" : "")}");
            Console.WriteLine($"   produto 0x{info.Product:X2} · dispositivo {info.DeviceNum} · detecção de fita 0x{info.StripDetect:X2} · " +
                              $"recursos 0x{info.SupportFlags:X2} ({string.Join("; ", Fusion2Report.DescribeSupportFlags(info.SupportFlags).DefaultIfEmpty("nenhum"))})");
            Console.WriteLine($"   varredura Gen2 (contagem real de LEDs) possível: {(info.Gen2Capable ? "sim" : "não")} — não executada neste inventário");
            Console.WriteLine($"   conector RGB 12 V: ordem de cor {info.RgbHeaderColorOrder}");
            Console.WriteLine("   canais ARGB (ordem do firmware; tamanho máximo configurado, não LEDs detectados):");
            for (int i = 0; i < 6; i++)
                Console.WriteLine($"     {i + 1}. {Fusion2Report.ArgbPositionNames[i],-20} até {info.ArgbMaxLeds[i],4} LEDs · ordem de cor {info.ColorOrders[i] ?? "—"}");
        }

        Console.WriteLine();
        Console.WriteLine("== LampArray da placa (página HID 0x59; só pedidos de atributos)");
        LampArrayAttributes? lampAttrs = null;
        var lamps = new List<LampInfo>();
        string lampStatus;
        IReadOnlyList<HidValueCap> lampCaps = [];
        using (var lr = LampArrayReader.Open(Fusion2ReadOnlyClient.VendorId, Fusion2ReadOnlyClient.ProductId, out var lmsg))
        {
            if (lr is null) lampStatus = lmsg;
            else
            {
                lampCaps = lr.FeatureValueCaps;
                try
                {
                    sent.Add("LampArrayAttributesReport (leitura)");
                    lampAttrs = lr.ReadAttributes();
                    uint n = Math.Min(lampAttrs.LampCount, 4096);
                    sent.Add($"LampAttributesRequestReport × {n} (escolhe o LED a descrever)");
                    for (uint id = 0; id < n; id++) lamps.Add(lr.ReadLamp(id));
                    lampStatus = "ok";
                }
                catch (Exception ex) { lampStatus = ex.Message; }
            }
        }
        if (lampAttrs is null)
        {
            Console.WriteLine("   não lido: " + lampStatus);
            foreach (var c in lampCaps)
                Console.WriteLine($"   cap: relatório {c.ReportId} · coleção 0x{c.LinkUsage:X2} · usage 0x{c.Usage:X2}{(c.IsRange ? $"–0x{c.UsageMax:X2}" : "")} · {c.BitSize} bits × {c.ReportCount}");
        }
        else
        {
            Console.WriteLine($"   tipo: {LampUsage.Kind(lampAttrs.Kind)} · {lampAttrs.LampCount} LEDs · caixa {lampAttrs.WidthUm / 1000.0:0} × {lampAttrs.HeightUm / 1000.0:0} × {lampAttrs.DepthUm / 1000.0:0} mm" +
                              $" · atualização mínima {lampAttrs.MinUpdateIntervalUs / 1000.0:0.#} ms");
            if (lampStatus != "ok") Console.WriteLine($"   leitura dos LEDs interrompida em {lamps.Count}: {lampStatus}");
            if (lamps.Count > 0)
            {
                var l0 = lamps[0];
                Console.WriteLine($"   cor: {l0.RedLevels}/{l0.GreenLevels}/{l0.BlueLevels} níveis R/G/B · intensidade {l0.IntensityLevels} · programável {(l0.Programmable ? "sim" : "não")} · latência {l0.UpdateLatencyUs / 1000.0:0.#} ms");
                Console.WriteLine("   trechos de LEDs consecutivos (posição em mm, x/y/z):");
                foreach (var r in LampLayout.Runs(lamps))
                    Console.WriteLine($"     LEDs {r.FirstId,4}–{r.LastId,-4} ({r.Count,3}) · {LampUsage.Purposes(r.Purposes),-12} · x {r.MinX / 1000.0:0}–{r.MaxX / 1000.0:0} · y {r.MinY / 1000.0:0}–{r.MaxY / 1000.0:0} · z {r.MinZ / 1000.0:0}–{r.MaxZ / 1000.0:0}");
            }
        }

        outPath ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanLedControl", "reports",
            $"iluminacao-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        var report = new
        {
            GeneratedAt = DateTimeOffset.Now,
            WritesToHardware = false,
            RequestsSent = sent,
            OtherRgbSoftware = others,
            Collections = collections,
            Fusion2 = new { Status = fusionStatus, Info = info, Raw60 = raw60, Raw61 = raw61 },
            LampArray = new { Status = lampStatus, Attributes = lampAttrs, Runs = LampLayout.Runs(lamps), Lamps = lamps, FeatureValueCaps = lampCaps },
        };
        File.WriteAllText(outPath, JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
        Console.WriteLine();
        Console.WriteLine("Relatório salvo em: " + Path.GetFullPath(outPath));
        return info is null ? 1 : 0;
    }
}
