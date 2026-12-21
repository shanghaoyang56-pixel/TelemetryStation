using System.Globalization;
using System.Text;
using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Storage;
using static TelemetryStation.Infrastructure.Tests.TestData;

namespace TelemetryStation.Infrastructure.Tests;

public class CsvExporterTests
{
    [Fact]
    public async Task WritesHeaderAndRows()
    {
        var writer = new StringWriter();
        var count = await CsvExporter.WriteAsync([Point(0), Point(1)], writer);

        var lines = writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, count);
        Assert.Equal(3, lines.Length);
        Assert.Equal(CsvExporter.Header, lines[0]);
        Assert.Equal(10, lines[1].Split(',').Length);
    }

    [Fact]
    public void RowUsesInvariantCultureAndPipeSeparatedStatus()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE"); // 德语系统小数点是逗号
            var row = CsvExporter.FormatRow(Point(3, temperature: 25.26, roll: -1.5,
                status: DeviceStatus.PayloadOn | DeviceStatus.LowVoltage));
            var fields = row.Split(',');

            Assert.Equal(10, fields.Length);
            Assert.Equal("25.3", fields[3]);
            Assert.Equal("-1.50", fields[6]);
            Assert.Equal("PayloadOn|LowVoltage", fields[9]);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public async Task FileHasUtf8Bom()
    {
        var path = Path.GetTempFileName();
        try
        {
            await CsvExporter.ExportAsync([Point(0)], path);
            var bytes = await File.ReadAllBytesAsync(path);

            Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]);
            Assert.StartsWith(CsvExporter.Header, Encoding.UTF8.GetString(bytes[3..]));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void NoneStatus()
    {
        Assert.Equal("None", CsvExporter.FormatStatus(DeviceStatus.None));
    }
}
