using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using TelemetryStation.Simulator;

SimulatorOptions options;
try
{
    options = SimulatorOptions.Parse(args);
}
catch (HelpRequestedException)
{
    Console.WriteLine(SimulatorOptions.Usage);
    return 0;
}
catch (Exception ex) when (ex is ArgumentException or FormatException)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine(SimulatorOptions.Usage);
    return 1;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var random = options.Seed is { } seed ? new Random(seed) : new Random();
void Log(string message) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {message}");

var device = new DeviceModel(options.PeriodMs, random, Log);
Log($"模拟下位机启动：周期 {options.PeriodMs} ms，丢帧 {options.DropRate:P1}，误码 {options.CorruptRate:P1}，拆包 {(options.Split ? "开" : "关")}");

try
{
    if (options.ModbusPort is { } modbusPort)
    {
        await new ModbusDeviceSimulator(modbusPort, device, Log).RunAsync(cts.Token);
    }
    else if (options.SerialPort is { } portName)
    {
        using var port = new SerialPort(portName, options.BaudRate, Parity.None, 8, StopBits.One);
        port.Open();
        Log($"已打开串口 {portName} @ {options.BaudRate}");
        await new DeviceSimulator(port.BaseStream, device, options, random, Log).RunAsync(cts.Token);
    }
    else
    {
        var listener = new TcpListener(IPAddress.Any, options.TcpPort!.Value);
        listener.Start();
        Log($"TCP 监听 0.0.0.0:{options.TcpPort}，等待上位机连接（一次服务一个客户端）");

        while (!cts.IsCancellationRequested)
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            Log($"上位机已连接：{client.Client.RemoteEndPoint}");
            try
            {
                await new DeviceSimulator(client.GetStream(), device, options, random, Log).RunAsync(cts.Token);
            }
            catch (IOException ex)
            {
                Log($"连接异常断开：{ex.Message}");
            }

            Log("等待下一次连接");
        }

        listener.Stop();
    }
}
catch (OperationCanceledException)
{
    Log("已退出");
}

return 0;
