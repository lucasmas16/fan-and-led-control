using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using FanLed.Desktop.ViewModels;
using FanLed.Storage;

namespace FanLed.Desktop.Views;

/// <summary>
/// Widget destacável, arrastável, sempre visível opcional (plano, seção 11).
/// Três variantes (expandido, compacto vertical, compacto horizontal), escala 100–250 %,
/// modo sem transparência e atalho Ctrl+Alt+Shift+F para alternar "cliques atravessam".
/// Continua visível com o painel fechado e não assume responsabilidade pelo controle.
/// </summary>
public partial class WidgetWindow : Window
{
    private const int GwlExStyle = -20, WsExTransparent = 0x20, WsExLayered = 0x80000, WsExToolWindow = 0x80;
    private const int WmHotkey = 0x0312, HotkeyId = 0xF1ED;
    private const uint ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModNoRepeat = 0x4000, VkF = 0x46;
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly LiveViewModel _vm;
    private readonly App _app;
    private bool _clickThrough;
    private IntPtr _hwnd;

    public WidgetWindow(LiveViewModel vm, App app)
    {
        InitializeComponent();
        _vm = vm;
        _app = app;
        DataContext = vm;
        ApplySettings();
        vm.WidgetSettingsChanged += OnSettingsChanged;
        IsVisibleChanged += (_, _) => vm.WidgetActive = IsVisible;
        Loaded += (_, _) => PlaceOnScreen();
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(_hwnd, GwlExStyle, GetWindowLong(_hwnd, GwlExStyle) | WsExToolWindow); // fora do Alt+Tab
            HotkeyRegistered = RegisterHotKey(_hwnd, HotkeyId, ModControl | ModAlt | ModShift | ModNoRepeat, VkF);
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        };
        Closed += (_, _) =>
        {
            vm.WidgetSettingsChanged -= OnSettingsChanged;
            if (_hwnd != IntPtr.Zero) UnregisterHotKey(_hwnd, HotkeyId);
        };
    }

    /// <summary>False se outro programa já usa Ctrl+Alt+Shift+F (a bandeja continua como recuperação).</summary>
    public bool HotkeyRegistered { get; private set; }

    /// <summary>Disparado quando "cliques atravessam" muda (bandeja atualiza aviso).</summary>
    public event Action<bool>? ClickThroughChanged;

    /// <summary>Cliques atravessam o widget. Recuperação: menu da bandeja ou Ctrl+Alt+Shift+F.</summary>
    public bool ClickThrough
    {
        get => _clickThrough;
        set
        {
            if (_clickThrough == value) return;
            _clickThrough = value;
            if (_hwnd != IntPtr.Zero)
            {
                var style = GetWindowLong(_hwnd, GwlExStyle);
                style = value ? style | WsExTransparent | WsExLayered : style & ~WsExTransparent;
                SetWindowLong(_hwnd, GwlExStyle, style);
            }
            ClickThroughChanged?.Invoke(value);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            ClickThrough = !ClickThrough;
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void OnSettingsChanged()
    {
        ApplySettings();
        // A troca de variante/escala muda o tamanho: mantém o widget inteiro dentro da área visível.
        Dispatcher.BeginInvoke(KeepInsideScreen, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void ApplySettings()
    {
        Topmost = _vm.Topmost;
        Opacity = _vm.NoTransparency ? 1 : Math.Clamp(_vm.WidgetOpacity, 0.3, 1);
        var pin = _vm.Topmost ? "" : "";
        var tip = _vm.Topmost ? "Sempre no topo (clique para soltar)" : "Fixar sempre no topo";
        foreach (var b in new[] { PinButton, PinButton2 })
        {
            b.Content = pin;
            b.ToolTip = tip;
            b.Foreground = _vm.Topmost ? (System.Windows.Media.Brush)FindResource("AccentBrush") : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB8, 0xC0, 0xCC));
        }
    }

    private void PlaceOnScreen()
    {
        var s = _app.Host.Settings.Widget;
        var vs = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        // Não prender a janela em um monitor desconectado.
        if (s.Left is double l && s.Top is double t && vs.Contains(new Point(l + 40, t + 20)))
        {
            Left = l; Top = t;
        }
        else
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - ActualWidth - 16;
            Top = wa.Bottom - ActualHeight - 16;
        }
        KeepInsideScreen();
    }

    private void KeepInsideScreen()
    {
        if (!IsLoaded) return;
        var vs = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (Left + ActualWidth > vs.Right) Left = Math.Max(vs.Left, vs.Right - ActualWidth - 8);
        if (Top + ActualHeight > vs.Bottom) Top = Math.Max(vs.Top, vs.Bottom - ActualHeight - 8);
        if (Left < vs.Left) Left = vs.Left;
        if (Top < vs.Top) Top = vs.Top;
    }

    public void SavePosition()
    {
        var s = _app.Host.Settings.Widget;
        s.Left = Left;
        s.Top = Top;
        _app.Host.SaveSettings();
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed || IsInsideButton(e.OriginalSource as DependencyObject)) return;
        DragMove();
        SavePosition();
    }

    private static bool IsInsideButton(DependencyObject? d)
    {
        while (d is not null)
        {
            if (d is System.Windows.Controls.Primitives.ButtonBase) return true;
            d = d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    private void OnOpenPanel(object sender, RoutedEventArgs e) => _app.OpenPanel();
    private void OnSettings(object sender, RoutedEventArgs e) => _app.OpenPanel(Pages.Settings);
    private void OnTogglePin(object sender, RoutedEventArgs e) => _vm.Topmost = !_vm.Topmost;
    private void OnHide(object sender, RoutedEventArgs e) => _app.ToggleWidget();

    private void OnCycleLayout(object sender, RoutedEventArgs e) => _vm.Layout = _vm.Layout switch
    {
        WidgetLayout.Expanded => WidgetLayout.Vertical,
        WidgetLayout.Vertical => WidgetLayout.Horizontal,
        _ => WidgetLayout.Expanded,
    };
}
