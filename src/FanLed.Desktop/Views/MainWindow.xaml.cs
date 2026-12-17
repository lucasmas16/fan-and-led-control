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
        Closed += (_, _) => { vm.NavigateRequested -= SelectTab; vm.SetLightingVisible(false); };
    }

    public MainViewModel Vm { get; }

    public void SelectTab(int index)
    {
        if (index >= 0 && index < Tabs.Items.Count) Tabs.SelectedIndex = index;
    }

    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, Tabs)) return;
        Vm.SetLightingVisible(Tabs.SelectedIndex == Pages.Lighting);
    }

    private void OnCurveEdited(object? sender, EventArgs e) => Vm.DraftEdited();

    private void OnDraftFieldChanged(object sender, RoutedEventArgs e) =>
        Dispatcher.BeginInvoke(Vm.DraftEdited, DispatcherPriority.Background);

    // Após a edição da célula ser confirmada no objeto, revalida e recalcula.
    private void OnGridEdited(object? sender, DataGridCellEditEndingEventArgs e) =>
        Dispatcher.BeginInvoke(Vm.DraftEdited, DispatcherPriority.Background);
}
