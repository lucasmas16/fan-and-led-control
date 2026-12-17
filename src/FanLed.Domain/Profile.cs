namespace FanLed.Domain;

public enum AggregationMode { Max, WeightedAverage }

public enum ChannelKind { Fan, Pump }

/// <summary>
/// Modo do grupo. Esta versão NÃO possui modo de escrita em hardware:
/// o controle real só será habilitado após a qualificação por canal (plano, seções 16–18).
/// </summary>
public enum GroupMode
{
    /// <summary>Apenas acompanha; firmware/fabricante continua no controle (ex.: bomba).</summary>
    MonitorOnly,
    /// <summary>Calcula a demanda e mostra o que seria aplicado, sem escrever no hardware.</summary>
    Simulated,
}

public enum LightingMode
{
    /// <summary>Cor segue a demanda combinada max(D) de um grupo.</summary>
    CombinedDemand,
    /// <summary>Cor segue a temperatura de um componente, normalizada entre Low e High.</summary>
    ComponentTemperature,
    /// <summary>Cor usa a maior margem normalizada entre todos os componentes.</summary>
    NormalizedMargin,
    Static,
}

/// <summary>Curva de um componente. Várias entradas são combinadas pelo máximo (ex.: RAM 1 e RAM 2).</summary>
public sealed class CurveDefinition
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<ThermalRole> Inputs { get; set; } = [];
    /// <summary>Se true, perda do sensor aciona o fallback do grupo; se false, a curva é apenas excluída.</summary>
    public bool InputsCritical { get; set; } = true;
    public List<CurvePoint> Points { get; set; } = [];
    /// <summary>Constante de tempo τ do filtro exponencial, em segundos (0 = sem filtro).</summary>
    public double SmoothingSeconds { get; set; } = 2;
    /// <summary>Histerese direcional para reduções, em °C.</summary>
    public double HysteresisCelsius { get; set; } = 3;
    /// <summary>Temperatura bruta válida que força o fallback imediatamente (ignora filtros e rampas).</summary>
    public double? CriticalCelsius { get; set; }
    public string ColorHex { get; set; } = "#4FC3F7";
}

public sealed class GroupPolicy
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public ChannelKind Kind { get; set; } = ChannelKind.Fan;
    public GroupMode Mode { get; set; } = GroupMode.Simulated;
    public int FanCount { get; set; } = 1;
    public List<string> CurveIds { get; set; } = [];
    public AggregationMode Aggregation { get; set; } = AggregationMode.Max;
    public Dictionary<string, double> Weights { get; set; } = [];
    /// <summary>Piso do grupo em %. Deve ficar acima do duty mínimo medido na calibração.</summary>
    public double MinDemand { get; set; } = 25;
    public double RiseRatePerSecond { get; set; } = 20;
    public double FallRatePerSecond { get; set; } = 2;
    public double FallHoldSeconds { get; set; } = 20;
    /// <summary>Demanda usada quando sensor crítico falta ou temperatura crítica é atingida.</summary>
    public double FallbackDemand { get; set; } = 100;
    public bool StopAllowed { get; set; }
}

public sealed class ColorStop
{
    public ColorStop() { }
    public ColorStop(double position, string colorHex) { Position = position; ColorHex = colorHex; }
    /// <summary>Posição de 0 a 100 (demanda % ou margem normalizada × 100).</summary>
    public double Position { get; set; }
    public string ColorHex { get; set; } = "#FFFFFF";
}

/// <summary>Predefinição de efeito (plano, seção 10). Respiração/arco-íris devem usar efeitos internos do dispositivo.</summary>
public enum LightingEffect
{
    /// <summary>Cor térmica conforme <see cref="LightingSettings.Mode"/>.</summary>
    Thermal,
    Static,
    Breathing,
    Rainbow,
    /// <summary>Cada zona escolhe a própria fonte térmica.</summary>
    PerZone,
}

/// <summary>Zona candidata de iluminação. Só será habilitada para saída quando o dispositivo for enumerado.</summary>
public sealed class LightingZone
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Fonte da zona no efeito PerZone; null = cor global.</summary>
    public ThermalRole? SourceRole { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class LightingSettings
{
    public LightingMode Mode { get; set; } = LightingMode.CombinedDemand;
    public LightingEffect Effect { get; set; } = LightingEffect.Thermal;
    /// <summary>Alertas críticos (override/fallback) sobrepõem a estética.</summary>
    public bool CriticalAlertPriority { get; set; } = true;
    public string AlertColorHex { get; set; } = "#FF1744";
    public List<LightingZone> Zones { get; set; } = [];
    /// <summary>Grupo cuja demanda alimenta a cor (modo CombinedDemand).</summary>
    public string SourceGroupId { get; set; } = "lateral";
    /// <summary>Componente usado no modo ComponentTemperature.</summary>
    public ThermalRole SourceRole { get; set; } = ThermalRole.Cpu;
    public List<ColorStop> Stops { get; set; } = [];
    public double Brightness { get; set; } = 0.8;
    public double Gamma { get; set; } = 2.2;
    public double TransitionSeconds { get; set; } = 3;
    public string StaticColorHex { get; set; } = "#00BCD4";
    public string NoDataColorHex { get; set; } = "#404040";
    /// <summary>Faixas Tbaixo/Talto por componente para a margem normalizada.</summary>
    public Dictionary<ThermalRole, TemperatureRange> Ranges { get; set; } = [];
    /// <summary>
    /// Alerta piscante: com a temperatura do componente <see cref="SourceRole"/> neste valor ou acima, a cor
    /// pisca (1 s acesa, 1 s apagada) até cair <see cref="BlinkHysteresis"/> °C abaixo. null = desligado.
    /// </summary>
    public double? BlinkAboveCelsius { get; set; }
    /// <summary>Saturação das cores (0 = cinza, 1 = paleta original, 2 = o dobro). Vale para a prévia e para os LEDs.</summary>
    public double Saturation { get; set; } = 1;
    /// <summary>
    /// Correção de saída para os LEDs (só no hardware): cada canal vai como (v/255)^LedGamma. LEDs respondem de forma
    /// linear, então tons baixos que no monitor quase somem aparecem fortes e "lavam" a cor; 2,2 compensa. 1 = sem correção.
    /// </summary>
    public double LedGamma { get; set; } = 1;
    public const double BlinkHysteresis = 2;
}

public sealed class TemperatureRange
{
    public TemperatureRange() { }
    public TemperatureRange(double low, double high) { Low = low; High = high; }
    public double Low { get; set; }
    public double High { get; set; }
}

public sealed class Profile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public int Version { get; set; } = 1;
    /// <summary>Permite usar sensores com vínculo ainda não confirmado. Seguro apenas porque não há escrita.</summary>
    public bool AllowUnverifiedInputs { get; set; } = true;
    public List<CurveDefinition> Curves { get; set; } = [];
    public List<GroupPolicy> Groups { get; set; } = [];
    public LightingSettings Lighting { get; set; } = new();

    public CurveDefinition? FindCurve(string id) => Curves.FirstOrDefault(c => c.Id == id);
    public GroupPolicy? FindGroup(string id) => Groups.FirstOrDefault(g => g.Id == id);
}

/// <summary>Vínculo entre papel térmico e um sensor físico, confirmado ou não pelo usuário.</summary>
public sealed class SensorBinding
{
    public ThermalRole Role { get; set; }
    public string? SensorId { get; set; }
    public bool Verified { get; set; }
}
