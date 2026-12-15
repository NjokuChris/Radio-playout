using KrystalPlayout.Data;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Scheduler;

/// <summary>
/// Broadcast Format Clock &amp; Music Scheduler Engine.
/// Generates hour-length broadcast logs from reusable Format Clocks while enforcing
/// artist separation, title separation, air-date windows, and fair least-recently-played rotation.
/// </summary>
public sealed class FormatClockGenerator
{
    private readonly PlayoutRepository _repository;

    public FormatClockGenerator(PlayoutRepository repository)
    {
        _repository = repository;
    }

    public async Task<GenerateClockLogResultDto> GenerateHourLogAsync(string clockId, CancellationToken ct = default)
    {
        var clocks = await _repository.GetFormatClocksAsync(ct);
        var clock = clocks.FirstOrDefault(c => string.Equals(c.Id, clockId, StringComparison.OrdinalIgnoreCase));
        if (clock == null)
            return new GenerateClockLogResultDto { Ok = false, Message = $"Format Clock '{clockId}' not found." };

        if (clock.Slots.Count == 0)
            return new GenerateClockLogResultDto { Ok = false, Message = $"Format Clock '{clock.Name}' has no slots." };

        var nowUtc = DateTime.UtcNow;
        var allMedia = await _repository.GetMediaLibraryAsync(ct: ct);
        var playable = allMedia.Where(m =>
            !m.IsMissing &&
            (m.AssetType == MediaAssetType.Rotator || (!string.IsNullOrWhiteSpace(m.FilePath) && File.Exists(m.FilePath))) &&
            (!m.StartDateUtc.HasValue || nowUtc >= m.StartDateUtc.Value) &&
            (!m.StopDateUtc.HasValue || nowUtc <= m.StopDateUtc.Value)).ToList();

        if (playable.Count == 0)
            return new GenerateClockLogResultDto { Ok = false, Message = "No playable media files exist in the Media Library." };

        // Seed separation history from real recent playback logs
        var recentLogs = await _repository.GetPlaybackLogsAsync(250, ct);
        var lastArtistTime = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var lastTitleTime = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var lastMediaTime = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        foreach (var log in recentLogs.OrderBy(l => l.StartedAtUtc))
        {
            if (!string.IsNullOrWhiteSpace(log.MediaArtist))
                lastArtistTime[log.MediaArtist.Trim()] = log.StartedAtUtc;
            if (!string.IsNullOrWhiteSpace(log.MediaTitle))
                lastTitleTime[log.MediaTitle.Trim()] = log.StartedAtUtc;
            if (!string.IsNullOrWhiteSpace(log.MediaId))
                lastMediaTime[log.MediaId] = log.StartedAtUtc;
        }

        long targetMs = Math.Clamp(clock.TargetDurationMinutes, 5, 240) * 60_000L;
        long accumulatedMs = 0;
        DateTime simulatedAirUtc = nowUtc;
        int relaxations = 0;
        var generated = new List<QueueItemDto>();
        int maxSafetyIterations = Math.Max(clock.Slots.Count * 8, 60);

        for (int iter = 0; iter < maxSafetyIterations && accumulatedMs < targetMs; iter++)
        {
            var slot = clock.Slots[iter % clock.Slots.Count];

            if (string.Equals(slot.SlotType, "VoiceTrack", StringComparison.OrdinalIgnoreCase))
            {
                var vtSample = playable.FirstOrDefault(m => m.CategoryId == (int)MediaCategoryType.VoiceTracks) ?? playable[0];
                var vtItem = new QueueItemDto
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Position = generated.Count + 1,
                    MediaId = vtSample.Id,
                    MediaNumber = "VT-SLOT",
                    Title = $"Voice Track ({clock.Name} #{generated.Count + 1})",
                    Artist = "Presenter",
                    CategoryName = "Voice Tracks",
                    FilePath = vtSample.FilePath,
                    DurationMs = 15_000,
                    CrossfadeMs = slot.CrossfadeMs,
                    Source = PlaybackSourceType.AutomatedPlaylist,
                    Status = PlaybackRecordStatus.Queued,
                    IsVoiceTrack = true,
                    AddedBy = $"CLOCK:{clock.Name}",
                    LockKind = QueueLockKind.None,
                    ItemOrigin = "VT"
                };
                generated.Add(vtItem);
                accumulatedMs += 15_000;
                simulatedAirUtc = simulatedAirUtc.AddMilliseconds(15_000);
                continue;
            }

            // Pick candidates matching slot category (or fallback to Music/any playable if that category is empty)
            var pool = playable.Where(m => m.CategoryId == slot.CategoryId).ToList();
            if (pool.Count == 0)
            {
                // Skip empty imaging/jingle slots rather than stuffing random music into a sweeper slot
                if (slot.CategoryId != (int)MediaCategoryType.Music)
                    continue;
                pool = playable;
            }

            // Sort pool by least-recently-played for fair rotation
            var ordered = pool
                .OrderBy(m => lastMediaTime.TryGetValue(m.Id, out var t) ? t : DateTime.MinValue)
                .ThenBy(_ => Random.Shared.Next())
                .ToList();

            bool enforceSeparation = slot.CategoryId == (int)MediaCategoryType.Music;
            MediaItemDto? chosen = null;

            if (enforceSeparation)
            {
                chosen = ordered.FirstOrDefault(m =>
                {
                    bool artistOk = string.IsNullOrWhiteSpace(m.Artist) ||
                                    !lastArtistTime.TryGetValue(m.Artist.Trim(), out var lastArt) ||
                                    (simulatedAirUtc - lastArt).TotalMinutes >= clock.ArtistSeparationMinutes;
                    bool titleOk = string.IsNullOrWhiteSpace(m.Title) ||
                                   !lastTitleTime.TryGetValue(m.Title.Trim(), out var lastTit) ||
                                   (simulatedAirUtc - lastTit).TotalMinutes >= clock.TitleSeparationMinutes;
                    return artistOk && titleOk;
                });

                if (chosen == null)
                {
                    // Relax title separation first, keep artist separation if possible
                    chosen = ordered.FirstOrDefault(m =>
                        string.IsNullOrWhiteSpace(m.Artist) ||
                        !lastArtistTime.TryGetValue(m.Artist.Trim(), out var lastArt) ||
                        (simulatedAirUtc - lastArt).TotalMinutes >= clock.ArtistSeparationMinutes);
                    relaxations++;
                }
            }

            if (chosen == null)
            {
                chosen = ordered[0];
                if (enforceSeparation) relaxations++;
            }

            long durMs = chosen.DurationMs > 0 ? chosen.DurationMs : 180_000;
            generated.Add(new QueueItemDto
            {
                Id = Guid.NewGuid().ToString("N"),
                Position = generated.Count + 1,
                MediaId = chosen.Id,
                MediaNumber = chosen.MediaNumber,
                Title = chosen.Title,
                Artist = chosen.Artist,
                CategoryName = chosen.CategoryName,
                FilePath = chosen.FilePath,
                DurationMs = durMs,
                CustomStartMs = chosen.CueInMs,
                CustomEndMs = chosen.CueOutMs,
                EomMs = chosen.EomMs,
                FadeInMs = chosen.FadeInMs,
                FadeOutMs = chosen.FadeOutMs,
                CrossfadeMs = chosen.CategoryId == (int)MediaCategoryType.Advertisements ? 0 : slot.CrossfadeMs,
                TrackGainDb = chosen.TrackGainDb,
                Source = PlaybackSourceType.AutomatedPlaylist,
                Status = PlaybackRecordStatus.Queued,
                AddedBy = $"CLOCK:{clock.Name}",
                LockKind = QueueLockKind.None,
                ItemOrigin = $"CLOCK:{clock.Id}"
            });

            if (!string.IsNullOrWhiteSpace(chosen.Artist))
                lastArtistTime[chosen.Artist.Trim()] = simulatedAirUtc;
            if (!string.IsNullOrWhiteSpace(chosen.Title))
                lastTitleTime[chosen.Title.Trim()] = simulatedAirUtc;
            lastMediaTime[chosen.Id] = simulatedAirUtc;

            long effectiveStep = Math.Max(1000, durMs - slot.CrossfadeMs);
            accumulatedMs += effectiveStep;
            simulatedAirUtc = simulatedAirUtc.AddMilliseconds(effectiveStep);
        }

        // Link adjacent prev/next IDs on generated Voice Track slots
        for (int i = 0; i < generated.Count; i++)
        {
            if (generated[i].IsVoiceTrack)
            {
                generated[i] = generated[i] with
                {
                    LinkedPrevMediaId = i > 0 ? generated[i - 1].MediaId : null,
                    LinkedNextMediaId = i + 1 < generated.Count ? generated[i + 1].MediaId : null
                };
            }
        }

        return new GenerateClockLogResultDto
        {
            Ok = generated.Count > 0,
            Message = generated.Count > 0
                ? $"Generated {generated.Count} items ({TimeSpan.FromMilliseconds(accumulatedMs):hh\\:mm\\:ss}) from clock '{clock.Name}' (separation relaxations: {relaxations})."
                : "No items could be generated from this format clock.",
            ClockName = clock.Name,
            GeneratedCount = generated.Count,
            TotalDurationMs = accumulatedMs,
            SeparationRelaxations = relaxations,
            Items = generated
        };
    }
}
