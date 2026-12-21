using TelemetryStation.Core.Models;

namespace TelemetryStation.App.ViewModels;

/// <summary>告警列表里的一行。</summary>
public sealed class AlarmItem(AlarmEvent alarm)
{
    public AlarmEvent Alarm { get; } = alarm;

    public string Time => Alarm.OccurredAt.LocalDateTime.ToString("HH:mm:ss.fff");

    public string Kind => Alarm.Recovered ? "恢复" : "告警";

    public string Source => Alarm.Source switch
    {
        AlarmSource.Device => "下位机",
        AlarmSource.Threshold => "阈值",
        _ => "通信",
    };

    public string Code => $"0x{Alarm.Code:X2}";

    public string Message => Alarm.Message;

    public bool IsRecovered => Alarm.Recovered;
}
