using System.Net;
using System.Net.Sockets;
using NModbus;
using TelemetryStation.Protocol.Modbus;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Simulator;

/// <summary>
/// Modbus TCP 从站：按采样周期刷新保持寄存器，轮询命令寄存器执行遥控指令。
/// 寄存器表见 ModbusRegisterMap / docs/protocol.md。
/// </summary>
public sealed class ModbusDeviceSimulator(int port, DeviceModel device, Action<string> log)
{
    private ushort _sequence;
    private ushort _lastPeriodRegister;

    public async Task RunAsync(CancellationToken ct)
    {
        var factory = new ModbusFactory();
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();

        var network = factory.CreateSlaveNetwork(listener);
        var slave = factory.CreateSlave(ModbusRegisterMap.DefaultUnitId);
        network.AddSlave(slave);
        var registers = slave.DataStore.HoldingRegisters;

        _lastPeriodRegister = (ushort)device.PeriodMs;
        registers.WritePoints(ModbusRegisterMap.SamplePeriodAddress, [_lastPeriodRegister]);

        log($"Modbus TCP 从站监听 0.0.0.0:{port}，从站地址 {ModbusRegisterMap.DefaultUnitId}，寄存器 0–{ModbusRegisterMap.BlockLength - 1}");
        var listenTask = network.ListenAsync(ct);

        try
        {
            var block = new ushort[ModbusRegisterMap.SequenceAddress + 1];
            while (!ct.IsCancellationRequested)
            {
                HandleCommandRegister(registers);
                HandlePeriodRegister(registers);

                var payload = device.GenerateTelemetry();
                ModbusRegisterMap.EncodeTelemetry(payload, ++_sequence, block);
                registers.WritePoints(ModbusRegisterMap.TelemetryStart, block);

                if (_sequence % 100 == 0)
                {
                    log($"已更新 {_sequence} 个样本");
                }

                await Task.Delay(device.PeriodMs, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            listener.Stop();
            try
            {
                await listenTask;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }
    }

    /// <summary>主站往 10 号寄存器写入子命令；执行后写结果到 11 号，并把 10 号清零表示已处理。</summary>
    private void HandleCommandRegister(IPointSource<ushort> registers)
    {
        var command = registers.ReadPoints(ModbusRegisterMap.CommandAddress, 1)[0];
        if (command == 0)
        {
            return;
        }

        var result = command <= byte.MaxValue ? device.Execute((RemoteCommand)command) : AckResult.UnknownCommand;
        registers.WritePoints(ModbusRegisterMap.CommandResultAddress, [(ushort)result]);
        registers.WritePoints(ModbusRegisterMap.CommandAddress, [0]);
    }

    /// <summary>主站改了 12 号寄存器就应用新周期；非法值写回原值。</summary>
    private void HandlePeriodRegister(IPointSource<ushort> registers)
    {
        var value = registers.ReadPoints(ModbusRegisterMap.SamplePeriodAddress, 1)[0];
        if (value == _lastPeriodRegister)
        {
            return;
        }

        if (device.SetPeriod(value) == AckResult.Success)
        {
            _lastPeriodRegister = value;
        }
        else
        {
            registers.WritePoints(ModbusRegisterMap.SamplePeriodAddress, [_lastPeriodRegister]);
        }
    }
}
