namespace FanLed.Domain;

/// <summary>Ponto da curva: temperatura em °C → demanda de ventilação em %.</summary>
public readonly record struct CurvePoint(double Temperature, double Demand);

public sealed class ValidationResult
{
    public List<string> Errors { get; } = [];
    public List<string> Warnings { get; } = [];
    public bool IsValid => Errors.Count == 0;

    public void Merge(ValidationResult other, string prefix = "")
    {
        Errors.AddRange(other.Errors.Select(e => prefix + e));
        Warnings.AddRange(other.Warnings.Select(w => prefix + w));
    }

    public override string ToString() =>
        string.Join(Environment.NewLine, Errors.Select(e => "ERRO: " + e).Concat(Warnings.Select(w => "AVISO: " + w)));
}

/// <summary>
/// Curva temperatura → demanda com interpolação linear (plano, seção 8).
/// Abaixo do primeiro ponto usa a primeira demanda; acima do último usa a última.
/// </summary>
public sealed class FanCurve
{
    private readonly CurvePoint[] _points;

    public FanCurve(IEnumerable<CurvePoint> points, bool requireMonotonic = true)
    {
        _points = points.ToArray();
        var validation = Validate(_points, requireMonotonic);
        if (!validation.IsValid)
            throw new ArgumentException("Curva inválida: " + string.Join("; ", validation.Errors), nameof(points));
    }

    public IReadOnlyList<CurvePoint> Points => _points;

    public static ValidationResult Validate(IReadOnlyList<CurvePoint> points, bool requireMonotonic = true)
    {
        var result = new ValidationResult();
        if (points.Count == 0)
        {
            result.Errors.Add("a curva não tem pontos");
            return result;
        }

        for (int i = 0; i < points.Count; i++)
        {
            var p = points[i];
            if (!double.IsFinite(p.Temperature) || !double.IsFinite(p.Demand))
            {
                result.Errors.Add($"ponto {i + 1} contém NaN ou infinito");
                continue;
            }
            if (p.Demand is < 0 or > 100)
                result.Errors.Add($"ponto {i + 1}: demanda {p.Demand}% fora de 0–100%");
            if (i > 0 && double.IsFinite(points[i - 1].Temperature))
            {
                if (p.Temperature <= points[i - 1].Temperature)
                    result.Errors.Add($"ponto {i + 1}: temperaturas devem ser estritamente crescentes");
                if (p.Demand < points[i - 1].Demand)
                {
                    var msg = $"ponto {i + 1}: demanda diminui com a temperatura";
                    if (requireMonotonic) result.Errors.Add(msg); else result.Warnings.Add(msg);
                }
            }
        }

        if (points.Count == 1)
            result.Warnings.Add("curva com um único ponto equivale a demanda fixa");

        return result;
    }

    public double Evaluate(double temperature)
    {
        if (!double.IsFinite(temperature))
            throw new ArgumentOutOfRangeException(nameof(temperature), "temperatura não finita");

        var first = _points[0];
        if (temperature <= first.Temperature) return first.Demand;
        var last = _points[^1];
        if (temperature >= last.Temperature) return last.Demand;

        for (int i = 1; i < _points.Length; i++)
        {
            var b = _points[i];
            if (temperature <= b.Temperature)
            {
                var a = _points[i - 1];
                var t = (temperature - a.Temperature) / (b.Temperature - a.Temperature);
                return a.Demand + t * (b.Demand - a.Demand);
            }
        }
        return last.Demand;
    }
}
