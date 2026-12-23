using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using FanLed.Domain;

namespace FanLed.Desktop.Controls;

/// <summary>
/// Editor de curvas: cada curva com sua cor e marcador na SUA temperatura atual (plano, seção 8).
/// Arraste pontos da curva selecionada; duplo clique adiciona; botão direito remove.
/// A edição mantém temperaturas crescentes e demanda monotônica.
/// </summary>
public sealed class CurveEditor : FrameworkElement
{
    private const double PadLeft = 44, PadRight = 14, PadTop = 12, PadBottom = 30;
    private int _dragIndex = -1;

    public static readonly DependencyProperty CurvesProperty = Register(nameof(Curves), typeof(IEnumerable<CurveDefinition>), null);
    public static readonly DependencyProperty SelectedCurveProperty = Register(nameof(SelectedCurve), typeof(CurveDefinition), null, twoWay: true);
    public static readonly DependencyProperty MarkersProperty = Register(nameof(Markers), typeof(IReadOnlyDictionary<string, double?>), null);
    public static readonly DependencyProperty RevisionProperty = Register(nameof(Revision), typeof(int), 0);

    private static DependencyProperty Register(string name, Type type, object? defaultValue, bool twoWay = false) =>
        DependencyProperty.Register(name, type, typeof(CurveEditor),
            new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender
                | (twoWay ? FrameworkPropertyMetadataOptions.BindsTwoWayByDefault : FrameworkPropertyMetadataOptions.None)));

    public IEnumerable<CurveDefinition>? Curves { get => (IEnumerable<CurveDefinition>?)GetValue(CurvesProperty); set => SetValue(CurvesProperty, value); }
    public CurveDefinition? SelectedCurve { get => (CurveDefinition?)GetValue(SelectedCurveProperty); set => SetValue(SelectedCurveProperty, value); }
    /// <summary>curveId → temperatura efetiva atual (após filtro/histerese).</summary>
    public IReadOnlyDictionary<string, double?>? Markers { get => (IReadOnlyDictionary<string, double?>?)GetValue(MarkersProperty); set => SetValue(MarkersProperty, value); }
    /// <summary>Incrementar força redesenho quando os pontos mudam fora do controle.</summary>
    public int Revision { get => (int)GetValue(RevisionProperty); set => SetValue(RevisionProperty, value); }

    public double XMin { get; set; } = 20;
    public double XMax { get; set; } = 100;

    public event EventHandler? CurveEdited;

    public CurveEditor()
    {
        Focusable = true;
        Cursor = Cursors.Cross;
    }

    private Rect Plot => new(PadLeft, PadTop, Math.Max(1, ActualWidth - PadLeft - PadRight), Math.Max(1, ActualHeight - PadTop - PadBottom));
    private Point ToScreen(double t, double d) { var r = Plot; return new(r.Left + (t - XMin) / (XMax - XMin) * r.Width, r.Bottom - d / 100 * r.Height); }
    private (double t, double d) FromScreen(Point p) { var r = Plot; return (XMin + (p.X - r.Left) / r.Width * (XMax - XMin), (r.Bottom - p.Y) / r.Height * 100); }

    protected override void OnRender(DrawingContext dc)
    {
        var r = Plot;
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x1F)), null, new Rect(0, 0, ActualWidth, ActualHeight));
        var grid = new Pen(new SolidColorBrush(Color.FromRgb(0x2A, 0x31, 0x3C)), 1);
        var label = new SolidColorBrush(Color.FromRgb(0x9A, 0xA6, 0xB8));
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        for (double t = XMin; t <= XMax + 0.01; t += 10)
        {
            var a = ToScreen(t, 0); var b = ToScreen(t, 100);
            dc.DrawLine(grid, a, b);
            Text(dc, $"{t:0}°", new Point(a.X - 8, r.Bottom + 6), label, dpi);
        }
        for (double d = 0; d <= 100.01; d += 20)
        {
            var a = ToScreen(XMin, d); var b = ToScreen(XMax, d);
            dc.DrawLine(grid, a, b);
            Text(dc, $"{d:0}%", new Point(4, a.Y - 8), label, dpi);
        }

        var curves = Curves?.ToList() ?? [];
        _labels.Clear();
        foreach (var c in curves.Where(c => c != SelectedCurve)) DrawCurve(dc, c, false, dpi);
        if (SelectedCurve is not null) DrawCurve(dc, SelectedCurve, true, dpi);
        PlaceLabels(dc);
    }

    // Rótulos dos marcadores: desenhados por último, com fundo, e empurrados para baixo quando um cobriria o outro.
    private readonly List<(FormattedText Text, Point At)> _labels = [];
    private void PlaceLabels(DrawingContext dc)
    {
        var placed = new List<Rect>();
        foreach (var (text, at) in Enumerable.Reverse(_labels))
        {
            var box = new Rect(Math.Min(at.X, Plot.Right - text.Width - 8), Math.Max(Plot.Top, at.Y), text.Width + 8, text.Height + 2);
            for (int i = 0; i < 12 && placed.Any(p => p.IntersectsWith(box)); i++) box.Y += box.Height;
            if (box.Bottom > Plot.Bottom) { box.Y = Math.Max(Plot.Top, at.Y); while (box.Y > Plot.Top && placed.Any(p => p.IntersectsWith(box))) box.Y -= box.Height; }
            placed.Add(box);
            dc.DrawRoundedRectangle(LabelBack, null, box, 4, 4);
            dc.DrawText(text, new Point(box.X + 4, box.Y + 1));
        }
    }
    private static readonly Brush LabelBack = new SolidColorBrush(Color.FromArgb(0xD8, 0x14, 0x18, 0x1F));

    private void DrawCurve(DrawingContext dc, CurveDefinition c, bool selected, double dpi)
    {
        if (c.Points.Count == 0) return;
        var color = ColorHex.TryParse(c.ColorHex, out var rgb) ? Color.FromRgb(rgb.R, rgb.G, rgb.B) : Colors.White;
        var brush = new SolidColorBrush(color);
        var pen = new Pen(brush, selected ? 2.6 : 1.4) { DashStyle = selected ? DashStyles.Solid : DashStyles.Dash };

        var pts = c.Points.OrderBy(p => p.Temperature).ToList();
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(ToScreen(XMin, pts[0].Demand), false, false);
            foreach (var p in pts) ctx.LineTo(ToScreen(Math.Clamp(p.Temperature, XMin, XMax), p.Demand), true, true);
            ctx.LineTo(ToScreen(XMax, pts[^1].Demand), true, true);
        }
        dc.DrawGeometry(null, pen, geo);

        if (selected)
            foreach (var p in pts)
            {
                var s = ToScreen(p.Temperature, p.Demand);
                dc.DrawEllipse(Brushes.White, new Pen(brush, 2), s, 5, 5);
            }

        if (Markers is not null && Markers.TryGetValue(c.Id, out var temp) && temp is double t)
        {
            var curve = new FanCurve(pts, requireMonotonic: false);
            var d = curve.Evaluate(t);
            var s = ToScreen(Math.Clamp(t, XMin, XMax), d);
            var dash = new Pen(brush, 1) { DashStyle = DashStyles.Dot };
            dc.DrawLine(dash, new Point(s.X, Plot.Bottom), s);
            dc.DrawEllipse(brush, new Pen(Brushes.Black, 1), s, 6, 6);
            _labels.Add((new FormattedText($"{c.Name.Split(' ')[0]} {t:0}° → {d:0}%", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 12, brush, dpi), new Point(s.X + 9, s.Y - 20)));
        }
    }

    private static void Text(DrawingContext dc, string s, Point at, Brush brush, double dpi) =>
        dc.DrawText(new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, brush, dpi), at);

    private int HitPoint(Point p)
    {
        if (SelectedCurve is null) return -1;
        for (int i = 0; i < SelectedCurve.Points.Count; i++)
        {
            var s = ToScreen(SelectedCurve.Points[i].Temperature, SelectedCurve.Points[i].Demand);
            if ((s - p).Length <= 9) return i;
        }
        return -1;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var p = e.GetPosition(this);
        if (e.ClickCount == 2 && SelectedCurve is not null && HitPoint(p) < 0)
        {
            AddPoint(p);
            e.Handled = true;
            return;
        }
        _dragIndex = HitPoint(p);
        if (_dragIndex >= 0) { CaptureMouse(); e.Handled = true; }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        Cursor = _dragIndex >= 0 || HitPoint(p) >= 0 ? Cursors.Hand : Cursors.Cross;
        if (_dragIndex < 0 || SelectedCurve is null) return;

        var pts = SelectedCurve.Points;
        var (t, d) = FromScreen(p);
        double tMin = _dragIndex > 0 ? pts[_dragIndex - 1].Temperature + 0.5 : 0;
        double tMax = _dragIndex < pts.Count - 1 ? pts[_dragIndex + 1].Temperature - 0.5 : 120;
        double dMin = _dragIndex > 0 ? pts[_dragIndex - 1].Demand : 0;
        double dMax = _dragIndex < pts.Count - 1 ? pts[_dragIndex + 1].Demand : 100;
        t = Math.Clamp(Math.Round(t * 2) / 2, tMin, tMax);
        d = Math.Clamp(Math.Round(d * 2) / 2, dMin, dMax);
        pts[_dragIndex] = new CurvePoint(t, d);
        InvalidateVisual();
        CurveEdited?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_dragIndex >= 0) { _dragIndex = -1; ReleaseMouseCapture(); }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        var i = HitPoint(e.GetPosition(this));
        if (i >= 0 && SelectedCurve is { Points.Count: > 2 })
        {
            SelectedCurve.Points.RemoveAt(i);
            InvalidateVisual();
            CurveEdited?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    private void AddPoint(Point p)
    {
        var pts = SelectedCurve!.Points;
        var (t, d) = FromScreen(p);
        t = Math.Round(t * 2) / 2;
        if (pts.Any(x => Math.Abs(x.Temperature - t) < 0.5)) return;
        var idx = pts.FindIndex(x => x.Temperature > t);
        if (idx < 0) idx = pts.Count;
        double dMin = idx > 0 ? pts[idx - 1].Demand : 0;
        double dMax = idx < pts.Count ? pts[idx].Demand : 100;
        pts.Insert(idx, new CurvePoint(t, Math.Clamp(Math.Round(d * 2) / 2, dMin, dMax)));
        InvalidateVisual();
        CurveEdited?.Invoke(this, EventArgs.Empty);
    }
}
