namespace TelemetryStation.Protocol.Tests;

public class SequenceTrackerTests
{
    [Fact]
    public void ContinuousSequenceHasNoLoss()
    {
        var tracker = new SequenceTracker();
        for (ushort i = 0; i < 10; i++)
        {
            Assert.Equal(0, tracker.Observe(i));
        }

        Assert.Equal(0, tracker.Lost);
        Assert.Equal(10, tracker.Received);
    }

    [Fact]
    public void GapCountsAsLoss()
    {
        var tracker = new SequenceTracker();
        tracker.Observe(1);
        Assert.Equal(3, tracker.Observe(5));
        Assert.Equal(3, tracker.Lost);
    }

    [Fact]
    public void WrapAroundIsHandled()
    {
        var tracker = new SequenceTracker();
        tracker.Observe(65534);
        Assert.Equal(0, tracker.Observe(65535));
        Assert.Equal(0, tracker.Observe(0));
        Assert.Equal(1, tracker.Observe(2));
    }

    [Fact]
    public void LargeJumpTreatedAsRestart()
    {
        var tracker = new SequenceTracker();
        tracker.Observe(40000);
        Assert.Equal(0, tracker.Observe(3));
        Assert.Equal(0, tracker.Lost);
    }
}
