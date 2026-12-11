using System.Collections.Concurrent;
using Xunit;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Scheduler.Tests;

public sealed class StationClockTests
{
    [Fact]
    public void TrySetTimeZone_SupportsIanaAndWindowsIds_AndPreservesLastValidOnInvalidInput()
    {
        var clock = new StationClock("Africa/Lagos");
        Assert.True(TimeZoneInfo.FindSystemTimeZoneById("Africa/Lagos").Id == clock.CurrentTimeZoneId ||
                    clock.CurrentTimeZone.BaseUtcOffset == TimeSpan.FromHours(1));

        // Invalid timezone values must fail cleanly and NEVER overwrite existing valid timezone
        string expectedId = clock.CurrentTimeZoneId;
        Assert.False(clock.TrySetTimeZone(null));
        Assert.False(clock.TrySetTimeZone("   "));
        Assert.False(clock.TrySetTimeZone("Mars/Olympus_Mons"));
        Assert.Equal(expectedId, clock.CurrentTimeZoneId);

        // Windows ID updates cleanly
        Assert.True(clock.TrySetTimeZone("Eastern Standard Time"));
        Assert.Equal("Eastern Standard Time", clock.CurrentTimeZoneId);
    }

    [Fact]
    public void DstTransitions_SpringForwardInvalidAndFallBackAmbiguous_AreHandledDeterministically()
    {
        // Eastern Time (US):
        // Spring forward 2026-03-08 02:00 -> 03:00 (UTC-5 -> UTC-4)
        // Fall back      2026-11-01 02:00 -> 01:00 (UTC-4 -> UTC-5)
        var clock = new StationClock("America/New_York");

        // 1. Invalid local time (02:30 during spring-forward gap) advances cleanly to 03:00 EDT = 07:00Z without throwing
        var springInvalid = new DateTime(2026, 3, 8, 2, 30, 0, DateTimeKind.Unspecified);
        var springUtc = clock.ConvertStationLocalToUtc(springInvalid);
        Assert.Equal(DateTimeKind.Utc, springUtc.Kind);
        Assert.Equal(new DateTime(2026, 3, 8, 7, 0, 0, DateTimeKind.Utc), springUtc);

        // 2. Ambiguous local time (01:30 during fall-back fold) picks earlier daylight occurrence (-04:00) = 05:30Z
        var fallAmbiguous = new DateTime(2026, 11, 1, 1, 30, 0, DateTimeKind.Unspecified);
        var fallUtc = clock.ConvertStationLocalToUtc(fallAmbiguous);
        Assert.Equal(DateTimeKind.Utc, fallUtc.Kind);
        Assert.Equal(new DateTime(2026, 11, 1, 5, 30, 0, DateTimeKind.Utc), fallUtc);
    }

    [Fact]
    public void NowAndWeekOfMonth_UseConfiguredStationTimezone_IndependentOfOsLocalZone()
    {
        // 2026-12-07 23:30:00Z -> in Lagos (+01:00) is 2026-12-08 00:30 (Tuesday, Week 2)
        //                       -> in New York (-05:00) is 2026-12-07 18:30 (Monday, Week 1)
        var fixedUtc = new DateTime(2026, 12, 7, 23, 30, 0, DateTimeKind.Utc);
        var lagosClock = new StationClock("Africa/Lagos", () => fixedUtc);
        var nyClock = new StationClock("America/New_York", () => fixedUtc);

        Assert.Equal(new DateTime(2026, 12, 8, 0, 30, 0), lagosClock.Now);
        Assert.Equal(DayOfWeek.Tuesday, lagosClock.Now.DayOfWeek);
        Assert.Equal(2, StationClock.GetWeekOfMonth(lagosClock.Now));

        Assert.Equal(new DateTime(2026, 12, 7, 18, 30, 0), nyClock.Now);
        Assert.Equal(DayOfWeek.Monday, nyClock.Now.DayOfWeek);
        Assert.Equal(1, StationClock.GetWeekOfMonth(nyClock.Now));
    }

    [Fact]
    public async Task ConcurrentUpdatesAndReads_AreThreadSafe()
    {
        var clock = new StationClock("Africa/Lagos");
        var exceptions = new ConcurrentQueue<Exception>();

        var tasks = Enumerable.Range(0, 12).Select(idx => Task.Run(() =>
        {
            try
            {
                string[] zones = { "Africa/Lagos", "America/New_York", "Europe/London", "Bad/Zone" };
                for (int i = 0; i < 250; i++)
                {
                    clock.TrySetTimeZone(zones[(idx + i) % zones.Length]);
                    var local = clock.Now;
                    _ = clock.ConvertStationLocalToUtc(local);
                }
            }
            catch (Exception ex)
            {
                exceptions.Enqueue(ex);
            }
        }));

        await Task.WhenAll(tasks);
        Assert.Empty(exceptions);
    }
}
