using FanLed.Service;
using FanLed.Storage;

// Serviço de controle (fase 3). Aplica as curvas do perfil ativo somente nos canais aprovados no ensaio
// supervisionado e somente com control.json ligado. Toda saída devolve os canais ao firmware.
//
// Uso:
//   FanLedControlService --dados <pasta>                 (modo serviço; o instalador passa a pasta de dados do usuário)
//   FanLedControlService --console [--segundos N] [--dados <pasta>]   (execução supervisionada no terminal; Ctrl+C devolve tudo)
Console.OutputEncoding = System.Text.Encoding.UTF8;

bool console = false;
int? seconds = null;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--console": console = true; break;
        case "--segundos" when i + 1 < args.Length: seconds = int.Parse(args[++i]); break;
        case "--dados" when i + 1 < args.Length: AppPaths.Root = args[++i]; break;
    }
}

var log = new ServiceLog(echo: console);
ControlLoop? current = null;
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    log.Write("Exceção não tratada: " + e.ExceptionObject);
    try { current?.ReleaseAll("exceção não tratada"); } catch { }
};

int RunLoop(ManualResetEventSlim stop, Action<Action<string>> registerPower, Action<Action<string>> registerSession)
{
    log.Write($"Serviço iniciado ({(console ? "console" : "Windows")}, dados em {AppPaths.Root})");
    using var loop = new ControlLoop(log);
    current = loop;
    registerPower(evt => { if (evt == "suspend") loop.Suspend(); else loop.Resume(); });
    registerSession(loop.SessionChanged);
    using var pipe = new PipeServer(loop, log);
    pipe.Start();
    var deadline = seconds is int s ? DateTime.UtcNow.AddSeconds(s) : DateTime.MaxValue;
    var next = DateTime.UtcNow;
    while (!stop.IsSet && DateTime.UtcNow < deadline)
    {
        loop.Tick();
        if (console) PrintStatus(loop);
        next = next.AddSeconds(1);
        var wait = next - DateTime.UtcNow;
        if (wait < TimeSpan.Zero) { next = DateTime.UtcNow; wait = TimeSpan.Zero; }
        stop.Wait(wait);
    }
    current = null;
    return 0; // Dispose do loop devolve os canais
}

if (console)
{
    var stop = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
    return RunLoop(stop, _ => { }, _ => { });
}

if (!WindowsServiceHost.Run(RunLoop, ex => log.Write("Serviço interrompido por erro: " + ex)))
{
    Console.WriteLine("Este executável roda como serviço Windows (instale com scripts\\servico.ps1) ou com --console.");
    return 2;
}
return 0;

static void PrintStatus(ControlLoop loop)
{
    var s = loop.Status();
    var parts = s.Channels.Where(c => c.State != FanLed.Control.ChannelState.Firmware || c.Commanded is not null)
        .Select(c => $"{c.Header.Split(' ')[0]} {c.State switch { FanLed.Control.ChannelState.Controlled => $"{c.Commanded:0}%", FanLed.Control.ChannelState.Faulted => "FALHA", _ => "fw" }} {c.Rpm:0}rpm");
    Console.WriteLine($"{DateTime.Now:HH:mm:ss} CPU {s.CpuTempC:0.0} °C · {s.Message} · {string.Join(" | ", parts)}");
}
