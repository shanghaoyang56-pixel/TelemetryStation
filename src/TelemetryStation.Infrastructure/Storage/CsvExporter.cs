using System.Globalization;
using System.Text;
using TelemetryStation.Core.Models;

namespace TelemetryStation.Infrastructure.Storage;

/// <summary>
/// 导出遥测数据为 CSV。文件用带 BOM 的 UTF-8，Excel 直接打开中文表头不乱码；
/// 数值一律用 InvariantCulture，避免在德语等系统下小数点变成逗号。
/// </summary>
public static class CsvExporter
{
    public const string Header = "接收时间,设备时间戳(ms),序号,温度(°C),电压(mV),电流(mA),滚转(°),俯仰(°),偏航(°),状态";

    public static async Task<int> ExportAsync(
        IEnumerable<TelemetryPoint> points, string path, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, useAsync: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return await WriteAsync(points, writer, cancellationToken);
    }

    public static async Task<int> WriteAsync(
        IEnumerable<TelemetryPoint> points, TextWriter writer, CancellationToken cancellationToken = default)
    {
        await writer.WriteLineAsync(Header);
        var count = 0;
        foreach (var p in points)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteLineAsync(FormatRow(p));
            count++;
        }

        await writer.FlushAsync(cancellationToken);
        return count;
    }

    public static string FormatRow(TelemetryPoint p)
    {
        var c = CultureInfo.InvariantCulture;
        return string.Join(',',
            p.ReceivedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", c),
            p.DeviceTimestampMs.ToString(c),
            p.Sequence.ToString(c),
            p.TemperatureC.ToString("0.0", c),
            p.VoltageMv.ToString(c),
            p.CurrentMa.ToString(c),
            p.RollDeg.ToString("0.00", c),
            p.PitchDeg.ToString("0.00", c),
            p.YawDeg.ToString("0.00", c),
            FormatStatus(p.Status));
    }

    /// <summary>状态位写成 "PayloadOn|HeaterOn"，用竖线分隔避免和 CSV 的逗号冲突。</summary>
    public static string FormatStatus(DeviceStatus status) => status == DeviceStatus.None
        ? "None"
        : string.Join('|', Enum.GetValues<DeviceStatus>().Where(f => f != DeviceStatus.None && status.HasFlag(f)));
}
