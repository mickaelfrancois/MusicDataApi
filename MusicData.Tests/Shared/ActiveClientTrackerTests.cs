using MusicData.Shared.Telemetry;

namespace MusicData.Tests.Shared;

public class ActiveClientTrackerTests
{
    [Fact]
    public void CountsDistinctClientsPerWindow_AndPurgesOldOnes()
    {
        ManualTime time = new();
        ActiveClientTracker tracker = new(time);

        tracker.Touch("a");
        tracker.Touch("a");
        time.Advance(TimeSpan.FromMinutes(10));
        tracker.Touch("b");

        Assert.Equal(1, tracker.CountSince(TimeSpan.FromMinutes(5)));
        Assert.Equal(2, tracker.CountSince(TimeSpan.FromMinutes(60)));

        time.Advance(TimeSpan.FromMinutes(55));
        Assert.Equal(1, tracker.CountSince(TimeSpan.FromMinutes(60)));
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(0, tracker.CountSince(TimeSpan.FromMinutes(60)));
    }

    [Fact]
    public void CapsTableSize_ButStillRefreshesKnownClients()
    {
        ActiveClientTracker tracker = new(new ManualTime());
        for (int i = 0; i < ActiveClientTracker.MaxEntries + 50; i++)
            tracker.Touch("c" + i);

        Assert.Equal(ActiveClientTracker.MaxEntries, tracker.CountSince(TimeSpan.FromMinutes(5)));
        tracker.Touch("c0");
        Assert.Equal(ActiveClientTracker.MaxEntries, tracker.CountSince(TimeSpan.FromMinutes(5)));
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => 1_000;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += (long)(by.TotalSeconds * TimestampFrequency);
    }
}
