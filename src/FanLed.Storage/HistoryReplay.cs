using FanLed.Domain;
using FanLed.Engine;

namespace FanLed.Storage;

/// <summary>
/// Converte séries gravadas em passos de 1 s para testar um perfil "no histórico" (plano, seção 12).
/// Cada passo usa a última amostra do papel até aquele segundo, desde que não seja mais antiga que
/// <paramref name="maxAge"/>; lacunas viram null (indisponível), nunca zero.
/// </summary>
public static class HistoryReplay
{
    public static List<SimulationStep> BuildSteps(IReadOnlyDictionary<ThermalRole, IReadOnlyList<HistoryPoint>> series,
        DateTimeOffset from, DateTimeOffset to, TimeSpan? maxAge = null)
    {
        var age = maxAge ?? TimeSpan.FromSeconds(5);
        var idx = series.Keys.ToDictionary(k => k, _ => 0);
        var steps = new List<SimulationStep>();
        for (var t = from; t <= to; t = t.AddSeconds(1))
        {
            var values = new Dictionary<ThermalRole, double?>();
            foreach (var (role, pts) in series)
            {
                var i = idx[role];
                while (i + 1 < pts.Count && pts[i + 1].Utc <= t) i++;
                idx[role] = i;
                values[role] = pts.Count > 0 && pts[i].Utc <= t && t - pts[i].Utc <= age ? pts[i].Value : null;
            }
            steps.Add(new SimulationStep(t - from, values));
        }
        return steps;
    }
}
