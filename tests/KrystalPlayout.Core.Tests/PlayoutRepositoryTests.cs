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

    public void Dispose()
    {
        _repo.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}

