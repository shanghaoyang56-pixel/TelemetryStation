using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using TelemetryStation.App.Services;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Services;
using TelemetryStation.Infrastructure.Recording;
using TelemetryStation.Infrastructure.Settings;
using TelemetryStation.Infrastructure.Sources;
using TelemetryStation.Infrastructure.Storage;
using TelemetryStation.Infrastructure.Transport;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Definitions;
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

    private readonly TelemetrySourceFactory _sourceFactory;
    private readonly TimeProvider _timeProvider;
    private readonly DispatcherTimer _uiTimer;
    private readonly ConcurrentQueue<string> _rawFrameQueue = new();
    private readonly List<TelemetryPoint> _batch = new(256);

    private const int MaxAlarmLines = 200;
    private const byte HeartbeatTimeoutCode = 0xC1;

    private readonly TelemetryRecorder _recorder;
    private readonly AlarmService _alarmService;
    private readonly ITelemetryRepository _repository;
    private readonly SettingsStore _settingsStore;
    private readonly IFileDialogService _dialogs;
    private ParameterSnapshot? _shownParameters;
    private int _uiTicks;
    private readonly ConcurrentQueue<AlarmEvent> _thresholdAlarmQueue = new();

    private ITelemetrySource? _source;
    private bool _heartbeatTimeoutReported;
    private bool _isSwitching;

    public MainViewModel(
        TelemetrySourceFactory sourceFactory,
        TimeProvider timeProvider,
        TelemetryRecorder recorder,
        AlarmService alarmService,
        ITelemetryRepository repository,
        SettingsStore settingsStore,
        HistoryViewModel history,
        FirmwareViewModel firmware,
        IFileDialogService dialogs)
    {
        _dialogs = dialogs;
        _sourceFactory = sourceFactory;
        _timeProvider = timeProvider;
        _recorder = recorder;
        _alarmService = alarmService;
        _repository = repository;
        History = history;
        Firmware = firmware;
        Firmware.Message += AddLog;

        // 直接给字段赋值，不触发"连接中切换传输方式"之类的联动逻辑。
        _settingsStore = settingsStore;
        var settings = settingsStore.Load();
        var source = settings.Source;
        (_selectedKind, _selectedPort, _baudRate, _tcpHost, _tcpPort) =
            (source.Kind, source.SerialPort, source.BaudRate, source.Host, source.TcpPort);
        (_modbusPort, _modbusUnitId, _modbusPollMs) = (source.ModbusPort, source.ModbusUnitId, source.ModbusPollMs);
        (_replayFile, _replaySpeed) = (source.ReplayFile, source.ReplaySpeed);
        _definitionFile = source.DefinitionFile;
        _chartWindowSeconds = ChartWindowOptions.Contains(settings.ChartWindowSeconds) ? settings.ChartWindowSeconds : 60;
        _retentionDays = recorder.RetentionDays = settings.RetentionDays;
        alarmService.Thresholds = settings.Thresholds;

        var t = alarmService.Thresholds;
        (_maxTemperatureC, _minVoltageMv, _maxCurrentMa, _maxAttitudeDeg) =
            (t.MaxTemperatureC, t.MinVoltageMv, t.MaxCurrentMa, t.MaxAttitudeDeg);

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _uiTimer.Tick += (_, _) => OnUiTick();
        RefreshPorts();
    }

    /// <summary>历史回放页的 ViewModel。</summary>
    public HistoryViewModel History { get; }

    /// <summary>固件升级页的 ViewModel。</summary>
    public FirmwareViewModel Firmware { get; }

    /// <summary>数据库文件位置，显示在界面上方便找到。</summary>
    public string DatabasePath =>
        _repository is SqliteTelemetryRepository sqlite ? sqlite.DatabasePath : "（未知）";

    /// <summary>告警列表（新的在最上面）。</summary>
    public ObservableCollection<AlarmItem> Alarms { get; } = [];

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

    // ---------------- 记录与告警 ----------------

    /// <summary>是否把遥测写入数据库。告警和指令日志始终记录。</summary>
    [ObservableProperty]
    private bool _isRecording = true;

    [ObservableProperty]
    private string _recorderText = "—";

    /// <summary>遥测保留天数，0 为永久保留。</summary>
    [ObservableProperty]
    private int _retentionDays;

    partial void OnRetentionDaysChanged(int value)
    {
        _recorder.RetentionDays = value;
        SaveSettings();
        AddLog(value > 0 ? $"遥测数据保留 {value} 天" : "遥测数据永久保留");
    }

    [ObservableProperty]
    private string _activeAlarmText = "无";

    [ObservableProperty]
    private double _maxTemperatureC;

    [ObservableProperty]
    private double _minVoltageMv;

    [ObservableProperty]
    private double _maxCurrentMa;

    [ObservableProperty]
    private double _maxAttitudeDeg;

    partial void OnIsRecordingChanged(bool value)
    {
        _recorder.IsRecording = value;
        AddLog(value ? "开始记录遥测数据" : "暂停记录遥测数据");
    }

    [RelayCommand]
    private void ApplyThresholds()
    {
        _alarmService.Thresholds = _alarmService.Thresholds with
        {
            MaxTemperatureC = MaxTemperatureC,
            MinVoltageMv = MinVoltageMv,
            MaxCurrentMa = MaxCurrentMa,
            MaxAttitudeDeg = MaxAttitudeDeg,
        };
        AddLog($"告警阈值已更新：温度 ≤ {MaxTemperatureC} °C，电压 ≥ {MinVoltageMv} mV，电流 ≤ {MaxCurrentMa} mA，姿态 ≤ {MaxAttitudeDeg}°");
        SaveSettings();
    }

    [RelayCommand]
    private void ClearAlarms() => Alarms.Clear();

    // ---------------- 连接参数 ----------------

    /// <summary>当前选择的传输方式。连接中切换会自动断开并用新方式重连（一键切换）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSerialSelected), nameof(IsTcpSelected), nameof(IsModbusSelected), nameof(IsReplaySelected), nameof(IsNetworkSelected), nameof(IsFrameProtocol))]
    private SourceKind _selectedKind = SourceKind.Tcp;

    public bool IsSerialSelected
    {
        get => SelectedKind == SourceKind.Serial;
        set
        {
            if (value)
            {
                SelectedKind = SourceKind.Serial;
            }
        }
    }

    public bool IsTcpSelected
    {
        get => SelectedKind == SourceKind.Tcp;
        set
        {
            if (value)
            {
                SelectedKind = SourceKind.Tcp;
            }
        }
    }

    public bool IsModbusSelected
    {
        get => SelectedKind == SourceKind.ModbusTcp;
        set
        {
            if (value)
            {
                SelectedKind = SourceKind.ModbusTcp;
            }
        }
    }

    public bool IsReplaySelected
    {
        get => SelectedKind == SourceKind.Replay;
        set
        {
            if (value)
            {
                SelectedKind = SourceKind.Replay;
            }
        }
    }

    public bool IsNetworkSelected => SelectedKind is SourceKind.Tcp or SourceKind.ModbusTcp;

    /// <summary>自定义协议（串口 / TCP / 回放）才有原始帧和下位机心跳。</summary>
    public bool IsFrameProtocol => SelectedKind != SourceKind.ModbusTcp;

    [ObservableProperty]
    private int _modbusPort = 5020;

    [ObservableProperty]
    private byte _modbusUnitId = 1;

    [ObservableProperty]
    private int _modbusPollMs = 50;

    // ---------------- 录制与回放 ----------------

    public IReadOnlyList<double> ReplaySpeedOptions { get; } = [0.5, 1, 2, 5, 10, 50];

    [ObservableProperty]
    private string _replayFile;

    [ObservableProperty]
    private double _replaySpeed = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordButtonText))]
    private bool _isCapturing;

    public string RecordButtonText => IsCapturing ? "停止录制" : "录制原始数据";

    /// <summary>录制文件目录。</summary>
    public string RecordingDirectory { get; } = System.IO.Path.Combine(App.DataDirectory, "recordings");

    [RelayCommand]
    private void BrowseReplay()
    {
        if (_dialogs.ShowOpenFile("选择录制文件", "录制文件|*.tsrec|所有文件|*.*", RecordingDirectory) is { } path)
        {
            ReplayFile = path;
        }
    }

    private bool CanCapture => IsOpen && _source is FrameTelemetrySource && SelectedKind != SourceKind.Replay;

    [RelayCommand(CanExecute = nameof(CanCapture))]
    private void ToggleCapture()
    {
        if (_source is not FrameTelemetrySource source)
        {
            return;
        }

        if (IsCapturing)
        {
            var bytes = source.StopRecording();
            IsCapturing = false;
            AddLog($"录制结束，共 {bytes / 1024.0:0.0} KB");
            return;
        }

        try
        {
            var path = System.IO.Path.Combine(RecordingDirectory, $"{DateTime.Now:yyyyMMdd_HHmmss}{RecordingFile.Extension}");
            source.StartRecording(path);
            ReplayFile = path; // 停止后切到"回放"就能直接播放刚录的
            IsCapturing = true;
            AddLog($"开始录制原始数据：{path}");
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            AddLog($"无法录制：{ex.Message}");
        }
    }

    // ---------------- 遥测参数表 ----------------

    /// <summary>参数表文件，空为内置。重新连接后生效。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DefinitionText))]
    private string _definitionFile;

    public string DefinitionText => DefinitionFile.Length == 0 ? "内置（标准遥测）" : DefinitionFile;

    public ObservableCollection<ParameterRow> Parameters { get; } = [];

    [RelayCommand]
    private void BrowseDefinition()
    {
        if (_dialogs.ShowOpenFile("选择参数表", "参数表|*.json|所有文件|*.*") is { } path)
        {
            ApplyDefinition(path);
        }
    }

    [RelayCommand]
    private void ResetDefinition() => ApplyDefinition("");

    private void ApplyDefinition(string path)
    {
        try
        {
            if (path.Length > 0)
            {
                TelemetryDefinition.Parse(System.IO.File.ReadAllText(path)); // 选中时就检查，不等到连接时才报错
            }

            DefinitionFile = path;
            SaveSettings();
            AddLog($"遥测参数表：{DefinitionText}（重新连接后生效）");
        }
        catch (Exception ex) when (ex is ProtocolException or System.IO.IOException or UnauthorizedAccessException)
        {
            AddLog($"参数表无效，未采用：{ex.Message}");
        }
    }

    partial void OnSelectedKindChanged(SourceKind value)
    {
        if (IsOpen && !_isSwitching)
        {
            _ = SwitchSourceAsync(value);
        }
    }

    /// <summary>一键切换：断开当前连接，用新的传输方式重新连接。</summary>
    private async Task SwitchSourceAsync(SourceKind kind)
    {
        _isSwitching = true;
        try
        {
            AddLog($"切换传输方式为 {DescribeKind(kind)}");
            await DisconnectAsync();
            await ConnectAsync();
        }
        finally
        {
            _isSwitching = false;
        }
    }

    private static string DescribeKind(SourceKind kind) => kind switch
    {
        SourceKind.Serial => "串口",
        SourceKind.Tcp => "TCP",
        SourceKind.Replay => "回放",
        _ => "Modbus TCP",
    };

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
    [NotifyCanExecuteChangedFor(nameof(ToggleCaptureCommand))]
    private bool _isOpen;

    private bool CanConnect => !IsOpen;

    private bool CanUseDevice => IsOpen && SelectedKind != SourceKind.Replay;

    [RelayCommand]
    private void RefreshPorts()
    {
        PortNames.Clear();
        foreach (var name in SerialTransport.GetPortNames())
        {
            PortNames.Add(name);
        }

        // 上次用的串口不在了（设备没插）就换成第一个可用的。
        if (SelectedPort is null || !PortNames.Contains(SelectedPort))
        {
            SelectedPort = PortNames.FirstOrDefault();
        }
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        try
        {
            var source = _sourceFactory.Create(CurrentSource());
            _source = source;

            source.StateChanged += state => System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
            {
                ConnectionText = $"{source.DisplayName}：{DescribeState(state)}";
                IsConnected = state == ConnectionState.Connected;
                AddLog($"连接状态：{DescribeState(state)}");
            });
            source.TelemetryDecoded += OnTelemetryDecoded;
            if (source is IRawFrameSource raw)
            {
                raw.RawFrame += EnqueueRawFrame;
            }

            _alarmService.Reset();
            _heartbeatTimeoutReported = false;
            ChartClearRequested?.Invoke();

            await source.OpenAsync();
            IsOpen = true;
            Firmware.Target = SelectedKind == SourceKind.Replay ? null : source as IFirmwareTarget;
            _uiTimer.Start();
            AddLog($"打开 {source.DisplayName}");
            SaveSettings();
        }
        catch (Exception ex)
        {
            AddLog($"连接失败：{ex.Message}");
            await DisconnectAsync();
        }
    }

    private SourceSettings CurrentSource() => new()
    {
        Kind = SelectedKind,
        SerialPort = SelectedPort ?? "COM3",
        BaudRate = BaudRate,
        Host = TcpHost,
        TcpPort = TcpPort,
        ModbusPort = ModbusPort,
        ModbusUnitId = ModbusUnitId,
        ModbusPollMs = ModbusPollMs,
        ReplayFile = ReplayFile,
        ReplaySpeed = ReplaySpeed,
        DefinitionFile = DefinitionFile,
    };

    /// <summary>保存连接参数、已生效的阈值和显示设置，下次启动自动恢复。</summary>
    public void SaveSettings() => _settingsStore.Save(new AppSettings
    {
        Source = CurrentSource(),
        Thresholds = _alarmService.Thresholds,
        ChartWindowSeconds = ChartWindowSeconds,
        RetentionDays = RetentionDays,
    });

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        _uiTimer.Stop();
        var source = _source;
        _source = null;
        Firmware.Target = null;
        if (source is not null)
        {
            source.TelemetryDecoded -= OnTelemetryDecoded;
            if (source is IRawFrameSource raw)
            {
                raw.RawFrame -= EnqueueRawFrame;
            }

            await source.DisposeAsync();
            AddLog($"关闭 {source.DisplayName}");
        }

        IsCapturing = false;
        IsOpen = false;
        IsConnected = false;
        IsHeartbeatOk = false;
        ConnectionText = "未连接";
    }

    [RelayCommand]
    private void ResetStats() => _source?.ResetStats();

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
        if (_source is null)
        {
            return;
        }

        try
        {
            var sentAt = _timeProvider.GetUtcNow();
            var result = await _source.SetSamplePeriodAsync(SamplePeriodMs);
            LogCommand(sentAt, $"设置采样周期 {SamplePeriodMs} ms", result);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or NModbus.SlaveException)
        {
            AddLog($"发送失败：{ex.Message}");
        }
    }

    private async Task SendRemoteAsync(RemoteCommand command)
    {
        if (_source is null)
        {
            return;
        }

        try
        {
            var sentAt = _timeProvider.GetUtcNow();
            var result = await _source.SendRemoteCommandAsync(command);
            LogCommand(sentAt, $"遥控 {command}", result);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or NModbus.SlaveException)
        {
            AddLog($"发送失败：{ex.Message}");
        }
    }

    /// <summary>指令结果写日志并入库。</summary>
    private void LogCommand(DateTimeOffset sentAt, string action, CommandResult result)
    {
        AddLog(Describe(action, result));
        _recorder.Post(new CommandLogEntry(
            sentAt, action, result.Sequence, result.Result?.ToString() ?? "Timeout", result.Attempts));
    }

    /// <summary>
    /// 接收线程上调用：入库 + 阈值判定。只做入队，不碰界面。
    /// </summary>
    private void OnTelemetryDecoded(TelemetryPoint point)
    {
        // 回放的是历史数据，重复入库会污染历史记录。
        var replaying = _source is null or FrameTelemetrySource { IsReplay: true };
        if (!replaying)
        {
            _recorder.Post(point);
        }

        foreach (var alarm in _alarmService.Evaluate(point))
        {
            if (!replaying)
            {
                _recorder.Post(alarm);
            }

            _thresholdAlarmQueue.Enqueue(alarm);
        }
    }

    private void ShowAlarm(AlarmEvent alarm)
    {
        Alarms.Insert(0, new AlarmItem(alarm));
        while (Alarms.Count > MaxAlarmLines)
        {
            Alarms.RemoveAt(Alarms.Count - 1);
        }

        AddLog($"{(alarm.Recovered ? "恢复" : "告警")}[{alarm.Code:X2}] {alarm.Message}");
    }

    /// <summary>上位机自己判定的告警（如心跳超时）：入库并显示。</summary>
    private void RaiseLocalAlarm(AlarmEvent alarm)
    {
        if (_source is not FrameTelemetrySource { IsReplay: true })
        {
            _recorder.Post(alarm);
        }

        ShowAlarm(alarm);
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
        if (_source is null)
        {
            return;
        }

        _batch.Clear();
        while (_source.Telemetry.TryRead(out var point))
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

        // 下位机上报的告警：入库并显示。
        while (_source.Alarms.TryRead(out var deviceAlarm))
        {
            RaiseLocalAlarm(deviceAlarm);
        }

        // 阈值告警：接收线程上已入库，这里只显示。
        while (_thresholdAlarmQueue.TryDequeue(out var thresholdAlarm))
        {
            ShowAlarm(thresholdAlarm);
        }

        DrainRawFrames();
        UpdateHeartbeat();
        UpdateStats();

        // 参数表 5 Hz 刷新就够看，不必跟着 50 ms 的曲线走。
        if (_uiTicks++ % 4 == 0)
        {
            UpdateParameters();
        }

        if (_source is FrameTelemetrySource { ReplayProgress: { } progress })
        {
            ConnectionText = $"{_source.DisplayName}：{(progress >= 1 ? "播放完毕" : $"{progress:P0}")}";
        }
    }

    private void UpdateParameters()
    {
        if (_source is not IParameterSource { LatestParameters: { } snapshot } || ReferenceEquals(snapshot, _shownParameters))
        {
            return;
        }

        if (_shownParameters?.Definition != snapshot.Definition)
        {
            Parameters.Clear();
            foreach (var definition in snapshot.Definition.Parameters)
            {
                Parameters.Add(new ParameterRow(definition));
            }
        }

        _shownParameters = snapshot;
        for (var i = 0; i < Parameters.Count; i++)
        {
            Parameters[i].Update(snapshot);
        }
    }

    private void UpdateLatest(TelemetryPoint latest)
    {
        LatestText =
            $"序号    {latest.Sequence}\n" +
            $"温度    {latest.TemperatureC,8:F1} °C\n" +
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

    /// <summary>
    /// 链路存活检测：超过 3 秒没确认链路正常（自定义协议没收到心跳 / Modbus 轮询失败）就报通信告警。
    /// 心跳的发送和 TCP 超时重连在数据源内部处理，这里只负责告警。
    /// </summary>
    private void UpdateHeartbeat()
    {
        var stale = _source!.IsLinkStale;
        IsHeartbeatOk = IsConnected && !stale && _source.SinceLastAlive is not null;

        if (stale)
        {
            if (!_heartbeatTimeoutReported)
            {
                _heartbeatTimeoutReported = true;
                var what = IsFrameProtocol ? "未收到下位机心跳" : "Modbus 轮询无响应";
                var since = _source.SinceLastAlive is { } s ? $"已 {s.TotalSeconds:F1} 秒" : "连接后一直";
                RaiseLocalAlarm(new AlarmEvent(_timeProvider.GetUtcNow(), AlarmSource.Communication, HeartbeatTimeoutCode,
                    $"链路超时：{since}{what}"));
            }
        }
        else if (_heartbeatTimeoutReported)
        {
            _heartbeatTimeoutReported = false;
            RaiseLocalAlarm(new AlarmEvent(_timeProvider.GetUtcNow(), AlarmSource.Communication, HeartbeatTimeoutCode,
                "链路已恢复", Recovered: true));
        }
    }

    private void UpdateStats()
    {
        var stats = _source!.GetStats();
        var alive = _source.SinceLastAlive is { } since ? $"{since.TotalSeconds:F1} 秒前" : "无";
        StatsText = IsFrameProtocol
            ? $"收到 {stats.FramesReceived} 帧，丢失 {stats.FramesLost}，收包率 {stats.ReceiveRate:P2}\n" +
              $"CRC 错误 {stats.CrcErrors}，丢弃字节 {stats.DiscardedBytes}\n" +
              $"上次心跳 {alive}"
            : $"收到 {stats.FramesReceived} 个样本，漏采 {stats.FramesLost}，采集率 {stats.ReceiveRate:P2}\n" +
              $"轮询失败 {stats.CrcErrors} 次（轮询间隔大于采样周期时会漏采）\n" +
              $"上次轮询成功 {alive}";

        var error = _recorder.LastError is { } e ? $"\n写库错误：{e}" : string.Empty;
        RecorderText = $"已写入 {_recorder.Written} 条，待写 {_recorder.Pending}，丢弃 {_recorder.Dropped}{error}";

        var active = _alarmService.ActiveAlarmCodes;
        ActiveAlarmText = active.Count == 0 ? "无" : string.Join("、", active.Select(DescribeAlarmCode));
    }

    private static string DescribeAlarmCode(byte code) => code switch
    {
        AlarmService.TemperatureHighCode => "温度过高",
        AlarmService.VoltageLowCode => "电压过低",
        AlarmService.CurrentHighCode => "电流过大",
        AlarmService.AttitudeOverCode => "姿态超限",
        _ => $"0x{code:X2}",
    };

    private void AddLog(string message)
    {
        Logs.Insert(0, $"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        while (Logs.Count > MaxLogLines)
        {
            Logs.RemoveAt(Logs.Count - 1);
        }
    }
}
