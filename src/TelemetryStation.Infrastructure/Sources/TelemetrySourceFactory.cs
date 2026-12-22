using Microsoft.Extensions.Logging;
using TelemetryStation.Infrastructure.Recording;
using TelemetryStation.Infrastructure.Transport;
using TelemetryStation.Protocol.Definitions;

namespace TelemetryStation.Infrastructure.Sources;

public enum SourceKind
{
    /// <summary>串口，自定义二进制协议。</summary>
    Serial,

    /// <summary>TCP 客户端，自定义二进制协议。</summary>
    Tcp,

    /// <summary>Modbus TCP 主站，轮询保持寄存器。</summary>
    ModbusTcp,

    /// <summary>回放录制的原始数据文件。</summary>
    Replay,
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

    public string ReplayFile { get; init; } = "";

    public double ReplaySpeed { get; init; } = 1;

    /// <summary>遥测参数表文件，空表示用内置的。只对自定义协议生效。</summary>
    public string DefinitionFile { get; init; } = "";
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
            loggerFactory, timeProvider, definition: LoadDefinition(settings)),

        SourceKind.Tcp => new FrameTelemetrySource(
            new TcpTransport(settings.Host, settings.TcpPort, loggerFactory.CreateLogger<TcpTransport>()),
            loggerFactory, timeProvider, definition: LoadDefinition(settings)),

        SourceKind.Replay => CreateReplay(settings),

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

    private FrameTelemetrySource CreateReplay(SourceSettings settings)
    {
        var transport = new ReplayTransport(settings.ReplayFile, settings.ReplaySpeed);
        return new FrameTelemetrySource(transport, loggerFactory, transport.Clock, definition: LoadDefinition(settings));
    }

    /// <summary>参数表有错时直接抛出，由界面显示原因；不能悄悄退回内置表，否则数值会错而用户不知道。</summary>
    private static TelemetryDefinition LoadDefinition(SourceSettings settings) => settings.DefinitionFile.Length == 0
        ? TelemetryDefinition.Default
        : TelemetryDefinition.Parse(File.ReadAllText(settings.DefinitionFile));
}
