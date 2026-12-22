using Microsoft.Extensions.Logging.Abstractions;
using TelemetryStation.Infrastructure.Services;
using TelemetryStation.Infrastructure.Settings;
using TelemetryStation.Infrastructure.Sources;

namespace TelemetryStation.Infrastructure.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"settings-{Guid.NewGuid():N}");

    private string FilePath => Path.Combine(_directory, "settings.json");

    private SettingsStore Store => new(FilePath, NullLogger<SettingsStore>.Instance);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void RoundTrips()
    {
        var settings = new AppSettings
        {
            Source = new SourceSettings { Kind = SourceKind.ModbusTcp, Host = "10.0.0.8", ModbusPort = 502 },
            Thresholds = new AlarmThresholds { MaxTemperatureC = 45.5 },
            RetentionDays = 7,
        };
        Store.Save(settings);
        Assert.Equal(settings, Store.Load());
    }

    [Fact]
    public void FallsBackToDefaultsWhenMissingOrCorrupted()
    {
        Assert.Equal(new AppSettings(), Store.Load());
        Directory.CreateDirectory(_directory);
        File.WriteAllText(FilePath, "{ 写到一半");
        Assert.Equal(new AppSettings(), Store.Load());
    }
}
