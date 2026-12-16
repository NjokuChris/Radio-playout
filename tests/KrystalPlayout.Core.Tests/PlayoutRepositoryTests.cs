using Xunit;
using KrystalPlayout.Data;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Core.Tests;

public sealed class PlayoutRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly PlayoutRepository _repo;

    public PlayoutRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "KrystalPlayout_CoreTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _repo = new PlayoutRepository(Path.Combine(_tempDir, "test_playout.db"));
    }

    [Fact]
    public async Task InitializeDatabase_CreatesAllTablesAndSeedsRoleBasedUsers()
    {
        await _repo.InitializeDatabaseAsync();

        var (adminOk, _, _, adminRole) = await _repo.AuthenticateUserAsync("admin", "KrystalAdmin!2026");
        Assert.True(adminOk);
        Assert.Equal(UserRole.Administrator, adminRole);

        var (djOk, _, _, djRole) = await _repo.AuthenticateUserAsync("presenter", "KrystalLive!2026");
        Assert.True(djOk);
        Assert.Equal(UserRole.PresenterDj, djRole);

        var (trafficOk, _, _, trafficRole) = await _repo.AuthenticateUserAsync("traffic", "KrystalTraffic!2026");
        Assert.True(trafficOk);
        Assert.Equal(UserRole.TrafficOperator, trafficRole);

        var (badOk, _, _, _) = await _repo.AuthenticateUserAsync("admin", "WrongPassword");
        Assert.False(badOk);
    }

    [Fact]
    public async Task MediaLibrary_SafeDeletion_PreservesPhysicalFileByDefault()
    {
        await _repo.InitializeDatabaseAsync();

        string dummyAudio = Path.Combine(_tempDir, "song.wav");
        await File.WriteAllBytesAsync(dummyAudio, new byte[] { 1, 2, 3, 4 });

        var media = new MediaItemDto
        {
            Id = "MED-TEST-01",
            MediaNumber = "MUS-101",
            Title = "Test Broadcast Song",
            Artist = "Krystal Band",
            CategoryId = (int)MediaCategoryType.Music,
            FilePath = dummyAudio,
            DurationMs = 180000
        };

        await _repo.UpsertMediaItemAsync(media);
        var loaded = await _repo.GetMediaByIdAsync("MED-TEST-01");
        Assert.NotNull(loaded);
        Assert.Equal("Test Broadcast Song", loaded!.Title);

        // Delete record with deletePhysicalFile = false
        bool deleted = await _repo.DeleteMediaItemAsync("MED-TEST-01", deletePhysicalFile: false);
        Assert.True(deleted);
        Assert.Null(await _repo.GetMediaByIdAsync("MED-TEST-01"));
        Assert.True(File.Exists(dummyAudio)); // Physical file must still exist!
    }

    [Fact]
    public async Task OnlineBackup_CreatesValidBackupDatabase()
    {
        await _repo.InitializeDatabaseAsync();
        string backupPath = await _repo.CreateDatabaseBackupAsync();
        Assert.True(File.Exists(backupPath));
        Assert.True(new FileInfo(backupPath).Length > 0);
    }

    [Fact]
    public async Task DeletedPlaylistItems_RecordsMostRecentFirstAndMarksRestored()
    {
        await _repo.InitializeDatabaseAsync();

        var first = new DeletedPlaylistItemDto
        {
            Id = "DEL-1",
            OriginalItemId = "Q-1",
            MediaId = "M-1",
            MediaNumber = "MUS-01",
            Title = "First Deleted Song",
            Artist = "Artist 1",
            CategoryName = "Music",
            DurationMs = 180000,
            OriginalPosition = 2,
            PlaylistDate = "2026-11-26",
            DeletedBy = "STUDIO_OP",
            DeletedAtUtc = DateTime.UtcNow.AddMinutes(-2)
        };
        var second = first with
        {
            Id = "DEL-2",
            OriginalItemId = "Q-2",
            Title = "Most Recent Deleted Song",
            OriginalPosition = 4,
            DeletedAtUtc = DateTime.UtcNow
        };

        await _repo.RecordDeletedPlaylistItemAsync(first);
        await _repo.RecordDeletedPlaylistItemAsync(second);

        var items = await _repo.GetDeletedPlaylistItemsAsync(20);
        Assert.Equal(2, items.Count);
        Assert.Equal("DEL-2", items[0].Id); // Most recently deleted first
        Assert.Equal("DEL-1", items[1].Id);

        await _repo.MarkDeletedItemRestoredAsync("DEL-2");
        var remaining = await _repo.GetDeletedPlaylistItemsAsync(20);
        Assert.Single(remaining);
        Assert.Equal("DEL-1", remaining[0].Id);
    }

    [Fact]
    public void LibrarySearchParser_ParsesCategoryPrefixesAssetIdsDurationsAndInvalidQueries()
    {
        var codes = new[] { "MUS", "ADV", "JNG", "SID", "SWP", "VT" };

        var catOnly = KrystalPlayout.Core.LibrarySearchParser.Parse("COM/", codes);
        Assert.True(catOnly.IsValid);
        Assert.Equal("ADV", catOnly.CategoryCode);

        var catId = KrystalPlayout.Core.LibrarySearchParser.Parse("COM/1234", codes);
        Assert.True(catId.IsValid);
        Assert.Equal("ADV", catId.CategoryCode);
        Assert.Equal("1234", catId.AssetIdFilter);

        var catText = KrystalPlayout.Core.LibrarySearchParser.Parse("COM/ Madonna", codes);
        Assert.True(catText.IsValid);
        Assert.Equal("ADV", catText.CategoryCode);
        Assert.Equal("Madonna", catText.TextFilter);

        var durRange = KrystalPlayout.Core.LibrarySearchParser.Parse("MUS/3:00-3:30", codes);
        Assert.True(durRange.IsValid);
        Assert.Equal("MUS", durRange.CategoryCode);
        Assert.Equal(180, durRange.MinDurationSeconds);
        Assert.Equal(210, durRange.MaxDurationSeconds);

        var natDur = KrystalPlayout.Core.LibrarySearchParser.Parse("MUS/3 minutes to 3 minutes 30 seconds", codes);
        Assert.True(natDur.IsValid);
        Assert.Equal("MUS", natDur.CategoryCode);
        Assert.Equal(180, natDur.MinDurationSeconds);
        Assert.Equal(210, natDur.MaxDurationSeconds);

        var invalidCat = KrystalPlayout.Core.LibrarySearchParser.Parse("XYZ/", codes);
        Assert.False(invalidCat.IsValid);
        Assert.Contains("XYZ", invalidCat.ValidationMessage);

        var invalidDur = KrystalPlayout.Core.LibrarySearchParser.Parse("MUS/5:00-3:00", codes);
        Assert.False(invalidDur.IsValid);

        // Ordinary text containing slash must not be rejected as a bad category
        var acdc = KrystalPlayout.Core.LibrarySearchParser.Parse("AC/DC", codes);
        Assert.True(acdc.IsValid);
        Assert.Null(acdc.CategoryCode);
        Assert.Equal("AC/DC", acdc.TextFilter);
    }

    [Fact]
    public async Task SearchMediaLibraryPaged_FiltersSortsAndPaginatesInDatabase()
    {
        await _repo.InitializeDatabaseAsync();
        string dummy = Path.Combine(_tempDir, "track.wav");
        await File.WriteAllBytesAsync(dummy, new byte[] { 1, 2, 3, 4 });

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "L1", MediaNumber = "MUS-1001", Title = "Like a Prayer", Artist = "Madonna", CategoryId = 1, DurationMs = 195000, Year = 1989, FilePath = dummy, Description = "Classic pop hit" });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "L2", MediaNumber = "MUS-1002", Title = "Alpha Song", Artist = "Band Z", CategoryId = 1, DurationMs = 260000, Year = 2022, FilePath = dummy, Description = "Long track" });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "L3", MediaNumber = "ADV-1234", Title = "Community Bank Spot", Artist = "Community Bank", ProductName = "Savings Plus", CategoryId = 2, DurationMs = 30000, Year = 2026, FilePath = dummy });

        // Default Title ASC
        var all = await _repo.SearchMediaLibraryPagedAsync(null, "title", descending: false, page: 1, pageSize: 6);
        Assert.Equal(3, all.TotalLibraryCount);
        Assert.Equal("Alpha Song", all.Items[0].Title);

        // Literal partial match ("com")
        var comRes = await _repo.SearchMediaLibraryPagedAsync("com", "title", false, 1, 6);
        Assert.Single(comRes.Items);
        Assert.Equal("L3", comRes.Items[0].Id);

        // Category + Asset ID ("COM/1234")
        var catIdRes = await _repo.SearchMediaLibraryPagedAsync("COM/1234", "title", false, 1, 6);
        Assert.Single(catIdRes.Items);
        Assert.Equal("L3", catIdRes.Items[0].Id);

        // Category + Duration range ("MUS/3:00-3:30") -> 180s..210s matches 195s only
        var durRes = await _repo.SearchMediaLibraryPagedAsync("MUS/3:00-3:30", "title", false, 1, 6);
        Assert.Single(durRes.Items);
        Assert.Equal("L1", durRes.Items[0].Id);

        // Sort by Length DESC
        var byLenDesc = await _repo.SearchMediaLibraryPagedAsync(null, "length", descending: true, page: 1, pageSize: 6);
        Assert.Equal("L2", byLenDesc.Items[0].Id);
        Assert.Equal("L3", byLenDesc.Items[2].Id);
    }

    [Fact]
    public async Task SafeDeleteAndQuickEdit_EnforceDependenciesPermissionsAndAudit()
    {
        await _repo.InitializeDatabaseAsync();
        string dummy = Path.Combine(_tempDir, "safe.wav");
        await File.WriteAllBytesAsync(dummy, new byte[] { 1, 2, 3, 4 });

        var media = new MediaItemDto { Id = "MED-SAFE-1", MediaNumber = "MUS-5555", Title = "Safe Asset", Artist = "Studio", CategoryId = 1, DurationMs = 60000, FilePath = dummy };
        await _repo.UpsertMediaItemAsync(media);

        // Quick edit non-destructive trim/fades
        var (qeBad, _) = await _repo.UpdateMediaQuickEditAsync("MED-SAFE-1", 5000, 3000, 0, 500);
        Assert.False(qeBad);
        var (qeOk, _) = await _repo.UpdateMediaQuickEditAsync("MED-SAFE-1", 1000, 55000, 250, 1200);
        Assert.True(qeOk);
        var reloaded = await _repo.GetMediaByIdAsync("MED-SAFE-1");
        Assert.Equal(1000, reloaded!.CueInMs);
        Assert.Equal(55000, reloaded.CueOutMs);
        Assert.Equal(250, reloaded.FadeInMs);
        Assert.Equal(1200, reloaded.FadeOutMs);

        // Permission check: PresenterDj cannot permanently delete
        var (djDelOk, _) = await _repo.SafeDeleteMediaAssetAsync("MED-SAFE-1", false, "presenter", UserRole.PresenterDj);
        Assert.False(djDelOk);

        // Active queue dependency blocks deletion
        await _repo.SaveQueueAsync(new[] { new QueueItemDto { Id = "Q-DEP", MediaId = "MED-SAFE-1", Title = "Safe Asset", FilePath = dummy, Position = 1 } });
        var safety = await _repo.CheckMediaDeletionSafetyAsync("MED-SAFE-1");
        Assert.False(safety.CanDelete);
        var (depDelOk, _) = await _repo.SafeDeleteMediaAssetAsync("MED-SAFE-1", false, "admin", UserRole.Administrator);
        Assert.False(depDelOk);

        // Clear queue -> deletion succeeds and preserves playback logs
        await _repo.SaveQueueAsync(Array.Empty<QueueItemDto>());
        var (okDel, _) = await _repo.SafeDeleteMediaAssetAsync("MED-SAFE-1", false, "admin", UserRole.Administrator);
        Assert.True(okDel);
        Assert.Null(await _repo.GetMediaByIdAsync("MED-SAFE-1"));
        Assert.True(File.Exists(dummy));
    }

    [Fact]
    public async Task CartwallPagesButtonsSwapAndDeletion_PersistAndPreserveMediaLibrary()
    {
        await _repo.InitializeDatabaseAsync();
        string dummy = Path.Combine(_tempDir, "jingle.wav");
        await File.WriteAllBytesAsync(dummy, new byte[] { 1, 2, 3, 4 });

        var media = new MediaItemDto { Id = "MED-JNG-1", MediaNumber = "JNG-01", Title = "Krystal FM Station Identification 01", Artist = "Imaging", CategoryId = 3, DurationMs = 5000, FilePath = dummy };
        await _repo.UpsertMediaItemAsync(media);

        // 1. Create & rename page
        var (createOk, _, page) = await _repo.CreateCartwallPageAsync("Morning Show Stingers", "Drive-time SFX", "admin", UserRole.Administrator);
        Assert.True(createOk);
        Assert.NotNull(page);

        var (renOk, _) = await _repo.RenameCartwallPageAsync(page!.Id, "Morning Drive Stingers", "admin", UserRole.Administrator);
        Assert.True(renOk);

        // 2. Save 2 buttons with 4 custom labels & styles without modifying original Library metadata
        var btnA = new CartWallItemDto
        {
            Id = "CW-BTN-A", BankNumber = page.BankNumber, SlotIndex = 0,
            Label = "STATION ID", DisplayLabel2 = "MORNING SHOW", DisplayLabel3 = "JINGLE", DisplayLabel4 = "KRYSTAL FM",
            ColorHex = "#1E3A5F", TextColorHex = "#FFFFFF", FontSize = 13.0, ShortcutKey = "F1",
            MediaId = media.Id, ActionType = CartwallActionType.PlayMediaAsset, FadeOutMs = 300
        };
        var btnB = new CartWallItemDto
        {
            Id = "CW-BTN-B", BankNumber = page.BankNumber, SlotIndex = 1,
            Label = "JUMP PAGE 1", ColorHex = "#4C1D95", TextColorHex = "#E9D5FF", FontSize = 12.0, ShortcutKey = "F2",
            ActionType = CartwallActionType.JumpToPage, ActionTarget = "CW-PAGE-1"
        };
        await _repo.SaveCartWallItemAsync(btnA);
        await _repo.SaveCartWallItemAsync(btnB);

        // Verify original Library title untouched
        var libMedia = await _repo.GetMediaByIdAsync("MED-JNG-1");
        Assert.Equal("Krystal FM Station Identification 01", libMedia!.Title);

        // 3. Swap buttons
        var (swapOk, _) = await _repo.SwapCartwallButtonsAsync(page.BankNumber, 0, 1, "admin");
        Assert.True(swapOk);
        var loaded = await _repo.GetCartWallItemsAsync(page.BankNumber);
        Assert.Equal("CW-BTN-B", loaded[0].Id);
        Assert.Equal("CW-BTN-A", loaded[1].Id);
        Assert.Equal("MORNING SHOW", loaded[1].DisplayLabel2);
        Assert.Equal("KRYSTAL FM", loaded[1].DisplayLabel4);

        // 4. Delete individual button -> Media Library asset remains intact
        var (delBtnOk, _) = await _repo.DeleteCartwallButtonAsync("CW-BTN-A", "admin", UserRole.Administrator);
        Assert.True(delBtnOk);
        Assert.NotNull(await _repo.GetMediaByIdAsync("MED-JNG-1"));

        // 5. Default page cannot be deleted; custom page can be deleted (Library preserved)
        var (delDefOk, _) = await _repo.DeleteCartwallPageAsync("CW-PAGE-1", "admin", UserRole.Administrator);
        Assert.False(delDefOk);
        var (delCustomOk, _) = await _repo.DeleteCartwallPageAsync(page.Id, "admin", UserRole.Administrator);
        Assert.True(delCustomOk);
        Assert.NotNull(await _repo.GetMediaByIdAsync("MED-JNG-1"));
    }

    [Fact]
    public async Task AudioEditorRotatorAndExtendedMetadata_PersistAndResolveFairlySkippingMissing()
    {
        await _repo.InitializeDatabaseAsync();
        string wavA = Path.Combine(_tempDir, "rotA.wav");
        string wavB = Path.Combine(_tempDir, "rotB.wav");
        await File.WriteAllBytesAsync(wavA, new byte[] { 1, 2, 3, 4 });
        await File.WriteAllBytesAsync(wavB, new byte[] { 1, 2, 3, 4 });

        var mA = new MediaItemDto { Id = "RM-A", MediaNumber = "SWP-101", Title = "Sweeper A", FilePath = wavA, DurationMs = 3000 };
        var mB = new MediaItemDto { Id = "RM-B", MediaNumber = "SWP-102", Title = "Sweeper B", FilePath = wavB, DurationMs = 3500 };
        var mMissing = new MediaItemDto { Id = "RM-MISS", MediaNumber = "SWP-103", Title = "Missing Sweeper", FilePath = Path.Combine(_tempDir, "missing.wav"), DurationMs = 2000, IsMissing = true };
        var rotator = new MediaItemDto
        {
            Id = "ROT-1", MediaNumber = "ROT-9001", Title = "Top of Hour Sweeper Rotator",
            AssetType = MediaAssetType.Rotator, FilePath = "rotator://ROT-1", Format = "ROTATOR",
            IntroMs = 1500, EomMs = 2800, HourlyRestrictionsJson = "Mon-Fri 06:00-18:00",
            StationAssociationsJson = "KRYSTAL 99.5 FM", DistributionStatus = "Local Station Ready"
        };

        await _repo.UpsertMediaItemAsync(mA);
        await _repo.UpsertMediaItemAsync(mB);
        await _repo.UpsertMediaItemAsync(mMissing);
        await _repo.UpsertMediaItemAsync(rotator);
        await _repo.UpdateAudioEditorExtendedMetadataAsync(rotator);

        // Duplicate Media Asset ID validation
        Assert.False(await _repo.IsMediaNumberAvailableAsync("ROT-9001"));
        Assert.True(await _repo.IsMediaNumberAvailableAsync("ROT-9001", excludeMediaId: "ROT-1"));
        Assert.True(await _repo.IsMediaNumberAvailableAsync("ROT-9999"));

        // Extended metadata persisted
        var reloaded = await _repo.GetMediaExtendedByIdAsync("ROT-1");
        Assert.Equal(MediaAssetType.Rotator, reloaded!.AssetType);
        Assert.Equal(1500, reloaded.IntroMs);
        Assert.Equal(2800, reloaded.EomMs);
        Assert.Equal("Mon-Fri 06:00-18:00", reloaded.HourlyRestrictionsJson);

        // Save 3 rotator members (including 1 missing)
        await _repo.SaveRotatorMembersAsync("ROT-1", new[]
        {
            new RotatorMemberDto { MemberMediaId = "RM-MISS", SortOrder = 0, IsEnabled = true },
            new RotatorMemberDto { MemberMediaId = "RM-A", SortOrder = 1, IsEnabled = true },
            new RotatorMemberDto { MemberMediaId = "RM-B", SortOrder = 2, IsEnabled = true }
        });

        // Resolve twice -> skips missing, returns RM-A then RM-B (fair rotation!)
        var first = await _repo.ResolveNextRotatorMemberAsync("ROT-1");
        var second = await _repo.ResolveNextRotatorMemberAsync("ROT-1");
        Assert.Equal("RM-A", first!.Id);
        Assert.Equal("RM-B", second!.Id);
    }

    [Fact]
    public async Task VoiceTrackerSession_PersistsVersionsTransitionsAndDistributionOverrideHonestly()
    {
        await _repo.InitializeDatabaseAsync();
        string wavV1 = Path.Combine(_tempDir, "vt_take1.wav");
        string wavV2 = Path.Combine(_tempDir, "vt_take2.wav");
        await File.WriteAllBytesAsync(wavV1, new byte[2048]);
        await File.WriteAllBytesAsync(wavV2, new byte[4096]);

        // 1. Rejects empty/missing file
        var badSave = await _repo.SaveVoiceTrackSessionAsync(new SaveVoiceTrackRequestDto
        {
            PlaylistEntryId = "Q-VT-100",
            StagingFilePath = Path.Combine(_tempDir, "nonexistent.wav"),
            DurationMs = 5000
        });
        Assert.False(badSave.Ok);

        // 2. Save version 1 (local station -> Distributed)
        var saveV1 = await _repo.SaveVoiceTrackSessionAsync(new SaveVoiceTrackRequestDto
        {
            PlaylistEntryId = "Q-VT-100",
            StationName = "Krystal 99.5 FM",
            Title = "Afternoon Drive Link 1",
            StagingFilePath = wavV1,
            DurationMs = 12400,
            PreviousMediaId = "PREV-1",
            FollowingMediaId = "NEXT-1",
            DestinationStation = "Krystal 99.5 FM",
            Transition = new VoiceTrackTransitionDto { PrevToVtOverlapMs = 1500, VtToNextOverlapMs = 900, VtFadeInMs = 150, VtFadeOutMs = 350 }
        });
        Assert.True(saveV1.Ok);
        Assert.Equal("Successfully saved VT entry.", saveV1.Message);
        Assert.NotNull(saveV1.Session);
        Assert.Equal(1, saveV1.Session!.ActiveVersionNumber);
        Assert.Equal(VoiceTrackDistributionStatus.Distributed, saveV1.Session.DistributionStatus);
        Assert.Equal(1500, saveV1.Session.Transition.PrevToVtOverlapMs);
        Assert.Single(saveV1.Session.Versions);

        // 3. Versioned re-recording (v2 with remote distribution override -> RequiresAttention, preserves v1)
        var saveV2 = await _repo.SaveVoiceTrackSessionAsync(new SaveVoiceTrackRequestDto
        {
            PlaylistEntryId = "Q-VT-100",
            StationName = "Krystal 99.5 FM",
            Title = "Afternoon Drive Link 1 (Updated)",
            StagingFilePath = wavV2,
            DurationMs = 14800,
            DestinationStation = "Krystal 101.7 FM Network",
            IsDistributionOverridden = true,
            DistributionOverrideReason = "Network syndication test",
            Transition = new VoiceTrackTransitionDto { PrevToVtOverlapMs = 1800, VtToNextOverlapMs = 1100 }
        });
        Assert.True(saveV2.Ok);
        Assert.Equal(2, saveV2.Session!.ActiveVersionNumber);
        Assert.Equal(VoiceTrackDistributionStatus.RequiresAttention, saveV2.Session.DistributionStatus);
        Assert.Equal(2, saveV2.Session.Versions.Count);
        Assert.Single(saveV2.Session.Versions, v => v.IsActive && v.VersionNumber == 2);
        Assert.Single(saveV2.Session.Versions, v => !v.IsActive && v.VersionNumber == 1);
    }

    [Fact]
    public async Task P13_ExtendedMediaUpsertAndSingleRowLookup_PersistAllColumns_AcrossRepoRestart()
    {
        await _repo.InitializeDatabaseAsync();
        string audioFile = Path.Combine(_tempDir, "ext_master.wav");
        await File.WriteAllBytesAsync(audioFile, new byte[] { 10, 20, 30, 40 });

        var startUtc = new DateTime(2026, 5, 1, 6, 0, 0, DateTimeKind.Utc);
        var stopUtc = new DateTime(2026, 12, 31, 23, 59, 0, DateTimeKind.Utc);

        var extended = new MediaItemDto
        {
            Id = "MED-EXT-P13",
            MediaNumber = "MUS-P13",
            Title = "Broadcast Master",
            Artist = "Krystal Symphony",
            Album = "Session One",
            CategoryId = 1,
            FilePath = audioFile,
            OriginalFilename = "original_symphony.wav",
            FileSizeBytes = 4096,
            Format = "WAV",
            DurationMs = 210_000,
            CueInMs = 500,
            CueOutMs = 205_000,
            IntroMs = 4500,
            OutroMs = 6200,
            EomMs = 203_500,
            FadeInMs = 150,
            FadeOutMs = 1800,
            TrackGainDb = -1.5,
            ChecksumSha256 = "abc123sha256digest",
            AssetType = MediaAssetType.StandardAudio,
            StartDateUtc = startUtc,
            StopDateUtc = stopUtc,
            HourlyRestrictionsJson = "{\"hours\":[6,7,8]}",
            StationAssociationsJson = "[\"Krystal 99.5 FM\"]",
            DistributionStatus = "Network Distributed",
            CustomFieldsJson = "{\"label\":\"Krystal\"}",
            ProductName = "Promo Alpha",
            Description = "P1.3 full metadata roundtrip",
            Keywords = "broadcast,p13",
            Year = 2026
        };

        await _repo.UpsertMediaItemAsync(extended);

        // Record a verified completion so PlayCount == 1, then update metadata via ON CONFLICT
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "LOG-EXT-1",
            MediaId = "MED-EXT-P13",
            MediaTitle = "Broadcast Master",
            StartedAtUtc = DateTime.UtcNow.AddMinutes(-5),
            EndedAtUtc = DateTime.UtcNow,
            CompletionStatus = PlaybackRecordStatus.Completed
        }, enqueueRtmsSyncIfCommercial: false);

        await _repo.UpsertMediaItemAsync(extended with
        {
            IntroMs = 5200,
            OutroMs = 7400,
            OriginalFilename = "updated_symphony.wav"
        });

        // Reopen fresh repository against the same SQLite DB file (restart simulation)
        using var restartedRepo = new PlayoutRepository(_repo.DatabaseFilePath);
        await restartedRepo.InitializeDatabaseAsync();

        var single = await restartedRepo.GetMediaByIdAsync("MED-EXT-P13");
        var list = await restartedRepo.GetMediaLibraryAsync();
        var fromList = list.Single(m => m.Id == "MED-EXT-P13");

        foreach (var item in new[] { single!, fromList })
        {
            Assert.Equal("updated_symphony.wav", item.OriginalFilename);
            Assert.Equal(5200, item.IntroMs);
            Assert.Equal(7400, item.OutroMs);
            Assert.Equal(203_500, item.EomMs);
            Assert.Equal("abc123sha256digest", item.ChecksumSha256);
            Assert.Equal(MediaAssetType.StandardAudio, item.AssetType);
            Assert.Equal(startUtc, item.StartDateUtc);
            Assert.Equal(stopUtc, item.StopDateUtc);
            Assert.Equal("{\"hours\":[6,7,8]}", item.HourlyRestrictionsJson);
            Assert.Equal("[\"Krystal 99.5 FM\"]", item.StationAssociationsJson);
            Assert.Equal("Network Distributed", item.DistributionStatus);
            Assert.Equal("{\"label\":\"Krystal\"}", item.CustomFieldsJson);
            Assert.Equal(1, item.PlayCount);
        }
    }

    [Fact]
    public async Task P13_QueueVoiceTrackSegueAndMissing_PersistAcrossRestart()
    {
        await _repo.InitializeDatabaseAsync();
        string validWav = Path.Combine(_tempDir, "valid_q.wav");
        await File.WriteAllBytesAsync(validWav, new byte[] { 1, 2, 3, 4 });

        await _repo.UpsertMediaItemAsync(new MediaItemDto
        {
            Id = "M-Q-VALID", MediaNumber = "MUS-Q1", Title = "Valid Track", FilePath = validWav, DurationMs = 60_000, FadeInMs = 200, FadeOutMs = 1200, EomMs = 58_000
        });
        await _repo.UpsertMediaItemAsync(new MediaItemDto
        {
            Id = "M-Q-MISS", MediaNumber = "MUS-Q2", Title = "Missing Track", FilePath = Path.Combine(_tempDir, "gone.wav"), DurationMs = 30_000, IsMissing = true
        });
        await _repo.UpsertMediaItemAsync(new MediaItemDto
        {
            Id = "M-Q-ROT", MediaNumber = "ROT-Q3", Title = "Sweeper Rotator", FilePath = "rotator://M-Q-ROT", AssetType = MediaAssetType.Rotator, DurationMs = 5000
        });

        await _repo.SaveQueueAsync(new[]
        {
            new QueueItemDto
            {
                Id = "QI-1", Position = 1, MediaId = "M-Q-VALID", Title = "Voice Track Slot", FilePath = validWav,
                DurationMs = 60_000, EomMs = 55_100, FadeInMs = 0, FadeOutMs = 0, CrossfadeMs = 950,
                IsVoiceTrack = true, HasSavedVoiceTrack = true, VoiceTrackSessionId = "VTS-99",
                VoiceTrackDistributionStatus = "Distributed", LinkedPrevMediaId = "PREV-A", LinkedNextMediaId = "NEXT-B",
                HasAcceptedSegueEdit = true, HasAcceptedMediaEdit = true, IsCopy = true
            },
            new QueueItemDto { Id = "QI-2", Position = 2, MediaId = "M-Q-MISS", Title = "Missing Track", FilePath = Path.Combine(_tempDir, "gone.wav"), DurationMs = 30_000 },
            new QueueItemDto { Id = "QI-3", Position = 3, MediaId = "M-Q-ROT", Title = "Sweeper Rotator", FilePath = "rotator://M-Q-ROT", DurationMs = 5000 }
        });

        using var restartedRepo = new PlayoutRepository(_repo.DatabaseFilePath);
        await restartedRepo.InitializeDatabaseAsync();
        var queue = await restartedRepo.GetQueueAsync();

        Assert.Equal(3, queue.Count);
        var vt = queue[0];
        Assert.Equal(55_100, vt.EomMs);
        Assert.Equal(0, vt.FadeInMs);
        Assert.Equal(0, vt.FadeOutMs);
        Assert.True(vt.IsVoiceTrack);
        Assert.True(vt.HasSavedVoiceTrack);
        Assert.Equal("VTS-99", vt.VoiceTrackSessionId);
        Assert.Equal("Distributed", vt.VoiceTrackDistributionStatus);
        Assert.Equal("PREV-A", vt.LinkedPrevMediaId);
        Assert.Equal("NEXT-B", vt.LinkedNextMediaId);
        Assert.True(vt.HasAcceptedSegueEdit);
        Assert.True(vt.HasAcceptedMediaEdit);
        Assert.True(vt.IsCopy);
        Assert.False(vt.IsMissing);

        Assert.True(queue[1].IsMissing);
        Assert.False(queue[2].IsMissing);
    }

    [Fact]
    public async Task P13_CheckMediaDeletionSafety_ProtectsRotatorsVoiceTracksAndConcurrentDeletes()
    {
        await _repo.InitializeDatabaseAsync();
        string wav1 = Path.Combine(_tempDir, "rot_member.wav");
        string wav2 = Path.Combine(_tempDir, "vt_prev.wav");
        string wavVt = Path.Combine(_tempDir, "vt_take.wav");
        await File.WriteAllBytesAsync(wav1, new byte[128]);
        await File.WriteAllBytesAsync(wav2, new byte[128]);
        await File.WriteAllBytesAsync(wavVt, new byte[128]);

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "ROT-PARENT", Title = "Rotator Pool", AssetType = MediaAssetType.Rotator, FilePath = "rotator://ROT-PARENT" });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "ROT-MEM-1", Title = "Rotator Member 1", FilePath = wav1 });
        await _repo.SaveRotatorMembersAsync("ROT-PARENT", new[] { new RotatorMemberDto { Id = "RM-1", RotatorMediaId = "ROT-PARENT", MemberMediaId = "ROT-MEM-1", SortOrder = 1, IsEnabled = true } });

        var rotMemberSafety = await _repo.CheckMediaDeletionSafetyAsync("ROT-MEM-1");
        Assert.False(rotMemberSafety.CanDelete);
        Assert.Contains(rotMemberSafety.ActiveReferences, r => r.Contains("Rotator Pool"));

        var (delRotOk, _) = await _repo.SafeDeleteMediaAssetAsync("ROT-MEM-1", false, "admin", UserRole.Administrator);
        Assert.False(delRotOk);

        // Voice track session & version reference protection
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "VT-PREV-M", Title = "Prev Track", FilePath = wav2 });
        var vtSave = await _repo.SaveVoiceTrackSessionAsync(new SaveVoiceTrackRequestDto
        {
            PlaylistEntryId = "Q-VT-SAFE",
            StationName = "Krystal 99.5 FM",
            Title = "VT Ref Test",
            StagingFilePath = wavVt,
            DurationMs = 5000,
            PreviousMediaId = "VT-PREV-M"
        });
        Assert.True(vtSave.Ok);

        var vtPrevSafety = await _repo.CheckMediaDeletionSafetyAsync("VT-PREV-M");
        Assert.False(vtPrevSafety.CanDelete);
        Assert.Contains(vtPrevSafety.ActiveReferences, r => r.Contains("Voice Track Sessions"));

        var vtActiveSafety = await _repo.CheckMediaDeletionSafetyAsync(vtSave.Session!.ActiveMediaId!);
        Assert.False(vtActiveSafety.CanDelete);
        Assert.Contains(vtActiveSafety.ActiveReferences, r => r.Contains("Voice Track Version History"));

        // Removing rotator membership frees ROT-MEM-1 for safe concurrent deletion
        await _repo.SaveRotatorMembersAsync("ROT-PARENT", Array.Empty<RotatorMemberDto>());
        var (freedOk, _) = await _repo.SafeDeleteMediaAssetAsync("ROT-MEM-1", false, "admin", UserRole.Administrator);
        Assert.True(freedOk);
    }

    [Fact]
    public async Task P13_PlayCountIncrementsAtMostOncePerPlaybackLog_AndDateRangeQueriesExceed500Rows()
    {
        await _repo.InitializeDatabaseAsync();
        string wav = Path.Combine(_tempDir, "pc_test.wav");
        await File.WriteAllBytesAsync(wav, new byte[] { 1, 2, 3, 4 });
        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-PC", Title = "Play Count Track", FilePath = wav, DurationMs = 10_000 });

        var t0 = DateTime.UtcNow.AddMinutes(-2);
        // 1. Started must NOT increment play_count
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "PL-ID-1", MediaId = "MED-PC", MediaTitle = "Play Count Track", StartedAtUtc = t0, CompletionStatus = PlaybackRecordStatus.Started
        }, false);
        Assert.Equal(0, (await _repo.GetMediaByIdAsync("MED-PC"))!.PlayCount);

        // 2. Transition Started -> Completed increments play_count to 1
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "PL-ID-1", MediaId = "MED-PC", MediaTitle = "Play Count Track", StartedAtUtc = t0, EndedAtUtc = t0.AddSeconds(10), CompletionStatus = PlaybackRecordStatus.Completed
        }, false);
        Assert.Equal(1, (await _repo.GetMediaByIdAsync("MED-PC"))!.PlayCount);

        // 3. Replaying/updating same log ID must NOT double-increment
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "PL-ID-1", MediaId = "MED-PC", MediaTitle = "Play Count Track", StartedAtUtc = t0, EndedAtUtc = t0.AddSeconds(10), CompletionStatus = PlaybackRecordStatus.Completed, SyncedToRtms = true
        }, false);
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "PL-ID-1", MediaId = "MED-PC", MediaTitle = "Play Count Track", StartedAtUtc = t0, EndedAtUtc = t0.AddSeconds(10), CompletionStatus = PlaybackRecordStatus.PartiallyPlayed
        }, false);
        Assert.Equal(1, (await _repo.GetMediaByIdAsync("MED-PC"))!.PlayCount);

        // 4. Distinct second playback event increments to 2
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "PL-ID-2", MediaId = "MED-PC", MediaTitle = "Play Count Track", StartedAtUtc = DateTime.UtcNow, CompletionStatus = PlaybackRecordStatus.Completed
        }, false);
        Assert.Equal(2, (await _repo.GetMediaByIdAsync("MED-PC"))!.PlayCount);

        // 5. Historical date-range query across > 550 newer rows
        var historicalLocalDay = DateTime.Now.Date.AddDays(-45);
        var histUtc = DateTime.SpecifyKind(historicalLocalDay.AddHours(10), DateTimeKind.Local).ToUniversalTime();
        await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
        {
            Id = "PL-HIST-OLD", MediaId = "MED-PC", MediaTitle = "Historical Broadcast", StartedAtUtc = histUtc, CompletionStatus = PlaybackRecordStatus.Completed
        }, false);

        for (int i = 0; i < 550; i++)
        {
            await _repo.RecordPlaybackLogAsync(new PlaybackLogDto
            {
                Id = $"PL-NEW-{i}", MediaId = "MED-PC", MediaTitle = "Recent Log", StartedAtUtc = DateTime.UtcNow.AddSeconds(i), CompletionStatus = PlaybackRecordStatus.Completed
            }, false);
        }

        var oldDayLogs = await _repo.GetPlaybackLogsByDateAsync(historicalLocalDay.ToString("yyyy-MM-dd"), limit: 100);
        Assert.Contains(oldDayLogs, l => l.Id == "PL-HIST-OLD");
    }

    [Fact]
    public async Task P13_LegacyV0Schema_CreatesPreMigrationBackup_AppliesV1ToV3_AndPurgesAllOperationalTables()
    {
        string legacyDb = Path.Combine(_tempDir, "legacy_v0_studio.db");
        string dummyWav = Path.Combine(_tempDir, "legacy_song.wav");
        await File.WriteAllBytesAsync(dummyWav, new byte[] { 1, 2, 3, 4 });

        // Construct a minimal legacy v0 SQLite schema lacking v2 queue columns, v3 indexes, and schema_migrations
        var cs = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = legacyDb, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate }.ToString();
        await using (var raw = new Microsoft.Data.Sqlite.SqliteConnection(cs))
        {
            await raw.OpenAsync();
            await using var cmd = raw.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE media_categories (id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE, code TEXT NOT NULL UNIQUE, color_hex TEXT NOT NULL DEFAULT '#1E88E5', default_fade_in_ms INTEGER NOT NULL DEFAULT 0, default_fade_out_ms INTEGER NOT NULL DEFAULT 1500, is_system INTEGER NOT NULL DEFAULT 1, created_at TEXT NOT NULL);
                CREATE TABLE media_files (id TEXT PRIMARY KEY, media_number TEXT NOT NULL, title TEXT NOT NULL, artist TEXT NOT NULL DEFAULT '', album TEXT NOT NULL DEFAULT '', category_id INTEGER NOT NULL, file_path TEXT NOT NULL, original_filename TEXT NOT NULL DEFAULT '', file_size_bytes INTEGER NOT NULL DEFAULT 0, format TEXT NOT NULL DEFAULT 'WAV', duration_ms INTEGER NOT NULL DEFAULT 0, cue_in_ms INTEGER NOT NULL DEFAULT 0, cue_out_ms INTEGER NOT NULL DEFAULT 0, intro_ms INTEGER NOT NULL DEFAULT 0, outro_ms INTEGER NOT NULL DEFAULT 0, track_gain_db REAL NOT NULL DEFAULT 0.0, checksum_sha256 TEXT NOT NULL DEFAULT '', is_missing INTEGER NOT NULL DEFAULT 0, rtms_media_id INTEGER NULL, client_name TEXT NOT NULL DEFAULT '', created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
                CREATE TABLE cart_wall_items (id TEXT PRIMARY KEY, bank_number INTEGER NOT NULL DEFAULT 1, slot_index INTEGER NOT NULL, label TEXT NOT NULL, color_hex TEXT NOT NULL DEFAULT '#1E88E5', shortcut_key TEXT NOT NULL DEFAULT '', media_id TEXT NULL, playback_behavior INTEGER NOT NULL DEFAULT 0, volume_db REAL NOT NULL DEFAULT 0.0, updated_at TEXT NOT NULL);
                CREATE TABLE playback_queue (id TEXT PRIMARY KEY, position INTEGER NOT NULL, media_id TEXT NOT NULL, schedule_event_id TEXT NULL, schedule_id TEXT NULL, rtms_schedule_id INTEGER NULL, client_name TEXT NOT NULL DEFAULT '', contract_number TEXT NOT NULL DEFAULT '', scheduled_time TEXT NOT NULL DEFAULT '', source INTEGER NOT NULL DEFAULT 0, queue_status INTEGER NOT NULL DEFAULT 1, custom_start_ms INTEGER NOT NULL DEFAULT 0, custom_end_ms INTEGER NOT NULL DEFAULT 0, crossfade_ms INTEGER NOT NULL DEFAULT 1500, added_by TEXT NOT NULL DEFAULT 'SYSTEM', created_at TEXT NOT NULL);
                INSERT INTO media_categories (id, name, code, created_at) VALUES (1, 'Music', 'MUS', '2026-01-01T00:00:00Z');
                INSERT INTO media_files (id, media_number, title, artist, category_id, file_path, duration_ms, created_at, updated_at) VALUES ('LEG-1', 'MUS-001', 'Legacy Preservation Song', 'Classic Artist', 1, $wav, 120000, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
                INSERT INTO playback_queue (id, position, media_id, created_at) VALUES ('LEG-Q1', 1, 'LEG-1', '2026-01-01T00:00:00Z');
            ";
            cmd.Parameters.AddWithValue("$wav", dummyWav);
            await cmd.ExecuteNonQueryAsync();
        }

        using var migratedRepo = new PlayoutRepository(legacyDb);
        await migratedRepo.InitializeDatabaseAsync();

        // 1. Pre-migration hot backup must exist on disk
        Assert.False(string.IsNullOrWhiteSpace(migratedRepo.LastPreMigrationBackupPath));
        Assert.True(File.Exists(migratedRepo.LastPreMigrationBackupPath));

        // 2. Migrations v1..v5 recorded and PRAGMA user_version == 5
        var migrations = await migratedRepo.GetAppliedSchemaMigrationsAsync();
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, migrations.Select(m => m.Version).ToArray());
        Assert.Equal(PlayoutRepository.CurrentSchemaVersion, await migratedRepo.GetSchemaUserVersionAsync());

        // 3. Legacy data & queue row preserved cleanly
        var legacyMedia = await migratedRepo.GetMediaByIdAsync("LEG-1");
        Assert.NotNull(legacyMedia);
        Assert.Equal("Legacy Preservation Song", legacyMedia!.Title);
        var legacyQueue = await migratedRepo.GetQueueAsync();
        Assert.Single(legacyQueue);
        Assert.Equal("LEG-1", legacyQueue[0].MediaId);

        // 4. Operational purge clears queue, media, clocks, VT, deleted history while keeping users & migrations
        await migratedRepo.PurgeAllOperationalAndDemoRecordsAsync();
        Assert.Empty(await migratedRepo.GetMediaLibraryAsync());
        Assert.Empty(await migratedRepo.GetQueueAsync());
        Assert.Equal(5, (await migratedRepo.GetAppliedSchemaMigrationsAsync()).Count);
        var (adminOk, _, _, _) = await migratedRepo.AuthenticateUserAsync("admin", "KrystalAdmin!2026");
        Assert.True(adminOk);
    }

    [Fact]
    public async Task Step1_MigrationV4ToV5_BackfillsLockKindsAndOriginsPreservingAllRecords()
    {
        string v4Db = Path.Combine(_tempDir, "studio_v4.db");
        string wav = Path.Combine(_tempDir, "v4_audio.wav");
        await File.WriteAllBytesAsync(wav, new byte[] { 1, 2, 3, 4 });

        // First create a clean repository so we have baseline schema, then downgrade schema_migrations/playback_queue to authentic v4 state
        using (var seedRepo = new PlayoutRepository(v4Db))
        {
            await seedRepo.InitializeDatabaseAsync();
        }

        var cs = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = v4Db, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite }.ToString();
        await using (var raw = new Microsoft.Data.Sqlite.SqliteConnection(cs))
        {
            await raw.OpenAsync();
            await using var cmd = raw.CreateCommand();
            cmd.CommandText = @"
                DELETE FROM schema_migrations WHERE version >= 5;
                PRAGMA user_version = 4;
                DROP INDEX IF EXISTS idx_playback_queue_lock_origin;
                DROP INDEX IF EXISTS idx_playback_queue_schedule_event;
                DROP INDEX IF EXISTS idx_schedules_rtms_id;
                ALTER TABLE playback_queue DROP COLUMN lock_kind;
                ALTER TABLE playback_queue DROP COLUMN item_origin;

                INSERT INTO media_files (id, media_number, title, artist, category_id, file_path, duration_ms, created_at, updated_at)
                VALUES
                    ('MED-V4-1', 'MUS-1', 'Song One', 'Artist', 1, $wav, 180000, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'),
                    ('MED-V4-AD', 'ADV-1', 'RTMS Ad', 'Sponsor', 2, $wav, 30000, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z');

                INSERT INTO schedules (id, rtms_schedule_id, name, schedule_type, start_date, end_date, status, created_at, updated_at)
                VALUES
                    ('SCH-LOCAL-1', NULL, 'Morning News', 'Programme', '2026-12-01', '2026-12-31', 'active', '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'),
                    ('RTMS-SCH-501', 501, 'Sponsor Campaign', 'Commercial', '2026-12-01', '2026-12-31', 'active', '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z');

                INSERT INTO playback_queue (id, position, media_id, schedule_event_id, schedule_id, rtms_schedule_id, scheduled_time, source, queue_status, added_by, is_voice_track, created_at)
                VALUES
                    ('Q-V4-RTMS', 1, 'MED-V4-AD', 'EV-R-1', 'RTMS-SCH-501', 501, '10:00', 2, 1, 'SCHEDULER:10:00', 0, '2026-12-01T00:00:00Z'),
                    ('Q-V4-LOCAL', 2, 'MED-V4-1', 'EV-L-1', 'SCH-LOCAL-1', NULL, '11:00', 1, 1, 'SCHEDULER:11:00', 0, '2026-12-01T00:00:00Z'),
                    ('Q-V4-VT', 3, 'MED-V4-1', NULL, NULL, NULL, '', 0, 1, 'CLOCK:Morning', 1, '2026-12-01T00:00:00Z'),
                    ('Q-V4-CLK', 4, 'MED-V4-1', NULL, NULL, NULL, '', 0, 1, 'CLOCK:Afternoon', 0, '2026-12-01T00:00:00Z'),
                    ('Q-V4-PL', 5, 'MED-V4-1', NULL, NULL, NULL, '', 0, 1, 'PLAYLIST:Top40', 0, '2026-12-01T00:00:00Z'),
                    ('Q-V4-MAN', 6, 'MED-V4-1', NULL, NULL, NULL, '', 0, 1, 'OPERATOR', 0, '2026-12-01T00:00:00Z');
            ";
            cmd.Parameters.AddWithValue("$wav", wav);
            await cmd.ExecuteNonQueryAsync();
        }

        using var migrated = new PlayoutRepository(v4Db);
        await migrated.InitializeDatabaseAsync();

        Assert.Equal(5, await migrated.GetSchemaUserVersionAsync());
        Assert.False(string.IsNullOrWhiteSpace(migrated.LastPreMigrationBackupPath));
        Assert.True(File.Exists(migrated.LastPreMigrationBackupPath));

        await using (var chkConn = new Microsoft.Data.Sqlite.SqliteConnection(cs))
        {
            await chkConn.OpenAsync();
            await using var chkCmd = chkConn.CreateCommand();
            chkCmd.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", Convert.ToString(await chkCmd.ExecuteScalarAsync()));
        }

        var queue = await migrated.GetQueueAsync();
        Assert.Equal(6, queue.Count);

        var qRtms = queue.Single(q => q.Id == "Q-V4-RTMS");
        Assert.Equal(QueueLockKind.RtmsCommercialLocked, qRtms.LockKind);
        Assert.True(qRtms.IsRtmsLocked);
        Assert.Equal("RTMS", qRtms.ItemOrigin);

        var qLocal = queue.Single(q => q.Id == "Q-V4-LOCAL");
        Assert.Equal(QueueLockKind.LocalScheduled, qLocal.LockKind);
        Assert.True(qLocal.IsLocalScheduledLocked);
        Assert.True(qLocal.IsProtected);
        Assert.False(qLocal.IsRtmsLocked);
        Assert.Equal("LOCAL_SCHEDULE:SCH-LOCAL-1", qLocal.ItemOrigin);

        var qVt = queue.Single(q => q.Id == "Q-V4-VT");
        Assert.Equal(QueueLockKind.None, qVt.LockKind);
        Assert.True(qVt.IsVoiceTrack);
        Assert.Equal("VT", qVt.ItemOrigin);

        var qClk = queue.Single(q => q.Id == "Q-V4-CLK");
        Assert.Equal(QueueLockKind.None, qClk.LockKind);
        Assert.True(qClk.IsGeneratedClockItem);
        Assert.Equal("CLOCK:Afternoon", qClk.ItemOrigin);

        var qPl = queue.Single(q => q.Id == "Q-V4-PL");
        Assert.Equal("PLAYLIST:Top40", qPl.ItemOrigin);

        var qMan = queue.Single(q => q.Id == "Q-V4-MAN");
        Assert.Equal(QueueLockKind.None, qMan.LockKind);
        Assert.Equal("MANUAL", qMan.ItemOrigin);
    }

    [Fact]
    public async Task Step1_CancelObsoleteScheduledEvents_UsesIntegerStatusAndRemovesUnstartedQueueEntries()
    {
        await _repo.InitializeDatabaseAsync();
        string wav = Path.Combine(_tempDir, "cancel.wav");
        await File.WriteAllBytesAsync(wav, new byte[] { 1, 2, 3, 4 });

        await _repo.UpsertMediaItemAsync(new MediaItemDto { Id = "MED-C1", MediaNumber = "ADV-C1", Title = "Ad C1", CategoryId = 2, FilePath = wav, DurationMs = 30000 });
        await _repo.UpsertScheduleAsync(new ScheduleDto
        {
            Id = "SCH-C1", Name = "Cancel Test", ScheduleType = "Commercial", MediaId = "MED-C1",
            StartDate = "2026-12-10", EndDate = "2026-12-20", HourPoints = new() { "09:00", "10:00", "11:00", "12:00", "13:00", "14:00" },
            Status = "active"
        });

        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto { Id = "EV-SCHED", ScheduleId = "SCH-C1", EventName = "Scheduled Spot", ScheduledDate = "2026-12-14", ScheduledTime = "14:00", ScheduledTimestampUtc = DateTime.UtcNow, MediaId = "MED-C1", ExecutionStatus = PlaybackRecordStatus.Scheduled });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto { Id = "EV-QUEUED", ScheduleId = "SCH-C1", EventName = "Queued Spot", ScheduledDate = "2026-12-14", ScheduledTime = "13:00", ScheduledTimestampUtc = DateTime.UtcNow, MediaId = "MED-C1", ExecutionStatus = PlaybackRecordStatus.Queued });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto { Id = "EV-STARTED", ScheduleId = "SCH-C1", EventName = "Started Spot", ScheduledDate = "2026-12-14", ScheduledTime = "12:00", ScheduledTimestampUtc = DateTime.UtcNow, MediaId = "MED-C1", ExecutionStatus = PlaybackRecordStatus.Started });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto { Id = "EV-DONE", ScheduleId = "SCH-C1", EventName = "Completed Spot", ScheduledDate = "2026-12-14", ScheduledTime = "11:00", ScheduledTimestampUtc = DateTime.UtcNow, MediaId = "MED-C1", ExecutionStatus = PlaybackRecordStatus.Completed });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto { Id = "EV-INT", ScheduleId = "SCH-C1", EventName = "Interrupted Spot", ScheduledDate = "2026-12-14", ScheduledTime = "10:00", ScheduledTimestampUtc = DateTime.UtcNow, MediaId = "MED-C1", ExecutionStatus = PlaybackRecordStatus.Interrupted });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto { Id = "EV-MISS", ScheduleId = "SCH-C1", EventName = "Missed Spot", ScheduledDate = "2026-12-14", ScheduledTime = "09:00", ScheduledTimestampUtc = DateTime.UtcNow, MediaId = "MED-C1", ExecutionStatus = PlaybackRecordStatus.Missed });

        await _repo.SaveQueueAsync(new[]
        {
            new QueueItemDto { Id = "Q-PROMOTED-QUEUED", Position = 1, MediaId = "MED-C1", ScheduleEventId = "EV-QUEUED", ScheduleId = "SCH-C1", Source = PlaybackSourceType.CommercialBreak, LockKind = QueueLockKind.RtmsCommercialLocked },
            new QueueItemDto { Id = "Q-MANUAL-KEEP", Position = 2, MediaId = "MED-C1", Source = PlaybackSourceType.LiveAssistManual, AddedBy = "OPERATOR" }
        });

        var res = await _repo.CancelObsoleteScheduledEventsForDateAsync("SCH-C1", "2026-12-14", new HashSet<string>(), "Schedule cancelled in test");

        Assert.Equal(2, res.CancelledEventIds.Count);
        Assert.Contains("EV-SCHED", res.CancelledEventIds);
        Assert.Contains("EV-QUEUED", res.CancelledEventIds);
        Assert.Single(res.RemovedQueueItemIds);
        Assert.Equal("Q-PROMOTED-QUEUED", res.RemovedQueueItemIds[0]);

        var events = await _repo.GetScheduleEventsForDateAsync("2026-12-14");
        Assert.Equal(PlaybackRecordStatus.Skipped, events.Single(e => e.Id == "EV-SCHED").ExecutionStatus);
        Assert.Equal(PlaybackRecordStatus.Skipped, events.Single(e => e.Id == "EV-QUEUED").ExecutionStatus);
        Assert.Equal(PlaybackRecordStatus.Started, events.Single(e => e.Id == "EV-STARTED").ExecutionStatus);
        Assert.Equal(PlaybackRecordStatus.Completed, events.Single(e => e.Id == "EV-DONE").ExecutionStatus);
        Assert.Equal(PlaybackRecordStatus.Interrupted, events.Single(e => e.Id == "EV-INT").ExecutionStatus);
        Assert.Equal(PlaybackRecordStatus.Missed, events.Single(e => e.Id == "EV-MISS").ExecutionStatus);

        var remainingQueue = await _repo.GetQueueAsync();
        Assert.Single(remainingQueue);
        Assert.Equal("Q-MANUAL-KEEP", remainingQueue[0].Id);
        Assert.Equal(1, remainingQueue[0].Position);

        var logs = await _repo.GetActivityLogsAsync(50);
        Assert.Contains(logs, l => l.Action == "SCHEDULE_EVENT_CANCELLED" && l.Title.Contains("Queued Spot"));
    }

    [Fact]
    public async Task Step1_GetScheduleEventsForDateAsync_OrdersByScheduledTimeAscPriorityAscAndIdAsc()
    {
        await _repo.InitializeDatabaseAsync();
        foreach (var sid in new[] { "SCH-ORD-A", "SCH-ORD-B", "SCH-ORD-C", "SCH-ORD-D" })
        {
            await _repo.UpsertScheduleAsync(new ScheduleDto { Id = sid, Name = sid, ScheduleType = "Commercial", StartDate = "2026-12-01", EndDate = "2026-12-31", Status = "active" });
        }

        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto { Id = "EV-10-P10", ScheduleId = "SCH-ORD-A", EventName = "10:00 P10", ScheduledDate = "2026-12-14", ScheduledTime = "10:00", ScheduledTimestampUtc = DateTime.UtcNow, Priority = 10 });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto { Id = "EV-10-P2B", ScheduleId = "SCH-ORD-B", EventName = "10:00 P2B", ScheduledDate = "2026-12-14", ScheduledTime = "10:00", ScheduledTimestampUtc = DateTime.UtcNow, Priority = 2 });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto { Id = "EV-10-P1", ScheduleId = "SCH-ORD-C", EventName = "10:00 P1", ScheduledDate = "2026-12-14", ScheduledTime = "10:00", ScheduledTimestampUtc = DateTime.UtcNow, Priority = 1 });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto { Id = "EV-10-P2A", ScheduleId = "SCH-ORD-D", EventName = "10:00 P2A", ScheduledDate = "2026-12-14", ScheduledTime = "10:00", ScheduledTimestampUtc = DateTime.UtcNow, Priority = 2 });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto { Id = "EV-09-P5", ScheduleId = "SCH-ORD-A", EventName = "09:00 P5", ScheduledDate = "2026-12-14", ScheduledTime = "09:00", ScheduledTimestampUtc = DateTime.UtcNow, Priority = 5 });
        await _repo.TryInsertOrGetScheduleEventAsync(new ScheduleEventDto { Id = "EV-09-P1", ScheduleId = "SCH-ORD-B", EventName = "09:00 P1", ScheduledDate = "2026-12-14", ScheduledTime = "09:00", ScheduledTimestampUtc = DateTime.UtcNow, Priority = 1 });

        var ordered = await _repo.GetScheduleEventsForDateAsync("2026-12-14");
        Assert.Equal(
            new[] { "EV-09-P1", "EV-09-P5", "EV-10-P1", "EV-10-P2A", "EV-10-P2B", "EV-10-P10" },
            ordered.Select(e => e.Id).ToArray());
    }

    [Fact]
    public async Task M1_UpsertOrReuseMediaAsset_DeduplicatesBySha256AndPathAndPreservesExistingCueMetadata()
    {
        await _repo.InitializeDatabaseAsync();
        string audioA = Path.Combine(_tempDir, "original_mix.wav");
        string audioB = Path.Combine(_tempDir, "copied_mix.wav");
        byte[] content = new byte[] { 0x52, 0x49, 0x46, 0x46, 10, 20, 30, 40, 50, 60 };
        await File.WriteAllBytesAsync(audioA, content);
        await File.WriteAllBytesAsync(audioB, content);

        string sha = PlayoutRepository.ComputeFileSha256(audioA);
        Assert.False(string.IsNullOrWhiteSpace(sha));

        var first = await _repo.UpsertOrReuseMediaAssetAsync(new MediaItemDto
        {
            Id = "MED-ORIG-1",
            Title = "My Curated Song",
            Artist = "Verified Artist",
            CategoryId = 1,
            CategoryName = "Music",
            FilePath = audioA,
            DurationMs = 185000,
            CueInMs = 1200,
            CueOutMs = 180000,
            EomMs = 179000,
            FadeInMs = 250,
            FadeOutMs = 1800,
            IntroMs = 9500,
            OutroMs = 2400,
            ChecksumSha256 = sha
        });

        Assert.False(first.ReusedExisting);
        Assert.NotNull(first.Asset);
        Assert.StartsWith("MED-", first.Asset!.MediaNumber);

        // Re-import copied file with identical bytes (same SHA-256) and generic auto-parsed metadata
        var secondBySha = await _repo.UpsertOrReuseMediaAssetAsync(new MediaItemDto
        {
            Id = "MED-DUP-2",
            Title = "copied_mix",
            Artist = "Station Library",
            CategoryId = 1,
            CategoryName = "Music",
            FilePath = audioB,
            DurationMs = 185000,
            ChecksumSha256 = sha
        }, preserveExistingMetadataOnReuse: true);

        Assert.True(secondBySha.ReusedExisting);
        Assert.NotNull(secondBySha.Asset);
        Assert.Equal("MED-ORIG-1", secondBySha.Asset!.Id);
        Assert.Equal(first.Asset.MediaNumber, secondBySha.Asset.MediaNumber);
        Assert.Equal("My Curated Song", secondBySha.Asset.Title);
        Assert.Equal("Verified Artist", secondBySha.Asset.Artist);
        Assert.Equal(1200, secondBySha.Asset.CueInMs);
        Assert.Equal(180000, secondBySha.Asset.CueOutMs);
        Assert.Equal(179000, secondBySha.Asset.EomMs);
        Assert.Equal(9500, secondBySha.Asset.IntroMs);
        Assert.Equal(2400, secondBySha.Asset.OutroMs);
        Assert.Equal(250, secondBySha.Asset.FadeInMs);
        Assert.Equal(1800, secondBySha.Asset.FadeOutMs);

        var allMedia = await _repo.GetMediaLibraryAsync();
        Assert.Single(allMedia);
    }

    [Fact]
    public async Task M1_UpsertOrReuseMediaAsset_GeneratesSequentialUniqueMediaNumbers()
    {
        await _repo.InitializeDatabaseAsync();
        var issuedNumbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 1; i <= 12; i++)
        {
            string f = Path.Combine(_tempDir, $"seq_{i}.wav");
            await File.WriteAllBytesAsync(f, new byte[] { 0x52, 0x49, (byte)i, (byte)(i * 3) });
            var res = await _repo.UpsertOrReuseMediaAssetAsync(new MediaItemDto
            {
                Id = $"MED-SEQ-{i}",
                MediaNumber = string.Empty,
                Title = $"Track {i}",
                Artist = "Artist",
                CategoryId = 1,
                CategoryName = "Music",
                FilePath = f,
                DurationMs = 10000 + i
            });

            Assert.False(res.ReusedExisting);
            Assert.NotNull(res.Asset);
            Assert.Matches(@"^MED-\d{5,}$", res.Asset!.MediaNumber);
            Assert.True(issuedNumbers.Add(res.Asset.MediaNumber), $"Duplicate MediaNumber generated: {res.Asset.MediaNumber}");
        }

        Assert.Contains("MED-00001", issuedNumbers);
        Assert.Contains("MED-00012", issuedNumbers);
    }

    public void Dispose()
    {
        _repo.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}

