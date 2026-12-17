using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using TelemetryStation.Core.Abstractions;

namespace TelemetryStation.Infrastructure.Transport;

/// <summary>
/// TCP 客户端传输，断线后按指数退避自动重连（1、2、4… 秒，上限 30 秒）。
/// </summary>
public sealed class TcpTransport(string host, int port, ILogger<TcpTransport> logger) : ITransport
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _connectionTask;
    private volatile NetworkStream? _stream;

    public string DisplayName => $"{host}:{port}";

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;

    public event Action<ReadOnlyMemory<byte>>? DataReceived;

    public event Action<ConnectionState>? StateChanged;

    public Task OpenAsync(CancellationToken cancellationToken = default)
    {
        if (_connectionTask is not null)
        {
            return Task.CompletedTask;
        }

        _cts = new CancellationTokenSource();
        _connectionTask = Task.Run(() => ConnectionLoopAsync(_cts.Token));
        return Task.CompletedTask;
    }

    public async Task CloseAsync()
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync();
        try
        {
            if (_connectionTask is not null)
            {
                await _connectionTask;
            }
        }
        catch (OperationCanceledException)
        {
        }

        _cts.Dispose();
        _cts = null;
        _connectionTask = null;
        SetState(ConnectionState.Disconnected);
    }

    /// <summary>
    /// 主动断开当前连接并进入重连，比如心跳超时时由上层调用。
    /// </summary>
    public void DropConnection() => _stream?.Socket.Close();

    public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var stream = _stream ?? throw new InvalidOperationException("TCP 未连接");
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await stream.WriteAsync(data, cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync();

    private async Task ConnectionLoopAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        var firstAttempt = true;

        while (!ct.IsCancellationRequested)
        {
            SetState(firstAttempt ? ConnectionState.Connecting : ConnectionState.Reconnecting);
            firstAttempt = false;

            try
            {
                using var client = new TcpClient { NoDelay = true };
                await client.ConnectAsync(host, port, ct);
                _stream = client.GetStream();
                backoff = TimeSpan.FromSeconds(1);
                SetState(ConnectionState.Connected);
                logger.LogInformation("TCP 已连接 {Endpoint}", DisplayName);

                await ReadLoopAsync(_stream, ct);
                logger.LogWarning("TCP 连接被对端关闭");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
            {
                logger.LogWarning("TCP 连接失败或断开：{Message}，{Delay} 秒后重连", ex.Message, backoff.TotalSeconds);
            }
            finally
            {
                _stream = null;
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

    private async Task ReadLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        while (!ct.IsCancellationRequested)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                return;
            }

            DataReceived?.Invoke(buffer.AsMemory(0, read));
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
