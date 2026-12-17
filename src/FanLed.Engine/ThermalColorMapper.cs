using FanLed.Domain;

namespace FanLed.Engine;

public sealed record LightingFrame(Rgb Color, double? Position, string Source, bool NoData, bool Alert = false, bool Blink = false);

/// <summary>
/// Iluminação térmica (plano, seção 10): demanda combinada, temperatura de componente ou
/// margem normalizada q = clamp((T − Tbaixo)/(Talto − Tbaixo), 0, 1). Sem dados → cor neutra.
/// </summary>
public sealed class ThermalColorMapper
{
    private readonly LightingSettings _settings;
    private readonly (double pos, Rgb color)[] _stops;
    private double[]? _current; // linear RGB 0..1 para transição suave
    private TimeSpan _last;
    private bool _blinking, _blinkLit;

    public ThermalColorMapper(LightingSettings settings)
    {
        _settings = settings;
        _stops = settings.Stops
            .Select(s => (s.Position, ColorHex.Parse(s.ColorHex)))
            .OrderBy(s => s.Position)
            .ToArray();
    }

    /// <summary>Calcula a posição 0–100 conforme o modo configurado; null = sem dados.</summary>
    public (double? position, string source) ResolvePosition(EngineResult? engine, ThermalSnapshot? snapshot, bool allowUnverified)
    {
        if (IsFixedColor) return (null, _settings.Effect == LightingEffect.Breathing ? "respiração" : "cor fixa");
        if (_settings.Effect == LightingEffect.Rainbow) return (null, "arco-íris");
        switch (_settings.Mode)
        {
            case LightingMode.Static:
                return (null, "cor fixa");
            case LightingMode.CombinedDemand:
            {
                var g = engine?.Group(_settings.SourceGroupId);
                return (g?.Aggregated, g is null ? "grupo ausente" : $"demanda calculada · {g.GroupName}");
            }
            case LightingMode.ComponentTemperature:
            {
                var r = snapshot?.Get(_settings.SourceRole);
                if (r is null || !r.IsUsable(allowUnverified)) return (null, ThermalRoles.DisplayName(_settings.SourceRole) + " sem dados");
                return (Normalize(_settings.SourceRole, r.Value!.Value) * 100, ThermalRoles.DisplayName(_settings.SourceRole));
            }
            case LightingMode.NormalizedMargin:
            {
                if (snapshot is null) return (null, "sem dados");
                double? best = null;
                string src = "sem dados";
                foreach (var (role, _) in _settings.Ranges)
                {
                    var r = snapshot.Get(role);
                    if (!r.IsUsable(allowUnverified)) continue;
                    var q = Normalize(role, r.Value!.Value);
                    if (best is null || q > best) { best = q; src = $"margem · {ThermalRoles.DisplayName(role)}"; }
                }
                return (best * 100, src);
            }
            default:
                return (null, "modo desconhecido");
        }
    }

    public double Normalize(ThermalRole role, double temperature)
    {
        if (!_settings.Ranges.TryGetValue(role, out var range) || range.High <= range.Low) return 0;
        return Math.Clamp((temperature - range.Low) / (range.High - range.Low), 0, 1);
    }

    /// <summary>Temperatura que dispara o alerta piscante (componente de origem); null = sem leitura utilizável.</summary>
    public double? AlertTemperature(ThermalSnapshot? snapshot, bool allowUnverified)
    {
        var r = snapshot?.Get(_settings.SourceRole);
        return r is not null && r.IsUsable(allowUnverified) ? r.Value : null;
    }

    /// <summary>
    /// Atualiza o estado do alerta piscante com histerese: liga em ≥ limite, desliga abaixo de limite − 2 °C.
    /// Sem leitura mantém o estado anterior por segurança (continua piscando se já piscava).
    /// </summary>
    public bool UpdateBlink(ThermalSnapshot? snapshot, bool allowUnverified)
    {
        if (_settings.BlinkAboveCelsius is not double limit || IsFixedColor || _settings.Effect == LightingEffect.Rainbow)
            return _blinking = false;
        if (AlertTemperature(snapshot, allowUnverified) is double t)
            _blinking = _blinking ? t >= limit - LightingSettings.BlinkHysteresis : t >= limit;
        return _blinking;
    }

    /// <summary>Efeitos que não dependem de temperatura usam a cor fixa.</summary>
    public bool IsFixedColor => _settings.Mode == LightingMode.Static
        || _settings.Effect is LightingEffect.Static or LightingEffect.Breathing;

    /// <summary>Sem dados só existe quando a cor depende de telemetria.</summary>
    public bool DependsOnTelemetry => !IsFixedColor && _settings.Effect != LightingEffect.Rainbow;

    /// <summary>Alerta térmico ativo: override crítico ou fallback em algum grupo controlado.</summary>
    public static bool HasThermalAlert(EngineResult? engine) =>
        engine?.Groups.Any(g => g.Mode != GroupMode.MonitorOnly && (g.CriticalOverride || g.FallbackActive)) ?? false;

    /// <summary>
    /// Cor de uma zona: no efeito PerZone usa a temperatura normalizada da fonte da zona
    /// (RAM usa o módulo mais quente); nos demais, a cor global.
    /// </summary>
    public (Rgb color, string source, bool noData) ZoneColor(LightingZone zone, EngineResult? engine, ThermalSnapshot? snapshot, bool allowUnverified)
    {
        if (_settings.CriticalAlertPriority && HasThermalAlert(engine))
            return (Scale(ColorHex.Parse(_settings.AlertColorHex)), "alerta térmico", false);
        if (_settings.Effect == LightingEffect.PerZone && zone.SourceRole is ThermalRole role)
        {
            double? best = null;
            var roles = role is ThermalRole.Ram1 or ThermalRole.Ram2 ? new[] { ThermalRole.Ram1, ThermalRole.Ram2 } : [role];
            foreach (var r in roles)
            {
                var reading = snapshot?.Get(r);
                if (reading is null || !reading.IsUsable(allowUnverified)) continue;
                var q = Normalize(r, reading.Value!.Value) * 100;
                if (best is null || q > best) best = q;
            }
            var name = role is ThermalRole.Ram1 or ThermalRole.Ram2 ? "RAM (mais quente)" : ThermalRoles.DisplayName(role);
            return best is null ? (ColorHex.Parse(_settings.NoDataColorHex), name + " sem dados", true) : (Palette(best), $"{name} · {best:0}%", false);
        }
        var (pos, src) = ResolvePosition(engine, snapshot, allowUnverified);
        return (ColorAt(pos), src, pos is null && DependsOnTelemetry);
    }

    private Rgb Palette(double? position)
    {
        if (position is null || _stops.Length == 0) return ColorHex.Parse(_settings.NoDataColorHex);
        var p = Math.Clamp(position.Value, 0, 100);
        if (p <= _stops[0].pos) return Scale(_stops[0].color);
        if (p >= _stops[^1].pos) return Scale(_stops[^1].color);
        for (int i = 1; i < _stops.Length; i++)
        {
            if (p > _stops[i].pos) continue;
            var (pa, a) = _stops[i - 1];
            var (pb, b) = _stops[i];
            return Scale(Lerp(a, b, (p - pa) / (pb - pa)));
        }
        return Scale(_stops[^1].color);
    }

    /// <summary>Cor da paleta térmica para uma posição, ignorando o efeito (prévia da barra).</summary>
    public Rgb PaletteAt(double? position) => Palette(position);

    /// <summary>Cor alvo da paleta, já com brilho e gamma.</summary>
    public Rgb ColorAt(double? position)
    {
        if (IsFixedColor)
            return Scale(ColorHex.Parse(_settings.StaticColorHex));
        if (_settings.Effect == LightingEffect.Rainbow)
            return Scale(LightingEffects.Hue(0));
        if (position is null || _stops.Length == 0)
            return ColorHex.Parse(_settings.NoDataColorHex);

        var p = Math.Clamp(position.Value, 0, 100);
        if (p <= _stops[0].pos) return Scale(_stops[0].color);
        if (p >= _stops[^1].pos) return Scale(_stops[^1].color);
        for (int i = 1; i < _stops.Length; i++)
        {
            if (p > _stops[i].pos) continue;
            var (pa, a) = _stops[i - 1];
            var (pb, b) = _stops[i];
            var t = (p - pa) / (pb - pa);
            return Scale(Lerp(a, b, t));
        }
        return Scale(_stops[^1].color);
    }

    /// <summary>Quadro com transição temporal suave (2–5 s) até a cor alvo.</summary>
    public LightingFrame Frame(EngineResult? engine, ThermalSnapshot? snapshot, TimeSpan now, bool allowUnverified = true)
    {
        var (pos, src) = ResolvePosition(engine, snapshot, allowUnverified);
        var alert = _settings.CriticalAlertPriority && HasThermalAlert(engine);
        var target = alert ? Scale(ColorHex.Parse(_settings.AlertColorHex)) : ColorAt(pos);
        if (alert) src = "alerta térmico (sobrepõe a estética)";
        var noData = !alert && pos is null && DependsOnTelemetry;
        var lin = new[] { ToLinear(target.R), ToLinear(target.G), ToLinear(target.B) };

        if (_current is null || _settings.TransitionSeconds <= 0 || noData || alert)
        {
            _current = lin;
        }
        else
        {
            var dt = Math.Max(0, (now - _last).TotalSeconds);
            var alpha = 1 - Math.Exp(-dt / (_settings.TransitionSeconds / 3));
            for (int i = 0; i < 3; i++) _current[i] += alpha * (lin[i] - _current[i]);
        }
        _last = now;
        var color = new Rgb(FromLinear(_current[0]), FromLinear(_current[1]), FromLinear(_current[2]));

        // Alerta piscante: alterna aceso/apagado a cada quadro (o serviço gera um quadro por segundo).
        var blink = UpdateBlink(snapshot, allowUnverified);
        if (blink)
        {
            _blinkLit = !_blinkLit;
            if (!_blinkLit) color = new Rgb(0, 0, 0);
            src += $" · ALERTA ≥ {_settings.BlinkAboveCelsius:0} °C (piscando)";
        }
        else _blinkLit = false;
        return new LightingFrame(color, pos, src, noData, alert, blink);
    }

    public Rgb Scale(Rgb c)
    {
        // Saturação em espaço linear em torno da luminância; depois o brilho perceptual segundo o gamma configurado.
        var k = Math.Pow(Math.Clamp(_settings.Brightness, 0, 1), _settings.Gamma / 2.2);
        double r = ToLinear(c.R), g = ToLinear(c.G), b = ToLinear(c.B);
        var s = Math.Clamp(_settings.Saturation, 0, 2);
        if (Math.Abs(s - 1) > 1e-9)
        {
            var y = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            r = y + s * (r - y); g = y + s * (g - y); b = y + s * (b - y);
        }
        return new Rgb(FromLinear(r * k), FromLinear(g * k), FromLinear(b * k));
    }

    /// <summary>Correção de saída para os LEDs (só no hardware): (v/255)^gamma por canal.</summary>
    public static Rgb LedCorrect(Rgb c, double ledGamma)
    {
        if (ledGamma <= 1 + 1e-9) return c;
        byte C(byte v) => (byte)Math.Round(Math.Pow(v / 255.0, ledGamma) * 255);
        return new Rgb(C(c.R), C(c.G), C(c.B));
    }

    private static Rgb Lerp(Rgb a, Rgb b, double t)
    {
        byte L(byte x, byte y) => FromLinear(ToLinear(x) + t * (ToLinear(y) - ToLinear(x)));
        return new Rgb(L(a.R, b.R), L(a.G, b.G), L(a.B, b.B));
    }

    private static double ToLinear(byte v) => Math.Pow(v / 255.0, 2.2);
    private static byte FromLinear(double v) => (byte)Math.Round(Math.Pow(Math.Clamp(v, 0, 1), 1 / 2.2) * 255);
}

/// <summary>
/// Efeitos animados para a PRÉVIA virtual. No hardware, respiração/arco-íris devem usar o efeito
/// interno do dispositivo, sem enviar quadros persistentes (plano, seção 10).
/// </summary>
public static class LightingEffects
{
    /// <summary>Período padrão da respiração (lento, sem piscar).</summary>
    public const double BreathingPeriod = 4.0;
    public const double RainbowPeriod = 8.0;

    /// <summary>Fator de brilho da respiração: 0,2–1,0, senoidal.</summary>
    public static double BreathingFactor(double seconds) =>
        0.2 + 0.8 * (0.5 + 0.5 * Math.Sin(2 * Math.PI * seconds / BreathingPeriod - Math.PI / 2));

    public static Rgb Dim(Rgb c, double factor)
    {
        factor = Math.Clamp(factor, 0, 1);
        return new Rgb((byte)Math.Round(c.R * factor), (byte)Math.Round(c.G * factor), (byte)Math.Round(c.B * factor));
    }

    /// <summary>Matiz 0–1 com saturação e valor máximos.</summary>
    public static Rgb Hue(double h)
    {
        h = (h % 1 + 1) % 1 * 6;
        var x = 1 - Math.Abs(h % 2 - 1);
        var (r, g, b) = (int)h switch
        {
            0 => (1d, x, 0d),
            1 => (x, 1d, 0d),
            2 => (0d, 1d, x),
            3 => (0d, x, 1d),
            4 => (x, 0d, 1d),
            _ => (1d, 0d, x),
        };
        return new Rgb((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
    }

    /// <summary>Cor animada de uma zona no instante <paramref name="seconds"/>.</summary>
    public static Rgb Animate(LightingEffect effect, Rgb baseColor, double seconds, int zoneIndex, ThermalColorMapper mapper) => effect switch
    {
        LightingEffect.Breathing => Dim(baseColor, BreathingFactor(seconds)),
        LightingEffect.Rainbow => mapper.Scale(Hue(seconds / RainbowPeriod + zoneIndex * 0.12)),
        _ => baseColor,
    };

    /// <summary>Nome aproximado da cor para rótulos acessíveis (não depender só da cor).</summary>
    public static string Name(Rgb c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        if (max < 0.12) return "apagado";
        if (max - min < 0.12) return max > 0.8 ? "branco" : "cinza";
        double h = max == r ? (g - b) / (max - min) % 6 : max == g ? (b - r) / (max - min) + 2 : (r - g) / (max - min) + 4;
        h = (h * 60 + 360) % 360;
        return h switch
        {
            < 15 => "vermelho",
            < 33 => "laranja",
            < 50 => "âmbar",
            < 68 => "amarelo",
            < 160 => "verde",
            < 200 => "ciano",
            < 255 => "azul",
            < 290 => "violeta",
            < 340 => "magenta",
            _ => "vermelho",
        };
    }
}
