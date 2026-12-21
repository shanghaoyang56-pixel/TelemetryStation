using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using TelemetryStation.App.ViewModels;

namespace TelemetryStation.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;

        // 曲线控件只在 View 里操作：ViewModel 推数据，View 画图。
        _viewModel.TelemetryBatch += ChartView.Append;
        _viewModel.ChartClearRequested += ChartView.Clear;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ChartView.WindowSeconds = _viewModel.ChartWindowSeconds;
        _viewModel.History.HistoryLoaded += HistoryChart.LoadHistory;

        // 原始帧列表自动滚到最新一行。
        ((INotifyCollectionChanged)RawFrameList.Items).CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Add && RawFrameList.Items.Count > 0)
            {
                RawFrameList.ScrollIntoView(RawFrameList.Items[RawFrameList.Items.Count - 1]);
            }
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ChartWindowSeconds))
        {
            ChartView.WindowSeconds = _viewModel.ChartWindowSeconds;
        }
    }
}
