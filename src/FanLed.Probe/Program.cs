using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using FanLed.Contracts;
using FanLed.Domain;
using FanLed.Engine;
using FanLed.Hardware.Lhm;
using FanLed.Hardware.Nvidia;

// Fase 0 do plano: relatório de capacidade SEM escrever controles.
// Uso: FanLed.Probe [--seconds N] [--out arquivo.json]
//      FanLed.Probe --rgb [--out arquivo.json]   (inventário de iluminação, fase 4, também sem escrita)
Console.OutputEncoding = System.Text.Encoding.UTF8;

//      FanLed.Probe --ram                                        (leitura da assinatura Fury; não muda a cor)
//      FanLed.Probe --ram-teste [--segundos N] [--atraso N]      (ESCREVE: vermelho, verde e azul na RAM)
//      FanLed.Probe --luz-teste [--segundos N] [--atraso N]      (ESCREVE: ensaio supervisionado de cor no LampArray)
//      FanLed.Probe --luz-devolver                               (devolve as luzes ao modo autônomo da placa)
if (args.Contains("--ram-teste"))
{
    int Arg(string name, int def) { int k = Array.IndexOf(args, name); return k >= 0 && k + 1 < args.Length ? int.Parse(args[k + 1]) : def; }
    return RamInventory.Test(Arg("--segundos", 10), Arg("--atraso", 20));
}
if (args.Contains("--ram")) return RamInventory.Run();
if (args.Contains("--luz-devolver")) return LightTest.Restore();
if (args.Contains("--luz-teste"))
{
    int Arg(string name, int def) { int k = Array.IndexOf(args, name); return k >= 0 && k + 1 < args.Length ? int.Parse(args[k + 1]) : def; }
    return LightTest.Run(Arg("--segundos", 15), Arg("--atraso", 0),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanLedControl", "logs", "ensaio-luz.log"));
}
if (args.Contains("--rgb"))
{
    int o = Array.IndexOf(args, "--out");
    return RgbInventory.Run(o >= 0 && o + 1 < args.Length ? args[o + 1] : null);
}

int seconds = 3;
string? outPath = null;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--seconds" && i + 1 < args.Length) seconds = Math.Max(1, int.Parse(args[++i]));
    else if (args[i] == "--out" && i + 1 < args.Length) outPath = args[++i];
}

var clock = SystemClock.Instance;
var registry = new SensorRegistry();
ISensorProvider[] providers = [new NvmlSensorProvider(), new LhmSensorProvider(excludeNvidiaGpu: true)];

Console.WriteLine($"Fan & LED Control · relatório de capacidade (somente leitura) · {DateTimeOffset.Now:dd/MM/yyyy HH:mm:ss}");
Console.WriteLine($"Elevado: {(LhmSensorProvider.IsElevated() ? "sim" : "NÃO — sensores de CPU/placa/RAM podem faltar")}");
Console.WriteLine();

foreach (var p in providers)
{
    registry.Register(p.Start());
    Console.WriteLine($"[{p.ProviderId}] {p.DisplayName}: {p.Status.State} — {p.Status.Message}");
}

var stats = new Dictionary<string, (double min, double max, int valid, int total)>();
for (int s = 0; s < seconds; s++)
{
    foreach (var p in providers)
    {
        var samples = p.Poll(clock.Monotonic, clock.UtcNow);
        registry.Ingest(samples);
        foreach (var x in samples)
        {
            var cur = stats.TryGetValue(x.SensorId, out var prev) ? prev : (min: double.MaxValue, max: double.MinValue, valid: 0, total: 0);
            cur.total++;
            if (x.Value is double v) { cur.valid++; cur.min = Math.Min(cur.min, v); cur.max = Math.Max(cur.max, v); }
            stats[x.SensorId] = cur;
        }
    }
    if (s < seconds - 1) Thread.Sleep(1000);
}

Console.WriteLine();
Console.WriteLine("Estado após a leitura:");
foreach (var p in providers)
    Console.WriteLine($"   [{p.ProviderId}] {p.Status.State} — {p.Status.Message}");

Console.WriteLine();
var rows = new List<object>();
foreach (var group in registry.Descriptors.GroupBy(d => d.HardwareName))
{
    Console.WriteLine($"== {group.Key}");
    foreach (var d in group.OrderBy(d => d.Kind).ThenBy(d => d.OriginalName))
    {
        var last = registry.Latest(d.SensorId);
        var st = stats.GetValueOrDefault(d.SensorId);
        var value = last?.Value is double v ? $"{v,8:0.0} {d.Unit}" : $"{"—",8}   ({last?.Quality})";
        var range = st.valid > 0 ? $"[{st.min:0.0}–{st.max:0.0}]" : "";
        Console.WriteLine($"   {d.Kind,-11} {d.OriginalName,-34} {value,-22} {range,-16} {d.SensorId}");
        rows.Add(new
        {
            d.SensorId, d.HardwareId, d.ProviderId, d.HardwareName, d.OriginalName, Kind = d.Kind.ToString(), d.Unit,
            Last = last?.Value, Quality = last?.Quality.ToString(), Min = st.valid > 0 ? st.min : (double?)null,
            Max = st.valid > 0 ? st.max : (double?)null, ValidSamples = st.valid, TotalSamples = st.total,
        });
    }
}

var suggestions = BindingSuggester.Suggest(registry.Descriptors, latest: id => registry.Latest(id)?.Value);
Console.WriteLine();
Console.WriteLine("Vínculos sugeridos (NÃO confirmados — confirme no painel 'Sensores'):");
foreach (var role in Enum.GetValues<ThermalRole>())
{
    var b = suggestions.FirstOrDefault(x => x.Role == role);
    var d = b?.SensorId is null ? null : registry.Descriptor(b.SensorId);
    Console.WriteLine($"   {ThermalRoles.DisplayName(role),-8} → {(d is null ? "não identificado (mapear manualmente)" : d.DisplayName)}");
}

Console.WriteLine();
Console.WriteLine("Capacidades (nenhum canal de escrita habilitado nesta versão):");
foreach (var c in providers.SelectMany(p => p.Capabilities))
    Console.WriteLine($"   [{c.Level}] {c.Target} — {c.Path}{(c.CanWrite ? " · escrita" : "")} · {c.Notes}");

outPath ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanLedControl", "reports",
    $"capacidade-{DateTime.Now:yyyyMMdd-HHmmss}.json");
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
var report = new
{
    GeneratedAt = DateTimeOffset.Now,
    Elevated = LhmSensorProvider.IsElevated(),
    Machine = Environment.MachineName,
    Os = Environment.OSVersion.VersionString,
    Providers = providers.Select(p => new { p.ProviderId, p.DisplayName, State = p.Status.State.ToString(), p.Status.Message }),
    Sensors = rows,
    SuggestedBindings = suggestions,
    Capabilities = providers.SelectMany(p => p.Capabilities),
};
var json = JsonSerializer.Serialize(report, new JsonSerializerOptions
{
    WriteIndented = true,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    Converters = { new JsonStringEnumConverter() },
});
File.WriteAllText(outPath, json);
Console.WriteLine();
Console.WriteLine("Relatório salvo em: " + Path.GetFullPath(outPath));

foreach (var p in providers) p.Dispose();
return 0;
