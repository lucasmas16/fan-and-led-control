using FanLed.Control;
using FanLed.Domain;
using FanLed.Lighting;
using FanLed.Storage;

namespace FanLed.Service;

/// <summary>
/// Saída das luzes pelo LampArray da placa (RGB Fusion 2, 048D:5711): uma cor para todo o gabinete
/// (ensaio aprovado em 05/12/2026). Abre o dispositivo sob demanda e o descarta em qualquer erro, para
/// reabrir depois de reconexão USB ou retomada. Um arquivo-marcador registra que o serviço está no controle,
/// para devolver as luzes à placa ao iniciar caso a execução anterior tenha sido morta.
/// </summary>
public sealed class LampArrayLightOutput : ILightOutput, IDisposable
{
    private LampArrayReader? _dev;
    private uint _lampCount;

    public static string MarkerPath => Path.Combine(AppPaths.Root, "luzes-em-controle.flag");

    private LampArrayReader Device()
    {
        if (_dev is not null) return _dev;
        var dev = LampArrayReader.Open(Fusion2ReadOnlyClient.VendorId, Fusion2ReadOnlyClient.ProductId, out var msg)
                  ?? throw new InvalidOperationException("LampArray da placa indisponível: " + msg);
        try { _lampCount = dev.ReadAttributes().LampCount; }
        catch { dev.Dispose(); throw; }
        return _dev = dev;
    }

    private void Run(Action<LampArrayReader> action)
    {
        try { action(Device()); }
        catch { Drop(); throw; }
    }

    public void TakeControl()
    {
        Run(d => d.SetAutonomous(false));
        try { File.WriteAllText(MarkerPath, DateTimeOffset.Now.ToString("O")); } catch { }
    }

    public void Reassert() => Run(d => d.SetAutonomous(false));

    public void SetColor(Rgb color) => Run(d => d.SetAllLamps(_lampCount, color.R, color.G, color.B));

    public void Release()
    {
        Run(d => d.SetAutonomous(true));
        try { File.Delete(MarkerPath); } catch { }
    }

    /// <summary>Se a execução anterior ficou com as luzes (marcador presente), devolve à placa.</summary>
    public string? RecoverFromPreviousRun()
    {
        if (!File.Exists(MarkerPath)) return null;
        try { Release(); return "Luzes: execução anterior terminou com o serviço no controle; devolvidas à placa"; }
        catch (Exception ex) { return "Luzes: não foi possível devolver as luzes da execução anterior: " + ex.Message; }
    }

    private void Drop()
    {
        try { _dev?.Dispose(); } catch { }
        _dev = null;
    }

    public void Dispose() => Drop();
}
