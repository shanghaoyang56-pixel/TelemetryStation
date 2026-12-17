using System.Windows;
using TelemetryStation.App.ViewModels;

namespace TelemetryStation.App.Views;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
