using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using TelemetryStation.Infrastructure.Sources;
using TelemetryStation.Infrastructure.Transport;
using TelemetryStation.Protocol;
using TelemetryStation.Simulator;

namespace TelemetryStation.Infrastructure.Tests;

/// <summary>
/// 测试用下位机：监听随机端口，每来一个连接就交给 handler 处理。
/// 默认 handler 是真正的模拟器，也可以换成"只收不回"之类的异常行为。
/// </summary>
internal sealed class FakeDevice : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<NetworkStream, CancellationToken, Task> _handler;
    private readonly Task _loop;
    private volatile TcpClient? _client;
    private int _connections;

    public FakeDevice(Func<NetworkStream, CancellationToken, Task> handler)
    {
        _handler = handler;
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Connections => Volatile.Read(ref _connections);

    public static FakeDevice Simulator(SimulatorOptions? options = null, DeviceModel? model = null)
    {
        options ??= new SimulatorOptions { TcpPort = 0, PeriodMs = 10 };
        var random = new Random(1);
        model ??= new DeviceModel(options.PeriodMs, random, _ => { });
        return new FakeDevice((stream, ct) => new DeviceSimulator(stream, model, options, random, _ => { }).RunAsync(ct));
    }

    /// <summary>逐帧处理的下位机：respond 返回要回的帧，null 表示不回。</summary>
    public static FakeDevice Scripted(Func<Frame, byte[]?> respond) => new(async (stream, ct) =>
    {
        var parser = new FrameParser();
        var buffer = new byte[4096];
        while (await stream.ReadAsync(buffer, ct) is var read and > 0)
        {
            foreach (var frame in parser.Append(buffer.AsSpan(0, read)))
            {
                if (respond(frame) is { } reply)
                {
                    await stream.WriteAsync(reply, ct);
                }
            }
        }
    });

    /// <summary>从设备侧强行断开当前连接。</summary>
    public void Kick() => _client?.Close();

    public FrameTelemetrySource CreateSource(HeartbeatOptions? heartbeat = null) => new(
        new TcpTransport("127.0.0.1", Port, NullLogger<TcpTransport>.Instance) { InitialBackoff = TimeSpan.FromMilliseconds(50) },
        NullLoggerFactory.Instance, heartbeat: heartbeat);

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        Kick();
        await _loop;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                _client = client;
                Interlocked.Increment(ref _connections);
                await _handler(client.GetStream(), _cts.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidOperationException)
            {
            }
        }
    }
}

internal static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException($"等待超时：{what}");
            }

            await Task.Delay(10);
        }
    }
}
