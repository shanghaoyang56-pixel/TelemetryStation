namespace TelemetryStation.Protocol;

/// <summary>
/// CRC-32/ISO-HDLC（zip、以太网用的那种）：反射多项式 0xEDB88320，初值和输出异或都是 0xFFFFFFFF。
/// "123456789" 的校验值为 0xCBF43926。固件整包校验用，比逐帧的 CRC-16 漏检概率低得多。
/// </summary>
public static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var b in data)
        {
            crc = (crc >> 8) ^ Table[(byte)(crc ^ b)];
        }

        return ~crc;
    }

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? (value >> 1) ^ 0xEDB88320 : value >> 1;
            }

            table[i] = value;
        }

        return table;
    }
}
