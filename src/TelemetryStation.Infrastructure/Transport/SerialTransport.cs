using System.IO.Ports;
using Microsoft.Extensions.Logging;

namespace TelemetryStation.Infrastructure.Transport;

/// <summary>
/// 串口传输。直接循环读 BaseStream，避免 DataReceived 事件在高频下的不稳定。
/// USB 转串口被拔掉后自动重试，插回同一个端口即恢复。
/// </summary>
public sealed class SerialTransport(string portName, int baudRate, ILogger<SerialTransport> logger) : StreamTransport(logger)
{
    public override string DisplayName => $"{portName} @ {baudRate}";

    protected override bool FailFastOnOpen => true;

    public static string[] GetPortNames() => SerialPort.GetPortNames();

    protected override Task<StreamConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        var port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            ReadBufferSize = 64 * 1024,
            WriteTimeout = 1000,
        };
        try
        {
            port.Open();
            return Task.FromResult(new StreamConnection(port.BaseStream, port));
        }
        catch
        {
            port.Dispose();
            throw;
        }
    }
}
