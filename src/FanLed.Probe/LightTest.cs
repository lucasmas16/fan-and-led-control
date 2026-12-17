using FanLed.Lighting;

/// <summary>
/// Ensaio supervisionado de cor pelo LampArray da placa (fase 4). ESCREVE nas luzes: guarda o AutonomousMode,
/// desliga o modo autônomo, mostra uma sequência de cores reenviando a cor a cada segundo e devolve o modo
/// original no fim, em erro ou em Ctrl+C. <c>--luz-devolver</c> só devolve o controle à placa.
/// </summary>
internal static class LightTest
{
    private static readonly (string name, byte r, byte g, byte b)[] Sequence =
        [("VERMELHO", 255, 0, 0), ("VERDE", 0, 255, 0), ("AZUL", 0, 0, 255)];

    public static int Run(int secondsPerColor, int startDelay, string logPath)
    {
        var log = new List<string>();
        void Log(string m)
        {
            var line = $"{DateTime.Now:HH:mm:ss} {m}";
            Console.WriteLine(line);
            log.Add(line);
        }

        using var dev = LampArrayReader.Open(Fusion2ReadOnlyClient.VendorId, Fusion2ReadOnlyClient.ProductId, out var msg);
        if (dev is null) { Console.WriteLine("LampArray não aberto: " + msg); return 1; }

        var attrs = dev.ReadAttributes();
        bool? read = TryReadAutonomous(dev);
        bool original = read ?? true; // padrão do protocolo: o LampArray inicia em modo autônomo
        Log($"LampArray: {attrs.LampCount} LED(s); modo autônomo original = " +
            (read is null ? "não legível na placa; assumido ligado (padrão do protocolo)" : read.Value ? "ligado" : "desligado"));

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        int code = 0;
        try
        {
            if (startDelay > 0) { Log($"começa em {startDelay} s"); cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(startDelay)); }
            cts.Token.ThrowIfCancellationRequested();
            dev.SetAutonomous(false);
            Log("modo autônomo DESLIGADO (programa no controle)");
            foreach (var (name, r, g, b) in Sequence)
            {
                Log($"{name} por {secondsPerColor} s");
                for (int s = 0; s < secondsPerColor && !cts.IsCancellationRequested; s++)
                {
                    dev.SetAllLamps(attrs.LampCount, r, g, b);
                    cts.Token.WaitHandle.WaitOne(1000);
                }
                cts.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) { Log("interrompido"); code = 2; }
        catch (Exception ex) { Log("ERRO: " + ex.Message); code = 1; }
        finally
        {
            try
            {
                dev.SetAutonomous(original);
                bool? now = TryReadAutonomous(dev);
                Log(now is null
                    ? $"devolvido: modo autônomo = {(original ? "ligado" : "desligado")} enviado (a placa não permite conferir por leitura)"
                    : $"devolvido: modo autônomo = {(now.Value ? "ligado" : "desligado")}");
                if (now is not null && now != original) code = 1;
            }
            catch (Exception ex) { Log("ERRO ao devolver: " + ex.Message + " — rode --luz-devolver"); code = 1; }
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllLines(logPath, log);
        }
        return code;
    }

    public static int Restore()
    {
        using var dev = LampArrayReader.Open(Fusion2ReadOnlyClient.VendorId, Fusion2ReadOnlyClient.ProductId, out var msg);
        if (dev is null) { Console.WriteLine("LampArray não aberto: " + msg); return 1; }
        dev.SetAutonomous(true);
        Console.WriteLine("modo autônomo = ligado enviado (placa no controle)");
        return 0;
    }

    private static bool? TryReadAutonomous(LampArrayReader dev)
    {
        try { return dev.ReadAutonomous(); }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}
