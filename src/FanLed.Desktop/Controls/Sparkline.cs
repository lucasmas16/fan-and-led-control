using System.Windows;
using System.Windows.Media;

namespace FanLed.Desktop.Controls;

/// <summary>Sparkline leve desenhada em OnRender (sem animação, 1 Hz).</summary>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double?>), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(Brushes.DeepSkyBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double?>? Values { get => (IReadOnlyList<double?>?)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        var values = Values;
        if (values is null || values.Count < 2 || ActualWidth <= 0 || ActualHeight <= 0) return;
        var valid = values.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        if (valid.Count < 2) return;
        double min = valid.Min(), max = valid.Max();
        if (max - min < 2) { var mid = (max + min) / 2; min = mid - 1; max = mid + 1; }

        var pen = new Pen(Stroke, 1.4);
        pen.Freeze();
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            bool open = false;
            for (int i = 0; i < values.Count; i++)
            {
                if (values[i] is not double v) { open = false; continue; } // lacuna nunca vira zero
                var x = i * ActualWidth / (values.Count - 1);
                var y = ActualHeight - (v - min) / (max - min) * ActualHeight;
                if (!open) { ctx.BeginFigure(new Point(x, y), false, false); open = true; }
                else ctx.LineTo(new Point(x, y), true, true);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }
}
