namespace FanLed.Domain;

/// <summary>Validação antes de salvar/aplicar um perfil (plano, seções 8, 15 e 20).</summary>
public static class ProfileValidator
{
    public static ValidationResult Validate(Profile profile)
    {
        var r = new ValidationResult();
        if (string.IsNullOrWhiteSpace(profile.Id)) r.Errors.Add("perfil sem Id");
        if (profile.Version < 1) r.Errors.Add("versão do perfil deve ser ≥ 1");

        var curveIds = new HashSet<string>();
        foreach (var c in profile.Curves)
        {
            var prefix = $"curva '{c.Name}' ({c.Id}): ";
            if (string.IsNullOrWhiteSpace(c.Id)) r.Errors.Add(prefix + "sem Id");
            else if (!curveIds.Add(c.Id)) r.Errors.Add(prefix + "Id duplicado");
            if (c.Inputs.Count == 0) r.Errors.Add(prefix + "sem sensor de entrada");
            if (c.Inputs.Contains(ThermalRole.Pump)) r.Errors.Add(prefix + "RPM da bomba não é entrada de temperatura");
            r.Merge(FanCurve.Validate(c.Points), prefix);
            if (c.SmoothingSeconds < 0 || !double.IsFinite(c.SmoothingSeconds)) r.Errors.Add(prefix + "filtro inválido");
            if (c.HysteresisCelsius < 0 || !double.IsFinite(c.HysteresisCelsius)) r.Errors.Add(prefix + "histerese inválida");
            if (c.CriticalCelsius is double crit && (!double.IsFinite(crit) || crit <= 0)) r.Errors.Add(prefix + "limite crítico inválido");
            if (c.Inputs.Contains(ThermalRole.Cpu) && c.CriticalCelsius is null)
                r.Warnings.Add(prefix + "curva de CPU sem limite crítico configurado");
        }

        var groupIds = new HashSet<string>();
        foreach (var g in profile.Groups)
        {
            var prefix = $"grupo '{g.Name}' ({g.Id}): ";
            if (string.IsNullOrWhiteSpace(g.Id)) r.Errors.Add(prefix + "sem Id");
            else if (!groupIds.Add(g.Id)) r.Errors.Add(prefix + "Id duplicado");

            foreach (var id in g.CurveIds)
                if (!curveIds.Contains(id)) r.Errors.Add(prefix + $"referencia curva inexistente '{id}'");

            if (g.Mode == GroupMode.Simulated && g.CurveIds.Count == 0)
                r.Errors.Add(prefix + "grupo simulado precisa de pelo menos uma curva");

            if (g.MinDemand is < 0 or > 100) r.Errors.Add(prefix + "piso fora de 0–100%");
            if (g.FallbackDemand is < 0 or > 100) r.Errors.Add(prefix + "fallback fora de 0–100%");
            if (g.FallbackDemand < g.MinDemand) r.Errors.Add(prefix + "fallback menor que o piso");
            if (g.RiseRatePerSecond <= 0) r.Errors.Add(prefix + "taxa de subida deve ser > 0");
            if (g.FallRatePerSecond <= 0) r.Errors.Add(prefix + "taxa de descida deve ser > 0");
            if (g.FallHoldSeconds < 0) r.Errors.Add(prefix + "espera para reduzir não pode ser negativa");
            if (g.FanCount < 1) r.Errors.Add(prefix + "quantidade de fans deve ser ≥ 1");

            if (g.Aggregation == AggregationMode.WeightedAverage)
            {
                r.Warnings.Add(prefix + "média ponderada pode reduzir a resposta a um componente isolado quente");
                foreach (var id in g.CurveIds)
                    if (!g.Weights.TryGetValue(id, out var w) || w <= 0)
                        r.Errors.Add(prefix + $"peso ausente ou ≤ 0 para curva '{id}'");
            }

            if (g.Kind == ChannelKind.Pump)
            {
                // Bomba é bomba: sem Fan Stop e sem mínimo que permita parar (plano, seção 4).
                if (g.StopAllowed) r.Errors.Add(prefix + "bomba não pode ter parada permitida");
                if (g.MinDemand <= 0) r.Errors.Add(prefix + "bomba precisa de piso > 0%");
            }
            else if (g.StopAllowed && g.MinDemand > 0)
            {
                r.Warnings.Add(prefix + "parada permitida, mas o piso impede parada");
            }
        }

        var l = profile.Lighting;
        foreach (var s in l.Stops)
            if (s.Position is < 0 or > 100 || !ColorHex.TryParse(s.ColorHex, out _))
                r.Errors.Add($"iluminação: parada de cor inválida ({s.Position}, {s.ColorHex})");
        if (!ColorHex.TryParse(l.StaticColorHex, out _)) r.Errors.Add($"iluminação: cor fixa inválida ({l.StaticColorHex})");
        if (!ColorHex.TryParse(l.AlertColorHex, out _)) r.Errors.Add($"iluminação: cor de alerta inválida ({l.AlertColorHex})");
        if (!ColorHex.TryParse(l.NoDataColorHex, out _)) r.Errors.Add($"iluminação: cor sem dados inválida ({l.NoDataColorHex})");
        if (l.TransitionSeconds is < 0 or > 30) r.Errors.Add("iluminação: transição deve ficar entre 0 e 30 s");
        if (l.Brightness is < 0 or > 1) r.Errors.Add("iluminação: brilho deve estar entre 0 e 1");
        if (l.Gamma <= 0) r.Errors.Add("iluminação: gamma deve ser > 0");
        if (l.Mode == LightingMode.CombinedDemand && profile.FindGroup(l.SourceGroupId) is null)
            r.Errors.Add($"iluminação: grupo de origem '{l.SourceGroupId}' não existe");
        foreach (var (role, range) in l.Ranges)
            if (range.High <= range.Low) r.Errors.Add($"iluminação: faixa de {ThermalRoles.DisplayName(role)} inválida");
        if (l.Saturation is < 0 or > 2) r.Errors.Add("iluminação: saturação deve ficar entre 0 e 200 %");
        if (l.LedGamma is < 1 or > 3) r.Errors.Add("iluminação: correção dos LEDs deve ficar entre 1,0 e 3,0");
        if (l.BlinkAboveCelsius is < 40 or > 110) r.Errors.Add("iluminação: o alerta piscante deve ficar entre 40 e 110 °C");

        return r;
    }
}

public readonly record struct Rgb(byte R, byte G, byte B)
{
    public override string ToString() => $"#{R:X2}{G:X2}{B:X2}";
}

public static class ColorHex
{
    public static bool TryParse(string? hex, out Rgb color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var s = hex.Trim().TrimStart('#');
        if (s.Length != 6) return false;
        if (!uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v)) return false;
        color = new Rgb((byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return true;
    }

    public static Rgb Parse(string hex) =>
        TryParse(hex, out var c) ? c : throw new FormatException($"cor inválida: {hex}");
}
