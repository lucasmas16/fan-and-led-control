using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FanLed.Desktop.ViewModels;

namespace FanLed.Desktop.Views;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        Vm = vm;
        DataContext = vm;
        vm.NavigateRequested += SelectTab;
        StateChanged += (_, _) => ReportPage();
        Closing += (_, e) => e.Cancel = Application.Current is App { Quitting: false } && !vm.ConfirmDiscard();
        Closed += (_, _) => { vm.NavigateRequested -= SelectTab; vm.SetPage(-1); };
        ReportPage();
    }

    public MainViewModel Vm { get; }

    public void SelectTab(int index)
    {
        if (index >= 0 && index < Tabs.Items.Count) Tabs.SelectedIndex = index;
    }

    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, Tabs)) return;
        ReportPage();
    }

    // Minimizada, a janela não precisa recalcular nada.
    private void ReportPage() => Vm?.SetPage(WindowState == WindowState.Minimized ? -1 : Tabs.SelectedIndex);

    private void OnCurveEdited(object? sender, EventArgs e) => Vm.DraftEdited();

    private void OnDraftFieldChanged(object sender, RoutedEventArgs e) =>
        Dispatcher.BeginInvoke(Vm.DraftEdited, DispatcherPriority.Background);

    // Após a edição da célula ser confirmada no objeto, revalida e recalcula.
    private void OnGridEdited(object? sender, DataGridCellEditEndingEventArgs e) =>
        Dispatcher.BeginInvoke(Vm.DraftEdited, DispatcherPriority.Background);
}
