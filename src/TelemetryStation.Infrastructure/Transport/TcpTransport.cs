using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace TelemetryStation.Infrastructure.Transport;

/// <summary>TCP 客户端传输。连接失败和断线都在后台自动重连。</summary>
public sealed class TcpTransport(string host, int port, ILogger<TcpTransport> logger) : StreamTransport(logger)
{
    public override string DisplayName => $"{host}:{port}";

    protected override async Task<StreamConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(host, port, cancellationToken);
            return new StreamConnection(client.GetStream(), client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
