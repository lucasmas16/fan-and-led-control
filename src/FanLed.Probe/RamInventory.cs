using FanLed.Hardware.Lhm;

/// <summary>
/// Identifica a RAM Kingston Fury no SMBus. Abre e fecha a transação de leitura; não muda a cor.
/// </summary>
internal static class RamInventory
{
    public static int Run()
    {
        Console.WriteLine($"Fan & LED Control · RAM Fury (leitura da assinatura) · {DateTimeOffset.Now:dd/MM/yyyy HH:mm:ss}");
        Console.WriteLine($"Elevado: {(LhmSensorProvider.IsElevated() ? "sim" : "NÃO — o SMBus da RAM exige administrador")}");
        if (!LhmSensorProvider.IsElevated()) return 1;

        using var bus = FuryRamController.OpenMemoryBus();
        var ram = new FuryRamController();
        var buses = ram.ListBuses();
        Console.WriteLine(buses.Count == 0 ? "Nenhum barramento SMBus." : "Barramentos:");
        foreach (var line in buses) Console.WriteLine("   " + line);

        bool found = ram.Find();
        Console.WriteLine();
        Console.WriteLine(found ? "Encontrada: " + ram.Report : "Não encontrada: " + ram.Report);
        if (found)
            Console.WriteLine("Endereços: " + string.Join(", ", ram.Addresses.Select(a => $"0x{a:X2}")));
        return found ? 0 : 2;
    }

    /// <summary>ESCREVE na RAM: guarda o efeito, mostra vermelho/verde/azul e devolve o efeito no fim.</summary>
    public static int Test(int secondsPerColor, int startDelay)
    {
        var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanLedControl", "logs", "ensaio-ram.log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        var log = new List<string>();
        void Log(string m)
        {
            var line = $"{DateTime.Now:HH:mm:ss} {m}";
            Console.WriteLine(line);
            log.Add(line);
        }

        Console.WriteLine($"Fan & LED Control · ensaio da RAM · {DateTimeOffset.Now:dd/MM/yyyy HH:mm:ss}");
        if (!LhmSensorProvider.IsElevated())
        {
            Console.WriteLine("Precisa de administrador.");
            return 1;
        }

        var ram = new FuryRamController();
        IDisposable? bus = null;
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        try
        {
            bus = FuryRamController.OpenMemoryBus();
            foreach (var line in ram.ListBuses()) Log("barramento " + line);
            if (!ram.Find())
            {
                Log("RAM não encontrada: " + ram.Report);
                return 2;
            }
            Log(ram.Report);
            Log("antes: " + ram.ReadReport());
            if (startDelay > 0)
            {
                Log($"cores em {startDelay} s — os dois pentes devem sair do amarelo juntos");
                cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(startDelay));
            }
            cts.Token.ThrowIfCancellationRequested();
            var first = true;
            foreach (var (name, r, g, b) in new (string, byte, byte, byte)[] { ("VERMELHO", 255, 0, 0), ("VERDE", 0, 255, 0), ("AZUL", 0, 0, 255) })
            {
                Log($"{name} por {secondsPerColor} s");
                var until = DateTime.UtcNow.AddSeconds(secondsPerColor);
                while (DateTime.UtcNow < until)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    ram.SetColor(r, g, b, resend: true);
                    if (first)
                    {
                        Log("depois do vermelho: " + ram.ReadReport());
                        first = false;
                    }
                    cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
                }
            }
            return 0;
        }
        catch (OperationCanceledException)
        {
            Log("interrompido");
            return 3;
        }
        catch (Exception ex)
        {
            Log("falha: " + ex.Message);
            return 1;
        }
        finally
        {
            try { ram.ShowRainbow(); Log("arco-íris reaplicado nos dois pentes"); }
            catch (Exception ex) { Log("falha ao devolver: " + ex.Message); }
            try { bus?.Dispose(); } catch { }
            File.WriteAllLines(logPath, log);
        }
    }
}
