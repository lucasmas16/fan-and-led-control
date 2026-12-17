using System.Globalization;

namespace FanLed.Domain;

/// <summary>
/// Comparação legível entre duas versões/perfis (plano, seção 12: "comparar" e "comparação entre versões").
/// Lista apenas o que muda o comportamento: pontos, filtros, grupos, limites e iluminação.
/// </summary>
public static class ProfileDiff
{
    public static List<string> Compare(Profile a, Profile b)
    {
        var d = new List<string>();
        if (a.Name != b.Name) d.Add($"Nome: '{a.Name}' → '{b.Name}'");
        if (a.AllowUnverifiedInputs != b.AllowUnverifiedInputs)
            d.Add($"Aceitar vínculos não confirmados: {YesNo(a.AllowUnverifiedInputs)} → {YesNo(b.AllowUnverifiedInputs)}");

        foreach (var ca in a.Curves)
        {
            var cb = b.FindCurve(ca.Id);
            if (cb is null) { d.Add($"Curva removida: {ca.Name}"); continue; }
            var p = $"Curva {ca.Name}: ";
            if (!ca.Points.SequenceEqual(cb.Points)) d.Add(p + $"pontos {Points(ca.Points)} → {Points(cb.Points)}");
            if (!ca.Inputs.SequenceEqual(cb.Inputs))
                d.Add(p + $"entradas {string.Join("+", ca.Inputs.Select(ThermalRoles.DisplayName))} → {string.Join("+", cb.Inputs.Select(ThermalRoles.DisplayName))}");
            Num(d, p + "filtro τ", ca.SmoothingSeconds, cb.SmoothingSeconds, "s");
            Num(d, p + "histerese", ca.HysteresisCelsius, cb.HysteresisCelsius, "°C");
            if (ca.CriticalCelsius != cb.CriticalCelsius) d.Add(p + $"crítico {Opt(ca.CriticalCelsius)} → {Opt(cb.CriticalCelsius)}");
            if (ca.InputsCritical != cb.InputsCritical) d.Add(p + $"sensor crítico {YesNo(ca.InputsCritical)} → {YesNo(cb.InputsCritical)}");
        }
        foreach (var cb in b.Curves.Where(c => a.FindCurve(c.Id) is null)) d.Add($"Curva adicionada: {cb.Name} {Points(cb.Points)}");

        foreach (var ga in a.Groups)
        {
            var gb = b.FindGroup(ga.Id);
            if (gb is null) { d.Add($"Grupo removido: {ga.Name}"); continue; }
            var p = $"Grupo {ga.Name}: ";
            if (ga.Mode != gb.Mode) d.Add(p + $"modo {ga.Mode} → {gb.Mode}");
            if (!ga.CurveIds.OrderBy(x => x).SequenceEqual(gb.CurveIds.OrderBy(x => x)))
                d.Add(p + $"curvas {string.Join(", ", ga.CurveIds)} → {string.Join(", ", gb.CurveIds)}");
            if (ga.Aggregation != gb.Aggregation) d.Add(p + $"combinação {ga.Aggregation} → {gb.Aggregation}");
            Num(d, p + "piso", ga.MinDemand, gb.MinDemand, "%");
            Num(d, p + "subida", ga.RiseRatePerSecond, gb.RiseRatePerSecond, "p.p./s");
            Num(d, p + "descida", ga.FallRatePerSecond, gb.FallRatePerSecond, "p.p./s");
            Num(d, p + "espera", ga.FallHoldSeconds, gb.FallHoldSeconds, "s");
            Num(d, p + "fallback", ga.FallbackDemand, gb.FallbackDemand, "%");
        }
        foreach (var gb in b.Groups.Where(g => a.FindGroup(g.Id) is null)) d.Add($"Grupo adicionado: {gb.Name}");

        var la = a.Lighting; var lb = b.Lighting;
        if (la.Effect != lb.Effect) d.Add($"Iluminação: efeito {la.Effect} → {lb.Effect}");
        if (la.Mode != lb.Mode) d.Add($"Iluminação: modo {la.Mode} → {lb.Mode}");
        if (la.SourceGroupId != lb.SourceGroupId) d.Add($"Iluminação: grupo de origem {la.SourceGroupId} → {lb.SourceGroupId}");
        if (la.SourceRole != lb.SourceRole) d.Add($"Iluminação: componente {ThermalRoles.DisplayName(la.SourceRole)} → {ThermalRoles.DisplayName(lb.SourceRole)}");
        Num(d, "Iluminação: brilho", la.Brightness * 100, lb.Brightness * 100, "%");
        Num(d, "Iluminação: transição", la.TransitionSeconds, lb.TransitionSeconds, "s");
        if (la.StaticColorHex != lb.StaticColorHex) d.Add($"Iluminação: cor fixa {la.StaticColorHex} → {lb.StaticColorHex}");
        if (la.CriticalAlertPriority != lb.CriticalAlertPriority)
            d.Add($"Iluminação: alerta térmico prioritário {YesNo(la.CriticalAlertPriority)} → {YesNo(lb.CriticalAlertPriority)}");
        Num(d, "Iluminação: saturação", la.Saturation * 100, lb.Saturation * 100, "%");
        Num(d, "Iluminação: correção dos LEDs", la.LedGamma, lb.LedGamma, "");
        if (la.BlinkAboveCelsius != lb.BlinkAboveCelsius)
            d.Add($"Iluminação: piscar em alerta {Opt(la.BlinkAboveCelsius)} → {Opt(lb.BlinkAboveCelsius)}");
        foreach (var role in la.Ranges.Keys.Union(lb.Ranges.Keys))
        {
            var ra = la.Ranges.GetValueOrDefault(role); var rb = lb.Ranges.GetValueOrDefault(role);
            if (ra?.Low != rb?.Low || ra?.High != rb?.High)
                d.Add($"Iluminação: faixa de {ThermalRoles.DisplayName(role)} {Range(ra)} → {Range(rb)}");
        }
        var sa = string.Join(" ", la.Stops.Select(s => $"{s.Position:0}:{s.ColorHex}"));
        var sb = string.Join(" ", lb.Stops.Select(s => $"{s.Position:0}:{s.ColorHex}"));
        if (sa != sb) d.Add($"Iluminação: paradas {sa} → {sb}");
        return d;
    }

    private static void Num(List<string> d, string label, double a, double b, string unit)
    {
        if (Math.Abs(a - b) > 1e-9) d.Add($"{label} {F(a)} → {F(b)} {unit}");
    }

    private static string Points(List<CurvePoint> pts) => string.Join(" ", pts.Select(p => $"{F(p.Temperature)}→{F(p.Demand)}"));
    private static string F(double v) => v.ToString("0.#", CultureInfo.GetCultureInfo("pt-BR"));
    private static string Opt(double? v) => v is double x ? F(x) + " °C" : "sem";
    private static string Range(TemperatureRange? r) => r is null ? "sem" : $"{F(r.Low)}–{F(r.High)} °C";
    private static string YesNo(bool v) => v ? "sim" : "não";
}
