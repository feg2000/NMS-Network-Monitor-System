using System.Globalization;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Core;

/// <summary>Works out when a schedule is due. All servers get the same answer for the same moment.</summary>
public static class ScheduleTimes
{
    private static readonly TimeSpan Day = TimeSpan.FromDays(1), Shortest = TimeSpan.FromMinutes(5);

    /// <summary>Returns null for "off", and throws FormatException if the text is not understood.</summary>
    public static TimeSpan? Interval(string every)
    {
        var text = every.Trim().ToLowerInvariant();
        switch (text)
        {
            case "" or "off" or "never": return null;
            case "hourly": return TimeSpan.FromHours(1);
            case "daily" or "nightly": return Day;
            case "weekly": return 7 * Day;
        }
        if (text.Length < 2 || !int.TryParse(text[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n is < 1 or > 1000)
            throw new FormatException();
        return text[^1] switch
        {
            'm' => TimeSpan.FromMinutes(n), 'h' => TimeSpan.FromHours(n), 'd' => n * Day, _ => throw new FormatException(),
        };
    }

    public static string? Problem(DiscoverySchedule s)
    {
        TimeSpan? interval;
        try { interval = Interval(s.Every); }
        catch (FormatException) { return $"'{s.Every}' is not understood. Use off, hourly, daily, weekly, or a time such as 30m, 6h or 2d."; }
        if (!TimeOnly.TryParseExact(s.At, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return $"'{s.At}' is not a time such as 02:00.";
        if (!string.IsNullOrEmpty(s.TimeZone) && !TimeZoneInfo.TryFindSystemTimeZoneById(s.TimeZone, out _))
            return $"Unknown time zone '{s.TimeZone}'.";
        if (interval is null) return null;
        if (interval < Shortest) return "The shortest interval is 5m.";
        if (interval < Day ? Day.Ticks % interval.Value.Ticks != 0 : interval.Value.Ticks % Day.Ticks != 0)
            return $"'{s.Every}' must divide a day evenly, such as 15m, 1h, 4h or 6h, or be whole days.";
        return null;
    }

    /// <summary>The most recent moment at which the schedule was due, or null if it is off.</summary>
    public static DateTimeOffset? Latest(DiscoverySchedule s, DateTimeOffset now)
    {
        if (Interval(s.Every) is not { } every) return null;
        var zone = string.IsNullOrEmpty(s.TimeZone) ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(s.TimeZone);
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var at = TimeOnly.ParseExact(s.At, "HH:mm", CultureInfo.InvariantCulture);

        if (every < Day)
        {
            var anchor = new DateTimeOffset(local.Date, local.Offset) + at.ToTimeSpan() - Day;
            return (anchor + (local - anchor).Ticks / every.Ticks * every).ToUniversalTime();
        }

        for (var date = DateOnly.FromDateTime(local.DateTime); ; date = date.AddDays(-1))
        {
            if (every.Days == 7 ? date.DayOfWeek != s.Day : date.DayNumber % every.Days != 0) continue;
            var time = date.ToDateTime(at);

            // This time does not exist on the day clocks go forward, so use the next hour.
            if (zone.IsInvalidTime(time)) time = time.AddHours(1);
            var due = new DateTimeOffset(time, zone.GetUtcOffset(time));
            if (due <= now) return due.ToUniversalTime();
        }
    }

    public static DateTimeOffset? Next(DiscoverySchedule s, DateTimeOffset now)
    {
        if (Interval(s.Every) is not { } every) return null;
        var current = Latest(s, now);

        // Days are 23 or 25 hours long when clocks change, so look a little either side of the usual interval.
        for (var probe = every - TimeSpan.FromHours(every < Day ? 0 : 2); ; probe += TimeSpan.FromMinutes(30))
            if (Latest(s, current!.Value + probe) is { } next && next > now) return next;
    }

    public static string Describe(DiscoverySchedule s)
    {
        if (Interval(s.Every) is not { } every) return "off";
        if (every == 7 * Day) return $"every {s.Day} at {s.At}";
        if (every == Day) return $"every day at {s.At}";
        if (every > Day) return $"every {every.Days} days at {s.At}";
        return every.Minutes == 0 ? every.Hours == 1 ? "every hour" : $"every {every.Hours} hours" : $"every {every.TotalMinutes} minutes";
    }
}
