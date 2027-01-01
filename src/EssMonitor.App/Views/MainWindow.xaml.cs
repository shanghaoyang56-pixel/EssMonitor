using System.ComponentModel;
using System.Windows;
using EssMonitor.App.ViewModels;
using Wpf.Ui.Controls;

namespace EssMonitor.App.Views;

public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _viewModel;
    private bool _closing;
    private bool _closed;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;

        // 图表控件只能在 View 里操作：ViewModel 推数据，这里负责画。
        viewModel.SamplesArrived += Overview.Charts.Append;
        viewModel.ChartsResetRequested += Overview.Charts.Clear;
        viewModel.CellAnalysis.CellSelected += CellChart.Show;
        viewModel.Energy.Loaded += EnergyBars.Show;
        viewModel.History.Loaded += HistoryCharts.Load;
        viewModel.Schedule.Applied += PlanChart.Show;
        PlanChart.Show(viewModel.Schedule.Current);
    }

    /// <summary>
    /// 先取消关闭，等设备处理和写库完成后再真正关闭；直接在 OnExit 里 await，进程可能提前退出而丢数据。
    /// </summary>
    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closed || Application.Current.MainWindow is null)
        {
            return;
        }

        e.Cancel = true;
        if (_closing)
        {
            return;
        }

        _closing = true;
        if (await _viewModel.TryCloseAsync())
        {
            _closed = true;
            _ = Dispatcher.BeginInvoke(Close);
        }

        _closing = false;
    }
}
