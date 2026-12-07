using BCHealthMonitor.Endpoints;
using Microsoft.Extensions.Time.Testing;

namespace BCHealthMonitor.Tests;

public class RejectedKeyLogTests
{
    [Fact]
    public void LogsTheFirstRejection_ThenOncePerWindow_WithTheSuppressedCount()
    {
        var time = new FakeTimeProvider();
        var log = new RejectedKeyLog(time);

        Assert.True(log.ShouldLog(out var suppressed));
        Assert.Equal(0, suppressed);
        for (var i = 0; i < 500; i++)
        {
            Assert.False(log.ShouldLog(out _));
        }

        time.Advance(RejectedKeyLog.Window);
        Assert.True(log.ShouldLog(out suppressed));
        Assert.Equal(500, suppressed);
        Assert.False(log.ShouldLog(out _));
    }
}
