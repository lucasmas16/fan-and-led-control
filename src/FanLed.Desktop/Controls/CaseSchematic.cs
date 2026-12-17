using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace FanLed.Desktop.Controls;

/// <summary>
/// Esquema ilustrativo do NZXT H9 Elite desta máquina (plano, seções 4, 10 e 12): radiador do A15 no topo
/// (exaustão), 3 fans na base e 3 na lateral (entrada), 1 traseira (exaustão), placa, bloco A15, RAM e GPU.
/// Cada zona recebe uma cor (demanda do grupo ou cor de iluminação) e um rótulo opcional.
/// Chaves aceitas: radiador, base, lateral, traseira, bomba|a15, memorias, placa, gpu; "gabinete" vale para todas as fans.
/// </summary>
public sealed class CaseSchematic : FrameworkElement
{
    private const double W = 470, H = 330;

    public static readonly DependencyProperty ZoneBrushesProperty = Reg(nameof(ZoneBrushes), typeof(IReadOnlyDictionary<string, Brush>));
    public static readonly DependencyProperty LabelsProperty = Reg(nameof(Labels), typeof(IReadOnlyDictionary<string, string>));
    public static readonly DependencyProperty ShowFlowProperty = DependencyProperty.Register(nameof(ShowFlow), typeof(bool), typeof(CaseSchematic),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    private static DependencyProperty Reg(string n, Type t) =>
        DependencyProperty.Register(n, t, typeof(CaseSchematic), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyDictionary<string, Brush>? ZoneBrushes { get => (IReadOnlyDictionary<string, Brush>?)GetValue(ZoneBrushesProperty); set => SetValue(ZoneBrushesProperty, value); }
    public IReadOnlyDictionary<string, string>? Labels { get => (IReadOnlyDictionary<string, string>?)GetValue(LabelsProperty); set => SetValue(LabelsProperty, value); }
    /// <summary>Setas de fluxo de ar (entrada/saída).</summary>
    public bool ShowFlow { get => (bool)GetValue(ShowFlowProperty); set => SetValue(ShowFlowProperty, value); }

    private static readonly Brush Idle = Frozen(Color.FromRgb(0x4A, 0x52, 0x60));
    private static readonly Brush CaseFill = Frozen(Color.FromRgb(0x10, 0x14, 0x1A));
    private static readonly Brush CaseStroke = Frozen(Color.FromRgb(0x3A, 0x42, 0x50));
    private static readonly Brush BoardFill = Frozen(Color.FromRgb(0x17, 0x1C, 0x24));
    private static readonly Brush Blade = Frozen(Color.FromRgb(0x2E, 0x35, 0x40));
    private static readonly Brush LabelBg = Frozen(Color.FromArgb(0xD8, 0x0F, 0x13, 0x18));
    private static readonly Brush TextBrush = Frozen(Color.FromRgb(0xE6, 0xEA, 0xF0));
    private static readonly Brush DimBrush = Frozen(Color.FromRgb(0x8A, 0x94, 0xA6));
    private static readonly Brush Flow = Frozen(Color.FromArgb(0x90, 0x8A, 0x94, 0xA6));

    protected override Size MeasureOverride(Size available)
    {
        var w = double.IsInfinity(available.Width) ? W : available.Width;
        var h = double.IsInfinity(available.Height) ? w * H / W : Math.Min(available.Height, w * H / W);
        return new Size(w, h);
    }

    private Brush Zone(params string[] keys)
    {
        var map = ZoneBrushes;
        if (map is null) return Idle;
        foreach (var k in keys) if (map.TryGetValue(k, out var b) && b is not null) return b;
        return Idle;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var k = Math.Min(ActualWidth / W, ActualHeight / H);
        dc.PushTransform(new TranslateTransform((ActualWidth - W * k) / 2, (ActualHeight - H * k) / 2));
        dc.PushTransform(new ScaleTransform(k, k));
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Gabinete de duas câmaras (vista pelo vidro).
        dc.DrawRoundedRectangle(CaseFill, new Pen(CaseStroke, 2), new Rect(8, 8, 454, 314), 10, 10);
        dc.DrawLine(new Pen(CaseStroke, 1.5) { DashStyle = DashStyles.Dash }, new Point(372, 14), new Point(372, 316));

        // Placa-mãe.
        var placa = Zone("placa");
        dc.DrawRoundedRectangle(BoardFill, new Pen(placa, 2), new Rect(64, 74, 272, 178), 6, 6);
        Glow(dc, placa, new Rect(64, 74, 272, 178), 6);

        // RAM (2 módulos).
        var ram = Zone("memorias");
        for (int i = 0; i < 2; i++)
        {
            var rr = new Rect(222 + i * 14, 88, 9, 70);
            dc.DrawRoundedRectangle(BoardFill, new Pen(ram, 2), rr, 2, 2);
            dc.DrawRectangle(WithAlpha(ram, 0.55), null, new Rect(rr.X + 2, rr.Y + 2, 5, 8));
        }

        // GPU.
        var gpu = Zone("gpu");
        var gr = new Rect(78, 182, 246, 34);
        dc.DrawRoundedRectangle(Frozen(Color.FromRgb(0x1A, 0x1F, 0x28)), new Pen(gpu, 2), gr, 5, 5);
        dc.DrawLine(new Pen(WithAlpha(gpu, 0.8), 3), new Point(96, 206), new Point(306, 206));
        Fan(dc, new Point(140, 199), 11, gpu, false);
        Fan(dc, new Point(262, 199), 11, gpu, false);

        // Bloco A15 e mangueiras para o radiador.
        var pump = Zone("bomba", "a15");
        var hose = new Pen(Frozen(Color.FromRgb(0x26, 0x2C, 0x36)), 5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        dc.DrawLine(hose, new Point(160, 98), new Point(160, 58));
        dc.DrawLine(hose, new Point(184, 98), new Point(184, 58));
        dc.DrawRoundedRectangle(Frozen(Color.FromRgb(0x1A, 0x1F, 0x28)), new Pen(pump, 2.5), new Rect(148, 96, 48, 48), 9, 9);
        dc.DrawEllipse(null, new Pen(pump, 2), new Point(172, 120), 14, 14);
        Glow(dc, pump, new Rect(148, 96, 48, 48), 9);

        // Radiador no topo: 3 fans (exaustão).
        var rad = Zone("radiador", "gabinete");
        dc.DrawRoundedRectangle(Frozen(Color.FromRgb(0x18, 0x1D, 0x25)), new Pen(CaseStroke, 1), new Rect(58, 16, 282, 44), 6, 6);
        foreach (var x in new[] { 104.0, 199, 294 }) Fan(dc, new Point(x, 38), 18, rad, true);

        // Base: 3 fans (entrada).
        var baseB = Zone("base", "gabinete");
        foreach (var x in new[] { 104.0, 199, 294 }) Fan(dc, new Point(x, 290), 18, baseB, true);

        // Lateral: 3 fans (entrada) na câmara traseira.
        var lat = Zone("lateral", "gabinete");
        foreach (var y in new[] { 92.0, 160, 228 }) Fan(dc, new Point(417, y), 22, lat, true);

        // Traseira: 1 fan (exaustão).
        var rear = Zone("traseira", "gabinete");
        Fan(dc, new Point(34, 110), 18, rear, true);

        if (ShowFlow)
        {
            Arrow(dc, new Point(199, 14), new Point(199, 0));      // topo: saída
            Arrow(dc, new Point(199, 330), new Point(199, 312));    // base: entrada
            Arrow(dc, new Point(470, 160), new Point(446, 160));    // lateral: entrada
            Arrow(dc, new Point(14, 110), new Point(0, 110));       // traseira: saída
        }

        // Rótulos.
        var labels = Labels;
        if (labels is not null)
        {
            Label(dc, labels, "radiador", new Point(346, 22), dpi, false);
            Label(dc, labels, "base", new Point(320, 276), dpi, false);
            Label(dc, labels, "lateral", new Point(366, 252), dpi, true);
            Label(dc, labels, "traseira", new Point(14, 134), dpi, false);
            Label(dc, labels, "bomba", new Point(202, 112), dpi, false);
            Label(dc, labels, "a15", new Point(202, 112), dpi, false);
            Label(dc, labels, "memorias", new Point(254, 96), dpi, false);
            Label(dc, labels, "gpu", new Point(84, 222), dpi, false);
            Label(dc, labels, "placa", new Point(70, 178), dpi, false);
        }
        dc.Pop();
        dc.Pop();
    }

    private static void Fan(DrawingContext dc, Point c, double r, Brush ring, bool glow)
    {
        if (glow) dc.DrawEllipse(WithAlpha(ring, 0.18), null, c, r + 4, r + 4);
        dc.DrawEllipse(Frozen(Color.FromRgb(0x14, 0x18, 0x1F)), new Pen(ring, r > 15 ? 3 : 2), c, r, r);
        for (int i = 0; i < 5; i++)
        {
            var a = i * Math.PI * 2 / 5;
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                var p0 = new Point(c.X + Math.Cos(a) * r * 0.22, c.Y + Math.Sin(a) * r * 0.22);
                var p1 = new Point(c.X + Math.Cos(a + 0.5) * r * 0.85, c.Y + Math.Sin(a + 0.5) * r * 0.85);
                var p2 = new Point(c.X + Math.Cos(a + 1.0) * r * 0.55, c.Y + Math.Sin(a + 1.0) * r * 0.55);
                ctx.BeginFigure(p0, true, true);
                ctx.QuadraticBezierTo(p1, p2, true, true);
            }
            dc.DrawGeometry(Blade, null, g);
        }
        dc.DrawEllipse(Frozen(Color.FromRgb(0x22, 0x28, 0x32)), null, c, r * 0.22, r * 0.22);
    }

    private static void Glow(DrawingContext dc, Brush b, Rect r, double radius)
    {
        var inflated = r; inflated.Inflate(3, 3);
        dc.DrawRoundedRectangle(null, new Pen(WithAlpha(b, 0.18), 4), inflated, radius + 2, radius + 2);
    }

    private static void Arrow(DrawingContext dc, Point from, Point to)
    {
        var pen = new Pen(Flow, 1.6) { EndLineCap = PenLineCap.Round };
        dc.DrawLine(pen, from, to);
        var v = to - from; v.Normalize();
        var n = new Vector(-v.Y, v.X);
        dc.DrawLine(pen, to, to - v * 5 + n * 4);
        dc.DrawLine(pen, to, to - v * 5 - n * 4);
    }

    private static void Label(DrawingContext dc, IReadOnlyDictionary<string, string> labels, string key, Point at, double dpi, bool center)
    {
        if (!labels.TryGetValue(key, out var text) || string.IsNullOrWhiteSpace(text)) return;
        var lines = text.Split('\n');
        var fts = lines.Select((l, i) => new FormattedText(l, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, i == 0 ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
            i == 0 ? 11 : 10, i == 0 ? TextBrush : DimBrush, dpi)).ToList();
        var w = fts.Max(f => f.Width) + 10;
        var h = fts.Sum(f => f.Height) + 6;
        var x = center ? at.X - w / 2 + 50 : at.X;
        dc.DrawRoundedRectangle(LabelBg, null, new Rect(x, at.Y, w, h), 4, 4);
        var y = at.Y + 3;
        foreach (var f in fts) { dc.DrawText(f, new Point(x + 5, y)); y += f.Height; }
    }

    private static Brush WithAlpha(Brush b, double o)
    {
        if (b is SolidColorBrush s) return Frozen(Color.FromArgb((byte)(o * 255), s.Color.R, s.Color.G, s.Color.B));
        var c = b.Clone(); c.Opacity = o; c.Freeze(); return c;
    }

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
