using System.Globalization;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using Xunit;

namespace NetworkMonitor.Tests;

public class ScheduleTests
{
    private static DateTimeOffset Time(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    private static DiscoverySchedule New(string every, string at = "02:00") => new() { Every = every, At = at, TimeZone = "America/New_York" };

    [Theory]
    [InlineData("daily", "02:00", "2026-07-01T05:59Z", "2026-06-30T06:00Z", "2026-07-01T06:00Z")]   // New York is 4 hours behind
    [InlineData("daily", "02:00", "2026-07-01T06:00Z", "2026-07-01T06:00Z", "2026-07-02T06:00Z")]
    [InlineData("hourly", "02:10", "2026-07-01T09:05Z", "2026-07-01T08:10Z", "2026-07-01T09:10Z")]
    [InlineData("6h", "02:00", "2026-07-01T04:30Z", "2026-07-01T00:00Z", "2026-07-01T06:00Z")]
    [InlineData("weekly", "02:00", "2026-07-01T12:00Z", "2026-06-28T06:00Z", "2026-07-05T06:00Z")]   // Sunday
    [InlineData("daily", "02:30", "2026-03-08T12:00Z", "2026-03-08T07:30Z", "2026-03-09T06:30Z")]    // 02:30 does not exist: clocks go forward
    [InlineData("daily", "02:00", "2026-11-01T12:00Z", "2026-11-01T07:00Z", "2026-11-02T07:00Z")]    // clocks go back
    public void FindsTheLatestAndNextTime(string every, string at, string now, string latest, string next)
    {
        Assert.Equal(Time(latest), ScheduleTimes.Latest(New(every, at), Time(now)));
        Assert.Equal(Time(next), ScheduleTimes.Next(New(every, at), Time(now)));
    }

    [Theory]
    [InlineData("off", null)]
    [InlineData("30m", null)]
    [InlineData("nightly", null)]
    [InlineData("1m", "shortest")]
    [InlineData("7h", "evenly")]
    [InlineData("36h", "evenly")]
    [InlineData("sometimes", "not understood")]
    public void MistakesAreExplained(string every, string? expected)
    {
        var problem = ScheduleTimes.Problem(New(every));
        if (expected is null) Assert.Null(problem);
        else Assert.Contains(expected, problem);
    }
}
