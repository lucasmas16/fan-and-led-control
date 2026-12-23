using System.IO;
using System.Windows;
using System.Windows.Threading;
using FanLed.Desktop.Services;
using FanLed.Desktop.ViewModels;
using FanLed.Desktop.Views;
using FanLed.Storage;

namespace FanLed.Desktop;

public partial class App : Application
{
    private Mutex? _mutex;
    private MonitoringHost? _host;
    private TrayIcon? _tray;
    private WidgetWindow? _widget;
    private MainWindow? _main;
    private bool _quitting;
    public bool Quitting => _quitting;

    public LiveViewModel? Live { get; private set; }
    public MonitoringHost Host => _host!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;

        _mutex = new Mutex(false, @"Local\FanLedControl.SingleInstance");
        var wait = e.Args.Contains("--elevated-restart") ? TimeSpan.FromSeconds(10) : TimeSpan.Zero;
        bool owned;
        try { owned = _mutex.WaitOne(wait); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned)
        {
            if (e.Args.Contains("--autostart")) { Shutdown(); return; } // logon com o app já aberto: sai em silêncio
            MessageBox.Show("O Fan & LED Control já está em execução (veja o ícone na bandeja).", "Fan & LED Control");
            Shutdown();
            return;
        }

        var firstRun = !File.Exists(AppPaths.Settings);
        _host = new MonitoringHost();
        Live = new LiveViewModel(_host);
        _host.Updated += state => Dispatcher.BeginInvoke(() =>
        {
            if (_quitting) return;
            Live.Update(state);
            _main?.Vm.OnHostUpdated();
            _tray?.SetText(Live.TrayText);
            var cpu = Live.Rows.FirstOrDefault(r => r.Role == FanLed.Domain.ThermalRole.Cpu);
            _tray?.SetTemperature(cpu?.Current, (cpu?.ValueBrush as System.Windows.Media.SolidColorBrush)?.Color);
        });
        _host.Start();
        Live.Prefill();
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _tray = new TrayIcon(this);
        _widget = new WidgetWindow(Live, this);
        if (_host.Settings.Widget.Visible) _widget.Show();
        if (firstRun || e.Args.Contains("--panel") || e.Args.Contains("--elevated-restart")) OpenPanel();
    }

    public void OpenPanel(int tab = 0)
    {
        if (_main is null)
        {
            _main = new MainWindow(new MainViewModel(_host!, Live!));
            _main.Closed += (_, _) => _main = null;
            _main.Show();
        }
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.SelectTab(tab);
        _main.Activate();
    }

    public void ToggleWidget()
    {
        if (_widget is null) return;
        if (_widget.IsVisible) _widget.Hide(); else _widget.Show();
        _host!.Settings.Widget.Visible = _widget.IsVisible;
        _host.SaveSettings();
    }

    public bool WidgetTopmost
    {
        get => Live!.Topmost;
        set => Live!.Topmost = value; // o widget reaplica via WidgetSettingsChanged
    }

    public bool WidgetClickThrough
    {
        get => _widget?.ClickThrough ?? false;
        set { if (_widget is not null) _widget.ClickThrough = value; }
    }

    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend) _host?.Suspend();
        else if (e.Mode == Microsoft.Win32.PowerModes.Resume) _host?.Resume();
    }

    public void ActivateProfile(string id)
    {
        var p = _host!.Profiles.LoadAll().FirstOrDefault(x => x.Id == id);
        if (p is not null) _host.ApplyProfile(p);
    }

    public void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _widget?.SavePosition();
        _tray?.Dispose();
        _main?.Close();
        _widget?.Close();
        if (_host is not null)
        {
            try { Task.Run(async () => await _host.DisposeAsync()).Wait(TimeSpan.FromSeconds(5)); } catch { }
        }
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        Shutdown();
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Logs);
            File.AppendAllText(Path.Combine(AppPaths.Logs, "erros.log"), $"[{DateTime.Now:O}] {e.Exception}\n\n");
            _host?.History?.Event("erro-ui", e.Exception.Message);
        }
        catch { }
        // Falha da interface não interrompe o ciclo térmico (que roda em outra thread).
        MessageBox.Show(e.Exception.Message, "Erro na interface", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
