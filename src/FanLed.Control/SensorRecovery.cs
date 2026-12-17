namespace FanLed.Control;

public enum SensorRecoveryAction { None, Reopen, Recovered }

/// <summary>
/// Recuperação de sensores no serviço: se a leitura necessária (CPU ou um grupo em fallback por falta de dados)
/// some, espera <see cref="Grace"/> e pede para reabrir os provedores de leitura; enquanto continuar faltando,
/// tenta de novo com espera crescente (<see cref="Backoff"/>). Incidente de 05/12/2026: depois de uma partida o
/// LHM ficou sem a CPU e só voltou ao reiniciar o serviço. O fallback de segurança continua valendo durante a espera.
/// </summary>
public sealed class SensorRecovery
{
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(300)];

    private TimeSpan? _missingSince;
    private TimeSpan _nextAttempt;

    /// <summary>Tentativas de reabertura desde que a leitura sumiu.</summary>
    public int Attempts { get; private set; }

    public SensorRecoveryAction Step(TimeSpan now, bool dataMissing)
    {
        if (!dataMissing)
        {
            var recovered = Attempts > 0;
            _missingSince = null;
            Attempts = 0;
            return recovered ? SensorRecoveryAction.Recovered : SensorRecoveryAction.None;
        }
        if (_missingSince is null)
        {
            _missingSince = now;
            _nextAttempt = now + Grace;
        }
        if (now < _nextAttempt) return SensorRecoveryAction.None;
        _nextAttempt = now + Backoff[Math.Min(Attempts, Backoff.Length - 1)];
        Attempts++;
        return SensorRecoveryAction.Reopen;
    }
}
