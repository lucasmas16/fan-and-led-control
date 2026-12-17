using System.Diagnostics;

namespace FanLed.Engine;

/// <summary>
/// Relógio monotônico para filtros, rampas e timeouts; UTC só para persistência.
/// Mudança do relógio do Windows não afeta <see cref="Monotonic"/>.
/// </summary>
public interface IClock
{
    TimeSpan Monotonic { get; }
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    public static readonly SystemClock Instance = new();
    public TimeSpan Monotonic => _sw.Elapsed;
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>Relógio controlável para testes e replay.</summary>
public sealed class VirtualClock : IClock
{
    private readonly DateTimeOffset _origin;
    public VirtualClock(DateTimeOffset? origin = null) => _origin = origin ?? new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    public TimeSpan Monotonic { get; private set; }
    public DateTimeOffset UtcNow => _origin + Monotonic;
    public void Advance(TimeSpan delta) => Monotonic += delta;
    public void AdvanceSeconds(double seconds) => Advance(TimeSpan.FromSeconds(seconds));
}
