namespace TelemetryStation.Protocol;

/// <summary>把字节格式化成 "EB 90 01 ..." 形式，用于日志和原始帧显示。</summary>
public static class HexFormatter
{
    public static string Format(ReadOnlySpan<byte> data, int maxBytes = int.MaxValue)
    {
        if (data.IsEmpty)
        {
            return string.Empty;
        }

        var shown = Math.Min(data.Length, maxBytes);
        var text = string.Create(shown * 3 - 1, data[..shown].ToArray(), static (span, bytes) =>
        {
            const string digits = "0123456789ABCDEF";
            for (var i = 0; i < bytes.Length; i++)
            {
                var offset = i * 3;
                span[offset] = digits[bytes[i] >> 4];
                span[offset + 1] = digits[bytes[i] & 0x0F];
                if (i < bytes.Length - 1)
                {
                    span[offset + 2] = ' ';
                }
            }
        });

        return shown < data.Length ? $"{text} …(+{data.Length - shown})" : text;
    }
}
