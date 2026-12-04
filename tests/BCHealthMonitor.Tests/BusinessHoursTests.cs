using BCHealthMonitor.Configuration;

namespace BCHealthMonitor.Tests;

public class BusinessHoursTests
{
    [Fact]
    public void IsBusinessHours_DuringBusinessHours_ReturnsTrue()
    {
        var options = new BusinessHoursOptions
        {
            Start = "08:00",
            End = "20:00",
            Days = new List<string> { "Mon", "Tue", "Wed", "Thu", "Fri" },
            Timezone = "UTC"
        };

        // Monday at 10:00 UTC
        var testTime = new DateTime(2024, 1, 15, 10, 0, 0, DateTimeKind.Utc);
        
        Assert.True(options.IsBusinessHours(testTime));
    }

    [Fact]
    public void IsBusinessHours_OutsideBusinessHours_ReturnsFalse()
    {
        var options = new BusinessHoursOptions
        {
            Start = "08:00",
            End = "20:00",
            Days = new List<string> { "Mon", "Tue", "Wed", "Thu", "Fri" },
            Timezone = "UTC"
        };

        // Monday at 22:00 UTC
        var testTime = new DateTime(2024, 1, 15, 22, 0, 0, DateTimeKind.Utc);
        
        Assert.False(options.IsBusinessHours(testTime));
    }

    [Fact]
    public void IsBusinessHours_OnWeekend_ReturnsFalse()
    {
        var options = new BusinessHoursOptions
        {
            Start = "08:00",
            End = "20:00",
            Days = new List<string> { "Mon", "Tue", "Wed", "Thu", "Fri" },
            Timezone = "UTC"
        };

        // Saturday at 10:00 UTC
        var testTime = new DateTime(2024, 1, 13, 10, 0, 0, DateTimeKind.Utc);
        
        Assert.False(options.IsBusinessHours(testTime));
    }

    [Fact]
    public void IsBusinessHours_OnSaturday_WhenIncluded_ReturnsTrue()
    {
        var options = new BusinessHoursOptions
        {
            Start = "08:00",
            End = "20:00",
            Days = new List<string> { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" },
            Timezone = "UTC"
        };

        // Saturday at 10:00 UTC
        var testTime = new DateTime(2024, 1, 13, 10, 0, 0, DateTimeKind.Utc);
        
        Assert.True(options.IsBusinessHours(testTime));
    }

    [Fact]
    public void IsBusinessHours_AtExactStartTime_ReturnsTrue()
    {
        var options = new BusinessHoursOptions
        {
            Start = "08:00",
            End = "20:00",
            Days = new List<string> { "Mon" },
            Timezone = "UTC"
        };

        // Monday at 08:00 UTC
        var testTime = new DateTime(2024, 1, 15, 8, 0, 0, DateTimeKind.Utc);
        
        Assert.True(options.IsBusinessHours(testTime));
    }

    [Fact]
    public void IsBusinessHours_AtExactEndTime_ReturnsFalse()
    {
        var options = new BusinessHoursOptions
        {
            Start = "08:00",
            End = "20:00",
            Days = new List<string> { "Mon" },
            Timezone = "UTC"
        };

        // Monday at 20:00 UTC (end time is exclusive)
        var testTime = new DateTime(2024, 1, 15, 20, 0, 0, DateTimeKind.Utc);
        
        Assert.False(options.IsBusinessHours(testTime));
    }

    [Fact]
    public void StartTime_ParsesCorrectly()
    {
        var options = new BusinessHoursOptions
        {
            Start = "08:30",
            End = "17:45"
        };

        Assert.Equal(new TimeOnly(8, 30), options.StartTime);
        Assert.Equal(new TimeOnly(17, 45), options.EndTime);
    }
}
