using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Services;
using TelemetryStation.Infrastructure.Transport;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.App.ViewModels;

/// <summary>
/// 主界面 ViewModel。UI 线程每 50 ms 从采集队列批量取数据刷新界面，
/// 接收线程只负责写队列，两者不直接交互。
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private const int MaxLogLines = 500;
    private const int MaxRawFrameLines = 300;
    private const int MaxRawFramesPerTick = 50;
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(3);

    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeProvider _timeProvider;
    private readonly DispatcherTimer _uiTimer;
    private readonly ConcurrentQueue<string> _rawFrameQueue = new();
    private readonly List<TelemetryPoint> _batch = new(256);

    private ITransport? _transport;
    private AcquisitionService? _acquisition;
    private CommandService? _commands;
    private long _lastHeartbeatSentTimestamp;
    private bool _heartbeatTimeoutReported;

    public MainViewModel(ILoggerFactory loggerFactory, TimeProvider timeProvider)
    {
        _loggerFactory = loggerFactory;
        _timeProvider = timeProvider;
        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _uiTimer.Tick += (_, _) => OnUiTick();
        RefreshPorts();
    }

    /// <summary>
    /// 每个 UI 刷新周期推送一批新的遥测点（在 UI 线程上触发）。
    /// 曲线控件只能在 View 里操作，所以用事件交给 View，ViewModel 不引用任何图表类型。
    /// </summary>
    public event Action<IReadOnlyList<TelemetryPoint>>? TelemetryBatch;

    /// <summary>请求清空曲线。</summary>
    public event Action? ChartClearRequested;

    public ObservableCollection<string> PortNames { get; } = [];

    public ObservableCollection<string> Logs { get; } = [];

    public ObservableCollection<string> RawFrames { get; } = [];

    public IReadOnlyList<int> ChartWindowOptions { get; } = [10, 30, 60, 120, 300];

    // ---------------- 连接参数 ----------------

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

    // ---------------- 显示文本 ----------------

    [ObservableProperty]
    private string _connectionText = "未连接";

    [ObservableProperty]
    private string _statsText = "—";

    [ObservableProperty]
    private string _latestText = "—";

    // ---------------- 状态灯 ----------------

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _isHeartbeatOk;

    [ObservableProperty]
    private bool _isPayloadOn;

    [ObservableProperty]
    private bool _isHeaterOn;

    [ObservableProperty]
    private bool _isLowVoltage;

    [ObservableProperty]
    private bool _isAttitudeAbnormal;

    // ---------------- 曲线 ----------------

    [ObservableProperty]
    private bool _isChartPaused;

    [ObservableProperty]
    private int _chartWindowSeconds = 60;

    // ---------------- 原始帧 ----------------

    /// <summary>是否记录原始帧。默认关闭：100 Hz 下每秒上百行，只在排查问题时打开。</summary>
    [ObservableProperty]
    private bool _showRawFrames;

    /// <summary>原始帧里是否隐藏心跳帧。</summary>
    [ObservableProperty]
    private bool _hideHeartbeatFrames = true;

    // ---------------- 连接状态 ----------------

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(PayloadOnCommand))]
    [NotifyCanExecuteChangedFor(nameof(PayloadOffCommand))]
    [NotifyCanExecuteChangedFor(nameof(HeaterOnCommand))]
    [NotifyCanExecuteChangedFor(nameof(HeaterOffCommand))]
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
            var transport = UseSerial
                ? (ITransport)new SerialTransport(SelectedPort ?? "COM3", BaudRate, _loggerFactory.CreateLogger<SerialTransport>())
                : new TcpTransport(TcpHost, TcpPort, _loggerFactory.CreateLogger<TcpTransport>());
            _transport = transport;

            transport.StateChanged += state => System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
            {
                ConnectionText = $"{transport.DisplayName}：{DescribeState(state)}";
                IsConnected = state == ConnectionState.Connected;
                AddLog($"连接状态：{DescribeState(state)}");
            });

            _acquisition = new AcquisitionService(transport, _loggerFactory.CreateLogger<AcquisitionService>(), _timeProvider);
            _commands = new CommandService(transport, _acquisition, _loggerFactory.CreateLogger<CommandService>());
            _acquisition.FrameReceived += frame => EnqueueRawFrame("RX", frame.Command, FrameBuilder.Build(frame));
            _commands.FrameSent += bytes => EnqueueRawFrame("TX", (CommandCode)bytes[3], bytes);

            _heartbeatTimeoutReported = false;
            ChartClearRequested?.Invoke();

            await transport.OpenAsync();
            IsOpen = true;
            _uiTimer.Start();
            AddLog($"打开 {transport.DisplayName}");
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
        IsConnected = false;
        IsHeartbeatOk = false;
        ConnectionText = "未连接";
    }

    [RelayCommand]
    private void ResetStats() => _acquisition?.ResetStats();

    [RelayCommand]
    private void ClearChart() => ChartClearRequested?.Invoke();

    [RelayCommand]
    private void ClearRawFrames()
    {
        _rawFrameQueue.Clear();
        RawFrames.Clear();
    }

    [RelayCommand(CanExecute = nameof(CanUseDevice))]
    private Task PayloadOnAsync() => SendRemoteAsync(RemoteCommand.PayloadOn);

    [RelayCommand(CanExecute = nameof(CanUseDevice))]
    private Task PayloadOffAsync() => SendRemoteAsync(RemoteCommand.PayloadOff);

    [RelayCommand(CanExecute = nameof(CanUseDevice))]
    private Task HeaterOnAsync() => SendRemoteAsync(RemoteCommand.HeaterOn);

    [RelayCommand(CanExecute = nameof(CanUseDevice))]
    private Task HeaterOffAsync() => SendRemoteAsync(RemoteCommand.HeaterOff);

    [RelayCommand(CanExecute = nameof(CanUseDevice))]
    private Task ResetDeviceAsync() => SendRemoteAsync(RemoteCommand.Reset);

    [RelayCommand(CanExecute = nameof(CanUseDevice))]
    private async Task SetPeriodAsync()
    {
        if (_commands is null)
        {
            return;
        }

        try
        {
            var result = await _commands.SetSamplePeriodAsync(SamplePeriodMs);
            AddLog(Describe($"设置采样周期 {SamplePeriodMs} ms", result));
        }
        catch (InvalidOperationException ex)
        {
            AddLog($"发送失败：{ex.Message}");
        }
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

    private static string DescribeState(ConnectionState state) => state switch
    {
        ConnectionState.Connected => "已连接",
        ConnectionState.Connecting => "连接中",
        ConnectionState.Reconnecting => "重连中",
        _ => "已断开",
    };

    /// <summary>接收线程 / 发送方调用，只入队，不碰界面。</summary>
    private void EnqueueRawFrame(string direction, CommandCode command, byte[] bytes)
    {
        if (!ShowRawFrames || (HideHeartbeatFrames && command == CommandCode.Heartbeat))
        {
            return;
        }

        _rawFrameQueue.Enqueue($"{DateTime.Now:HH:mm:ss.fff} {direction} [{command}] {HexFormatter.Format(bytes, 64)}");

        // 界面跟不上时丢掉最旧的，避免队列无限增长。
        while (_rawFrameQueue.Count > MaxRawFrameLines * 2 && _rawFrameQueue.TryDequeue(out _))
        {
        }
    }

    /// <summary>UI 线程上每 50 ms 执行一次：批量消费队列，刷新曲线、数值、状态灯和统计。</summary>
    private void OnUiTick()
    {
        if (_acquisition is null)
        {
            return;
        }

        _batch.Clear();
        while (_acquisition.Telemetry.TryRead(out var point))
        {
            _batch.Add(point);
        }

        if (_batch.Count > 0)
        {
            if (!IsChartPaused)
            {
                TelemetryBatch?.Invoke(_batch);
            }

            UpdateLatest(_batch[^1]);
        }

        while (_acquisition.Alarms.TryRead(out var alarm))
        {
            AddLog($"告警[{alarm.Code:X2}] {alarm.Message}");
        }

        DrainRawFrames();
        UpdateHeartbeat();
        UpdateStats();
    }

    private void UpdateLatest(TelemetryPoint latest)
    {
        LatestText =
            $"序号    {latest.Sequence}\n" +
            $"温度    {latest.TemperatureC,8:F1} ℃\n" +
            $"电压    {latest.VoltageMv,8} mV\n" +
            $"电流    {latest.CurrentMa,8} mA\n" +
            $"滚转    {latest.RollDeg,8:F2} °\n" +
            $"俯仰    {latest.PitchDeg,8:F2} °\n" +
            $"偏航    {latest.YawDeg,8:F2} °";

        IsPayloadOn = latest.Status.HasFlag(DeviceStatus.PayloadOn);
        IsHeaterOn = latest.Status.HasFlag(DeviceStatus.HeaterOn);
        IsLowVoltage = latest.Status.HasFlag(DeviceStatus.LowVoltage);
        IsAttitudeAbnormal = latest.Status.HasFlag(DeviceStatus.AttitudeAbnormal);
    }

    private void DrainRawFrames()
    {
        var added = 0;
        while (added < MaxRawFramesPerTick && _rawFrameQueue.TryDequeue(out var line))
        {
            RawFrames.Add(line);
            added++;
        }

        while (RawFrames.Count > MaxRawFrameLines)
        {
            RawFrames.RemoveAt(0);
        }
    }

    /// <summary>每秒向下位机发一次心跳；超过 3 秒没收到下位机心跳就判定链路异常。</summary>
    private void UpdateHeartbeat()
    {
        if (_commands is not null && IsConnected &&
            _timeProvider.GetElapsedTime(_lastHeartbeatSentTimestamp) >= HeartbeatInterval)
        {
            _lastHeartbeatSentTimestamp = _timeProvider.GetTimestamp();
            _ = SendHeartbeatSafeAsync(_commands);
        }

        var since = _acquisition?.SinceLastHeartbeat;
        IsHeartbeatOk = IsConnected && since is { } s && s < HeartbeatTimeout;

        if (IsConnected && since is { } elapsed && elapsed >= HeartbeatTimeout)
        {
            if (!_heartbeatTimeoutReported)
            {
                _heartbeatTimeoutReported = true;
                AddLog($"心跳超时：{elapsed.TotalSeconds:F1} 秒未收到下位机心跳");

                // TCP 半开连接（对端掉电、网线拔掉）读不到 0 字节，靠心跳超时主动断开触发重连。
                if (_transport is TcpTransport tcp)
                {
                    tcp.DropConnection();
                }
            }
        }
        else if (IsHeartbeatOk)
        {
            _heartbeatTimeoutReported = false;
        }
    }

    private async Task SendHeartbeatSafeAsync(CommandService commands)
    {
        try
        {
            await commands.SendHeartbeatAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or ObjectDisposedException)
        {
            // 正在断开或重连，下一个周期再发。
        }
    }

    private void UpdateStats()
    {
        var stats = _acquisition!.GetStats();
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
