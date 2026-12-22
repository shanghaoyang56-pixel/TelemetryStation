using TelemetryStation.Core.Models;

namespace TelemetryStation.Infrastructure.Services;

/// <summary>告警阈值配置。不可变，修改时整体替换。</summary>
public sealed record AlarmThresholds
{
    public double MaxTemperatureC { get; init; } = 60;

    public double MinVoltageMv { get; init; } = 7000;

    public double MaxCurrentMa { get; init; } = 3000;

    /// <summary>滚转、俯仰任一轴绝对值的上限。</summary>
    public double MaxAttitudeDeg { get; init; } = 10;

    /// <summary>连续多少个点越限才触发，用来过滤单点噪声。</summary>
    public int ConsecutiveSamples { get; init; } = 3;
}

/// <summary>
/// 阈值告警判定。每条规则是边沿触发的状态机：
/// 正常 → 连续 N 个点越限 → 告警（报一次）→ 回到限值内超过回差 → 恢复（报一次）。
/// 回差避免数值在限值附近抖动时反复告警。纯逻辑、无 IO，便于单元测试。
/// </summary>
public sealed class AlarmService
{
    public const byte TemperatureHighCode = 0x81;
    public const byte VoltageLowCode = 0x82;
    public const byte CurrentHighCode = 0x83;
    public const byte AttitudeOverCode = 0x84;

    private readonly object _lock = new();
    private readonly Rule[] _rules;
    private AlarmThresholds _thresholds;

    public AlarmService(AlarmThresholds? thresholds = null)
    {
        _thresholds = thresholds ?? new AlarmThresholds();
        _rules =
        [
            new Rule(TemperatureHighCode, "温度过高", "°C", p => p.TemperatureC, IsUpperLimit: true,
                t => t.MaxTemperatureC, Hysteresis: 1.0),
            new Rule(VoltageLowCode, "母线电压过低", "mV", p => p.VoltageMv, IsUpperLimit: false,
                t => t.MinVoltageMv, Hysteresis: 50),
            new Rule(CurrentHighCode, "电流过大", "mA", p => p.CurrentMa, IsUpperLimit: true,
                t => t.MaxCurrentMa, Hysteresis: 100),
            new Rule(AttitudeOverCode, "姿态角超限", "°", p => Math.Max(Math.Abs(p.RollDeg), Math.Abs(p.PitchDeg)),
                IsUpperLimit: true, t => t.MaxAttitudeDeg, Hysteresis: 0.5),
        ];
    }

    public AlarmThresholds Thresholds
    {
        get
        {
            lock (_lock)
            {
                return _thresholds;
            }
        }

        set
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (_lock)
            {
                _thresholds = value;
            }
        }
    }

    /// <summary>当前处于告警状态的规则代码。</summary>
    public IReadOnlyList<byte> ActiveAlarmCodes
    {
        get
        {
            lock (_lock)
            {
                return _rules.Where(r => r.Active).Select(r => r.Code).ToArray();
            }
        }
    }

    /// <summary>用一个新数据点更新所有规则，返回这一刻新产生的告警或恢复事件。</summary>
    public IReadOnlyList<AlarmEvent> Evaluate(TelemetryPoint point)
    {
        List<AlarmEvent>? events = null;
        lock (_lock)
        {
            foreach (var rule in _rules)
            {
                if (rule.Evaluate(point, _thresholds) is { } e)
                {
                    (events ??= []).Add(e);
                }
            }
        }

        return events ?? (IReadOnlyList<AlarmEvent>)[];
    }

    /// <summary>断开连接时调用，清空所有规则状态。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            foreach (var rule in _rules)
            {
                rule.Reset();
            }
        }
    }

    private sealed class Rule(
        byte code,
        string name,
        string unit,
        Func<TelemetryPoint, double> value,
        bool IsUpperLimit,
        Func<AlarmThresholds, double> limit,
        double Hysteresis)
    {
        private int _violations;

        public byte Code { get; } = code;

        public bool Active { get; private set; }

        public AlarmEvent? Evaluate(TelemetryPoint point, AlarmThresholds thresholds)
        {
            var v = value(point);
            var l = limit(thresholds);
            var violated = IsUpperLimit ? v > l : v < l;

            if (!Active)
            {
                _violations = violated ? _violations + 1 : 0;
                if (_violations < Math.Max(1, thresholds.ConsecutiveSamples))
                {
                    return null;
                }

                Active = true;
                _violations = 0;
                var cmp = IsUpperLimit ? "上限" : "下限";
                return new AlarmEvent(point.ReceivedAt, AlarmSource.Threshold, Code,
                    $"{name}：{v:0.##} {unit}（{cmp} {l:0.##} {unit}）");
            }

            // 已告警：回到限值内且超过回差才算恢复。
            var recovered = IsUpperLimit ? v <= l - Hysteresis : v >= l + Hysteresis;
            if (!recovered)
            {
                return null;
            }

            Active = false;
            return new AlarmEvent(point.ReceivedAt, AlarmSource.Threshold, Code,
                $"{name}已恢复：{v:0.##} {unit}", Recovered: true);
        }

        public void Reset()
        {
            Active = false;
            _violations = 0;
        }
    }
}
