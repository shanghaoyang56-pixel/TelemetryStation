using TelemetryStation.Core.Models;
using TelemetryStation.Infrastructure.Services;
using static TelemetryStation.Infrastructure.Tests.TestData;

namespace TelemetryStation.Infrastructure.Tests;

public class AlarmServiceTests
{
    private static List<AlarmEvent> Feed(AlarmService service, IEnumerable<TelemetryPoint> points)
        => points.SelectMany(service.Evaluate).ToList();

    [Fact]
    public void NormalDataProducesNoAlarm()
    {
        var service = new AlarmService();
        var events = Feed(service, Enumerable.Range(0, 100).Select(i => Point(i)));
        Assert.Empty(events);
    }

    [Fact]
    public void TriggersOnlyAfterConsecutiveViolations()
    {
        var service = new AlarmService(new AlarmThresholds { MaxTemperatureC = 60, ConsecutiveSamples = 3 });

        Assert.Empty(service.Evaluate(Point(0, temperature: 61)));
        Assert.Empty(service.Evaluate(Point(1, temperature: 62)));
        var events = service.Evaluate(Point(2, temperature: 63));

        var alarm = Assert.Single(events);
        Assert.Equal(AlarmService.TemperatureHighCode, alarm.Code);
        Assert.Equal(AlarmSource.Threshold, alarm.Source);
        Assert.False(alarm.Recovered);
        Assert.Contains("温度过高", alarm.Message);
    }

    [Fact]
    public void SingleSpikeIsFilteredOut()
    {
        var service = new AlarmService(new AlarmThresholds { ConsecutiveSamples = 3 });
        var temps = new[] { 25.0, 70, 25, 70, 70, 25, 25 };
        var events = Feed(service, temps.Select((t, i) => Point(i, temperature: t)));
        Assert.Empty(events);
    }

    [Fact]
    public void AlarmIsReportedOnceWhileActive()
    {
        var service = new AlarmService(new AlarmThresholds { ConsecutiveSamples = 1 });
        var events = Feed(service, Enumerable.Range(0, 50).Select(i => Point(i, voltage: 6800)));

        var alarm = Assert.Single(events);
        Assert.Equal(AlarmService.VoltageLowCode, alarm.Code);
        Assert.Equal([AlarmService.VoltageLowCode], service.ActiveAlarmCodes);
    }

    [Fact]
    public void RecoveryRequiresHysteresis()
    {
        // 电压下限 7000 mV，回差 50 mV：回到 7020 不算恢复，回到 7060 才恢复。
        var service = new AlarmService(new AlarmThresholds { MinVoltageMv = 7000, ConsecutiveSamples = 1 });

        Assert.Single(service.Evaluate(Point(0, voltage: 6900)));
        Assert.Empty(service.Evaluate(Point(1, voltage: 7020)));
        var recovered = Assert.Single(service.Evaluate(Point(2, voltage: 7060)));

        Assert.True(recovered.Recovered);
        Assert.Contains("已恢复", recovered.Message);
        Assert.Empty(service.ActiveAlarmCodes);
    }

    [Fact]
    public void FlappingAroundLimitDoesNotSpam()
    {
        var service = new AlarmService(new AlarmThresholds { MaxTemperatureC = 60, ConsecutiveSamples = 1 });
        var temps = new[] { 61.0, 59.5, 60.5, 59.8, 60.2, 59.9 }; // 都在 59~61 之间来回跳
        var events = Feed(service, temps.Select((t, i) => Point(i, temperature: t)));

        Assert.Single(events); // 只有第一次越限
    }

    [Fact]
    public void AttitudeUsesLargerOfRollAndPitch()
    {
        var service = new AlarmService(new AlarmThresholds { MaxAttitudeDeg = 10, ConsecutiveSamples = 1 });
        var events = service.Evaluate(Point(0, roll: 2, pitch: -12));

        Assert.Equal(AlarmService.AttitudeOverCode, Assert.Single(events).Code);
    }

    [Fact]
    public void MultipleRulesCanFireTogether()
    {
        var service = new AlarmService(new AlarmThresholds { ConsecutiveSamples = 1 });
        var events = service.Evaluate(Point(0, temperature: 80, voltage: 6000, current: 5000));

        Assert.Equal(
            [AlarmService.TemperatureHighCode, AlarmService.VoltageLowCode, AlarmService.CurrentHighCode],
            events.Select(e => e.Code));
    }

    [Fact]
    public void ChangingThresholdTakesEffect()
    {
        var service = new AlarmService(new AlarmThresholds { ConsecutiveSamples = 1 });
        Assert.Empty(service.Evaluate(Point(0, temperature: 40)));

        service.Thresholds = service.Thresholds with { MaxTemperatureC = 35 };
        Assert.Single(service.Evaluate(Point(1, temperature: 40)));
    }

    [Fact]
    public void ResetClearsActiveState()
    {
        var service = new AlarmService(new AlarmThresholds { ConsecutiveSamples = 1 });
        service.Evaluate(Point(0, temperature: 80));
        service.Reset();

        Assert.Empty(service.ActiveAlarmCodes);
        Assert.Single(service.Evaluate(Point(1, temperature: 80))); // 重新连接后会再报一次
    }
}
