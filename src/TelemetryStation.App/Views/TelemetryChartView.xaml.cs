using System.Windows.Controls;
using ScottPlot;
using ScottPlot.Plottables;
using ScottPlot.WPF;
using TelemetryStation.Core.Models;

namespace TelemetryStation.App.Views;

/// <summary>
/// 四宫格实时曲线：温度、电压、电流、三轴姿态。
/// 横轴是相对连接开始的秒数，按滑动窗口显示最近 WindowSeconds 秒；
/// 超过 BufferSeconds 的旧点会被裁掉，长时间运行内存不会一直涨。
/// </summary>
/// <remarks>
/// 曲线控件只能在 UI 线程操作，所以放在 View 的 code-behind 里，
/// ViewModel 只负责按批推送数据（见 MainViewModel.TelemetryBatch）。
/// </remarks>
public partial class TelemetryChartView : UserControl
{
    private const double BufferSeconds = 600;

    private readonly List<(WpfPlot Control, DataLogger[] Series)> _plots = [];
    private readonly DataLogger _temperature;
    private readonly DataLogger _voltage;
    private readonly DataLogger _current;
    private readonly DataLogger _roll;
    private readonly DataLogger _pitch;
    private readonly DataLogger _yaw;

    private DateTimeOffset? _origin;
    private double _windowSeconds = 60;
    private bool _isHistoryMode;

    public TelemetryChartView()
    {
        InitializeComponent();

        _temperature = Setup(TemperaturePlot, "温度", "°C", ("温度", Colors.OrangeRed))[0];
        _voltage = Setup(VoltagePlot, "母线电压", "mV", ("电压", Colors.RoyalBlue))[0];
        _current = Setup(CurrentPlot, "电流", "mA", ("电流", Colors.SeaGreen))[0];
        var attitude = Setup(AttitudePlot, "姿态角", "°",
            ("滚转", Colors.Crimson), ("俯仰", Colors.DarkOrange), ("偏航", Colors.SlateBlue));
        (_roll, _pitch, _yaw) = (attitude[0], attitude[1], attitude[2]);

        // 偏航角范围 ±180°，比滚转、俯仰大得多，放到右侧坐标轴。
        AttitudePlot.Plot.YLabel("滚转 / 俯仰", 12);
        _yaw.Axes.YAxis = AttitudePlot.Plot.Axes.Right;
        AttitudePlot.Plot.Axes.Right.Label.Text = "偏航";
        AttitudePlot.Plot.Font.Set(ChartFont.Name);
        AttitudePlot.Plot.Legend.FontName = ChartFont.Name;
        AttitudePlot.Plot.ShowLegend(Alignment.UpperLeft);

        ApplyWindow();
    }

    /// <summary>
    /// 历史模式：横轴用真实日期时间，整段显示（不滑动），数据由 LoadHistory 一次性加载。
    /// 在 XAML 里设置，如 &lt;views:TelemetryChartView IsHistoryMode="True" /&gt;。
    /// </summary>
    public bool IsHistoryMode
    {
        get => _isHistoryMode;
        set
        {
            _isHistoryMode = value;
            foreach (var (control, _) in _plots)
            {
                if (value)
                {
                    control.Plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.DateTimeAutomatic
                    {
                        LabelFormatter = t => t.ToString("HH:mm:ss"),
                    };
                    control.Plot.XLabel("时间", 12);
                    control.Plot.Font.Set(ChartFont.Name);
                }
            }

            ApplyWindow();
            RefreshAll();
        }
    }

    /// <summary>历史模式下加载一段数据，替换掉原有曲线。</summary>
    public void LoadHistory(IReadOnlyList<TelemetryPoint> points)
    {
        Clear();
        foreach (var p in points)
        {
            var x = p.ReceivedAt.LocalDateTime.ToOADate();
            _temperature.Add(x, p.TemperatureC);
            _voltage.Add(x, p.VoltageMv);
            _current.Add(x, p.CurrentMa);
            _roll.Add(x, p.RollDeg);
            _pitch.Add(x, p.PitchDeg);
            _yaw.Add(x, p.YawDeg);
        }

        foreach (var (control, _) in _plots)
        {
            control.Plot.Axes.AutoScale();
        }

        RefreshAll();
    }

    /// <summary>横轴显示的时间窗口（秒）。</summary>
    public double WindowSeconds
    {
        get => _windowSeconds;
        set
        {
            _windowSeconds = Math.Clamp(value, 5, BufferSeconds);
            ApplyWindow();
            RefreshAll();
        }
    }

    /// <summary>追加一批数据并刷新。由 UI 线程调用。</summary>
    public void Append(IReadOnlyList<TelemetryPoint> points)
    {
        if (points.Count == 0)
        {
            return;
        }

        _origin ??= points[0].ReceivedAt;
        foreach (var p in points)
        {
            var x = (p.ReceivedAt - _origin.Value).TotalSeconds;
            _temperature.Add(x, p.TemperatureC);
            _voltage.Add(x, p.VoltageMv);
            _current.Add(x, p.CurrentMa);
            _roll.Add(x, p.RollDeg);
            _pitch.Add(x, p.PitchDeg);
            _yaw.Add(x, p.YawDeg);
        }

        var latestX = (points[^1].ReceivedAt - _origin.Value).TotalSeconds;
        TrimOlderThan(latestX - BufferSeconds);
        RefreshAll();
    }

    public void Clear()
    {
        _origin = null;
        foreach (var (_, series) in _plots)
        {
            foreach (var s in series)
            {
                s.Clear();
            }
        }

        RefreshAll();
    }

    private DataLogger[] Setup(WpfPlot control, string title, string unit, params (string Name, Color Color)[] series)
    {
        var plot = control.Plot;
        plot.Title($"{title} ({unit})", 13);
        plot.XLabel("时间 (s)", 12);
        plot.Font.Set(ChartFont.Name); // 要在标题、坐标轴文字都设置之后调用

        var loggers = series.Select(s =>
        {
            var logger = plot.Add.DataLogger();
            logger.LegendText = s.Name;
            logger.Color = s.Color;
            logger.LineWidth = 1.5f;
            return logger;
        }).ToArray();

        plot.HideLegend(); // 单条曲线看标题就够了
        _plots.Add((control, loggers));
        return loggers;
    }

    private void ApplyWindow()
    {
        if (_isHistoryMode)
        {
            // 历史数据是静态的：加载时自动缩放一次，之后交给用户自由缩放平移。
            foreach (var s in _plots.SelectMany(p => p.Series))
            {
                s.ManageAxisLimits = false;
            }

            return;
        }

        foreach (var (_, series) in _plots)
        {
            // 同一张图里只让第一条曲线管理坐标轴，避免几条曲线互相抢。
            series[0].ViewSlide(_windowSeconds);
            foreach (var s in series.Skip(1))
            {
                s.ManageAxisLimits = false;
            }
        }

        // 偏航在右轴上，需要自己管理右轴范围。
        _yaw.ViewSlide(_windowSeconds);
    }

    private void TrimOlderThan(double minX)
    {
        foreach (var (_, series) in _plots)
        {
            foreach (var s in series)
            {
                var coordinates = s.Data.Coordinates;
                var count = 0;
                while (count < coordinates.Count && coordinates[count].X < minX)
                {
                    count++;
                }

                if (count > 0)
                {
                    coordinates.RemoveRange(0, count);
                }
            }
        }
    }

    private void RefreshAll()
    {
        foreach (var (control, _) in _plots)
        {
            control.Refresh();
        }
    }
}
