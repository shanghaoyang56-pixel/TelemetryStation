using System.IO.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Infrastructure.Transport;

namespace TelemetryStation.Infrastructure.Tests;

/// <summary>用内存流代替串口，验证"打开失败立即报错"和"拔掉后自动重连"。</summary>
public sealed class StreamTransportTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task FailFastTransportThrowsOnFirstOpen()
    {
        await using var transport = new FakeSerial { Plugged = false, InitialBackoff = Fast, MaxBackoff = Fast };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => transport.OpenAsync());
        Assert.Equal(ConnectionState.Disconnected, transport.State);

        transport.Plugged = true; // 修正后可以再次打开
        await transport.OpenAsync();
        await Wait.UntilAsync(() => transport.State == ConnectionState.Connected, "打开");
    }

    [Fact]
    public async Task ReconnectsAfterUnplugAndReplug()
    {
        await using var transport = new FakeSerial { InitialBackoff = Fast, MaxBackoff = Fast };
        var received = 0;
        transport.DataReceived += d => Interlocked.Add(ref received, d.Length);
        await transport.OpenAsync();
        await transport.Device!.WriteAsync(new byte[3]);
        await Wait.UntilAsync(() => received == 3, "收到数据");

        transport.Unplug();
        await Wait.UntilAsync(() => transport.State == ConnectionState.Reconnecting && transport.Attempts >= 3, "拔掉后反复重试");
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.SendAsync(new byte[1]));

        transport.Plugged = true;
        await Wait.UntilAsync(() => transport.State == ConnectionState.Connected, "插回后恢复");
        await transport.Device!.WriteAsync(new byte[2]);
        await Wait.UntilAsync(() => received == 5, "恢复后收到数据");
    }

    [Fact]
    public async Task CloseReturnsPromptlyWhileReadIsBlocked()
    {
        var transport = new FakeSerial();
        await transport.OpenAsync();
        await transport.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(ConnectionState.Disconnected, transport.State);
    }

    private sealed class FakeSerial() : StreamTransport(NullLogger.Instance)
    {
        private Pipe? _pipe;

        public override string DisplayName => "COM-TEST";

        public volatile bool Plugged = true;

        public int Attempts;

        public Stream? Device => _pipe?.Writer.AsStream();

        protected override bool FailFastOnOpen => true;

        protected override Task<StreamConnection> ConnectAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Attempts);
            if (!Plugged)
            {
                throw new UnauthorizedAccessException("端口不存在");
            }

            var pipe = _pipe = new Pipe();
            return Task.FromResult(new StreamConnection(pipe.Reader.AsStream(), new Owner(pipe)));
        }

        public void Unplug()
        {
            Plugged = false;
            _pipe!.Writer.Complete(new IOException("设备已移除"));
        }

        private sealed class Owner(Pipe pipe) : IDisposable
        {
            public void Dispose() => pipe.Writer.Complete();
        }
    }
}
