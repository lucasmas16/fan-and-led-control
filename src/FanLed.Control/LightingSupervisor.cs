using FanLed.Domain;
using FanLed.Engine;

namespace FanLed.Control;

/// <summary>Saída física das luzes (no serviço: LampArray da placa). Toda chamada pode lançar exceção.</summary>
public interface ILightOutput
{
    /// <summary>Tira a placa do modo autônomo (programa no controle).</summary>
    void TakeControl();
    /// <summary>Repete a saída do modo autônomo com o controle já assumido (a placa não informa em que modo está).</summary>
    void Reassert();
    void SetColor(Rgb color);
    /// <summary>Devolve as luzes ao efeito da própria placa (modo autônomo).</summary>
    void Release();
}

public enum LightState
{
    /// <summary>A placa mostra o próprio efeito; nada é escrito.</summary>
    Board,
    /// <summary>O serviço envia a cor térmica a cada ciclo.</summary>
    Controlled,
    /// <summary>Falha de escrita; nova tentativa depois de <see cref="LightingSupervisor.RetryDelay"/>.</summary>
    Faulted,
}

/// <summary>
/// Regras da iluminação real (fase 4). Independente do controle das ventoinhas: uma falha aqui nunca
/// interrompe o ciclo térmico. Efeitos animados (arco-íris/respiração) ficam com o efeito interno da placa
/// (plano, §10: não enviar quadros de animação). Toda saída devolve as luzes à placa.
/// </summary>
public sealed class LightingSupervisor(ILightOutput output, Action<string> log)
{
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>De quanto em quanto tempo o comando de assumir é repetido: limita quanto dura um arco-íris indevido.</summary>
    public static readonly TimeSpan ReassertInterval = TimeSpan.FromSeconds(30);
    /// <summary>Depois de uma troca de sessão, repete a cada ciclo por este tempo (o Windows pode mexer na placa depois do aviso).</summary>
    public static readonly TimeSpan SessionChangeWindow = TimeSpan.FromSeconds(10);

    private TimeSpan _retryAt;
    private TimeSpan _reassertAt;
    private TimeSpan _sessionUntil = TimeSpan.MinValue;

    public LightState State { get; private set; } = LightState.Board;
    public Rgb? LastColor { get; private set; }
    public string Message { get; private set; } = "luzes com a placa";

    /// <summary>
    /// O Windows trocou de sessão (área de trabalho remota, bloqueio, logon). Nessa hora ele pode devolver a placa ao
    /// modo autônomo sem que nenhuma escrita falhe.
    /// </summary>
    public void SessionChanged(TimeSpan now)
    {
        if (State == LightState.Controlled) _sessionUntil = now + SessionChangeWindow;
    }

    /// <summary>Um ciclo: decide se a luz fica com a placa ou recebe a cor do quadro.</summary>
    public void Step(TimeSpan now, bool enabled, LightingSettings? settings, LightingFrame? frame)
    {
        if (!enabled)
        {
            Release("controle de luz desligado");
            Message = "luzes com a placa (controle de luz desligado)";
            return;
        }
        if (settings?.Effect is LightingEffect.Rainbow or LightingEffect.Breathing)
        {
            Release("efeito animado usa o efeito da placa");
            Message = "efeito animado: usando o efeito salvo na placa";
            return;
        }
        if (settings is null || frame is null)
        {
            Release("sem perfil");
            Message = "luzes com a placa (sem perfil)";
            return;
        }
        if (State == LightState.Faulted && now < _retryAt) return;

        try
        {
            if (State != LightState.Controlled)
            {
                output.TakeControl();
                State = LightState.Controlled;
                _reassertAt = now + ReassertInterval;
                log("Luzes: serviço no controle (cor térmica)");
            }
            else if (now >= _reassertAt || now < _sessionUntil)
            {
                output.Reassert();
                _reassertAt = now + ReassertInterval;
            }
            output.SetColor(ThermalColorMapper.LedCorrect(frame.Color, settings.LedGamma));
            LastColor = frame.Color;
            Message = $"{LightingEffects.Name(frame.Color)} · {frame.Source}" + (frame.NoData ? " (sem dados)" : "");
        }
        catch (Exception ex)
        {
            log($"Luzes: falha ao escrever ({ex.Message}); devolvendo à placa e tentando de novo em {RetryDelay.TotalSeconds:0} s");
            try { output.Release(); } catch { }
            State = LightState.Faulted;
            LastColor = null;
            _retryAt = now + RetryDelay;
            Message = "falha nas luzes: " + ex.Message;
        }
    }

    /// <summary>Devolve as luzes à placa se o serviço estiver no controle (parada, suspensão, erro, pedido do app).</summary>
    public void Release(string reason)
    {
        if (State == LightState.Board) return;
        bool wasControlled = State == LightState.Controlled;
        State = LightState.Board;
        LastColor = null;
        Message = "luzes com a placa";
        if (!wasControlled) return;
        try
        {
            output.Release();
            log($"Luzes: devolvidas à placa ({reason})");
        }
        catch (Exception ex) { log($"Luzes: falha ao devolver à placa ({reason}): {ex.Message}"); }
    }
}
