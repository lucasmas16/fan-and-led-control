using FanLed.Domain;

namespace FanLed.Engine;

public enum CurveStatus { Ok, Excluded, MissingCritical }

public sealed record CurveEvaluation(
    string CurveId,
    string Name,
    ThermalRole? InputRole,
    double? RawInput,
    double? EffectiveInput,
    double? Demand,
    CurveStatus Status,
    bool CriticalTriggered,
    string? Reason);

/// <summary>Decisão de um grupo em um ciclo (plano, seção 15: ControlDecision).</summary>
public sealed record ControlDecision(
    string GroupId,
    string GroupName,
    GroupMode Mode,
    IReadOnlyDictionary<string, double?> Demands,
    string? DominantCurveId,
    string? DominantName,
    double? Aggregated,
    double? Desired,
    double? Output,
    bool FallbackActive,
    bool CriticalOverride,
    IReadOnlyList<string> ActiveLimits)
{
    public string Explain()
    {
        if (Mode == GroupMode.MonitorOnly) return $"{GroupName}: controlado pelo firmware (somente monitoramento).";
        var parts = new List<string>();
        if (DominantName is not null && Aggregated is double a) parts.Add($"{DominantName} pede {a:0.#}%");
        parts.AddRange(ActiveLimits);
        return $"{GroupName}: {Output:0.#}% — " + string.Join("; ", parts);
    }
}

public sealed record EngineResult(
    TimeSpan Monotonic,
    DateTimeOffset Utc,
    int ProfileVersion,
    IReadOnlyList<CurveEvaluation> Curves,
    IReadOnlyList<ControlDecision> Groups)
{
    public ControlDecision? Group(string id) => Groups.FirstOrDefault(g => g.GroupId == id);
    public CurveEvaluation? Curve(string id) => Curves.FirstOrDefault(c => c.CurveId == id);
}

/// <summary>
/// Motor determinístico de curvas: sensor → filtro → histerese → curva → demanda;
/// grupo: máximo das demandas → piso → fallback/override crítico → rampa.
/// Não escreve em hardware. Executado a 1 Hz pelo host.
/// </summary>
public sealed class ThermalEngine
{
    private sealed class CurveState
    {
        public required CurveDefinition Definition;
        public required FanCurve Curve;
        public readonly ExponentialFilter Filter = new();
        public readonly DirectionalHysteresis Hysteresis = new();
    }

    private readonly Dictionary<string, CurveState> _curves = [];
    private readonly Dictionary<string, RateLimiter> _limiters = [];

    public ThermalEngine(Profile profile)
    {
        var validation = ProfileValidator.Validate(profile);
        if (!validation.IsValid)
            throw new ArgumentException("Perfil inválido:" + Environment.NewLine + validation, nameof(profile));

        Profile = profile;
        foreach (var c in profile.Curves)
            _curves[c.Id] = new CurveState { Definition = c, Curve = new FanCurve(c.Points) };
        foreach (var g in profile.Groups)
            _limiters[g.Id] = new RateLimiter();
    }

    public Profile Profile { get; }

    public EngineResult Evaluate(ThermalSnapshot snapshot)
    {
        var now = snapshot.Monotonic;
        var evaluations = new Dictionary<string, CurveEvaluation>();
        foreach (var (id, state) in _curves)
            evaluations[id] = EvaluateCurve(state, snapshot, now);

        var decisions = Profile.Groups.Select(g => EvaluateGroup(g, evaluations, now)).ToList();
        return new EngineResult(now, snapshot.Utc, Profile.Version, evaluations.Values.ToList(), decisions);
    }

    private CurveEvaluation EvaluateCurve(CurveState state, ThermalSnapshot snapshot, TimeSpan now)
    {
        var def = state.Definition;
        var allowUnverified = Profile.AllowUnverifiedInputs;

        // Entradas homogêneas são combinadas pelo máximo (ex.: RAM 1 e RAM 2).
        RoleReading? hottest = null;
        var missing = new List<string>();
        foreach (var role in def.Inputs)
        {
            var reading = snapshot.Get(role);
            if (!reading.IsUsable(allowUnverified))
            {
                missing.Add($"{ThermalRoles.DisplayName(role)}: {reading.Reason ?? reading.Quality.ToString()}");
                continue;
            }
            if (hottest is null || reading.Value > hottest.Value) hottest = reading;
        }

        if (hottest is null)
        {
            state.Filter.Reset();
            state.Hysteresis.Reset();
            var status = def.InputsCritical ? CurveStatus.MissingCritical : CurveStatus.Excluded;
            return new CurveEvaluation(def.Id, def.Name, null, null, null, null, status, false, string.Join("; ", missing));
        }

        var raw = hottest.Value!.Value;
        var filtered = state.Filter.Update(raw, now, def.SmoothingSeconds);
        var effective = state.Hysteresis.Update(filtered, def.HysteresisCelsius);
        var demand = state.Curve.Evaluate(effective);

        // Condição crítica usa a leitura bruta válida: nunca descartar um pico alto só por ser rápido.
        var critical = def.CriticalCelsius is double limit && raw >= limit;
        var reason = missing.Count > 0 ? "parcial: " + string.Join("; ", missing) : null;
        return new CurveEvaluation(def.Id, def.Name, hottest.Role, raw, effective, demand, CurveStatus.Ok, critical, reason);
    }

    private ControlDecision EvaluateGroup(GroupPolicy group, IReadOnlyDictionary<string, CurveEvaluation> curves, TimeSpan now)
    {
        var demands = new Dictionary<string, double?>();
        var limits = new List<string>();

        if (group.Mode == GroupMode.MonitorOnly)
            return new ControlDecision(group.Id, group.Name, group.Mode, demands, null, null, null, null, null, false, false, limits);

        bool criticalMissing = false, criticalTemp = false;
        string? dominant = null;
        double? best = null;
        double weightedSum = 0, weightTotal = 0;

        foreach (var id in group.CurveIds)
        {
            var ev = curves[id];
            demands[id] = ev.Demand;
            if (ev.Status == CurveStatus.MissingCritical)
            {
                criticalMissing = true;
                limits.Add($"sensor crítico indisponível em '{ev.Name}' → fallback {group.FallbackDemand:0}%");
            }
            if (ev.CriticalTriggered)
            {
                criticalTemp = true;
                limits.Add($"temperatura crítica em '{ev.Name}' ({ev.RawInput:0.#} °C) → {group.FallbackDemand:0}% imediato");
            }
            if (ev.Demand is double d)
            {
                if (best is null || d > best) { best = d; dominant = id; }
                var w = group.Aggregation == AggregationMode.WeightedAverage ? group.Weights.GetValueOrDefault(id, 1) : 1;
                weightedSum += w * d;
                weightTotal += w;
            }
        }

        double? aggregated = group.Aggregation switch
        {
            _ when best is null => null,
            AggregationMode.WeightedAverage => weightedSum / weightTotal,
            _ => best,
        };

        double desired = aggregated ?? group.FallbackDemand;
        if (aggregated is null && !criticalMissing)
            limits.Add($"sem demandas válidas → fallback {group.FallbackDemand:0}%");
        if (desired < group.MinDemand)
        {
            desired = group.MinDemand;
            limits.Add($"piso do grupo {group.MinDemand:0}%");
        }
        if (criticalMissing) desired = Math.Max(desired, group.FallbackDemand);

        var limiter = _limiters[group.Id];
        double output;
        if (criticalTemp)
        {
            output = group.FallbackDemand;
            limiter.Force(output, now);
        }
        else
        {
            output = limiter.Step(desired, now, group.RiseRatePerSecond, group.FallRatePerSecond, group.FallHoldSeconds, out var holding);
            if (holding) limits.Add($"aguardando {group.FallHoldSeconds:0} s para reduzir");
            else if (output < desired - 0.05) limits.Add($"rampa de subida {group.RiseRatePerSecond:0} p.p./s");
            else if (output > desired + 0.05) limits.Add($"rampa de descida {group.FallRatePerSecond:0.#} p.p./s");
        }

        var dominantName = dominant is null ? null : curves[dominant].Name;
        return new ControlDecision(group.Id, group.Name, group.Mode, demands, dominant, dominantName,
            aggregated, desired, output, criticalMissing || aggregated is null, criticalTemp, limits);
    }
}
