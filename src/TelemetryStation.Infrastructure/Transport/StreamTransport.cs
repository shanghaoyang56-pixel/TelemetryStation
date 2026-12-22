using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using TelemetryStation.Core.Abstractions;

namespace TelemetryStation.Infrastructure.Transport;

/// <summary>一条已建立的连接：数据流和它的持有者（TcpClient、SerialPort）。释放持有者即断开。</summary>
public sealed record StreamConnection(Stream Stream, IDisposable Owner) : IDisposable
{
    public void Dispose() => Owner.Dispose();
}

/// <summary>
/// 基于 Stream 的传输基类：后台循环负责连接、读取和断线重连，子类只需要实现"怎么建立连接"。
/// 断线后按 1、2、4… 秒退避重连，上限 30 秒。
/// </summary>
public abstract class StreamTransport(ILogger logger) : ITransport
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile StreamConnection? _connection;

    public abstract string DisplayName { get; }

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;

    public event Action<ReadOnlyMemory<byte>>? DataReceived;

    public event Action<ConnectionState>? StateChanged;

    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 首次连接失败时直接抛给调用方，而不是在后台一直重试。
    /// 串口名填错、被占用属于配置问题，应该立刻告诉用户。
    /// </summary>
    protected virtual bool FailFastOnOpen => false;

    protected abstract Task<StreamConnection> ConnectAsync(CancellationToken cancellationToken);

    public async Task OpenAsync(CancellationToken cancellationToken = default)
    {
        if (_loop is not null)
        {
            return;
        }

        StreamConnection? first = null;
        if (FailFastOnOpen)
        {
            SetState(ConnectionState.Connecting);
            try
            {
                first = await ConnectAsync(cancellationToken);
            }
            catch
            {
                SetState(ConnectionState.Disconnected);
                throw;
            }
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = Task.Run(() => ConnectionLoopAsync(first, ct), CancellationToken.None);
    }

    public async Task CloseAsync()
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync();
        _connection?.Dispose(); // 串口的 ReadAsync 不响应取消，只有关闭端口才能让它返回
        if (_loop is not null)
        {
            await _loop;
        }

        _cts.Dispose();
        (_cts, _loop) = (null, null);
        SetState(ConnectionState.Disconnected);
    }

    /// <summary>主动断开当前连接并进入重连，比如心跳超时时由上层调用。</summary>
    public void DropConnection() => _connection?.Dispose();

    public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var connection = _connection ?? throw new InvalidOperationException($"{DisplayName} 未连接");
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await connection.Stream.WriteAsync(data, cancellationToken);
            await connection.Stream.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        GC.SuppressFinalize(this);
    }

    private async Task ConnectionLoopAsync(StreamConnection? existing, CancellationToken ct)
    {
        var backoff = InitialBackoff;
        if (existing is null)
        {
            SetState(ConnectionState.Connecting);
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var connection = existing ?? await ConnectAsync(ct);
                existing = null;
                _connection = connection;
                backoff = InitialBackoff;
                SetState(ConnectionState.Connected);
                logger.LogInformation("已连接 {Endpoint}", DisplayName);

                await ReadLoopAsync(connection.Stream, ct);
                logger.LogWarning("{Endpoint} 连接被对端关闭", DisplayName);
            }
            catch (Exception ex) when (ex is SocketException or IOException or InvalidOperationException
                                           or UnauthorizedAccessException or OperationCanceledException)
            {
                // 串口被拔掉后重新打开会报 FileNotFoundException / UnauthorizedAccessException，都继续重试。
                if (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("{Endpoint} 连接失败或断开：{Message}，{Delay} 秒后重连",
                        DisplayName, ex.Message, backoff.TotalSeconds);
                }
            }
            finally
            {
                _connection = null;
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            SetState(ConnectionState.Reconnecting);
            try
            {
                await Task.Delay(backoff, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private async Task ReadLoopAsync(Stream stream, CancellationToken ct)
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
