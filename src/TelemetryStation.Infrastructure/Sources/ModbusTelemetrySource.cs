using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using NModbus;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Services;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Modbus;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Infrastructure.Sources;

public sealed record ModbusOptions
{
    public string Host { get; init; } = "127.0.0.1";

    public int Port { get; init; } = 502;

    public byte UnitId { get; init; } = ModbusRegisterMap.DefaultUnitId;

    /// <summary>轮询间隔。应不大于设备采样周期，否则会漏样本（计入丢失数）。</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>单次请求超时。</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// Modbus TCP 主站数据源：定时读保持寄存器块（功能码 03），采样序号变化即为新样本；
/// 遥控指令写命令寄存器（功能码 06）并等待从站清零、读回结果码。
/// 连接断开后按指数退避自动重连。
/// </summary>
/// <remarks>
/// Modbus 是一问一答的轮询协议，没有字节流和帧的概念，所以不走 ITransport + FrameParser，
/// 而是直接实现 ITelemetrySource。NModbus 的 master 不是线程安全的，轮询和指令共用一把锁。
/// </remarks>
public sealed class ModbusTelemetrySource : ITelemetrySource
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly ModbusOptions _options;
    private readonly ILogger<ModbusTelemetrySource> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ModbusFactory _factory = new();
    private readonly SemaphoreSlim _io = new(1, 1);
    private readonly SequenceTracker _sequence = new();
    private readonly object _statsLock = new();

    private readonly Channel<TelemetryPoint> _telemetry = Channel.CreateBounded<TelemetryPoint>(
        new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropOldest });

    private readonly Channel<AlarmEvent> _alarms = Channel.CreateUnbounded<AlarmEvent>();

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private IModbusMaster? _master;
    private ushort? _lastSequence;
    private long _pollErrors;
    private readonly LinkMonitor _link;

    public ModbusTelemetrySource(ModbusOptions options, ILogger<ModbusTelemetrySource> logger, TimeProvider? timeProvider = null)
    {
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _link = new LinkMonitor(_timeProvider, TimeSpan.FromSeconds(3));
    }

    public string DisplayName => $"Modbus {_options.Host}:{_options.Port} #{_options.UnitId}";

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;

    public event Action<ConnectionState>? StateChanged;

    public event Action<TelemetryPoint>? TelemetryDecoded;

    public ChannelReader<TelemetryPoint> Telemetry => _telemetry.Reader;

    public ChannelReader<AlarmEvent> Alarms => _alarms.Reader;

    public TimeSpan? SinceLastAlive => _link.SinceLastAlive;

    public bool IsLinkStale => _link.IsStale;

    /// <summary>Modbus 模式下 CrcErrors 表示轮询失败次数（超时、异常响应）。</summary>
    public CommunicationStats GetStats()
    {
        lock (_statsLock)
        {
            return new CommunicationStats(_sequence.Received, _sequence.Lost, Interlocked.Read(ref _pollErrors), 0);
        }
    }

    public void ResetStats()
    {
        lock (_statsLock)
        {
            _sequence.Reset();
            _lastSequence = null;
            Interlocked.Exchange(ref _pollErrors, 0);
        }
    }

    public Task OpenAsync(CancellationToken cancellationToken = default)
    {
        if (_loop is not null)
        {
            return Task.CompletedTask;
        }

        _link.OnOpened();
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => ConnectionLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task CloseAsync()
    {
        if (_cts is null)
        {
            return;
        }

        _link.OnClosed();
        await _cts.CancelAsync();
        try
        {
            if (_loop is not null)
            {
                await _loop;
            }
        }
        catch (OperationCanceledException)
        {
        }

        _cts.Dispose();
        _cts = null;
        _loop = null;
        SetState(ConnectionState.Disconnected);
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        _telemetry.Writer.TryComplete();
        _alarms.Writer.TryComplete();
    }

    public async Task<CommandResult> SendRemoteCommandAsync(RemoteCommand command, CancellationToken cancellationToken = default)
    {
        var deadline = _timeProvider.GetTimestamp();
        await _io.WaitAsync(cancellationToken);
        try
        {
            var master = _master ?? throw new InvalidOperationException("Modbus 未连接");
            await master.WriteSingleRegisterAsync(_options.UnitId, ModbusRegisterMap.CommandAddress, (ushort)command);

            // 从站执行完会把命令寄存器清零，再读结果码。
            while (_timeProvider.GetElapsedTime(deadline) < _options.RequestTimeout)
            {
                await Task.Delay(20, cancellationToken);
                var regs = await master.ReadHoldingRegistersAsync(_options.UnitId, ModbusRegisterMap.CommandAddress, 2);
                if (regs[0] == 0)
                {
                    return new CommandResult(0, (AckResult)regs[1], 1);
                }
            }

            return new CommandResult(0, null, 1);
        }
        finally
        {
            _io.Release();
        }
    }

    public async Task<CommandResult> SetSamplePeriodAsync(ushort periodMs, CancellationToken cancellationToken = default)
    {
        if (!new SetParameterPayload(periodMs).IsValid)
        {
            return new CommandResult(0, AckResult.InvalidArgument, 0);
        }

        await _io.WaitAsync(cancellationToken);
        try
        {
            var master = _master ?? throw new InvalidOperationException("Modbus 未连接");
            await master.WriteSingleRegisterAsync(_options.UnitId, ModbusRegisterMap.SamplePeriodAddress, periodMs);
            return new CommandResult(0, AckResult.Success, 1);
        }
        finally
        {
            _io.Release();
        }
    }

    private async Task ConnectionLoopAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        var first = true;

        while (!ct.IsCancellationRequested)
        {
            SetState(first ? ConnectionState.Connecting : ConnectionState.Reconnecting);
            first = false;

            using var client = new TcpClient { NoDelay = true };
            try
            {
                await client.ConnectAsync(_options.Host, _options.Port, ct);
                var master = _factory.CreateMaster(client);
                master.Transport.ReadTimeout = (int)_options.RequestTimeout.TotalMilliseconds;
                master.Transport.WriteTimeout = (int)_options.RequestTimeout.TotalMilliseconds;
                master.Transport.Retries = 0;

                await _io.WaitAsync(ct);
                _master = master;
                _io.Release();

                backoff = TimeSpan.FromSeconds(1);
                SetState(ConnectionState.Connected);
                _logger.LogInformation("Modbus 已连接 {Endpoint}", DisplayName);

                await PollLoopAsync(master, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                _logger.LogWarning("Modbus 连接失败或断开：{Message}，{Delay} 秒后重连", ex.Message, backoff.TotalSeconds);
            }
            finally
            {
                await _io.WaitAsync(CancellationToken.None);
                _master?.Dispose();
                _master = null;
                _io.Release();
            }

            try
            {
                SetState(ConnectionState.Reconnecting);
                await Task.Delay(backoff, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    /// <summary>
    /// 轮询循环。从站异常响应（SlaveException）只计一次错误继续轮询；
    /// 连续 3 次超时视为连接已失效，抛出去由外层重连。
    /// </summary>
    private async Task PollLoopAsync(IModbusMaster master, CancellationToken ct)
    {
        var consecutiveTimeouts = 0;
        using var timer = new PeriodicTimer(_options.PollInterval, _timeProvider);

        while (await timer.WaitForNextTickAsync(ct))
        {
            ushort[] registers;
            await _io.WaitAsync(ct);
            try
            {
                registers = await master.ReadHoldingRegistersAsync(_options.UnitId, ModbusRegisterMap.TelemetryStart, ModbusRegisterMap.BlockLength);
                consecutiveTimeouts = 0;
            }
            catch (SlaveException ex)
            {
                Interlocked.Increment(ref _pollErrors);
                _logger.LogWarning("Modbus 异常响应：{Message}", ex.Message);
                continue;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                Interlocked.Increment(ref _pollErrors);
                if (++consecutiveTimeouts >= 3)
                {
                    throw new IOException("Modbus 连续轮询失败", ex);
                }

                continue;
            }
            finally
            {
                _io.Release();
            }

            _link.MarkAlive();
            HandleSample(registers);
        }
    }

    private void HandleSample(ushort[] registers)
    {
        var (payload, sequence) = ModbusRegisterMap.DecodeTelemetry(registers);
        lock (_statsLock)
        {
            if (_lastSequence == sequence)
            {
                return; // 从站还没产生新样本
            }

            _lastSequence = sequence;
            _sequence.Observe(sequence);
        }

        var point = payload.ToPoint(sequence, _timeProvider.GetUtcNow());
        _telemetry.Writer.TryWrite(point);
        TelemetryDecoded?.Invoke(point);
    }

    private void SetState(ConnectionState state)
    {
        if (State == state)
        {
            return;
        }

        State = state;
        StateChanged?.Invoke(state);
    }
}
