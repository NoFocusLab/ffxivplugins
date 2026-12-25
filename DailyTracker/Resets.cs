using System;

namespace DailyTracker;

/// <summary>Game reset times (UTC): daily 15:00, weekly Tuesday 08:00.</summary>
public static class Resets
{
    public static DateTime LastDaily()
    {
        var now = DateTime.UtcNow;
        var today = now.Date.AddHours(15);
        return now >= today ? today : today.AddDays(-1);
    }

    public static DateTime LastWeekly()
    {
        var now = DateTime.UtcNow;
        var d = now.Date.AddHours(8);
        while (d.DayOfWeek != DayOfWeek.Tuesday || d > now) d = d.AddDays(-1);
        return d;
    }

    public static DateTime Last(ResetKind kind) => kind == ResetKind.Daily ? LastDaily() : LastWeekly();
    public static DateTime Next(ResetKind kind) => kind == ResetKind.Daily ? LastDaily().AddDays(1) : LastWeekly().AddDays(7);

    public static string Until(DateTime utc)
    {
        var t = utc - DateTime.UtcNow;
        if (t <= TimeSpan.Zero) return "now";
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays}d {t.Hours}h";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes}m";
        return $"{Math.Max(1, t.Minutes)}m";
    }
}
