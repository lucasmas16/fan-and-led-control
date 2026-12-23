using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FanLed.Desktop.Controls;

/// <summary>Ponto de série: X em segundos relativos ao fim da janela (≤ 0); Y null = lacuna.</summary>
public readonly record struct ChartPoint(double X, double? Y);

public sealed class ChartSeries(string label, Brush brush, IReadOnlyList<ChartPoint> points, string unit = "")
{
    public string Label { get; } = label;
    public Brush Brush { get; } = brush;
    public IReadOnlyList<ChartPoint> Points { get; } = points;
    public string Unit { get; } = unit;
}

/// <summary>Marcador vertical (evento) em segundos relativos ao fim da janela.</summary>
public sealed record ChartEvent(double X, string Text);

/// <summary>
/// Gráfico de linhas alinhado no tempo, com eixos, legenda, marcadores de eventos e leitura sob o cursor
/// (plano, seções 11 e 19). Lacunas nunca são desenhadas como zero. Redesenha só quando os dados mudam.
/// </summary>
public sealed class TimeChart : FrameworkElement
{
    private const double PadLeft = 44, PadRight = 12, PadTop = 22, PadBottom = 22;

    public static readonly DependencyProperty SeriesProperty = Reg(nameof(Series), typeof(IReadOnlyList<ChartSeries>), null);
    public static readonly DependencyProperty EventsProperty = Reg(nameof(Events), typeof(IReadOnlyList<ChartEvent>), null);
    public static readonly DependencyProperty WindowSecondsProperty = Reg(nameof(WindowSeconds), typeof(double), 600.0);
    public static readonly DependencyProperty EndTimeProperty = Reg(nameof(EndTime), typeof(DateTimeOffset?), null);
    public static readonly DependencyProperty UnitProperty = Reg(nameof(Unit), typeof(string), "");
    public static readonly DependencyProperty ValueUnitProperty = Reg(nameof(ValueUnit), typeof(string), "");
    /// <summary>Unidade mostrada só na leitura sob o cursor (o eixo fica limpo quando a unidade já está no título).</summary>
    public string ValueUnit { get => (string)GetValue(ValueUnitProperty); set => SetValue(ValueUnitProperty, value); }
    public static readonly DependencyProperty TitleProperty = Reg(nameof(Title), typeof(string), "");
    public static readonly DependencyProperty YMinProperty = Reg(nameof(YMin), typeof(double), double.NaN);
    public static readonly DependencyProperty YMaxProperty = Reg(nameof(YMax), typeof(double), double.NaN);
    public static readonly DependencyProperty MinSpanProperty = Reg(nameof(MinSpan), typeof(double), 10.0);
    public static readonly DependencyProperty ShowLegendProperty = Reg(nameof(ShowLegend), typeof(bool), true);
    public static readonly DependencyProperty CompactProperty = Reg(nameof(Compact), typeof(bool), false);

    private static DependencyProperty Reg(string name, Type type, object? def) =>
        DependencyProperty.Register(name, type, typeof(TimeChart), new FrameworkPropertyMetadata(def, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<ChartSeries>? Series { get => (IReadOnlyList<ChartSeries>?)GetValue(SeriesProperty); set => SetValue(SeriesProperty, value); }
    public IReadOnlyList<ChartEvent>? Events { get => (IReadOnlyList<ChartEvent>?)GetValue(EventsProperty); set => SetValue(EventsProperty, value); }
    public double WindowSeconds { get => (double)GetValue(WindowSecondsProperty); set => SetValue(WindowSecondsProperty, value); }
    /// <summary>Horário do fim da janela; quando definido e a janela passa de 1 h, o eixo mostra hora local.</summary>
    public DateTimeOffset? EndTime { get => (DateTimeOffset?)GetValue(EndTimeProperty); set => SetValue(EndTimeProperty, value); }
    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public double YMin { get => (double)GetValue(YMinProperty); set => SetValue(YMinProperty, value); }
    public double YMax { get => (double)GetValue(YMaxProperty); set => SetValue(YMaxProperty, value); }
    public double MinSpan { get => (double)GetValue(MinSpanProperty); set => SetValue(MinSpanProperty, value); }
    public bool ShowLegend { get => (bool)GetValue(ShowLegendProperty); set => SetValue(ShowLegendProperty, value); }
    public bool Compact { get => (bool)GetValue(CompactProperty); set => SetValue(CompactProperty, value); }

    private static readonly Brush GridBrush = Frozen(Color.FromRgb(0x24, 0x2B, 0x36));
    private static readonly Brush LabelBrush = Frozen(Color.FromRgb(0x9A, 0xA6, 0xB8));
    private static readonly Brush TextBrush = Frozen(Color.FromRgb(0xE6, 0xEA, 0xF0));
    private static readonly Brush EventBrush = Frozen(Color.FromArgb(0xB0, 0xF2, 0xB1, 0x3A));
    private static readonly Brush CursorBrush = Frozen(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));

    private static readonly Pen EventPen = FrozenPen(Color.FromArgb(0x38, 0xF2, 0xB1, 0x3A));
    private static Pen FrozenPen(Color c) { var p = new Pen(Frozen(c), 1); p.Freeze(); return p; }

    private double _lo, _hi;
    private double? _cursorX;

    public TimeChart()
    {
        ToolTipService.SetInitialShowDelay(this, 0);
        ToolTipService.SetBetweenShowDelay(this, 0);
    }

    private Rect Plot
    {
        get
        {
            var top = Compact ? 6 : PadTop + _legendRow;
            return new(PadLeft, top, Math.Max(1, ActualWidth - PadLeft - PadRight), Math.Max(1, ActualHeight - top - PadBottom));
        }
    }

    // Altura extra quando a legenda não cabe ao lado do título (vai para uma segunda linha).
    private double _legendRow;

    private double X(double sec) { var r = Plot; return r.Left + (sec + WindowSeconds) / WindowSeconds * r.Width; }
    private double Y(double v) { var r = Plot; return r.Bottom - (v - _lo) / (_hi - _lo) * r.Height; }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var series = Series ?? [];
        var legendWidth = ShowLegend ? series.Sum(s => Format(s.Label, LabelBrush, dpi, 10.5).Width + 30) : 0;
        var titleWidth = !string.IsNullOrEmpty(Title) && !Compact ? Format(Title, TextBrush, dpi, 12, true).Width : 0;
        _legendRow = !Compact && titleWidth > 0 && PadLeft + titleWidth + 12 > ActualWidth - PadRight - legendWidth ? 18 : 0;
        var r = Plot;
        ComputeRange(series);

        var gridPen = new Pen(GridBrush, 1);
        var step = NiceStep((_hi - _lo) / (Compact ? 3 : 5));
        for (var v = Math.Ceiling(_lo / step) * step; v <= _hi + 1e-9; v += step)
        {
            var y = Y(v);
            dc.DrawLine(gridPen, new Point(r.Left, y), new Point(r.Right, y));
            Text(dc, $"{(Math.Abs(v) >= 1000 ? v.ToString("N0") : v.ToString("0.##"))} {Unit}".Trim(), new Point(0, y - 8), LabelBrush, dpi, 11);
        }

        var ticks = Compact ? 5 : 6;
        for (int i = 0; i <= ticks; i++)
        {
            var sec = -WindowSeconds + i * WindowSeconds / ticks;
            var x = X(sec);
            dc.DrawLine(gridPen, new Point(x, r.Top), new Point(x, r.Bottom));
            var label = TimeLabel(sec);
            var ft = Format(label, LabelBrush, dpi, 11);
            var lx = Math.Clamp(x - ft.Width / 2, r.Left - 20, ActualWidth - ft.Width);
            dc.DrawText(ft, new Point(lx, r.Bottom + 4));
        }

        if (!string.IsNullOrEmpty(Title) && !Compact) Text(dc, Title, new Point(r.Left, 2), TextBrush, dpi, 12, true);

        dc.PushClip(new RectangleGeometry(new Rect(r.Left - 1, r.Top - 4, r.Width + 2, r.Height + 8)));
        var lastEvent = double.NegativeInfinity;
        foreach (var ev in Events ?? [])
        {
            if (ev.X < -WindowSeconds || ev.X > 0) continue;
            var x = X(ev.X);
            if (x - lastEvent < 8) continue; // acontecimentos colados viram um marcador só; o texto de todos aparece sob o cursor
            lastEvent = x;
            dc.DrawLine(EventPen, new Point(x, r.Top), new Point(x, r.Bottom));
            var tri = new StreamGeometry();
            using (var c = tri.Open()) { c.BeginFigure(new Point(x - 4, r.Top), true, true); c.LineTo(new Point(x + 4, r.Top), true, false); c.LineTo(new Point(x, r.Top + 6), true, false); }
            dc.DrawGeometry(EventBrush, null, tri);
        }

        foreach (var s in series)
        {
            var pen = new Pen(s.Brush, Compact ? 1.5 : 1.8) { LineJoin = PenLineJoin.Round };
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                bool open = false;
                foreach (var p in s.Points)
                {
                    if (p.Y is not double v || p.X < -WindowSeconds - 1) { open = false; continue; } // lacuna nunca vira zero
                    var pt = new Point(X(p.X), Y(v));
                    if (!open) { ctx.BeginFigure(pt, false, false); open = true; }
                    else ctx.LineTo(pt, true, true);
                }
            }
            geo.Freeze();
            dc.DrawGeometry(null, pen, geo);
        }

        if (_cursorX is double cx && cx >= r.Left && cx <= r.Right)
            dc.DrawLine(new Pen(CursorBrush, 1), new Point(cx, r.Top), new Point(cx, r.Bottom));
        dc.Pop();

        if (ShowLegend && series.Count > 0)
        {
            var x = r.Right;
            var top = Compact ? r.Top : 3 + _legendRow;
            foreach (var s in series.Reverse())
            {
                var ft = Format(s.Label, LabelBrush, dpi, 10.5);
                x -= ft.Width + 4;
                dc.DrawText(ft, new Point(x, top));
                x -= 16;
                var ly = top + ft.Height / 2;
                dc.DrawLine(new Pen(s.Brush, 2.5), new Point(x, ly), new Point(x + 12, ly));
                x -= 10;
            }
        }
    }

    private void ComputeRange(IReadOnlyList<ChartSeries> series)
    {
        var values = series.SelectMany(s => s.Points).Where(p => p.Y.HasValue && p.X >= -WindowSeconds).Select(p => p.Y!.Value).ToList();
        double lo = values.Count > 0 ? values.Min() : 0, hi = values.Count > 0 ? values.Max() : 100;
        if (!double.IsNaN(YMin)) lo = YMin;
        if (!double.IsNaN(YMax)) hi = YMax;
        if (double.IsNaN(YMin) || double.IsNaN(YMax))
        {
            if (hi - lo < MinSpan) { var mid = (hi + lo) / 2; lo = double.IsNaN(YMin) ? mid - MinSpan / 2 : lo; hi = double.IsNaN(YMax) ? lo + MinSpan : hi; }
            var step = NiceStep((hi - lo) / 4);
            if (double.IsNaN(YMin)) lo = Math.Floor(lo / step) * step;
            if (double.IsNaN(YMax)) hi = Math.Ceiling(hi / step) * step;
            if (hi <= lo) hi = lo + step;
        }
        _lo = lo; _hi = hi;
    }

    private string TimeLabel(double sec)
    {
        if (Math.Abs(sec) < 0.5) return "agora";
        if (EndTime is DateTimeOffset end && WindowSeconds > 3600)
            return end.AddSeconds(sec).ToLocalTime().ToString("HH:mm");
        var min = -sec / 60;
        return min >= 1 ? $"-{min:0.#} min" : $"-{-sec:0} s";
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var r = Plot;
        var p = e.GetPosition(this);
        if (p.X < r.Left || p.X > r.Right) { _cursorX = null; ToolTip = null; InvalidateVisual(); return; }
        _cursorX = p.X;
        var sec = (p.X - r.Left) / r.Width * WindowSeconds - WindowSeconds;
        var lines = new List<string> { TimeLabel(sec) + (EndTime is DateTimeOffset end ? $" · {end.AddSeconds(sec).ToLocalTime():HH:mm:ss}" : "") };
        foreach (var s in Series ?? [])
        {
            ChartPoint? best = null;
            foreach (var pt in s.Points)
                if (best is null || Math.Abs(pt.X - sec) < Math.Abs(best.Value.X - sec)) best = pt;
            var tol = Math.Max(2, WindowSeconds / 200);
            var unit = !string.IsNullOrEmpty(s.Unit) ? s.Unit : string.IsNullOrEmpty(Unit) ? ValueUnit : Unit;
            lines.Add(best is { Y: double v } b && Math.Abs(b.X - sec) <= tol ? $"{s.Label}: {v:0.#} {unit}" : $"{s.Label}: sem dados");
        }
        var tolEv = WindowSeconds / r.Width * 8;
        foreach (var ev in (Events ?? []).Where(ev => Math.Abs(ev.X - sec) <= tolEv).Take(8)) lines.Add("⚑ " + ev.Text);
        ToolTip = string.Join(Environment.NewLine, lines);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _cursorX = null;
        InvalidateVisual();
    }

    private static double NiceStep(double raw)
    {
        if (raw <= 0 || double.IsNaN(raw)) return 1;
        var mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var n = raw / mag;
        return (n <= 1 ? 1 : n <= 2 ? 2 : n <= 2.5 ? 2.5 : n <= 5 ? 5 : 10) * mag;
    }

    private static FormattedText Format(string s, Brush b, double dpi, double size, bool bold = false) =>
        new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal), size, b, dpi);

    private static void Text(DrawingContext dc, string s, Point at, Brush b, double dpi, double size, bool bold = false) =>
        dc.DrawText(Format(s, b, dpi, size, bold), at);

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
