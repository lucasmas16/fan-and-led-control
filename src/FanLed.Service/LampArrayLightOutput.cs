using FanLed.Control;
using FanLed.Domain;
using FanLed.Lighting;
using FanLed.Storage;

namespace FanLed.Service;

/// <summary>
/// Saída de uma cor única por LampArray: a placa (RGB Fusion 2, 048D:5711, gabinete inteiro; ensaio aprovado em
/// 05/12/2026) ou o teclado Logitech (G915 X; ensaio aprovado em 31/12/2026). Abre o dispositivo sob demanda e o descarta em qualquer erro, para
/// reabrir depois de reconexão USB ou retomada. Um arquivo-marcador registra que o serviço está no controle,
/// para devolver as luzes ao dono ao iniciar caso a execução anterior tenha sido morta.
/// </summary>
public sealed class LampArrayLightOutput : ILightOutput, IDisposable
{
    private delegate LampArrayReader? Opener(out string message);

    private readonly string _name;
    private readonly string _marker;
    private readonly Opener _open;
    private LampArrayReader? _dev;
    private uint _lampCount;

    private LampArrayLightOutput(string name, string marker, Opener open) { _name = name; _marker = marker; _open = open; }

    public static LampArrayLightOutput Board() => new("LampArray da placa indisponível: ", "luzes-em-controle.flag",
        (out string m) => LampArrayReader.Open(Fusion2ReadOnlyClient.VendorId, Fusion2ReadOnlyClient.ProductId, out m));

    public static LampArrayLightOutput Keyboard() => new("", "teclado-em-controle.flag", LampArrayReader.OpenLogitechKeyboard);

    private string MarkerPath => Path.Combine(AppPaths.Root, _marker);

    /// <summary>A execução anterior terminou sem devolver as luzes.</summary>
    public bool HeldByPreviousRun => File.Exists(MarkerPath);

    private LampArrayReader Device()
    {
        if (_dev is not null) return _dev;
        var dev = _open(out var msg) ?? throw new InvalidOperationException(_name + msg);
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
        if (!HeldByPreviousRun) return null;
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
