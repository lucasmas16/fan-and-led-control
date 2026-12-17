using FanLed.Domain;

namespace FanLed.Engine;

/// <summary>Um passo de replay: instante relativo e temperaturas por papel (null = indisponível).</summary>
public sealed record SimulationStep(TimeSpan At, IReadOnlyDictionary<ThermalRole, double?> Values);

/// <summary>
/// Executa um perfil sobre uma sequência gravada ou sintética, sem hardware (plano, M2: laboratório de curvas).
/// </summary>
public static class SimulationRunner
{
    public static IReadOnlyList<EngineResult> Run(Profile profile, IEnumerable<SimulationStep> steps)
    {
        var engine = new ThermalEngine(profile);
        return steps.Select(s => engine.Evaluate(ThermalSnapshot.FromValues(s.At, s.Values))).ToList();
    }

    /// <summary>Gera passos de 1 s com temperatura constante, útil para estados estacionários.</summary>
    public static IEnumerable<SimulationStep> Steady(IReadOnlyDictionary<ThermalRole, double?> values, int seconds, TimeSpan? start = null)
    {
        var t0 = start ?? TimeSpan.Zero;
        for (int i = 0; i <= seconds; i++)
            yield return new SimulationStep(t0 + TimeSpan.FromSeconds(i), values);
    }
}
