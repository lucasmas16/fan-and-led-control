using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using FanLed.Engine;
using LibreHardwareMonitor.Hardware;

// Fase 3 do plano (FAN-002): ensaio SUPERVISIONADO de UM canal de ventoinha.
// É o único executável do projeto que escreve no hardware, e só faz isso com --executar.
// Sequência (§18): linha de base → degraus de duty acima do mínimo → devolve ao modo original (SetDefault)
// → confirma o retorno. A bomba e canais não confirmados são recusados pela QualificationPolicy.
//
// Uso: FanLed.Qualify --canal SYS_FAN3 [--degraus 70,50,35] [--segundos 15] [--executar]
//      sem --executar: só mostra o plano e a linha de base (nada é escrito).
Console.OutputEncoding = System.Text.Encoding.UTF8;

string? channelArg = null, stepsArg = null;
int hold = 15;
bool execute = false;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--canal" when i + 1 < args.Length: channelArg = args[++i]; break;
        case "--degraus" when i + 1 < args.Length: stepsArg = args[++i]; break;
        case "--segundos" when i + 1 < args.Length: hold = int.Parse(args[++i]); break;
        case "--executar": execute = true; break;
    }
}

if (channelArg is null)
{
    Console.WriteLine("Uso: FanLed.Qualify --canal <header|id> [--degraus 70,50,35] [--segundos 15] [--executar]");
    Console.WriteLine("Canais permitidos:");
    foreach (var c in QualificationPolicy.Channels) Console.WriteLine($"  {c.Header,-22} {c.Group,-9} mínimo {c.MinDuty} %  {c.ControlId}");
    return 2;
}

QualifiableChannel channel;
IReadOnlyList<int> steps;
try
{
    channel = QualificationPolicy.Resolve(channelArg);
    var requested = stepsArg?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse)
                    ?? [70, 50, Math.Max(channel.MinDuty, 35)];
    steps = QualificationPolicy.ValidateSteps(channel, requested);
    hold = QualificationPolicy.ValidateHold(hold);
}
catch (Exception ex) { Console.WriteLine("Recusado: " + ex.Message); return 3; }

const string CpuTempId = "/amdcpu/0/temperature/2"; // Core (Tctl/Tdie), mesmo sensor do vínculo CPU
var others = Process.GetProcesses().Select(p => p.ProcessName)
    .Where(n => n is "GCC" or "MSI.CentralServer" or "FanControl" or "SignalRgb" or "OpenRGB").Distinct().ToList();

Console.WriteLine($"Fan & LED Control · ensaio supervisionado · {DateTime.Now:dd/MM/yyyy HH:mm:ss}");
Console.WriteLine($"Canal: {channel.Header} ({channel.Group}) · {channel.ControlId} · tach {channel.TachId}");
Console.WriteLine($"Degraus: {string.Join(" → ", steps.Select(s => s + " %"))}, {hold} s cada · aborta com CPU ≥ {QualificationPolicy.AbortCpuTempC} °C ou ventoinha parada");
Console.WriteLine(execute ? "MODO: EXECUTAR (escreve no canal e restaura ao final; Ctrl+C restaura na hora)" : "MODO: simulação (nada é escrito; use --executar)");
if (others.Count > 0) Console.WriteLine($"Aviso: outros programas de ventoinha abertos: {string.Join(", ", others)}. Se reescreverem o canal, o ensaio registra conflito.");
Console.WriteLine();

// A detecção do Super I/O pode falhar se outro processo (ex.: o app aberto) estiver com o barramento no momento:
// tenta abrir de novo algumas vezes antes de desistir. Nada é escrito até os três sensores existirem.
Computer computer = null!;
List<IHardware> hardware = [];
ISensor? control = null, tach = null, cpu = null;
ISensor? Find(string id) => hardware.SelectMany(h => h.Sensors).FirstOrDefault(s => s.Identifier.ToString() == id);
void UpdateAll() { foreach (var h in hardware) { try { h.Update(); } catch { } } }
for (int attempt = 1; attempt <= 5; attempt++)
{
    computer = new Computer { IsCpuEnabled = true, IsMotherboardEnabled = true };
    computer.Open();
    hardware = Flatten(computer.Hardware).ToList();
    // Alguns sensores (ex.: temperatura da CPU) só aparecem depois de algumas atualizações.
    for (int k = 0; k < 3; k++)
    {
        UpdateAll();
        control = Find(channel.ControlId);
        tach = Find(channel.TachId);
        cpu = Find(CpuTempId);
        if (control?.Control is not null && tach is not null && cpu is not null) break;
        Thread.Sleep(1000);
    }
    if (control?.Control is not null && tach is not null && cpu is not null) break;
    Console.WriteLine($"Tentativa {attempt}: sensores ainda não encontrados ({string.Join(", ", hardware.Select(h => h.Identifier.ToString()))}).");
    computer.Close();
    Thread.Sleep(2000);
}
if (control?.Control is null || tach is null || cpu is null)
{
    Console.WriteLine($"Sensores não encontrados (controle {control is not null}, tach {tach is not null}, CPU {cpu is not null}). Rode como administrador com o PawnIO instalado.");
    computer.Close();
    return 4;
}

var log = new List<Row>();
var restored = 0;
void Restore(string why)
{
    if (Interlocked.Exchange(ref restored, 1) == 1) return;
    try { control.Control!.SetDefault(); Console.WriteLine($"Canal devolvido ao modo original ({why})."); }
    catch (Exception ex) { Console.WriteLine($"FALHA AO RESTAURAR {channel.Header}: {ex.Message}. Reinicie o PC ou reaplique o perfil no GCC/BIOS."); }
}
var cancel = false;
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel = true; };
AppDomain.CurrentDomain.ProcessExit += (_, _) => { if (execute) Restore("processo encerrado"); };

Row Sample(string phase, double? commanded)
{
    UpdateAll();
    var r = new Row(DateTime.Now, phase, commanded, control.Value, tach.Value, cpu.Value);
    log.Add(r);
    Console.WriteLine($"{r.Time:HH:mm:ss} {phase,-12} comando {(commanded is null ? "  —" : $"{commanded,3:0}%")}  " +
                      $"leitura {(r.ControlRead is float c ? $"{c,3:0}%" : "auto")}  {r.Rpm,6:0} RPM  CPU {r.CpuTemp,5:0.0} °C");
    return r;
}

string? abortReason = null;
var conflicts = 0;
for (int s = 0; s < 10 && !cancel; s++) { Sample("base", null); Thread.Sleep(1000); }
var baseline = log.Where(r => r.Phase == "base").ToList();
var baselineAuto = baseline.All(r => r.ControlRead is null);

if (execute && !cancel)
{
    try
    {
        foreach (var duty in steps)
        {
            var guard = new QualificationGuard(channel);
            control.Control!.SetSoftware(duty);
            for (int t = 0; t < hold && abortReason is null && !cancel; t++)
            {
                Thread.Sleep(1000);
                var r = Sample($"degrau {duty}%", duty);
                if (r.ControlRead is not float read || Math.Abs(read - duty) > 2) conflicts++;
                abortReason = guard.Check(r.CpuTemp, r.Rpm, duty);
            }
            if (abortReason is not null || cancel) break;
        }
    }
    catch (Exception ex) { abortReason = "erro ao escrever: " + ex.Message; }
    finally { Restore(abortReason ?? (cancel ? "Ctrl+C" : "fim dos degraus")); }

    for (int t = 0; t < hold; t++) { Thread.Sleep(1000); Sample("restaurado", null); }
}
computer.Close();

// Resumo
var restoredRows = log.Where(r => r.Phase == "restaurado").ToList();
var stepSummary = steps.Select(d =>
{
    var rows = log.Where(r => r.Phase == $"degrau {d}%" && r.Rpm is not null).ToList();
    if (rows.Count == 0) return new StepResult(d, null, null);
    var final = Median(rows.Skip(rows.Count / 2).Select(r => (double)r.Rpm!.Value))!.Value;
    var settle = rows.FindIndex(r => Math.Abs(r.Rpm!.Value - final) <= final * 0.03);
    return new StepResult(d, Math.Round(final), settle < 0 ? null : settle + 1);
}).ToList();
var baseRpm = Median(baseline.Where(r => r.Rpm is not null).Select(r => (double)r.Rpm!.Value));
var afterRpm = restoredRows.Count > 0 ? Median(restoredRows.Skip(restoredRows.Count / 2).Where(r => r.Rpm is not null).Select(r => (double)r.Rpm!.Value)) : (double?)null;
// Linha de base em modo automático: o retorno é o bit automático de volta (leitura null).
// Linha de base em modo software (outro programa, ex.: GCC, controla): o retorno é esse programa voltar a
// escrever, ou seja, a leitura sair do último degrau comandado.
var lastCommand = steps.Count > 0 ? steps[^1] : 0;
var externalResumed = !baselineAuto && restoredRows.Any(r => r.ControlRead is float c && Math.Abs(c - lastCommand) > 2);
var modeBack = restoredRows.Count == 0 ? (bool?)null : baselineAuto ? restoredRows.TakeLast(3).All(r => r.ControlRead is null) : externalResumed;
var rpmBack = afterRpm is null || baseRpm is null ? (bool?)null : Math.Abs(afterRpm.Value - baseRpm.Value) <= Math.Max(150, baseRpm.Value * 0.15);
var responds = stepSummary.Count(x => x.Rpm is not null) >= 2 && stepSummary.Max(x => x.Rpm) - stepSummary.Min(x => x.Rpm) > 100;

string verdict = !execute ? "simulação (nada escrito)"
    : abortReason is not null ? "abortado: " + abortReason
    : cancel ? "interrompido pelo usuário"
    : conflicts > hold ? "conflito: outro programa reescreveu o canal durante o ensaio"
    : responds && modeBack == true && rpmBack == true ? "aprovado: RPM responde e o canal voltou ao modo original"
    : responds && externalResumed ? "aprovado com dono externo: RPM responde e o outro programa retomou o canal após a devolução"
    : !responds ? "reprovado: RPM não respondeu aos degraus"
    : "atenção: o retorno ao modo original não foi confirmado";

Console.WriteLine();
Console.WriteLine($"Linha de base: {baseRpm:0} RPM, modo {(baselineAuto ? "automático do chip" : "software (outro programa controla)")}");
foreach (var x in stepSummary) Console.WriteLine($"  {x.Duty,3} % → {x.Rpm?.ToString("0") ?? "—",6} RPM, estabiliza em {x.SettleSeconds?.ToString() ?? "—"} s");
if (execute) Console.WriteLine($"Após restaurar: {afterRpm:0} RPM, modo original {(modeBack == true ? "confirmado" : "NÃO confirmado")}, leituras divergentes do comando: {conflicts}");
Console.WriteLine($"Resultado: {verdict}");

var report = new
{
    GeneratedAt = DateTimeOffset.Now, Channel = channel, Steps = steps, HoldSeconds = hold, Executed = execute,
    OtherFanSoftware = others, BaselineRpm = baseRpm, BaselineAutomatic = baselineAuto, StepResults = stepSummary,
    RestoredRpm = afterRpm, ModeRestored = modeBack, RpmRestored = rpmBack, ReadbackConflicts = conflicts,
    AbortReason = abortReason, Verdict = verdict, Samples = log,
};
var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanLedControl", "reports");
Directory.CreateDirectory(dir);
var file = Path.Combine(dir, $"ensaio-{channel.Header.Split(' ')[0]}-{DateTime.Now:yyyyMMdd-HHmmss}.json");
File.WriteAllText(file, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
Console.WriteLine($"Relatório: {file}");
return verdict.StartsWith("aprovado") || !execute ? 0 : 1;

static IEnumerable<IHardware> Flatten(IEnumerable<IHardware> hardware)
{
    foreach (var hw in hardware)
    {
        yield return hw;
        foreach (var sub in Flatten(hw.SubHardware)) yield return sub;
    }
}

static double? Median(IEnumerable<double> values)
{
    var v = values.OrderBy(x => x).ToList();
    return v.Count == 0 ? null : v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
}

record Row(DateTime Time, string Phase, double? Commanded, float? ControlRead, float? Rpm, float? CpuTemp);
record StepResult(int Duty, double? Rpm, int? SettleSeconds);
