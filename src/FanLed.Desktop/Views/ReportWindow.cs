using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FanLed.Desktop.Controls;

namespace FanLed.Desktop.Views;

public sealed record ReportSection(string Heading, IReadOnlyList<string> Lines);

/// <summary>Relatório modal do fluxo Simular → Validar → Aplicar: resultados concretos antes de confirmar (seção 12).</summary>
public sealed class ReportWindow : Window
{
    private ReportWindow(string title, string subtitle, IReadOnlyList<ReportSection> sections, string? primary,
        IReadOnlyList<ChartSeries>? chart, double chartSeconds, string chartUnit)
    {
        Title = title;
        Width = 860;
        Height = chart is { Count: > 0 } ? 720 : 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.FindResource("BgBrush");
        Foreground = (Brush)Application.Current.FindResource("TextBrush");
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12.5;
        ShowInTaskbar = false;

        var root = new DockPanel { Margin = new Thickness(20) };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold });
        header.Children.Add(new TextBlock { Text = subtitle, Foreground = (Brush)Application.Current.FindResource("DimBrush") });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        if (primary is not null)
        {
            var ok = new Button { Content = primary, Style = (Style)Application.Current.FindResource("AccentButton"), IsDefault = true };
            ok.Click += (_, _) => { DialogResult = true; };
            buttons.Children.Add(new Button { Content = "Cancelar", IsCancel = true, Style = (Style)Application.Current.FindResource("GhostButton") });
            buttons.Children.Add(ok);
        }
        else buttons.Children.Add(new Button { Content = "Fechar", IsCancel = true, IsDefault = true, Style = (Style)Application.Current.FindResource("GhostButton") });
        root.Children.Add(buttons);

        if (chart is { Count: > 0 })
        {
            var border = new Border { Style = (Style)Application.Current.FindResource("Card"), Height = 220 };
            border.Child = new TimeChart { Series = chart, WindowSeconds = Math.Max(10, chartSeconds), Unit = chartUnit, Title = "Saída simulada", YMin = 0, YMax = 100 };
            DockPanel.SetDock(border, Dock.Top);
            root.Children.Add(border);
        }

        var stack = new StackPanel();
        foreach (var s in sections)
        {
            var card = new Border { Style = (Style)Application.Current.FindResource("Card") };
            var inner = new StackPanel();
            inner.Children.Add(new TextBlock { Text = s.Heading, FontWeight = FontWeights.SemiBold, FontSize = 13.5, Margin = new Thickness(0, 0, 0, 6) });
            foreach (var l in s.Lines)
                inner.Children.Add(new TextBlock { Text = "•  " + l, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1),
                    Foreground = (Brush)Application.Current.FindResource("TextBrush") });
            card.Child = inner;
            stack.Children.Add(card);
        }
        root.Children.Add(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
    }

    public static bool Show(Window? owner, string title, string subtitle, IReadOnlyList<ReportSection> sections, string? primary = null,
        IReadOnlyList<ChartSeries>? chart = null, double chartSeconds = 600, string chartUnit = "")
    {
        var w = new ReportWindow(title, subtitle, sections, primary, chart, chartSeconds, chartUnit) { Owner = owner };
        return w.ShowDialog() == true;
    }
}
