using System.Globalization;

namespace TelemetryStation.Simulator;

/// <summary>
/// 命令行参数。示例：
///   --port COM4 --baud 115200          串口模式（配合 com0com 虚拟串口）
///   --tcp 9000                         TCP 服务端模式，等待上位机连接
///   --modbus 5020                      Modbus TCP 从站模式
///   --period 100                       遥测周期 ms（上位机可用 0x20 指令修改）
///   --drop 0.01 --corrupt 0.01 --split 故障注入
/// </summary>
public sealed record SimulatorOptions
{
    public string? SerialPort { get; init; }

    public int BaudRate { get; init; } = 115200;

    public int? TcpPort { get; init; }

    public int? ModbusPort { get; init; }

    public int PeriodMs { get; init; } = 100;

    /// <summary>每帧被丢弃的概率。</summary>
    public double DropRate { get; init; }

    /// <summary>每帧被翻转一个字节（制造 CRC 错误）的概率。</summary>
    public double CorruptRate { get; init; }

    /// <summary>是否把帧拆成多段、间隔几毫秒发送（制造半包和粘包）。</summary>
    public bool Split { get; init; }

    public int? Seed { get; init; }

    /// <summary>遥测负载附加电量、信号强度、陀螺温度，配合 docs/telemetry-extended.json 使用。</summary>
    public bool Extended { get; init; }

    public static SimulatorOptions Parse(string[] args)
    {
        var options = new SimulatorOptions();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} 缺少参数值");

            options = args[i] switch
            {
                "--port" => options with { SerialPort = Next() },
                "--baud" => options with { BaudRate = int.Parse(Next(), CultureInfo.InvariantCulture) },
                "--tcp" => options with { TcpPort = int.Parse(Next(), CultureInfo.InvariantCulture) },
                "--modbus" => options with { ModbusPort = int.Parse(Next(), CultureInfo.InvariantCulture) },
                "--period" => options with { PeriodMs = int.Parse(Next(), CultureInfo.InvariantCulture) },
                "--drop" => options with { DropRate = double.Parse(Next(), CultureInfo.InvariantCulture) },
                "--corrupt" => options with { CorruptRate = double.Parse(Next(), CultureInfo.InvariantCulture) },
                "--extended" => options with { Extended = true },
                "--split" => options with { Split = true },
                "--seed" => options with { Seed = int.Parse(Next(), CultureInfo.InvariantCulture) },
                "-h" or "--help" => throw new HelpRequestedException(),
                _ => throw new ArgumentException($"未知参数 {args[i]}"),
            };
        }

        var modes = new object?[] { options.SerialPort, options.TcpPort, options.ModbusPort }.Count(m => m is not null);
        if (modes != 1)
        {
            throw new ArgumentException("必须且只能指定 --port、--tcp、--modbus 其中之一");
        }

        return options;
    }

    public const string Usage = """
        TelemetryStation 模拟下位机

        用法:
          Simulator --port COM4 [--baud 115200] [选项]
          Simulator --tcp 9000 [选项]
          Simulator --modbus 5020 [--period <ms>]   （Modbus TCP 从站，故障注入选项不生效）

        选项:
          --period <ms>      遥测周期，默认 100
          --drop <0-1>       丢帧概率
          --corrupt <0-1>    误码概率（翻转一个字节）
          --split            把帧拆成多段发送
          --extended         附加 3 个扩展遥测参数（参数表见 docs/telemetry-extended.json）
          --seed <n>         随机种子，便于复现
        """;
}

public sealed class HelpRequestedException : Exception;
