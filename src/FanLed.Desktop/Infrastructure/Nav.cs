using System.Windows;

namespace FanLed.Desktop.Infrastructure;

/// <summary>Título de seção mostrado acima de um item da navegação lateral (ex.: "Avançado").</summary>
public static class Nav
{
    public static readonly DependencyProperty SectionProperty =
        DependencyProperty.RegisterAttached("Section", typeof(string), typeof(Nav), new PropertyMetadata(null));
    public static string? GetSection(DependencyObject o) => (string?)o.GetValue(SectionProperty);
    public static void SetSection(DependencyObject o, string? value) => o.SetValue(SectionProperty, value);
}
