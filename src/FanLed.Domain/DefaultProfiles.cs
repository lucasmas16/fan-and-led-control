namespace FanLed.Domain;

/// <summary>
/// Perfis iniciais do plano (seções 8 e 9). São hipóteses de engenharia para SIMULAÇÃO e calibração,
/// não presets prontos para aplicar no hardware.
/// </summary>
public static class DefaultProfiles
{
    public static IReadOnlyList<Profile> All() => [Balanced(), Silent(), Gaming(), Rendering()];

    public static Profile Balanced() => new()
    {
        Id = "equilibrado",
        Name = "Equilibrado",
        Description = "Curvas combinadas pela maior demanda, subida responsiva e descida lenta.",
        Curves =
        [
            Cpu([(40, 25), (55, 35), (65, 50), (75, 70), (85, 100)]),
            Gpu([(35, 25), (45, 30), (55, 45), (65, 65), (75, 85), (82, 100)]),
            Vrm([(45, 25), (60, 35), (75, 60), (90, 100)]),
            Ram([(35, 25), (45, 35), (55, 55), (65, 80), (70, 100)]),
        ],
        Groups = StandardGroups(),
        Lighting = DefaultLighting(),
    };

    public static Profile Silent()
    {
        var p = Balanced();
        p.Id = "silencioso";
        p.Name = "Silencioso";
        p.Description = "Menos ruído em baixa carga; mesmos limites críticos. Bomba não herda redução.";
        p.Curves[0].Points = Pts([(45, 20), (60, 30), (70, 50), (80, 75), (88, 100)]);
        p.Curves[1].Points = Pts([(40, 20), (55, 35), (65, 55), (75, 80), (82, 100)]);
        foreach (var g in p.Groups.Where(g => g.Kind == ChannelKind.Fan))
        {
            g.MinDemand = 20;
            g.FallHoldSeconds = 30;
        }
        return p;
    }

    public static Profile Gaming()
    {
        var p = Balanced();
        p.Id = "jogo";
        p.Name = "Jogo";
        p.Description = "Base e lateral acompanham a GPU; radiador mantém prioridade da CPU.";
        p.Curves[1].Points = Pts([(35, 30), (45, 35), (55, 55), (65, 75), (75, 90), (80, 100)]);
        p.FindGroup("base")!.MinDemand = 35;
        p.FindGroup("lateral")!.MinDemand = 30;
        return p;
    }

    public static Profile Rendering()
    {
        var p = Balanced();
        p.Id = "renderizacao";
        p.Name = "Renderização";
        p.Description = "Radiador responde à CPU; ventilação do gabinete preservada para VRM/RAM; menos oscilação.";
        p.Curves[0].Points = Pts([(40, 30), (55, 40), (65, 60), (75, 80), (83, 100)]);
        foreach (var g in p.Groups.Where(g => g.Kind == ChannelKind.Fan))
        {
            g.FallHoldSeconds = 45;
            g.FallRatePerSecond = 1;
        }
        return p;
    }

    private static List<GroupPolicy> StandardGroups() =>
    [
        new()
        {
            Id = "radiador", Name = "Radiador superior", FanCount = 3,
            Description = "3 fans do A15 360, saída para cima. Prioridade da CPU; sem Fan Stop.",
            CurveIds = ["cpu"], MinDemand = 30,
        },
        new()
        {
            Id = "base", Name = "Base (entrada)", FanCount = 3,
            Description = "3 fans de entrada inferiores. GPU predominante com guardas de CPU/VRM.",
            CurveIds = ["gpu", "cpu", "vrm"], MinDemand = 30,
        },
        new()
        {
            Id = "lateral", Name = "Lateral (entrada)", FanCount = 3,
            Description = "3 fans de entrada verticais. Equilíbrio do gabinete: máximo CPU/GPU/RAM/VRM.",
            CurveIds = ["cpu", "gpu", "ram", "vrm"], MinDemand = 25,
        },
        new()
        {
            Id = "traseira", Name = "Traseira (saída)", FanCount = 1,
            Description = "1 fan de saída. Verificar se é DC (F120Q). Máximo CPU/VRM, GPU como apoio.",
            CurveIds = ["cpu", "vrm", "gpu"], MinDemand = 25,
        },
        new()
        {
            Id = "bomba", Name = "Bomba A15", Kind = ChannelKind.Pump, Mode = GroupMode.MonitorOnly,
            Description = "Mantida na operação validada do fabricante/firmware. Apenas monitoramento.",
            MinDemand = 100, FallbackDemand = 100,
        },
    ];

    public static LightingSettings DefaultLighting() => new()
    {
        Mode = LightingMode.CombinedDemand,
        SourceGroupId = "lateral",
        SourceRole = ThermalRole.Cpu,
        Brightness = 0.8,
        Gamma = 2.2,
        TransitionSeconds = 3,
        Stops =
        [
            new(0, "#1E88E5"),
            new(25, "#00BCD4"),
            new(45, "#43A047"),
            new(62, "#FDD835"),
            new(80, "#FFA000"),
            new(100, "#E53935"),
        ],
        Zones = DefaultZones(),
        Ranges = new()
        {
            [ThermalRole.Cpu] = new(40, 90),
            [ThermalRole.Gpu] = new(35, 83),
            [ThermalRole.IGpu] = new(35, 80),
            [ThermalRole.Ram1] = new(35, 70),
            [ThermalRole.Ram2] = new(35, 70),
            [ThermalRole.VrmMos] = new(45, 95),
        },
    };

    /// <summary>Zonas candidatas da máquina (plano, seção 10): todas "a validar" até o OpenRGB enumerar.</summary>
    public static List<LightingZone> DefaultZones() =>
    [
        new() { Id = "gabinete", Name = "Gabinete", Description = "Fans do radiador, base, lateral e traseira" },
        new() { Id = "a15", Name = "Bloco A15", Description = "Bomba/bloco do water cooler", SourceRole = ThermalRole.Cpu },
        new() { Id = "memorias", Name = "Memórias", Description = "Módulos de RAM", SourceRole = ThermalRole.Ram1 },
        new() { Id = "placa", Name = "Placa-mãe", Description = "Iluminação da placa", SourceRole = ThermalRole.VrmMos },
        new() { Id = "gpu", Name = "GPU", Description = "Placa de vídeo", SourceRole = ThermalRole.Gpu },
    ];

    private static CurveDefinition Cpu((double, double)[] pts) => new()
    {
        Id = "cpu", Name = "CPU (Tctl/Tdie)", Inputs = [ThermalRole.Cpu], Points = Pts(pts),
        SmoothingSeconds = 2, HysteresisCelsius = 3, CriticalCelsius = 90, ColorHex = "#FF7043",
    };

    private static CurveDefinition Gpu((double, double)[] pts) => new()
    {
        Id = "gpu", Name = "GPU core", Inputs = [ThermalRole.Gpu], Points = Pts(pts),
        SmoothingSeconds = 2, HysteresisCelsius = 3, ColorHex = "#66BB6A",
    };

    private static CurveDefinition Vrm((double, double)[] pts) => new()
    {
        Id = "vrm", Name = "VRM MOS", Inputs = [ThermalRole.VrmMos], Points = Pts(pts),
        SmoothingSeconds = 5, HysteresisCelsius = 3, InputsCritical = false, ColorHex = "#AB47BC",
    };

    private static CurveDefinition Ram((double, double)[] pts) => new()
    {
        Id = "ram", Name = "RAM (mais quente)", Inputs = [ThermalRole.Ram1, ThermalRole.Ram2], Points = Pts(pts),
        SmoothingSeconds = 5, HysteresisCelsius = 3, InputsCritical = false, ColorHex = "#42A5F5",
    };

    private static List<CurvePoint> Pts((double t, double d)[] pts) => pts.Select(p => new CurvePoint(p.t, p.d)).ToList();
}
