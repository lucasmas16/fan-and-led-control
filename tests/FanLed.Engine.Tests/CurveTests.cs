using FanLed.Domain;

namespace FanLed.Engine.Tests;

public class CurveTests
{
    private static FanCurve CurveOf(string id) =>
        new(DefaultProfiles.Balanced().FindCurve(id)!.Points);

    [Theory]
    // Seção 8 — "Exemplos numéricos reproduzíveis"
    [InlineData("cpu", 77, 76.0)]
    [InlineData("gpu", 58, 51.0)]
    [InlineData("vrm", 52, 29.6667)]
    [InlineData("ram", 47, 39.0)]
    [InlineData("cpu", 50, 31.6667)]
    [InlineData("gpu", 75, 85.0)]
    [InlineData("vrm", 60, 35.0)]
    [InlineData("ram", 45, 35.0)]
    [InlineData("vrm", 85, 86.6667)]
    [InlineData("gpu", 45, 30.0)]
    [InlineData("vrm", 50, 28.3333)]
    [InlineData("ram", 65, 80.0)]
    public void Interpolates_plan_examples(string curve, double temp, double expected) =>
        Assert.Equal(expected, CurveOf(curve).Evaluate(temp), 3);

    [Fact]
    public void Clamps_below_first_and_above_last_point()
    {
        var c = CurveOf("cpu");
        Assert.Equal(25, c.Evaluate(-10));
        Assert.Equal(25, c.Evaluate(40));
        Assert.Equal(100, c.Evaluate(85));
        Assert.Equal(100, c.Evaluate(120));
    }

    [Fact]
    public void Output_is_always_within_0_100()
    {
        var c = CurveOf("gpu");
        for (double t = -50; t <= 150; t += 0.25)
            Assert.InRange(c.Evaluate(t), 0, 100);
    }

    [Fact]
    public void Rejects_empty_curve() =>
        Assert.False(FanCurve.Validate([]).IsValid);

    [Fact]
    public void Rejects_duplicate_or_decreasing_temperatures()
    {
        Assert.False(FanCurve.Validate([new(40, 20), new(40, 30)]).IsValid);
        Assert.False(FanCurve.Validate([new(50, 20), new(40, 30)]).IsValid);
    }

    [Fact]
    public void Rejects_nan_infinite_and_out_of_range_demand()
    {
        Assert.False(FanCurve.Validate([new(double.NaN, 20)]).IsValid);
        Assert.False(FanCurve.Validate([new(40, double.PositiveInfinity)]).IsValid);
        Assert.False(FanCurve.Validate([new(40, -1)]).IsValid);
        Assert.False(FanCurve.Validate([new(40, 101)]).IsValid);
    }

    [Fact]
    public void Non_monotonic_is_error_by_default_and_warning_when_allowed()
    {
        CurvePoint[] pts = [new(40, 50), new(60, 30)];
        Assert.False(FanCurve.Validate(pts).IsValid);
        var relaxed = FanCurve.Validate(pts, requireMonotonic: false);
        Assert.True(relaxed.IsValid);
        Assert.NotEmpty(relaxed.Warnings);
    }

    [Fact]
    public void Evaluate_rejects_non_finite_temperature() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => CurveOf("cpu").Evaluate(double.NaN));
}
