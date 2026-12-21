using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using NModbus;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Sources;
using TelemetryStation.Protocol.Modbus;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Infrastructure.Tests;

/// <summary>在测试进程里起一个 NModbus 从站，验证主站数据源的轮询、样本判定和指令下发。</summary>
public sealed class ModbusTelemetrySourceTests : IAsyncLifetime
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private IModbusSlave _slave = null!;
    private Task _listenTask = Task.CompletedTask;

    private int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private IPointSource<ushort> Registers => _slave.DataStore.HoldingRegisters;

    public Task InitializeAsync()
    {
        _listener.Start();
        var factory = new ModbusFactory();
        var network = factory.CreateSlaveNetwork(_listener);
        _slave = factory.CreateSlave(ModbusRegisterMap.DefaultUnitId);
        network.AddSlave(_slave);
        _listenTask = network.ListenAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        try
        {
            await _listenTask;
        }
        catch
        {
            // 停止监听时的异常无关紧要
        }
    }

    private ModbusTelemetrySource CreateSource() => new(
        new ModbusOptions { Host = "127.0.0.1", Port = Port, PollInterval = TimeSpan.FromMilliseconds(20) },
        NullLogger<ModbusTelemetrySource>.Instance);

    private void WriteSample(ushort sequence, short temperatureDeciC = 250)
    {
        var block = new ushort[ModbusRegisterMap.SequenceAddress + 1];
        var payload = new TelemetryPayload(sequence * 100u, temperatureDeciC, 7400, 1200, 0, 0, 0, DeviceStatus.HeaterOn);
        ModbusRegisterMap.EncodeTelemetry(payload, sequence, block);
        Registers.WritePoints(ModbusRegisterMap.TelemetryStart, block);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException("等待条件超时");
            }

            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task ConnectsAndReadsSamples()
    {
        await using var source = CreateSource();
        var received = new List<TelemetryPoint>();
        source.TelemetryDecoded += p => { lock (received) received.Add(p); };

        WriteSample(1, temperatureDeciC: 315);
        await source.OpenAsync();
        await WaitUntilAsync(() => source.State == ConnectionState.Connected);
        await WaitUntilAsync(() => { lock (received) return received.Count >= 1; });

        var point = received[0];
        Assert.Equal(1, point.Sequence);
        Assert.Equal(31.5, point.TemperatureC, 6);
        Assert.NotNull(source.SinceLastAlive);
    }

    [Fact]
    public async Task SameSequenceIsNotDuplicatedAndGapsCountAsLost()
    {
        await using var source = CreateSource();
        WriteSample(10);
        await source.OpenAsync();
        await WaitUntilAsync(() => source.GetStats().FramesReceived == 1);

        // 序号不变：轮询多次也不应产生新样本。
        await Task.Delay(150);
        Assert.Equal(1, source.GetStats().FramesReceived);

        // 跳过 11、12，直接到 13：计 2 个丢失。
        WriteSample(13);
        await WaitUntilAsync(() => source.GetStats().FramesReceived == 2);
        Assert.Equal(2, source.GetStats().FramesLost);
    }

    [Fact]
    public async Task RemoteCommandWaitsForSlaveToClearRegister()
    {
        await using var source = CreateSource();
        WriteSample(1);
        await source.OpenAsync();
        await WaitUntilAsync(() => source.State == ConnectionState.Connected);

        // 模拟从站：发现命令寄存器非零就执行，写结果码并清零。
        ushort executed = 0;
        var slaveLoop = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                var cmd = Registers.ReadPoints(ModbusRegisterMap.CommandAddress, 1)[0];
                if (cmd != 0)
                {
                    executed = cmd;
                    Registers.WritePoints(ModbusRegisterMap.CommandResultAddress, [(ushort)AckResult.Success]);
                    Registers.WritePoints(ModbusRegisterMap.CommandAddress, [0]);
                }

                await Task.Delay(10);
            }
        });

        var result = await source.SendRemoteCommandAsync(RemoteCommand.PayloadOn);

        Assert.Equal(AckResult.Success, result.Result);
        Assert.Equal((ushort)RemoteCommand.PayloadOn, executed);
    }

    [Fact]
    public async Task RemoteCommandTimesOutWhenSlaveDoesNotRespond()
    {
        await using var source = CreateSource();
        WriteSample(1);
        await source.OpenAsync();
        await WaitUntilAsync(() => source.State == ConnectionState.Connected);

        var result = await source.SendRemoteCommandAsync(RemoteCommand.Reset); // 没有从站逻辑清零

        Assert.True(result.TimedOut);
    }

    [Fact]
    public async Task SetSamplePeriodValidatesAndWritesRegister()
    {
        await using var source = CreateSource();
        WriteSample(1);
        await source.OpenAsync();
        await WaitUntilAsync(() => source.State == ConnectionState.Connected);

        Assert.Equal(AckResult.InvalidArgument, (await source.SetSamplePeriodAsync(5)).Result);
        Assert.Equal(AckResult.Success, (await source.SetSamplePeriodAsync(250)).Result);
        Assert.Equal(250, Registers.ReadPoints(ModbusRegisterMap.SamplePeriodAddress, 1)[0]);
    }

    [Fact]
    public async Task ReconnectsAfterServerUnavailable()
    {
        // 先连一个不存在的端口：应进入重连状态而不是抛异常。
        var unusedPort = new TcpListener(IPAddress.Loopback, 0);
        unusedPort.Start();
        var port = ((IPEndPoint)unusedPort.LocalEndpoint).Port;
        unusedPort.Stop();

        await using var source = new ModbusTelemetrySource(
            new ModbusOptions { Host = "127.0.0.1", Port = port }, NullLogger<ModbusTelemetrySource>.Instance);
        var states = new List<ConnectionState>();
        source.StateChanged += s => { lock (states) states.Add(s); };

        await source.OpenAsync();
        await WaitUntilAsync(() => { lock (states) return states.Contains(ConnectionState.Reconnecting); });
        Assert.NotEqual(ConnectionState.Connected, source.State);
    }
}
