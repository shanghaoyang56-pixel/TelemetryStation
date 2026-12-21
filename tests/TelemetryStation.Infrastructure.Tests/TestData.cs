using TelemetryStation.Core.Models;

namespace TelemetryStation.Infrastructure.Tests;

internal static class TestData
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);

    public static TelemetryPoint Point(
        int index = 0,
        double temperature = 25,
        int voltage = 7400,
        int current = 1200,
        double roll = 0,
        double pitch = 0,
        DeviceStatus status = DeviceStatus.HeaterOn) => new(
            DeviceTimestampMs: (uint)(index * 100),
            ReceivedAt: T0.AddMilliseconds(index * 100),
            Sequence: (ushort)index,
            TemperatureC: temperature,
            VoltageMv: voltage,
            CurrentMa: current,
            RollDeg: roll,
            PitchDeg: pitch,
            YawDeg: index % 360 - 180,
            Status: status);

    /// <summary>每个测试一个独立的临时数据库文件，测试结束删除。</summary>
    public sealed class TempDatabase : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"telemetry-test-{Guid.NewGuid():N}.db");

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try
                {
                    File.Delete(Path + suffix);
                }
                catch (IOException)
                {
                }
            }
        }
    }
}
