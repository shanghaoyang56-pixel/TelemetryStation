namespace TelemetryStation.Core.Abstractions;

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
}

/// <summary>
/// 字节流传输通道（串口、TCP 等）。只负责收发原始字节，不关心协议。
/// </summary>
public interface ITransport : IAsyncDisposable
{
    /// <summary>传输方式的显示名，如 "COM3 @ 115200"。</summary>
    string DisplayName { get; }

    ConnectionState State { get; }

    /// <summary>在后台线程触发，参数是本次收到的字节。</summary>
    event Action<ReadOnlyMemory<byte>>? DataReceived;

    event Action<ConnectionState>? StateChanged;

    Task OpenAsync(CancellationToken cancellationToken = default);

    Task CloseAsync();

    Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
}
