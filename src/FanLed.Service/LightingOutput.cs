using FanLed.Control;
using FanLed.Domain;
using FanLed.Hardware.Lhm;

namespace FanLed.Service;

/// <summary>
/// Cor térmica no LampArray da placa e, no mesmo ciclo, na RAM Kingston Fury e no teclado (se ligado).
/// RAM e teclado são outros controladores: se um falhar, o gabinete continua com a cor.
/// </summary>
public sealed class LightingOutput : ILightOutput, IDisposable
{
    private readonly LampArrayLightOutput _lamps = LampArrayLightOutput.Board();
    private readonly KeyboardWorker _keyboard;
    private readonly FuryRamController _ram = new();
    private readonly Action<string> _log;
    private bool _ramReady;
    private int _ramFailures;
    private DateTime _ramRetryAt = DateTime.MaxValue;

    public LightingOutput(Action<string> log)
    {
        _log = log;
        var keyboard = LampArrayLightOutput.Keyboard();
        _keyboard = new KeyboardWorker(keyboard, log, keyboard.HeldByPreviousRun);
    }

    public string KeyboardMessage => _keyboard.Message;

    public void ConfigureKeyboard(bool enabled, double brightness) => _keyboard.Configure(enabled, brightness);

    public string? RecoverFromPreviousRun()
    {
        var lamp = _lamps.RecoverFromPreviousRun();
        if (lamp is null) return null;
        try
        {
            if (_ram.Find())
            {
                _ram.Release();
                _log($"RAM: {_ram.Report}; efeito devolvido junto com a placa");
            }
        }
        catch (Exception ex) { _log("RAM: falha ao devolver o efeito: " + ex.Message); }
        return lamp;
    }

    public void TakeControl()
    {
        _lamps.TakeControl();
        _ramFailures = 0;
        TakeRam();
    }

    /// <summary>Placa e teclado: a RAM é outro controlador, que o Windows não devolve ao modo autônomo.</summary>
    public void Reassert()
    {
        _keyboard.Reassert();
        _lamps.Reassert();
    }

    private void TakeRam()
    {
        try
        {
            _ram.TakeControl();
            _ramReady = true;
            _log("RAM: serviço no controle (" + _ram.Report + ")");
        }
        catch (Exception ex)
        {
            ScheduleRamRetry();
            _log($"RAM: continua no efeito dela ({ex.Message}); nova tentativa às {_ramRetryAt:HH:mm:ss}");
        }
    }

    // 30 s, 2 min, 8 min e depois a cada 30 min: a RAM volta sozinha depois de uma falha passageira do barramento.
    private void ScheduleRamRetry()
    {
        _ramReady = false;
        _ramRetryAt = DateTime.Now.AddSeconds(Math.Min(1800, 30 * Math.Pow(4, Math.Min(_ramFailures++, 5))));
    }

    public void SetColor(Rgb color)
    {
        _lamps.SetColor(color);
        _keyboard.SetColor(color);
        if (!_ramReady && DateTime.Now >= _ramRetryAt) TakeRam();
        if (!_ramReady) return;
        try { _ram.SetColor(color.R, color.G, color.B); }
        catch (Exception ex)
        {
            ScheduleRamRetry();
            _log($"RAM: falha ao escrever a cor ({ex.Message}); o gabinete segue e a RAM tenta de novo às {_ramRetryAt:HH:mm:ss}");
            try { _ram.Release(); } catch { }
            _ram.Invalidate();
        }
    }

    public void Release()
    {
        _keyboard.Release();
        if (_ramReady || _ram.Holding)
        {
            try { _ram.Release(); _log("RAM: efeito anterior restaurado"); }
            catch (Exception ex) { _log("RAM: falha ao restaurar (" + ex.Message + ")"); }
        }
        _ramReady = false;
        _ramRetryAt = DateTime.MaxValue;
        _lamps.Release();
    }

    public void Dispose()
    {
        _keyboard.Dispose();
        _lamps.Dispose();
    }
}
