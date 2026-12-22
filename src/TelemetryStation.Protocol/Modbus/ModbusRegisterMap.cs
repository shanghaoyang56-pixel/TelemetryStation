using TelemetryStation.Core.Models;
using TelemetryStation.Protocol.Payloads;

namespace TelemetryStation.Protocol.Modbus;

/// <summary>
/// Modbus TCP 保持寄存器表（功能码 03 读、06 写），地址从 0 开始，从站地址默认 1。
/// 遥测字段的单位和换算与自定义协议的遥测负载完全一致，见 docs/protocol.md。
/// </summary>
/// <remarks>
/// | 地址 | 内容 | 类型 |
/// | 0–1 | 时间戳 ms（高字在前） | uint32 |
/// | 2 | 温度 ×0.1 °C | int16 |
/// | 3 | 电压 mV | uint16 |
/// | 4 | 电流 mA | int16 |
/// | 5–7 | 滚转/俯仰/偏航 ×0.01° | int16 |
/// | 8 | 状态位 | uint16 |
/// | 9 | 采样序号，每产生一个新样本加 1 | uint16 |
/// | 10 | 命令寄存器：写入遥控子命令，执行完由从站清 0 | 读写 |
/// | 11 | 上一条命令的结果码（AckResult） | 只读 |
/// | 12 | 采样周期 ms（10–5000） | 读写 |
/// </remarks>
public static class ModbusRegisterMap
{
    public const byte DefaultUnitId = 1;

    public const ushort TelemetryStart = 0;
    public const ushort SequenceAddress = 9;
    public const ushort CommandAddress = 10;
    public const ushort CommandResultAddress = 11;
    public const ushort SamplePeriodAddress = 12;

    /// <summary>一次读完的寄存器数量（0–12）。</summary>
    public const ushort BlockLength = 13;

    /// <summary>把一个遥测样本写进寄存器块的 0–9 号寄存器。</summary>
    public static void EncodeTelemetry(TelemetryPayload payload, ushort sequence, Span<ushort> registers)
    {
        if (registers.Length < SequenceAddress + 1)
        {
            throw new ArgumentException($"寄存器块至少需要 {SequenceAddress + 1} 个", nameof(registers));
        }

        registers[0] = (ushort)(payload.TimestampMs >> 16);
        registers[1] = (ushort)(payload.TimestampMs & 0xFFFF);
        registers[2] = unchecked((ushort)payload.TemperatureDeciC);
        registers[3] = payload.VoltageMv;
        registers[4] = unchecked((ushort)payload.CurrentMa);
        registers[5] = unchecked((ushort)payload.RollCentiDeg);
        registers[6] = unchecked((ushort)payload.PitchCentiDeg);
        registers[7] = unchecked((ushort)payload.YawCentiDeg);
        registers[8] = (ushort)payload.Status;
        registers[SequenceAddress] = sequence;
    }

    /// <summary>从寄存器块解出遥测样本和采样序号。</summary>
    public static (TelemetryPayload Payload, ushort Sequence) DecodeTelemetry(ReadOnlySpan<ushort> registers)
    {
        if (registers.Length < SequenceAddress + 1)
        {
            throw new ProtocolException($"寄存器块至少需要 {SequenceAddress + 1} 个，实际 {registers.Length} 个");
        }

        var payload = new TelemetryPayload(
            TimestampMs: ((uint)registers[0] << 16) | registers[1],
            TemperatureDeciC: unchecked((short)registers[2]),
            VoltageMv: registers[3],
            CurrentMa: unchecked((short)registers[4]),
            RollCentiDeg: unchecked((short)registers[5]),
            PitchCentiDeg: unchecked((short)registers[6]),
            YawCentiDeg: unchecked((short)registers[7]),
            Status: (DeviceStatus)(registers[8] & 0xFF));

        return (payload, registers[SequenceAddress]);
    }
}
