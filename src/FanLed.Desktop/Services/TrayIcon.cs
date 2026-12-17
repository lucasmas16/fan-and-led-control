using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using FanLed.Desktop.ViewModels;
using Forms = System.Windows.Forms;

namespace FanLed.Desktop.Services;

/// <summary>Ícone da bandeja: temperatura da CPU no próprio ícone; abrir painel, widget, perfil, sair.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly App _app;
    private Icon _image;
    private string _shown = "";
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);

    public TrayIcon(App app)
    {
        _app = app;
        _image = CreateIcon();
        _icon = new Forms.NotifyIcon { Icon = _image, Text = "Fan & LED Control", Visible = true };
        _icon.DoubleClick += (_, _) => _app.OpenPanel();
        _icon.ContextMenuStrip = new Forms.ContextMenuStrip();
        _icon.ContextMenuStrip.Opening += (_, _) => BuildMenu();
        BuildMenu();
    }

    private void BuildMenu()
    {
        var m = _icon.ContextMenuStrip!;
        m.Items.Clear();
        m.Items.Add("Abrir painel", null, (_, _) => _app.OpenPanel());
        m.Items.Add("Mostrar/ocultar widget", null, (_, _) => _app.ToggleWidget());
        m.Items.Add(new Forms.ToolStripMenuItem("Widget sempre no topo", null, (_, _) => _app.WidgetTopmost = !_app.WidgetTopmost) { Checked = _app.WidgetTopmost });
        m.Items.Add(new Forms.ToolStripMenuItem("Widget: cliques atravessam (desmarque aqui para recuperar)", null,
            (_, _) => _app.WidgetClickThrough = !_app.WidgetClickThrough) { Checked = _app.WidgetClickThrough });

        var profiles = new Forms.ToolStripMenuItem("Perfil (simulação)");
        foreach (var p in _app.Host.Profiles.LoadAll())
        {
            var id = p.Id;
            profiles.DropDownItems.Add(new Forms.ToolStripMenuItem($"{p.Name} v{p.Version}", null, (_, _) => _app.ActivateProfile(id))
                { Checked = _app.Host.Profile.Id == p.Id });
        }
        m.Items.Add(profiles);
        m.Items.Add("Histórico e eventos", null, (_, _) => _app.OpenPanel(Pages.History));
        m.Items.Add("Configurações", null, (_, _) => _app.OpenPanel(Pages.Settings));
        m.Items.Add(new Forms.ToolStripSeparator());
        m.Items.Add("Sair", null, (_, _) => _app.Quit());
    }

    public void SetText(string text) => _icon.Text = text.Length > 63 ? text[..63] : text;

    /// <summary>Mostra a temperatura da CPU no ícone (seção 11); sem leitura volta ao ícone da ventoinha.</summary>
    public void SetTemperature(double? celsius, System.Windows.Media.Color? color)
    {
        var key = celsius is double c ? $"{Math.Round(c):0}|{color}" : "fan";
        if (key == _shown) return;
        _shown = key;
        var next = celsius is double v ? CreateTemperatureIcon(v, color) : CreateIcon();
        var old = _image;
        _image = next;
        _icon.Icon = next;
        Release(old);
    }

    private static Icon CreateTemperatureIcon(double celsius, System.Windows.Media.Color? color)
    {
        var text = Math.Clamp(Math.Round(celsius), 0, 199).ToString("0");
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(0x17, 0x1C, 0x24));
            using var path = RoundRect(new RectangleF(0, 0, 32, 32), 7);
            g.FillPath(bg, path);
            var c = color ?? System.Windows.Media.Color.FromRgb(0x4F, 0xC3, 0xF7);
            using var fg = new SolidBrush(Color.FromArgb(c.R, c.G, c.B));
            using var font = new Font("Segoe UI", text.Length >= 3 ? 13f : 18f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(text, font, fg, new RectangleF(-2, 0, 36, 33), fmt);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    private static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        var d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // Icon.FromHandle não assume a posse do HICON: libera explicitamente para não vazar handles a cada troca.
    private static void Release(Icon icon)
    {
        var h = icon.Handle;
        icon.Dispose();
        DestroyIcon(h);
    }

    private static Icon CreateIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(0x17, 0x1C, 0x24));
            g.FillEllipse(bg, 1, 1, 30, 30);
            using var ring = new Pen(Color.FromArgb(0x4F, 0xC3, 0xF7), 3);
            g.DrawEllipse(ring, 3, 3, 26, 26);
            using var blade = new SolidBrush(Color.FromArgb(0xFF, 0xA0, 0x00));
            for (int i = 0; i < 3; i++)
            {
                g.TranslateTransform(16, 16);
                g.RotateTransform(120 * i);
                g.FillEllipse(blade, -3, -12, 7, 12);
                g.ResetTransform();
            }
            g.FillEllipse(Brushes.White, 13, 13, 6, 6);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        Release(_image);
    }
}
