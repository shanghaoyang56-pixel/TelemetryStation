using System.IO;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TelemetryStation.App.Services;
using TelemetryStation.Infrastructure.Services;

namespace TelemetryStation.App.ViewModels;

/// <summary>固件升级页。协议细节都在 FirmwareUpdateService 里，这里只管选文件和显示进度。</summary>
public sealed partial class FirmwareViewModel(IFileDialogService dialogs) : ObservableObject
{
    private CancellationTokenSource? _cts;

    /// <summary>写到运行日志。</summary>
    public event Action<string>? Message;

    /// <summary>当前连接的设备；未连接或不支持升级（Modbus）时为 null。</summary>
    public IFirmwareTarget? Target
    {
        get => _target;
        set
        {
            _target = value;
            if (value is null)
            {
                _cts?.Cancel();
                DeviceVersion = "—";
            }

            OnPropertyChanged(nameof(CanUse));
            QueryVersionCommand.NotifyCanExecuteChanged();
            StartCommand.NotifyCanExecuteChanged();
        }
    }

    private IFirmwareTarget? _target;

    public bool CanUse => Target is not null;

    [ObservableProperty]
    private string _deviceVersion = "—";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private string _filePath = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private string _newVersion = "";

    [ObservableProperty]
    private double _percent;

    [ObservableProperty]
    private string _status = "选择固件文件（.bin），确认版本号后开始升级。";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(CancelCommand), nameof(QueryVersionCommand))]
    private bool _isUpdating;

    private bool CanQuery => Target is not null && !IsUpdating;

    private bool CanStart => CanQuery && FilePath.Length > 0 && NewVersion.Trim().Length > 0;

    [RelayCommand]
    private void Browse()
    {
        if (dialogs.ShowOpenFile("选择固件", "固件文件|*.bin|所有文件|*.*") is { } path)
        {
            SelectFile(path);
        }
    }

    /// <summary>文件名里带版本号（如 firmware-2.1.0.bin）时自动填入。</summary>
    public void SelectFile(string path)
    {
        FilePath = path;
        if (VersionPattern().Match(Path.GetFileNameWithoutExtension(path)) is { Success: true } match)
        {
            NewVersion = match.Value;
        }
    }

    [RelayCommand(CanExecute = nameof(CanQuery))]
    private async Task QueryVersionAsync()
    {
        try
        {
            DeviceVersion = await Target!.QueryFirmwareVersionAsync() ?? "无应答";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            DeviceVersion = "读取失败";
        }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        IsUpdating = true;
        using var cts = _cts = new CancellationTokenSource();
        var started = Environment.TickCount64;
        try
        {
            var image = new FirmwareImage(NewVersion.Trim(), await File.ReadAllBytesAsync(FilePath, cts.Token));
            Message?.Invoke($"开始固件升级：{Path.GetFileName(FilePath)}，{image.Data.Length} 字节，CRC-32 {image.Crc32:X8}");
            var progress = new Progress<FirmwareProgress>(p =>
            {
                if (!IsUpdating)
                {
                    return; // 进度是异步投递的，结束后到达的不再覆盖最终结果
                }

                Percent = 100.0 * p.Sent / p.Total;
                var seconds = Math.Max(0.001, (Environment.TickCount64 - started) / 1000.0);
                Status = $"{p.Sent / 1024.0:0.0} / {p.Total / 1024.0:0.0} KB，{(p.Sent - p.ResumedFrom) / 1024.0 / seconds:0.0} KB/s" +
                         (p.ResumedFrom > 0 ? $"，从 {p.ResumedFrom / 1024.0:0.0} KB 处续传" : "") +
                         (p.Recoveries > 0 ? $"，已恢复 {p.Recoveries} 次" : "");
            });

            // 放到线程池上跑，逐块收发不占用 UI 线程。
            var target = Target!;
            DeviceVersion = await Task.Run(() => target.UpdateFirmwareAsync(image, progress, cts.Token), cts.Token);
            Percent = 100;
            Finish($"升级成功，当前版本 {DeviceVersion}，用时 {(Environment.TickCount64 - started) / 1000.0:0.0} 秒");
        }
        catch (OperationCanceledException)
        {
            Finish("已取消。再次升级同一个文件会从断点继续。");
        }
        catch (Exception ex) when (ex is FirmwareUpdateException or IOException or UnauthorizedAccessException or Protocol.ProtocolException)
        {
            Finish($"升级失败：{ex.Message}");
        }
        finally
        {
            _cts = null;
            IsUpdating = false;
        }
    }

    private bool CanCancel => IsUpdating;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => _cts?.Cancel();

    private void Finish(string text)
    {
        IsUpdating = false;
        Status = text;
        Message?.Invoke($"固件升级：{text}");
    }

    [GeneratedRegex(@"\d+(\.\d+)+")]
    private static partial Regex VersionPattern();
}
