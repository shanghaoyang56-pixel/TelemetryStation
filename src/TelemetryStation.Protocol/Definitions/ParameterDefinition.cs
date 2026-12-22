using System.Buffers.Binary;

namespace TelemetryStation.Protocol.Definitions;

public enum ParameterType
{
    UInt8,
    Int8,
    UInt16,
    Int16,
    UInt32,
    Int32,
    Float32,
}

/// <summary>
/// 一个遥测参数在负载里的位置和换算方法：工程值 = 原始值 × Scale + Bias。
/// 加、改参数只改 JSON，不改代码。
/// </summary>
public sealed record ParameterDefinition
{
    /// <summary>程序内部使用的标识，如 "temperature"。</summary>
    public required string Key { get; init; }

    /// <summary>界面显示的名称。</summary>
    public required string Name { get; init; }

    /// <summary>在负载里的起始字节。</summary>
    public required int Offset { get; init; }

    public required ParameterType Type { get; init; }

    public bool BigEndian { get; init; }

    public double Scale { get; init; } = 1;

    public double Bias { get; init; }

    public string Unit { get; init; } = "";

    /// <summary>显示几位小数。</summary>
    public int Decimals { get; init; }

    /// <summary>正常范围下限，超出时在参数表里标红。不填表示不检查。</summary>
    public double? Min { get; init; }

    public double? Max { get; init; }

    public int Size => Type switch
    {
        ParameterType.UInt8 or ParameterType.Int8 => 1,
        ParameterType.UInt16 or ParameterType.Int16 => 2,
        _ => 4,
    };

    public double Decode(ReadOnlySpan<byte> payload)
    {
        Span<byte> raw = stackalloc byte[4];
        payload.Slice(Offset, Size).CopyTo(raw);
        if (BigEndian)
        {
            raw[..Size].Reverse(); // 统一按小端取值
        }

        // 第一个分支显式转 double：否则整个 switch 的类型会被推断成 float，32 位整数会丢精度。
        var value = Type switch
        {
            ParameterType.UInt8 => (double)raw[0],
            ParameterType.Int8 => (sbyte)raw[0],
            ParameterType.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(raw),
            ParameterType.Int16 => BinaryPrimitives.ReadInt16LittleEndian(raw),
            ParameterType.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(raw),
            ParameterType.Int32 => BinaryPrimitives.ReadInt32LittleEndian(raw),
            _ => BinaryPrimitives.ReadSingleLittleEndian(raw),
        };
        return value * Scale + Bias;
    }

    public bool IsInRange(double value) => !(value < Min) && !(value > Max);
}
