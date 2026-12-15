using System.Text;
using System.Windows.Media;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Desktop;

/// <summary>
/// Shared display formatting and RFC-4180 CSV helpers for Scheduler, RTMS Ads, and Logs modules.
/// Ensures consistent status labels, colors, and station-local time formatting without duplicated logic.
/// </summary>
internal static class BroadcastDisplayHelper
{
    public static string FormatPlaybackRecordStatus(PlaybackRecordStatus status) => status switch
    {
        PlaybackRecordStatus.Scheduled => "Scheduled",
        PlaybackRecordStatus.Queued => "Queued",
        PlaybackRecordStatus.Started => "On Air / Playing",
        PlaybackRecordStatus.Completed => "Played",
        PlaybackRecordStatus.PartiallyPlayed => "Partially Played",
        PlaybackRecordStatus.Interrupted => "Partially Played",
        PlaybackRecordStatus.Missed => "Missed",
        PlaybackRecordStatus.Failed => "Failed",
        PlaybackRecordStatus.Skipped => "Cancelled",
        PlaybackRecordStatus.Cancelled => "Cancelled",
        _ => status.ToString()
    };

    public static string FormatLogFilterBucket(PlaybackRecordStatus status) => status switch
    {
        PlaybackRecordStatus.Completed => "Played",
        PlaybackRecordStatus.PartiallyPlayed or PlaybackRecordStatus.Interrupted => "Partially Played",
        PlaybackRecordStatus.Missed => "Missed",
        PlaybackRecordStatus.Failed => "Failed",
        PlaybackRecordStatus.Skipped or PlaybackRecordStatus.Cancelled => "Cancelled",
        _ => "Other"
    };

    public static Brush GetStatusBrush(PlaybackRecordStatus status) => status switch
    {
        PlaybackRecordStatus.Completed => new SolidColorBrush(Color.FromRgb(74, 222, 128)),
        PlaybackRecordStatus.Started => new SolidColorBrush(Color.FromRgb(34, 197, 94)),
        PlaybackRecordStatus.Queued => new SolidColorBrush(Color.FromRgb(96, 165, 250)),
        PlaybackRecordStatus.Scheduled => new SolidColorBrush(Color.FromRgb(147, 197, 253)),
        PlaybackRecordStatus.PartiallyPlayed or PlaybackRecordStatus.Interrupted => new SolidColorBrush(Color.FromRgb(251, 191, 36)),
        PlaybackRecordStatus.Missed => new SolidColorBrush(Color.FromRgb(251, 146, 60)),
        PlaybackRecordStatus.Failed => new SolidColorBrush(Color.FromRgb(248, 113, 113)),
        PlaybackRecordStatus.Skipped or PlaybackRecordStatus.Cancelled => new SolidColorBrush(Color.FromRgb(148, 163, 184)),
        _ => new SolidColorBrush(Color.FromRgb(203, 213, 225))
    };

    public static string FormatScheduleConflictSummary(ScheduleDto s)
    {
        if (s.Priority != 1)
            return s.CompetitorGroup is { Length: > 0 } grp ? $"Grp: {grp}" : "Standard Priority";

        string mode = s.ExclusivePriorityOne ? "Strict Exclusive" : "Non-Competing Category";
        if (!string.IsNullOrWhiteSpace(s.CompetitorGroup))
            return $"{mode} ({s.CompetitorGroup})";
        return string.IsNullOrWhiteSpace(s.ClientCategoryName)
            ? mode
            : $"{mode} ({s.ClientCategoryName})";
    }

    public static string FormatDaysSummary(List<string>? days)
    {
        if (days == null || days.Count == 0 || days.Count == 7)
            return "Every Day";

        return string.Join(", ", days);
    }

    public static string FormatWeeksSummary(List<string>? weeks)
    {
        if (weeks == null || weeks.Count == 0)
            return "All Weeks";

        return string.Join(", ", weeks);
    }

    public static string FormatStationLocalTime(DateTime utcTimestamp, TimeZoneInfo zone, string format = "yyyy-MM-dd HH:mm:ss")
    {
        var normalized = utcTimestamp.Kind == DateTimeKind.Utc
            ? utcTimestamp
            : DateTime.SpecifyKind(utcTimestamp, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(normalized, zone);
        return local.ToString(format);
    }

    public static DateTime ConvertToStationLocal(DateTime utcTimestamp, StudioStateStore? store) =>
        store != null
            ? store.ToStationLocal(utcTimestamp)
            : TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcTimestamp, DateTimeKind.Utc), TimeZoneInfo.Local);

    public static string FormatLastPlayed(DateTime? lastPlayedUtc, StudioStateStore? store, string format = "dd MMM HH:mm") =>
        lastPlayedUtc.HasValue
            ? FormatStationLocalTime(lastPlayedUtc.Value, store?.StationTimeZone ?? TimeZoneInfo.Local, format)
            : "Never";

    public static string FormatStationDateTime(DateTime utcTimestamp, StudioStateStore? store, string format = "yyyy-MM-dd HH:mm:ss") =>
        FormatStationLocalTime(utcTimestamp, store?.StationTimeZone ?? TimeZoneInfo.Local, format);

    public static string FormatEventStationTime(ScheduleEventDto ev, StudioStateStore? store)
    {
        if (ev.ScheduledTimestampUtc != default && store != null)
            return store.FormatStationLocal(ev.ScheduledTimestampUtc, "HH:mm:ss");

        return ev.ScheduledTime ?? string.Empty;
    }

    public static string FormatEventUtcTime(ScheduleEventDto ev)
    {
        if (ev.ScheduledTimestampUtc == default)
            return "--:--:--";

        var utc = ev.ScheduledTimestampUtc.Kind == DateTimeKind.Utc
            ? ev.ScheduledTimestampUtc
            : DateTime.SpecifyKind(ev.ScheduledTimestampUtc, DateTimeKind.Utc);
        return utc.ToString("HH:mm:ss");
    }

    public static string FormatDurationMs(long ms)
    {
        if (ms <= 0) return "00:00";
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1
            ? ts.ToString(@"hh\:mm\:ss")
            : ts.ToString(@"mm\:ss");
    }

    public static string EscapeCsv(string? value)
    {
        var s = value ?? string.Empty;
        return $"\"{s.Replace("\"", "\"\"")}\"";
    }

    public static string BuildCsvRow(params string?[] fields)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < fields.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(EscapeCsv(fields[i]));
        }
        return sb.ToString();
    }
}
