using System.IO.Ports;
using Microsoft.Extensions.Logging;
using TelemetryStation.Core.Abstractions;

namespace TelemetryStation.Infrastructure.Transport;

/// <summary>
/// 串口传输。后台任务循环读 BaseStream，避免 DataReceived 事件在高频下的不稳定。
/// </summary>
public sealed class SerialTransport(string portName, int baudRate, ILogger<SerialTransport> logger) : ITransport
{
    private SerialPort? _port;
    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public string DisplayName => $"{portName} @ {baudRate}";

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;

    public event Action<ReadOnlyMemory<byte>>? DataReceived;

    public event Action<ConnectionState>? StateChanged;

    public static string[] GetPortNames() => SerialPort.GetPortNames();

    public Task OpenAsync(CancellationToken cancellationToken = default)
    {
        if (_port is { IsOpen: true })
        {
            return Task.CompletedTask;
        }

        SetState(ConnectionState.Connecting);
        try
        {
            _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
            {
                ReadBufferSize = 64 * 1024,
                WriteTimeout = 1000,
            };
            _port.Open();
        }
        catch
        {
            SetState(ConnectionState.Disconnected);
            throw;
        }

        _readCts = new CancellationTokenSource();
        _readTask = Task.Run(() => ReadLoopAsync(_port.BaseStream, _readCts.Token));
        SetState(ConnectionState.Connected);
        logger.LogInformation("串口已打开 {Port}", DisplayName);
        return Task.CompletedTask;
    }

    public async Task CloseAsync()
    {
        if (_readCts is not null)
        {
            await _readCts.CancelAsync();
        }

        _port?.Close();
        if (_readTask is not null)
        {
            try
            {
                await _readTask;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
        }

        _port?.Dispose();
        _port = null;
        _readCts?.Dispose();
        _readCts = null;
        SetState(ConnectionState.Disconnected);
    }

    public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var port = _port ?? throw new InvalidOperationException("串口未打开");
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await port.BaseStream.WriteAsync(data, cancellationToken);
            await port.BaseStream.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync();

    private async Task ReadLoopAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer, ct);
                if (read > 0)
                {
                    DataReceived?.Invoke(buffer.AsMemory(0, read));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException && !ct.IsCancellationRequested)
        {
            // USB 转串口被拔掉等情况。
            logger.LogWarning(ex, "串口读取异常，连接已断开");
            SetState(ConnectionState.Disconnected);
        }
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
