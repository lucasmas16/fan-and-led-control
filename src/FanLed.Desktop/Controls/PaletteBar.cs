using System.Globalization;
using System.Windows;
using System.Windows.Media;
using FanLed.Domain;

namespace FanLed.Desktop.Controls;

/// <summary>Barra da paleta térmica com paradas e marcador da posição atual ("76% · âmbar").</summary>
public sealed class PaletteBar : FrameworkElement
{
    public static readonly DependencyProperty StopsProperty = Reg(nameof(Stops), typeof(IEnumerable<ColorStop>), null);
    public static readonly DependencyProperty PositionProperty = Reg(nameof(Position), typeof(double?), null);
    public static readonly DependencyProperty LabelProperty = Reg(nameof(Label), typeof(string), null);
    public static readonly DependencyProperty ShowStopsProperty = Reg(nameof(ShowStops), typeof(bool), true);
    public static readonly DependencyProperty RevisionProperty = Reg(nameof(Revision), typeof(int), 0);
    public static readonly DependencyProperty BarHeightProperty = Reg(nameof(BarHeight), typeof(double), 14.0);

    private static DependencyProperty Reg(string n, Type t, object? d) =>
        DependencyProperty.Register(n, t, typeof(PaletteBar), new FrameworkPropertyMetadata(d, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public IEnumerable<ColorStop>? Stops { get => (IEnumerable<ColorStop>?)GetValue(StopsProperty); set => SetValue(StopsProperty, value); }
    public double? Position { get => (double?)GetValue(PositionProperty); set => SetValue(PositionProperty, value); }
    public string? Label { get => (string?)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public bool ShowStops { get => (bool)GetValue(ShowStopsProperty); set => SetValue(ShowStopsProperty, value); }
    public int Revision { get => (int)GetValue(RevisionProperty); set => SetValue(RevisionProperty, value); }
    public double BarHeight { get => (double)GetValue(BarHeightProperty); set => SetValue(BarHeightProperty, value); }

    public static readonly DependencyProperty RangeLowProperty = Reg(nameof(RangeLow), typeof(double), double.NaN);
    public static readonly DependencyProperty RangeHighProperty = Reg(nameof(RangeHigh), typeof(double), double.NaN);
    /// <summary>Com a faixa definida, as marcas mostram °C em vez de posição %.</summary>
    public double RangeLow { get => (double)GetValue(RangeLowProperty); set => SetValue(RangeLowProperty, value); }
    public double RangeHigh { get => (double)GetValue(RangeHighProperty); set => SetValue(RangeHighProperty, value); }

    private double LabelSpace => string.IsNullOrEmpty(Label) ? (Position is null ? 0 : 4) : 26;
    private double BottomSpace => ShowStops ? 20 : 0;

    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 200 : available.Width, LabelSpace + BarHeight + BottomSpace + 4);

    protected override void OnRender(DrawingContext dc)
    {
        var stops = Stops?.OrderBy(s => s.Position).ToList() ?? [];
        var w = ActualWidth;
        if (w <= 0) return;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var top = LabelSpace;
        var bar = new Rect(BarHeight / 2, top, Math.Max(1, w - BarHeight), BarHeight);

        var col = new GradientStopCollection();
        foreach (var s in stops)
            if (ColorHex.TryParse(s.ColorHex, out var c)) col.Add(new GradientStop(Color.FromRgb(c.R, c.G, c.B), s.Position / 100));
        Brush fill = col.Count > 0 ? new LinearGradientBrush(col, 0) : Brushes.Gray;
        dc.DrawRoundedRectangle(fill, null, bar, BarHeight / 2, BarHeight / 2);

        var dim = new SolidColorBrush(Color.FromRgb(0x9A, 0xA6, 0xB8));
        if (ShowStops)
            foreach (var s in stops)
            {
                var x = bar.Left + s.Position / 100 * bar.Width;
                var c = ColorHex.TryParse(s.ColorHex, out var rgb) ? new SolidColorBrush(Color.FromRgb(rgb.R, rgb.G, rgb.B)) : Brushes.White;
                dc.DrawEllipse(c, new Pen(Brushes.White, 1.5), new Point(x, bar.Top + bar.Height / 2), BarHeight / 2 - 1, BarHeight / 2 - 1);
                var ft = Text(RangeHigh > RangeLow ? $"{RangeLow + s.Position / 100 * (RangeHigh - RangeLow):0}°" : $"{s.Position:0}%", dim, dpi, 11);
                dc.DrawText(ft, new Point(Math.Clamp(x - ft.Width / 2, 0, w - ft.Width), bar.Bottom + 4));
            }

        if (Position is double p)
        {
            var x = bar.Left + Math.Clamp(p, 0, 100) / 100 * bar.Width;
            dc.DrawEllipse(null, new Pen(Brushes.White, 2.5), new Point(x, bar.Top + bar.Height / 2), BarHeight / 2 + 2, BarHeight / 2 + 2);
            if (!string.IsNullOrEmpty(Label))
            {
                var ft = Text(Label, new SolidColorBrush(Color.FromRgb(0x0B, 0x10, 0x16)), dpi, 11, true);
                var bw = ft.Width + 14;
                var bx = Math.Clamp(x - bw / 2, 0, w - bw);
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0xE6, 0xEA, 0xF0)), null, new Rect(bx, 0, bw, 20), 10, 10);
                dc.DrawText(ft, new Point(bx + 7, 10 - ft.Height / 2));
                dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0xE6, 0xEA, 0xF0)), 1.5), new Point(x, 20), new Point(x, bar.Top - 2));
            }
        }
    }

    private static FormattedText Text(string s, Brush b, double dpi, double size, bool bold = false) =>
        new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal), size, b, dpi);
}
