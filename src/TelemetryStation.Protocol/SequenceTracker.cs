namespace TelemetryStation.Protocol;

/// <summary>
/// 按序号统计丢包。序号为 uint16，65535 之后回绕到 0。
/// </summary>
public sealed class SequenceTracker
{
    /// <summary>序号跳变超过这个值，视为对端重启而不是丢包。</summary>
    private const int MaxReasonableGap = 1000;

    private ushort? _last;

    public long Lost { get; private set; }

    public long Received { get; private set; }

    /// <summary>记录一个收到的序号，返回这次判定丢失的帧数。</summary>
    public int Observe(ushort sequence)
    {
        Received++;

        if (_last is not { } last)
        {
            _last = sequence;
            return 0;
        }

        _last = sequence;
        var gap = (ushort)(sequence - last); // 自动处理回绕
        if (gap == 0 || gap > MaxReasonableGap)
        {
            // 重复帧或对端重启：不计丢包。
            return 0;
        }

        var lost = gap - 1;
        Lost += lost;
        return lost;
    }

    public void Reset()
    {
        _last = null;
        Lost = 0;
        Received = 0;
    }
}
