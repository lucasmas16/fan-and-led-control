namespace FanLed.Engine;

/// <summary>Filtro exponencial: α = 1 − exp(−Δt/τ).</summary>
public sealed class ExponentialFilter
{
    private double? _value;
    private TimeSpan _last;

    public double? Value => _value;

    public double Update(double input, TimeSpan now, double tauSeconds)
    {
        if (_value is null || tauSeconds <= 0)
        {
            _value = input;
            _last = now;
            return input;
        }
        var dt = Math.Max(0, (now - _last).TotalSeconds);
        _last = now;
        var alpha = 1 - Math.Exp(-dt / tauSeconds);
        _value += alpha * (input - _value.Value);
        return _value.Value;
    }

    public void Reset() => _value = null;
}

/// <summary>
/// Histerese direcional: subidas são aceitas imediatamente; reduções só acompanham
/// quando a temperatura cai abaixo da referência menos a banda.
/// </summary>
public sealed class DirectionalHysteresis
{
    private double? _effective;
    public double? Value => _effective;

    public double Update(double input, double band)
    {
        if (_effective is null || input >= _effective || band <= 0)
            _effective = input;
        else if (input <= _effective - band)
            _effective = input + band;
        return _effective.Value;
    }

    public void Reset() => _effective = null;
}

/// <summary>
/// Limite de variação assimétrico com espera para reduzir.
/// Ex.: subida 20 p.p./s, descida 2 p.p./s após 20 s abaixo do valor atual.
/// </summary>
public sealed class RateLimiter
{
    private double? _current;
    private TimeSpan _lastStep;
    private TimeSpan _lastAtOrAbove;

    public double? Current => _current;

    /// <summary>Retorna true em <paramref name="holding"/> quando a redução está aguardando a espera.</summary>
    public double Step(double target, TimeSpan now, double risePerSecond, double fallPerSecond, double holdSeconds, out bool holding)
    {
        holding = false;
        if (_current is null)
        {
            _current = target;
            _lastStep = now;
            _lastAtOrAbove = now;
            return target;
        }

        var dt = Math.Max(0, (now - _lastStep).TotalSeconds);
        _lastStep = now;
        var current = _current.Value;

        if (target >= current - 1e-9)
        {
            _lastAtOrAbove = now;
            current = Math.Min(target, current + risePerSecond * dt);
        }
        else if ((now - _lastAtOrAbove).TotalSeconds >= holdSeconds)
        {
            current = Math.Max(target, current - fallPerSecond * dt);
        }
        else
        {
            holding = true;
        }

        _current = current;
        return current;
    }

    /// <summary>Força o valor (override crítico); a próxima redução volta a respeitar a espera.</summary>
    public void Force(double value, TimeSpan now)
    {
        _current = value;
        _lastStep = now;
        _lastAtOrAbove = now;
    }

    public void Reset() => _current = null;
}
