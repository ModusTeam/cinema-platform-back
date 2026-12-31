namespace Cinema.Domain.Services;

/// <summary>
/// S5 cinema operating schedule rules (Europe/Kyiv local time, 5-minute start grid, DST-aware):
/// - Mon–Thu: 09:00 .. 23:00 inclusive
/// - Fri:     09:00 .. 00:30 next day inclusive
/// - Sat:     08:00 .. 00:30 next day inclusive
/// - Sun:     08:00 .. 23:00 inclusive
/// </summary>
public static class S5SchedulePolicy
{
    public const int StartStepMinutes = 5;

    public static bool IsWithinOperatingWindow(DateTime startTimeUtc, string? timeZoneId = "Europe/Kyiv")
    {
        var tz = ResolveTimeZone(timeZoneId);
        var utc = startTimeUtc.Kind == DateTimeKind.Utc
            ? startTimeUtc
            : DateTime.SpecifyKind(startTimeUtc, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);

        if (local.Second != 0 || local.Millisecond != 0 || (local.Minute % StartStepMinutes) != 0)
            return false;

        var tod = TimeOnly.FromDateTime(local);

        // Late-night carryover: 00:00..00:30 belongs to the previous operating day if Friday or Saturday!
        if (tod <= new TimeOnly(0, 30))
        {
            var prevDay = local.AddDays(-1).DayOfWeek;
            return prevDay is DayOfWeek.Friday or DayOfWeek.Saturday;
        }

        return local.DayOfWeek switch
        {
            DayOfWeek.Monday or DayOfWeek.Tuesday or DayOfWeek.Wednesday or DayOfWeek.Thursday
                => tod >= new TimeOnly(9, 0) && tod <= new TimeOnly(23, 0),
            DayOfWeek.Friday
                => tod >= new TimeOnly(9, 0),
            DayOfWeek.Saturday
                => tod >= new TimeOnly(8, 0),
            DayOfWeek.Sunday
                => tod >= new TimeOnly(8, 0) && tod <= new TimeOnly(23, 0),
            _ => false
        };
    }

    public static TimeZoneInfo ResolveTimeZone(string? timeZoneId)
    {
        var id = string.IsNullOrWhiteSpace(timeZoneId) ? "Europe/Kyiv" : timeZoneId.Trim();
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("FLE Standard Time"); }
            catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
        }
    }
}
