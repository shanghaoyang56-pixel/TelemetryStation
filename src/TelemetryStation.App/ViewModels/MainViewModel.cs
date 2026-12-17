using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Services;
using TelemetryStation.Infrastructure.Transport;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.App.ViewModels;

/// <summary>
/// 主界面 ViewModel。UI 线程每 50 ms 从采集队列批量取数据刷新界面，
/// 接收线程只负责写队列，两者不直接交互。
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private const int MaxLogLines = 500;

    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeProvider _timeProvider;
    private readonly DispatcherTimer _uiTimer;

    private ITransport? _transport;
    private AcquisitionService? _acquisition;
    private CommandService? _commands;

    public MainViewModel(ILoggerFactory loggerFactory, TimeProvider timeProvider)
    {
        _loggerFactory = loggerFactory;
        _timeProvider = timeProvider;
        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _uiTimer.Tick += (_, _) => DrainQueues();
        RefreshPorts();
    }

    public ObservableCollection<string> PortNames { get; } = [];

    public ObservableCollection<string> Logs { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseTcp))]
    private bool _useSerial = true;

    public bool UseTcp
    {
        get => !UseSerial;
        set => UseSerial = !value;
    }

    [ObservableProperty]
    private string? _selectedPort;

    [ObservableProperty]
    private int _baudRate = 115200;

    [ObservableProperty]
    private string _tcpHost = "127.0.0.1";

    [ObservableProperty]
    private int _tcpPort = 9000;

    [ObservableProperty]
    private ushort _samplePeriodMs = 100;

    [ObservableProperty]
    private string _connectionText = "未连接";

    [ObservableProperty]
    private string _statsText = "—";

    [ObservableProperty]
    private string _latestText = "—";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(PayloadOnCommand))]
    [NotifyCanExecuteChangedFor(nameof(PayloadOffCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResetDeviceCommand))]
    [NotifyCanExecuteChangedFor(nameof(SetPeriodCommand))]
    private bool _isOpen;

    private bool CanConnect => !IsOpen;

    private bool CanUseDevice => IsOpen;

    [RelayCommand]
    private void RefreshPorts()
    {
        PortNames.Clear();
        foreach (var name in SerialTransport.GetPortNames())
        {
            PortNames.Add(name);
        }

        SelectedPort ??= PortNames.FirstOrDefault();
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        try
        {
            _transport = UseSerial
                ? new SerialTransport(SelectedPort ?? "COM3", BaudRate, _loggerFactory.CreateLogger<SerialTransport>())
                : new TcpTransport(TcpHost, TcpPort, _loggerFactory.CreateLogger<TcpTransport>());

            _transport.StateChanged += state =>
                System.Windows.Application.Current.Dispatcher.BeginInvoke(() => ConnectionText = $"{_transport.DisplayName}：{state}");

            _acquisition = new AcquisitionService(_transport, _loggerFactory.CreateLogger<AcquisitionService>(), _timeProvider);
            _commands = new CommandService(_transport, _acquisition, _loggerFactory.CreateLogger<CommandService>());

            await _transport.OpenAsync();
            IsOpen = true;
            _uiTimer.Start();
            AddLog($"打开 {_transport.DisplayName}");
        }
        catch (Exception ex)
        {
            AddLog($"连接失败：{ex.Message}");
            await DisconnectAsync();
        }
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        _uiTimer.Stop();
        _commands?.Dispose();
        _acquisition?.Dispose();
        if (_transport is not null)
        {
            await _transport.DisposeAsync();
            AddLog($"关闭 {_transport.DisplayName}");
        }

        _commands = null;
        _acquisition = null;
        _transport = null;
        IsOpen = false;
        ConnectionText = "未连接";
    }

    [RelayCommand]
    private void ResetStats() => _acquisition?.ResetStats();

    [RelayCommand(CanExecute = nameof(CanUseDevice))]
    private Task PayloadOnAsync() => SendRemoteAsync(RemoteCommand.PayloadOn);

    [RelayCommand(CanExecute = nameof(CanUseDevice))]
    private Task PayloadOffAsync() => SendRemoteAsync(RemoteCommand.PayloadOff);

    [RelayCommand(CanExecute = nameof(CanUseDevice))]
    private Task ResetDeviceAsync() => SendRemoteAsync(RemoteCommand.Reset);

    [RelayCommand(CanExecute = nameof(CanUseDevice))]
    private async Task SetPeriodAsync()
    {
        if (_commands is null)
        {
            return;
        }

        var result = await _commands.SetSamplePeriodAsync(SamplePeriodMs);
        AddLog(Describe($"设置采样周期 {SamplePeriodMs} ms", result));
    }

    private async Task SendRemoteAsync(RemoteCommand command)
    {
        if (_commands is null)
        {
            return;
        }

        try
        {
            var result = await _commands.SendRemoteCommandAsync(command);
            AddLog(Describe($"遥控 {command}", result));
        }
        catch (InvalidOperationException ex)
        {
            AddLog($"发送失败：{ex.Message}");
        }
    }

    private static string Describe(string action, CommandResult result) => result.TimedOut
        ? $"{action}：{result.Attempts} 次均超时"
        : $"{action}：{result.Result}（第 {result.Attempts} 次）";

    /// <summary>UI 线程上批量消费队列。阶段 4 在这里把数据追加到 ScottPlot 曲线。</summary>
    private void DrainQueues()
    {
        if (_acquisition is null)
        {
            return;
        }

        TelemetryPoint? latest = null;
        while (_acquisition.Telemetry.TryRead(out var point))
        {
            latest = point;
            // TODO 阶段 4：追加到曲线数据缓冲区。
        }

        while (_acquisition.Alarms.TryRead(out var alarm))
        {
            AddLog($"告警[{alarm.Code:X2}] {alarm.Message}");
        }

        if (latest is not null)
        {
            LatestText =
                $"序号    {latest.Sequence}\n" +
                $"温度    {latest.TemperatureC,8:F1} ℃\n" +
                $"电压    {latest.VoltageMv,8} mV\n" +
                $"电流    {latest.CurrentMa,8} mA\n" +
                $"滚转    {latest.RollDeg,8:F2} °\n" +
                $"俯仰    {latest.PitchDeg,8:F2} °\n" +
                $"偏航    {latest.YawDeg,8:F2} °\n" +
                $"状态    {latest.Status}";
        }

        var stats = _acquisition.GetStats();
        var heartbeat = _acquisition.SinceLastHeartbeat is { } since ? $"{since.TotalSeconds:F1} 秒前" : "无";
        StatsText =
            $"收到 {stats.FramesReceived} 帧，丢失 {stats.FramesLost}，收包率 {stats.ReceiveRate:P2}\n" +
            $"CRC 错误 {stats.CrcErrors}，丢弃字节 {stats.DiscardedBytes}\n" +
            $"上次心跳 {heartbeat}";
    }

    private void AddLog(string message)
    {
        Logs.Insert(0, $"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        while (Logs.Count > MaxLogLines)
        {
            Logs.RemoveAt(Logs.Count - 1);
        }
    }
}
