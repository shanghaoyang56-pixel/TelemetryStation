using Microsoft.Extensions.Logging;
using TelemetryStation.Infrastructure.Transport;

namespace TelemetryStation.Infrastructure.Sources;

public enum SourceKind
{
    /// <summary>串口，自定义二进制协议。</summary>
    Serial,

    /// <summary>TCP 客户端，自定义二进制协议。</summary>
    Tcp,

    /// <summary>Modbus TCP 主站，轮询保持寄存器。</summary>
    ModbusTcp,
}

/// <summary>连接参数：界面上填写的全部内容，按 Kind 取用其中一部分。</summary>
public sealed record SourceSettings
{
    public SourceKind Kind { get; init; } = SourceKind.Tcp;

    public string SerialPort { get; init; } = "COM3";

    public int BaudRate { get; init; } = 115200;

    public string Host { get; init; } = "127.0.0.1";

    public int TcpPort { get; init; } = 9000;

    public int ModbusPort { get; init; } = 5020;

    public byte ModbusUnitId { get; init; } = 1;

    public int ModbusPollMs { get; init; } = 50;
}

/// <summary>
/// 按连接参数创建数据源。界面"一键切换"就是用新参数重新 Create。
/// </summary>
public sealed class TelemetrySourceFactory(ILoggerFactory loggerFactory, TimeProvider timeProvider)
{
    public ITelemetrySource Create(SourceSettings settings) => settings.Kind switch
    {
        SourceKind.Serial => new FrameTelemetrySource(
            new SerialTransport(settings.SerialPort, settings.BaudRate, loggerFactory.CreateLogger<SerialTransport>()),
            loggerFactory, timeProvider),

        SourceKind.Tcp => new FrameTelemetrySource(
            new TcpTransport(settings.Host, settings.TcpPort, loggerFactory.CreateLogger<TcpTransport>()),
            loggerFactory, timeProvider),

        SourceKind.ModbusTcp => new ModbusTelemetrySource(
            new ModbusOptions
            {
                Host = settings.Host,
                Port = settings.ModbusPort,
                UnitId = settings.ModbusUnitId,
                PollInterval = TimeSpan.FromMilliseconds(Math.Clamp(settings.ModbusPollMs, 10, 5000)),
            },
            loggerFactory.CreateLogger<ModbusTelemetrySource>(), timeProvider),

        _ => throw new ArgumentOutOfRangeException(nameof(settings), settings.Kind, "未知的传输方式"),
    };
}
