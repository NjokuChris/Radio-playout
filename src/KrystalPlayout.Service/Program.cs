using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using KrystalPlayout.API;
using KrystalPlayout.Audio;
using KrystalPlayout.Core;
using KrystalPlayout.Data;
using KrystalPlayout.RTMS;
using KrystalPlayout.Scheduler;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Service;

public static class Program
{
    public static async Task Main(string[] args)
    {
        // Enforce single instance so duplicate background services can never play overlapping audio.
        using var singleInstanceMutex = new Mutex(initiallyOwned: true, "KrystalPlayoutService_SingleInstance_v1", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            Console.WriteLine("KrystalPlayout.Service is already running. Exiting duplicate instance.");
            return;
        }

        var builder = WebApplication.CreateBuilder(args);
        builder.Host.UseWindowsService(options =>
        {
            options.ServiceName = "KrystalPlayoutService";
        });

        // Suppress noisy HttpClient console spam during periodic RTMS health checks
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);

        string serviceUrl = builder.Configuration["KrystalPlayout:ServiceUrl"] ?? "http://127.0.0.1:5188";
        builder.WebHost.UseUrls(serviceUrl);

        string? customDbPath = builder.Configuration["KrystalPlayout:DatabasePath"];
        builder.Services.AddSingleton(_ => new PlayoutRepository(customDbPath));
        builder.Services.AddSingleton<IAudioEngine, NaudioBroadcastEngine>();
        builder.Services.AddSingleton<IAudioProductionService, AudioProductionService>();
        builder.Services.AddSingleton<BroadcastScheduleEvaluator>();
        builder.Services.AddSingleton<PlayoutOrchestrator>();
        builder.Services.AddHttpClient<RtmsIntegrationAdapter>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(3);
        });
        builder.Services.AddSignalR();
        builder.Services.AddHostedService<KrystalPlayoutBackgroundWorker>();

        var app = builder.Build();
        app.MapKrystalPlayoutApi();
        await app.RunAsync();
    }
}

/// <summary>
/// Independent Broadcast Playout Background Worker.
/// Initializes the database, seeds initial station demo audio if empty, starts the audio engine,
/// drives the deterministic scheduler & RTMS sync loop, and broadcasts SignalR telemetry to connected desktop UIs.
/// </summary>
public sealed class KrystalPlayoutBackgroundWorker : BackgroundService
{
    private readonly PlayoutRepository _repository;
    private readonly IAudioEngine _audioEngine;
    private readonly PlayoutOrchestrator _orchestrator;
    private readonly RtmsIntegrationAdapter _rtmsAdapter;
    private readonly IHubContext<PlayoutHub> _hubContext;

    public KrystalPlayoutBackgroundWorker(
        PlayoutRepository repository,
        IAudioEngine audioEngine,
        PlayoutOrchestrator orchestrator,
        RtmsIntegrationAdapter rtmsAdapter,
        IHubContext<PlayoutHub> hubContext)
    {
        _repository = repository;
        _audioEngine = audioEngine;
        _orchestrator = orchestrator;
        _rtmsAdapter = rtmsAdapter;
        _hubContext = hubContext;

        _orchestrator.TelemetryUpdated += async (_, telemetry) =>
        {
            try
            {
                await _hubContext.Clients.All.SendAsync("TelemetryUpdated", telemetry);
            }
            catch { }
        };

        _orchestrator.QueueUpdated += async (_, queue) =>
        {
            try
            {
                await _hubContext.Clients.All.SendAsync("QueueUpdated", queue);
            }
            catch { }
        };

        _orchestrator.PlaybackLogged += async (_, log) =>
        {
            try
            {
                await _hubContext.Clients.All.SendAsync("PlaybackLogged", log);
            }
            catch { }
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _orchestrator.InitializeAsync(stoppingToken);
        await EnsureEmptyCartSlotsInitializedAsync(stoppingToken);
        await _audioEngine.InitializeAsync(cancellationToken: stoppingToken);
        await _repository.RecordActivityLogAsync("SYSTEM", "Service", "SERVICE_START", "Started", "Service", "", stoppingToken);

        // Do not start blaring audio unexpectedly on initial service boot before the studio operator presses Play
        // unless AutoPlayOnServiceBoot is explicitly set to "true" in system_settings.
        string? autoPlayOnBoot = await _repository.GetSettingAsync("AutoPlayOnServiceBoot", stoppingToken);
        if (string.Equals(autoPlayOnBoot, "true", StringComparison.OrdinalIgnoreCase))
        {
            await _orchestrator.EnsureAutomatedPlaybackRunningAsync(stoppingToken);
        }

        int rtmsTickCounter = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _orchestrator.ExecuteSchedulerTickAsync(DateTime.Now, stoppingToken);

                rtmsTickCounter++;
                if (rtmsTickCounter >= 30) // Every ~30 seconds sync with Krystal RTMS
                {
                    rtmsTickCounter = 0;
                    var syncRes = await _rtmsAdapter.SynchronizeAsync(stoppingToken);
                    _orchestrator.RtmsSyncStatus = syncRes.StatusMessage;
                    _orchestrator.PendingRtmsSyncCount = syncRes.PendingOutboundCount;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                await _repository.RecordErrorLogAsync("ERROR", "KrystalPlayoutBackgroundWorker", ex.Message, ex.ToString(), stoppingToken);
            }

            try
            {
                await Task.Delay(1000, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task EnsureEmptyCartSlotsInitializedAsync(CancellationToken ct)
    {
        for (int bank = 1; bank <= 3; bank++)
        {
            var existingCarts = await _repository.GetCartWallItemsAsync(bank, ct);
            if (existingCarts.Count > 0) continue;

            for (int slot = 1; slot <= 8; slot++)
            {
                await _repository.SaveCartWallItemAsync(new CartWallItemDto
                {
                    Id = $"CART-B{bank}-SLOT-{slot}",
                    BankNumber = bank,
                    SlotIndex = slot,
                    Label = $"Empty Slot {slot} (Right-Click to Assign)",
                    ColorHex = "#1E293B",
                    ShortcutKey = $"F{slot}",
                    MediaId = null,
                    MediaTitle = string.Empty,
                    FilePath = string.Empty,
                    DurationMs = 0,
                    PlaybackBehavior = CartPlaybackBehavior.RestartOnTrigger,
                    VolumeDb = 0.0
                }, ct);
            }
        }
    }
}
