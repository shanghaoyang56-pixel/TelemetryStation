using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using TelemetryStation.App.Services;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Storage;

namespace TelemetryStation.App.ViewModels;

/// <summary>
/// 历史回放页：按时间段查询数据库，显示整段曲线、统计、告警和指令记录，可导出 CSV。
/// </summary>
public sealed partial class HistoryViewModel : ObservableObject
{
    /// <summary>曲线最多显示的点数，超过则由数据库等间隔抽稀。导出 CSV 不抽稀。</summary>
    private const int MaxChartPoints = 200_000;

    private readonly ITelemetryRepository _repository;
    private readonly IFileDialogService _fileDialog;
    private readonly ILogger<HistoryViewModel> _logger;

    public HistoryViewModel(ITelemetryRepository repository, IFileDialogService fileDialog, ILogger<HistoryViewModel> logger)
    {
        _repository = repository;
        _fileDialog = fileDialog;
        _logger = logger;
        SetRange(TimeSpan.FromHours(1));
    }

    /// <summary>查询完成后推送曲线数据（UI 线程），由 View 交给历史曲线控件。</summary>
    public event Action<IReadOnlyList<TelemetryPoint>>? HistoryLoaded;

    public ObservableCollection<string> Alarms { get; } = [];

    public ObservableCollection<string> Commands { get; } = [];

    [ObservableProperty]
    private DateTime? _fromDate;

    [ObservableProperty]
    private string _fromTime = "00:00:00";

    [ObservableProperty]
    private DateTime? _toDate;

    [ObservableProperty]
    private string _toTime = "23:59:59";

    [ObservableProperty]
    private string _summaryText = "选择时间段后点击查询";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(QueryCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportCsvCommand))]
    private bool _isBusy;

    private bool CanRun => !IsBusy;

    [RelayCommand]
    private Task Last5MinutesAsync() => SetRangeAndQueryAsync(TimeSpan.FromMinutes(5));

    [RelayCommand]
    private Task LastHourAsync() => SetRangeAndQueryAsync(TimeSpan.FromHours(1));

    [RelayCommand]
    private async Task TodayAsync()
    {
        var today = DateTime.Today;
        (FromDate, FromTime) = (today, "00:00:00");
        (ToDate, ToTime) = (today, "23:59:59");
        await QueryAsync();
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task QueryAsync()
    {
        if (!TryGetRange(out var from, out var to))
        {
            return;
        }

        IsBusy = true;
        SummaryText = "查询中…";
        try
        {
            var total = await _repository.CountAsync(from, to);
            var points = await _repository.QueryAsync(from, to, MaxChartPoints);
            var alarms = await _repository.QueryAlarmsAsync(from, to);
            var commands = await _repository.QueryCommandLogAsync(from, to);

            HistoryLoaded?.Invoke(points);

            Alarms.Clear();
            foreach (var a in alarms)
            {
                Alarms.Add($"{a.OccurredAt.LocalDateTime:MM-dd HH:mm:ss.fff}  {(a.Recovered ? "恢复" : "告警")}  [{a.Code:X2}] {a.Message}");
            }

            Commands.Clear();
            foreach (var c in commands)
            {
                Commands.Add($"{c.SentAt.LocalDateTime:MM-dd HH:mm:ss.fff}  {c.Command}  → {c.Result}（{c.Attempts} 次，序号 {c.Sequence}）");
            }

            SummaryText = Summarize(total, points, alarms);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "历史查询失败");
            SummaryText = $"查询失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task ExportCsvAsync()
    {
        if (!TryGetRange(out var from, out var to))
        {
            return;
        }

        var path = _fileDialog.ShowSaveFile(
            "导出 CSV", "CSV 文件 (*.csv)|*.csv", $"telemetry_{from.LocalDateTime:yyyyMMdd_HHmmss}_{to.LocalDateTime:HHmmss}.csv");
        if (path is null)
        {
            return;
        }

        IsBusy = true;
        SummaryText = "导出中…";
        try
        {
            var points = await _repository.QueryAsync(from, to, maxPoints: int.MaxValue);
            var count = await CsvExporter.ExportAsync(points, path);
            SummaryText = $"已导出 {count} 条到 {path}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导出 CSV 失败");
            SummaryText = $"导出失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SetRangeAndQueryAsync(TimeSpan span)
    {
        SetRange(span);
        await QueryAsync();
    }

    private void SetRange(TimeSpan span)
    {
        var to = DateTime.Now;
        var from = to - span;
        (FromDate, FromTime) = (from.Date, from.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
        (ToDate, ToTime) = (to.Date, to.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
    }

    private bool TryGetRange(out DateTimeOffset from, out DateTimeOffset to)
    {
        from = to = default;
        if (!TryCombine(FromDate, FromTime, out var f) || !TryCombine(ToDate, ToTime, out var t))
        {
            SummaryText = "时间格式应为 HH:mm:ss，例如 08:30:00";
            return false;
        }

        if (f >= t)
        {
            SummaryText = "开始时间必须早于结束时间";
            return false;
        }

        (from, to) = (new DateTimeOffset(f), new DateTimeOffset(t));
        return true;
    }

    private static bool TryCombine(DateTime? date, string time, out DateTime result)
    {
        result = default;
        if (date is null ||
            !TimeSpan.TryParseExact(time.Trim(), [@"hh\:mm\:ss", @"hh\:mm"], CultureInfo.InvariantCulture, out var t))
        {
            return false;
        }

        result = DateTime.SpecifyKind(date.Value.Date + t, DateTimeKind.Local);
        return true;
    }

    private static string Summarize(long total, IReadOnlyList<TelemetryPoint> points, IReadOnlyList<AlarmEvent> alarms)
    {
        if (total == 0)
        {
            return "该时间段没有数据";
        }

        var sampled = points.Count < total ? $"（曲线抽稀显示 {points.Count} 条）" : string.Empty;
        string Range(Func<TelemetryPoint, double> f, string unit, string format) =>
            $"{points.Min(f).ToString(format)} ~ {points.Max(f).ToString(format)} {unit}，均值 {points.Average(f).ToString(format)}";

        var alarmCount = alarms.Count(a => !a.Recovered);
        return $"共 {total} 条{sampled}，告警 {alarmCount} 次\n" +
               $"温度 {Range(p => p.TemperatureC, "°C", "0.0")}\n" +
               $"电压 {Range(p => p.VoltageMv, "mV", "0")}\n" +
               $"电流 {Range(p => p.CurrentMa, "mA", "0")}";
    }
}
