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

    public void Dispose()
    {
        _repo.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}

