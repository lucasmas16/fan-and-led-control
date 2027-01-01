using FanLed.Domain;
using FanLed.Engine;

namespace FanLed.Control;

/// <summary>
/// Regras da luz do teclado, sem hardware nem thread: recebe a cor desejada (null = luz com o G HUB) e decide o que
/// escrever. Só reenvia quando a cor muda ou a cada <see cref="RefreshInterval"/>, para poupar o rádio e a bateria.
/// </summary>
public sealed class KeyboardSync(ILightOutput output, Action<string> log, bool heldBefore = false)
{
    /// <summary>Teclado dormindo, desligado ou sem resposta: intervalo entre tentativas.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(10);
    public const int MaxReleaseAttempts = 10;
    public const string IdleMessage = "com o efeito do G HUB";

    private bool _active;
    private Rgb? _sent;
    private TimeSpan _retryAt = TimeSpan.MinValue, _releaseAt = TimeSpan.MinValue, _refreshAt;
    private int _releaseAttempts;
    private volatile string _message = IdleMessage;
    private string? _lastFailure;

    /// <summary>A luz pode estar conosco: falta devolver (inclusive a de uma execução anterior que foi morta).</summary>
    public bool Holding { get; private set; } = heldBefore;
    public string Message => _message;

    public void Step(TimeSpan now, Rgb? wanted, bool reassert)
    {
        if (wanted is not { } color) { Release(now); return; }
        _releaseAt = TimeSpan.MinValue;
        _releaseAttempts = 0;
        if (now < _retryAt) return;
        try
        {
            if (!_active)
            {
                output.TakeControl();
                _active = Holding = true;
                _sent = null;
            }
            else if (reassert)
            {
                output.Reassert();
                _sent = null;
            }
            if (_sent != color || now >= _refreshAt)
            {
                output.SetColor(color);
                if (_message != "com a cor do gabinete") log("Teclado: recebendo a cor do gabinete");
                _sent = color;
                _refreshAt = now + RefreshInterval;
            }
            _message = "com a cor do gabinete";
            _lastFailure = null;
        }
        catch (Exception ex)
        {
            _active = false;
            _retryAt = now + RetryDelay;
            _message = $"sem resposta, nova tentativa a cada {RetryDelay.TotalSeconds:0} s ({ex.Message})";
            // Um teclado desligado falha a cada tentativa: o log só recebe a primeira de cada tipo.
            if (_lastFailure != ex.Message) log($"Teclado: {ex.Message}; o gabinete segue e o teclado tenta de novo a cada {RetryDelay.TotalSeconds:0} s");
            _lastFailure = ex.Message;
        }
    }

    private void Release(TimeSpan now)
    {
        _active = false;
        _sent = null;
        _retryAt = TimeSpan.MinValue;
        _lastFailure = null;
        _message = IdleMessage;
        if (!Holding || now < _releaseAt) return;
        try
        {
            output.Release();
            Holding = false;
            log("Teclado: luz devolvida ao G HUB");
        }
        catch (Exception ex)
        {
            _releaseAt = now + RetryDelay;
            if (++_releaseAttempts == 1) log($"Teclado: falha ao devolver a luz ({ex.Message}); tentando de novo");
            if (_releaseAttempts >= MaxReleaseAttempts) Holding = false;
        }
    }
}

/// <summary>
/// Executa o <see cref="KeyboardSync"/> em thread própria. Uma chamada ao teclado pode levar 5 s para falhar, e o ciclo
/// térmico (1 s) não pode esperar: aqui os métodos públicos só guardam o pedido e voltam na hora.
/// </summary>
public sealed class KeyboardWorker : IDisposable
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly ILightOutput _output;
    private readonly Action<string> _log;
    private readonly KeyboardSync _sync;
    private Thread? _thread;
    private bool _enabled, _reassert, _stop;
    private double _brightness = 1;
    private Rgb? _color;

    public KeyboardWorker(ILightOutput output, Action<string> log, bool heldBefore = false)
    {
        _output = output;
        _log = log;
        _sync = new KeyboardSync(output, log, heldBefore);
    }

    public string Message => _sync.Message;

    public void Configure(bool enabled, double brightness)
    {
        lock (_gate)
        {
            _enabled = enabled;
            _brightness = double.IsFinite(brightness) ? Math.Clamp(brightness, 0, 1) : 1;
            Signal();
        }
    }

    public void SetColor(Rgb color) { lock (_gate) { _color = color; Signal(); } }
    public void Reassert() { lock (_gate) { _reassert = true; Signal(); } }
    public void Release() { lock (_gate) { _color = null; Signal(); } }

    public static Rgb Scale(Rgb c, double brightness) =>
        new((byte)Math.Round(c.R * brightness), (byte)Math.Round(c.G * brightness), (byte)Math.Round(c.B * brightness));

    // A thread só existe se houver o que fazer: teclado ligado na configuração ou luz a devolver.
    private void Signal()
    {
        if (_enabled || _sync.Holding)
        {
            _stop = false;
            if (_thread is null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "Teclado" };
                _thread.Start();
            }
        }
        _wake.Set();
    }

    private void Run()
    {
        while (true)
        {
            bool stop, reassert;
            Rgb? wanted;
            lock (_gate)
            {
                stop = _stop;
                wanted = !stop && _enabled && _color is { } c ? Scale(c, _brightness) : null;
                reassert = _reassert;
                _reassert = false;
            }
            try { _sync.Step(SystemClock.Instance.Monotonic, wanted, reassert); }
            catch (Exception ex) { _log("Teclado: erro inesperado: " + ex.Message); }
            if (stop)
            {
                try { (_output as IDisposable)?.Dispose(); } catch { }
                lock (_gate)
                {
                    if (_stop) { _thread = null; return; } // religado enquanto devolvia: continua
                }
            }
            _wake.WaitOne(TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>Devolve a luz e encerra a thread, esperando pouco: um teclado travado não segura a parada do serviço.</summary>
    public void Dispose()
    {
        Thread? thread;
        lock (_gate)
        {
            _color = null;
            _stop = true;
            thread = _thread;
            _wake.Set();
        }
        if (thread is not null && !thread.Join(StopTimeout)) _log("Teclado: não respondeu a tempo ao encerrar");
    }
}
