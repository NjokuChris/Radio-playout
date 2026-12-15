using System.Globalization;

namespace KrystalPlayout.Shared;

/// <summary>
/// Thread-safe station wall-clock resolver grounded in the authoritative RTMS/station TimeZoneId.
/// Converts cleanly between UTC storage instants and station-local editorial wall-clock schedules,
/// handling IANA/Windows timezone IDs and DST transitions deterministically, and providing atomic
/// cycle snapshots so an evaluation cycle never mixes timezone configurations mid-pass.
/// </summary>
public sealed class StationClock
{
    public sealed record Snapshot(string TimeZoneId, TimeZoneInfo Zone, DateTime UtcNow);

    public sealed record ParsedWeeksOfMonth(
        bool HasFilter,
        HashSet<string> ValidTokens,
        List<string> InvalidTokens);

    private sealed record ClockState(string TimeZoneId, TimeZoneInfo Zone);

    private readonly object _lock = new();
    private readonly Func<DateTime> _utcNowProvider;
    private ClockState _state;

    public event Action<string>? TimeZoneChanged;

    public StationClock(string? initialTimeZoneId = null, Func<DateTime>? utcNowProvider = null)
    {
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
        if (TryResolveTimeZone(initialTimeZoneId, out var resolved))
        {
            _state = new ClockState(resolved.Id, resolved);
        }
        else
        {
            var local = TimeZoneInfo.Local;
            _state = new ClockState(local.Id, local);
        }
    }

    public TimeZoneInfo CurrentTimeZone
    {
        get { lock (_lock) return _state.Zone; }
    }

    public string CurrentTimeZoneId
    {
        get { lock (_lock) return _state.TimeZoneId; }
    }

    public DateTime UtcNow => NormalizeUtc(_utcNowProvider());

    /// <summary>
    /// Current wall-clock date/time in the configured broadcast station timezone (DateTimeKind.Unspecified).
    /// </summary>
    public DateTime Now
    {
        get
        {
            var snap = CaptureSnapshot();
            return ToStationLocal(snap.UtcNow, snap.Zone);
        }
    }

    public string TodayDateString => Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// Captures an atomic immutable snapshot of (TimeZoneId, TimeZoneInfo, UtcNow) for an entire evaluation cycle.
    /// </summary>
    public Snapshot CaptureSnapshot()
    {
        ClockState current;
        lock (_lock)
        {
            current = _state;
        }
        return new Snapshot(current.TimeZoneId, current.Zone, NormalizeUtc(_utcNowProvider()));
    }

    public bool TrySetTimeZone(string? timeZoneId)
    {
        if (!TryResolveTimeZone(timeZoneId, out var resolved))
            return false;

        bool changed;
        lock (_lock)
        {
            changed = !string.Equals(_state.TimeZoneId, resolved.Id, StringComparison.OrdinalIgnoreCase);
            _state = new ClockState(resolved.Id, resolved);
        }

        if (changed)
            TimeZoneChanged?.Invoke(resolved.Id);

        return true;
    }

    public DateTime ToStationLocal(DateTime timestamp) =>
        ToStationLocal(timestamp, CurrentTimeZone);

    public DateTime ToStationLocal(DateTime timestamp, TimeZoneInfo zone)
    {
        DateTime utc = NormalizeUtc(timestamp);
        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utc, zone), DateTimeKind.Unspecified);
    }

    public DateTimeOffset ToStationLocalOffset(DateTime timestamp)
    {
        DateTime utc = NormalizeUtc(timestamp);
        return TimeZoneInfo.ConvertTime(new DateTimeOffset(utc, TimeSpan.Zero), CurrentTimeZone);
    }

    public DateTime ConvertStationLocalToUtc(DateTime stationLocal) =>
        ConvertStationLocalToUtc(stationLocal, CurrentTimeZone);

    /// <summary>
    /// Converts an editorial station-local date/time into canonical UTC using an explicit TimeZoneInfo,
    /// deterministically handling DST transitions:
    /// - Spring-forward gap (invalid local time): advances minute-by-minute to the first valid post-transition instant.
    /// - Fall-back overlap (ambiguous local time): deterministically selects the earlier/daylight offset.
    /// </summary>
    public DateTime ConvertStationLocalToUtc(DateTime stationLocal, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(stationLocal, DateTimeKind.Unspecified);

        if (zone.IsInvalidTime(local))
        {
            int guard = 0;
            while (zone.IsInvalidTime(local) && guard < 1440)
            {
                local = local.AddMinutes(1);
                guard++;
            }
        }

        if (zone.IsAmbiguousTime(local))
        {
            var offsets = zone.GetAmbiguousTimeOffsets(local);
            TimeSpan earliestOccurrenceOffset = offsets.Max();
            return new DateTimeOffset(local, earliestOccurrenceOffset).UtcDateTime;
        }

        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(local, zone), DateTimeKind.Utc);
    }

    public static int GetWeekOfMonth(DateTime stationLocalDate) =>
        ((Math.Clamp(stationLocalDate.Day, 1, 31) - 1) / 7) + 1;

    /// <summary>
    /// Returns the canonical RTMS-equivalent week tokens matching a station-local date:
    /// "1st" (1-7), "2nd" (8-14), "3rd" (15-21), "4th" (22-28), "5th" (29-31), and "Last"
    /// when within the final 7 calendar days of the month (day &gt; daysInMonth - 7 or occurrence == 5).
    /// </summary>
    public static HashSet<string> GetWeekTokensForDate(DateTime stationLocalDate)
    {
        int day = Math.Clamp(stationLocalDate.Day, 1, 31);
        int daysInMonth = DateTime.DaysInMonth(stationLocalDate.Year, stationLocalDate.Month);
        int occurrence = ((day - 1) / 7) + 1;

        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        switch (occurrence)
        {
            case 1: tokens.Add("1st"); break;
            case 2: tokens.Add("2nd"); break;
            case 3: tokens.Add("3rd"); break;
            case 4: tokens.Add("4th"); break;
            default:
                tokens.Add("5th");
                tokens.Add("Last");
                break;
        }

        if (day > daysInMonth - 7)
            tokens.Add("Last");

        return tokens;
    }

    /// <summary>
    /// Normalizes WeeksOfMonth values across numeric ("1".."5") and RTMS ordinal strings ("1st".."5th", "Last").
    /// Null/empty input yields HasFilter = false (all weeks eligible).
    /// Non-empty input with invalid values preserves InvalidTokens and does NOT collapse silently to "all weeks".
    /// </summary>
    public static ParsedWeeksOfMonth ParseWeeksOfMonth(IEnumerable<string>? rawTokens)
    {
        if (rawTokens == null)
            return new ParsedWeeksOfMonth(false, new HashSet<string>(StringComparer.OrdinalIgnoreCase), new List<string>());

        var rawList = rawTokens.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        if (rawList.Count == 0)
            return new ParsedWeeksOfMonth(false, new HashSet<string>(StringComparer.OrdinalIgnoreCase), new List<string>());

        var valid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invalid = new List<string>();

        foreach (var token in rawList)
        {
            if (TryNormalizeWeekToken(token, out string canonical))
                valid.Add(canonical);
            else
                invalid.Add(token);
        }

        return new ParsedWeeksOfMonth(true, valid, invalid);
    }

    public static bool TryNormalizeWeekToken(string? token, out string canonical)
    {
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(token)) return false;

        switch (token.Trim().ToLowerInvariant())
        {
            case "1":
            case "1st":
                canonical = "1st";
                return true;
            case "2":
            case "2nd":
                canonical = "2nd";
                return true;
            case "3":
            case "3rd":
                canonical = "3rd";
                return true;
            case "4":
            case "4th":
                canonical = "4th";
                return true;
            case "5":
            case "5th":
                canonical = "5th";
                return true;
            case "last":
                canonical = "Last";
                return true;
            default:
                return false;
        }
    }

    public static bool DateMatchesWeeksOfMonth(DateTime stationLocalDate, IEnumerable<string>? rawTokens)
    {
        var parsed = ParseWeeksOfMonth(rawTokens);
        if (!parsed.HasFilter) return true;
        if (parsed.ValidTokens.Count == 0) return false;
        return GetWeekTokensForDate(stationLocalDate).Overlaps(parsed.ValidTokens);
    }

    /// <summary>
    /// Verifies exact calendar date-by-date overlap between two schedules across date-range,
    /// days-of-week, and weeks-of-month (including partial trailing "Last" weeks), bounded to a full
    /// 366-day cycle for recurring ranges.
    /// </summary>
    public static bool SchedulesHaveCalendarAndWeekOverlap(
        string startDateA,
        string endDateA,
        IEnumerable<string>? daysA,
        IEnumerable<string>? weeksA,
        string startDateB,
        string endDateB,
        IEnumerable<string>? daysB,
        IEnumerable<string>? weeksB)
    {
        if (!DateTime.TryParseExact(startDateA, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var sA) ||
            !DateTime.TryParseExact(endDateA, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var eA) ||
            !DateTime.TryParseExact(startDateB, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var sB) ||
            !DateTime.TryParseExact(endDateB, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var eB))
        {
            return false;
        }

        var overlapStart = sA > sB ? sA : sB;
        var overlapEnd = eA < eB ? eA : eB;
        if (overlapStart > overlapEnd) return false;

        var normDaysA = NormalizeDaySet(daysA);
        var normDaysB = NormalizeDaySet(daysB);
        if (normDaysA.Count > 0 && normDaysB.Count > 0 && !normDaysA.Overlaps(normDaysB))
            return false;

        var parsedWeeksA = ParseWeeksOfMonth(weeksA);
        var parsedWeeksB = ParseWeeksOfMonth(weeksB);
        if ((parsedWeeksA.HasFilter && parsedWeeksA.ValidTokens.Count == 0) ||
            (parsedWeeksB.HasFilter && parsedWeeksB.ValidTokens.Count == 0))
        {
            return false;
        }

        if (!parsedWeeksA.HasFilter && !parsedWeeksB.HasFilter)
            return true;

        var probeEnd = overlapStart.AddDays(366) < overlapEnd ? overlapStart.AddDays(366) : overlapEnd;
        for (var d = overlapStart; d <= probeEnd; d = d.AddDays(1))
        {
            string dow3 = d.ToString("ddd", CultureInfo.InvariantCulture).ToLowerInvariant();
            if (normDaysA.Count > 0 && !normDaysA.Contains(dow3)) continue;
            if (normDaysB.Count > 0 && !normDaysB.Contains(dow3)) continue;

            var dateWeeks = GetWeekTokensForDate(d);
            bool matchA = !parsedWeeksA.HasFilter || dateWeeks.Overlaps(parsedWeeksA.ValidTokens);
            bool matchB = !parsedWeeksB.HasFilter || dateWeeks.Overlaps(parsedWeeksB.ValidTokens);
            if (matchA && matchB)
                return true;
        }

        return false;
    }

    private static HashSet<string> NormalizeDaySet(IEnumerable<string>? days) =>
        days == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : days.Where(d => !string.IsNullOrWhiteSpace(d))
                  .Select(d => d.Trim().Length >= 3 ? d.Trim()[..3].ToLowerInvariant() : d.Trim().ToLowerInvariant())
                  .ToHashSet(StringComparer.Ordinal);

    private static DateTime NormalizeUtc(DateTime timestamp) => timestamp.Kind switch
    {
        DateTimeKind.Utc => timestamp,
        DateTimeKind.Local => timestamp.ToUniversalTime(),
        _ => DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)
    };

    public static bool TryResolveTimeZone(string? timeZoneId, out TimeZoneInfo zone)
    {
        zone = TimeZoneInfo.Local;
        if (string.IsNullOrWhiteSpace(timeZoneId))
            return false;

        string trimmed = timeZoneId.Trim();
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(trimmed);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
        }
        catch (InvalidTimeZoneException)
        {
            return false;
        }

        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(trimmed, out string? winId))
        {
            try
            {
                zone = TimeZoneInfo.FindSystemTimeZoneById(winId);
                return true;
            }
            catch { }
        }

        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(trimmed, out string? ianaId))
        {
            try
            {
                zone = TimeZoneInfo.FindSystemTimeZoneById(ianaId);
                return true;
            }
            catch { }
        }

        return false;
    }

    public static string NormalizeTimeHhMm(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "00:00";
        string trimmed = input.Trim();
        return trimmed.Length >= 5 ? trimmed[..5] : trimmed;
    }

    /// <summary>
    /// Computes the authoritative set of valid HH:mm broadcast slots for a schedule on a given station-local date,
    /// returning an empty set if the schedule is inactive, out of date range, excluded by day/week filters, or fully cancelled by exceptions.
    /// </summary>
    public static HashSet<string> ComputeEffectiveScheduleHourPointsForDate(
        ScheduleDto sch,
        DateTime stationLocalDate,
        IReadOnlyList<ScheduleExceptionDto>? dayExceptions = null)
    {
        if (sch == null || !string.Equals(sch.Status, "active", StringComparison.OrdinalIgnoreCase))
            return new HashSet<string>(StringComparer.Ordinal);

        string targetDate = stationLocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (string.CompareOrdinal(targetDate, sch.StartDate) < 0 || string.CompareOrdinal(targetDate, sch.EndDate) > 0)
            return new HashSet<string>(StringComparer.Ordinal);

        string dayOfWeek3 = stationLocalDate.ToString("ddd", CultureInfo.InvariantCulture);
        if (sch.DaysOfWeek.Count > 0 && !sch.DaysOfWeek.Any(d => d.StartsWith(dayOfWeek3, StringComparison.OrdinalIgnoreCase)))
            return new HashSet<string>(StringComparer.Ordinal);

        if (!DateMatchesWeeksOfMonth(stationLocalDate, sch.WeeksOfMonth))
            return new HashSet<string>(StringComparer.Ordinal);

        var effectiveHours = new List<string>(sch.HourPoints);
        if (dayExceptions is { Count: > 0 })
        {
            foreach (var ex in dayExceptions)
            {
                if (ex.HourPointsOverride != null)
                {
                    effectiveHours = new List<string>(ex.HourPointsOverride);
                }
                else
                {
                    string exType = (ex.ExceptionType ?? string.Empty).Trim().ToLowerInvariant();
                    if (exType is "cancel" or "cancelled" or "deleted")
                    {
                        if (!string.IsNullOrWhiteSpace(ex.OriginalTime))
                        {
                            string normOrig = NormalizeTimeHhMm(ex.OriginalTime);
                            effectiveHours.RemoveAll(h => string.Equals(NormalizeTimeHhMm(h), normOrig, StringComparison.Ordinal));
                        }
                        else
                        {
                            effectiveHours.Clear();
                        }
                    }
                    else if (exType is "shift" or "moved" or "override" && !string.IsNullOrWhiteSpace(ex.NewTime))
                    {
                        if (!string.IsNullOrWhiteSpace(ex.OriginalTime))
                        {
                            string normOrig = NormalizeTimeHhMm(ex.OriginalTime);
                            effectiveHours.RemoveAll(h => string.Equals(NormalizeTimeHhMm(h), normOrig, StringComparison.Ordinal));
                        }
                        string normNew = NormalizeTimeHhMm(ex.NewTime);
                        if (TimeSpan.TryParseExact(normNew, @"hh\:mm", CultureInfo.InvariantCulture, out _) &&
                            !effectiveHours.Any(h => string.Equals(NormalizeTimeHhMm(h), normNew, StringComparison.Ordinal)))
                        {
                            effectiveHours.Add(normNew);
                        }
                    }
                }
            }
        }

        return effectiveHours
            .Select(NormalizeTimeHhMm)
            .Where(t => TimeSpan.TryParseExact(t, @"hh\:mm", CultureInfo.InvariantCulture, out _))
            .ToHashSet(StringComparer.Ordinal);
    }
}
