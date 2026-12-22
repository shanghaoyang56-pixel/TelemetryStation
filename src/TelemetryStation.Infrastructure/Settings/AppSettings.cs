using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using TelemetryStation.Infrastructure.Services;
using TelemetryStation.Infrastructure.Sources;

namespace TelemetryStation.Infrastructure.Settings;

/// <summary>重启后需要保留的用户设置。</summary>
public sealed record AppSettings
{
    public SourceSettings Source { get; init; } = new();

    public AlarmThresholds Thresholds { get; init; } = new();

    public int ChartWindowSeconds { get; init; } = 60;

    /// <summary>遥测数据保留天数，0 表示永久保留。告警和指令记录不清理。</summary>
    public int RetentionDays { get; init; } = 30;
}

/// <summary>设置存成 JSON 文件。</summary>
public sealed class SettingsStore(string path, ILogger<SettingsStore> logger)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>文件不存在或损坏时用默认值，不影响程序启动。</summary>
    public AppSettings Load()
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("设置文件读取失败，使用默认值：{Message}", ex.Message);
            return new AppSettings();
        }
    }

    /// <summary>先写临时文件再替换，避免写到一半断电留下损坏的文件。</summary>
    public void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError("设置保存失败：{Message}", ex.Message);
        }
    }
}
