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
        builder.Services.AddSingleton<StationClock>();
        builder.Services.AddSingleton<IAudioEngine, NaudioBroadcastEngine>();
        builder.Services.AddSingleton<IAudioProductionService, AudioProductionService>();
        builder.Services.AddSingleton<BroadcastScheduleEvaluator>();
        builder.Services.AddSingleton<FormatClockGenerator>();
        builder.Services.AddSingleton<NowPlayingExporter>();
        builder.Services.AddSingleton<PlayoutOrchestrator>();
        builder.Services.AddSingleton<BroadcastMaintenanceService>();
        builder.Services.AddSingleton<SessionTokenService>();
        builder.Services.AddHttpClient<RtmsIntegrationAdapter>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(60);
        });
        builder.Services.AddSignalR();
        builder.Services.AddHostedService<KrystalPlayoutBackgroundWorker>();

        var app = builder.Build();

        // P1.1: Global exception handler ensures structured JSON 500 responses instead of unformatted stack traces
        app.UseExceptionHandler(errorApp =>
        {
            errorApp.Run(async context =>
            {
                var feature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerPathFeature>();
                var ex = feature?.Error;
                try
                {
                    var repo = context.RequestServices.GetService<PlayoutRepository>();
                    if (repo != null && ex != null)
                        await repo.RecordErrorLogAsync("ERROR", "HttpApi", ex.Message, ex.ToString());
                }
                catch { }

                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsJsonAsync(new
                {
                    Ok = false,
                    Message = ex != null ? $"Internal server error: {ex.Message}" : "Internal server error."
                });
            });
        });

        // P0.6: Enterprise API Key Security Middleware — protects BOTH /api/v1/* AND SignalR /hubs/playout
        app.Use(async (context, next) =>
        {
            bool isProtectedApi = context.Request.Path.StartsWithSegments("/api/v1") &&
                                  !context.Request.Path.StartsWithSegments("/api/v1/health") &&
                                  !context.Request.Path.StartsWithSegments("/api/v1/auth/login");
            bool isProtectedHub = context.Request.Path.StartsWithSegments("/hubs/playout");

            if (isProtectedApi || isProtectedHub)
            {
                var repo = context.RequestServices.GetRequiredService<PlayoutRepository>();
                string? configuredKey = await repo.GetSettingAsync("ApiAccessKey");
                if (!string.IsNullOrWhiteSpace(configuredKey))
                {
                    bool isLoopback = context.Connection.RemoteIpAddress != null &&
                                      System.Net.IPAddress.IsLoopback(context.Connection.RemoteIpAddress);
                    string? enforceLoopback = await repo.GetSettingAsync("ApiRequireKeyOnLoopback");
                    bool requireKey = !isLoopback || string.Equals(enforceLoopback, "true", StringComparison.OrdinalIgnoreCase);

                    if (requireKey)
                    {
                        string? provided = context.Request.Headers["X-Krystal-Api-Key"].FirstOrDefault();
                        if (string.IsNullOrEmpty(provided) && isProtectedHub)
                        {
                            provided = context.Request.Query["api_key"].FirstOrDefault()
                                       ?? context.Request.Query["access_token"].FirstOrDefault();
                        }

                        bool keyMatches = false;
                        if (!string.IsNullOrEmpty(provided))
                        {
                            byte[] a = System.Text.Encoding.UTF8.GetBytes(provided);
                            byte[] b = System.Text.Encoding.UTF8.GetBytes(configuredKey);
                            keyMatches = a.Length == b.Length &&
                                         System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
                        }

                        if (!keyMatches)
                        {
                            context.Response.StatusCode = 401;
                            await context.Response.WriteAsJsonAsync(new { Ok = false, Message = "Unauthorized: valid X-Krystal-Api-Key required." });
                            return;
                        }
                    }
                }
            }
            await next();
        });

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
    private readonly BroadcastMaintenanceService _maintenance;
    private readonly RtmsIntegrationAdapter _rtmsAdapter;
    private readonly IHubContext<PlayoutHub> _hubContext;
    private PlaybackTelemetryDto? _pendingTelemetry;
    private long _lastTelemetryPushTick;
    private PlaybackStatus _lastPushedStatus = PlaybackStatus.Stopped;
    private string _lastPushedEventId = string.Empty;
    private int _lastPushedCartCount;
    private int _telemetryPumpActive;
    private long _lastPushedRundownVersion;
    private readonly object _rundownPushLock = new();

    public KrystalPlayoutBackgroundWorker(
        PlayoutRepository repository,
        IAudioEngine audioEngine,
        PlayoutOrchestrator orchestrator,
        BroadcastMaintenanceService maintenance,
        RtmsIntegrationAdapter rtmsAdapter,
        IHubContext<PlayoutHub> hubContext)
    {
        _repository = repository;
        _audioEngine = audioEngine;
        _orchestrator = orchestrator;
        _maintenance = maintenance;
        _rtmsAdapter = rtmsAdapter;
        _hubContext = hubContext;

        // Single-writer coalesced telemetry broadcaster: immediate on track/status transitions, ~75ms throttled for continuous VU/clock ticks
        _orchestrator.TelemetryUpdated += (_, telemetry) =>
        {
            Interlocked.Exchange(ref _pendingTelemetry, telemetry);
            bool isUrgent = telemetry.Status != _lastPushedStatus ||
                            !string.Equals(telemetry.ActivePlaybackEventId, _lastPushedEventId, StringComparison.Ordinal) ||
                            (telemetry.ActiveCarts?.Count ?? 0) != _lastPushedCartCount;
            long now = Environment.TickCount64;
            if (!isUrgent && now - Interlocked.Read(ref _lastTelemetryPushTick) < 75)
                return;

            if (Interlocked.CompareExchange(ref _telemetryPumpActive, 1, 0) == 0)
            {
                _ = FlushPendingTelemetryAsync();
            }
        };

        _orchestrator.QueueUpdated += async (_, queue) =>
        {
            try
            {
                await _hubContext.Clients.All.SendAsync("QueueUpdated", queue);
            }
            catch { }
        };

        _orchestrator.RundownUpdated += async (_, rundown) =>
        {
            try
            {
                lock (_rundownPushLock)
                {
                    if (rundown.Version <= _lastPushedRundownVersion)
                        return;
                    _lastPushedRundownVersion = rundown.Version;
                }
                await _hubContext.Clients.All.SendAsync("RundownUpdated", rundown);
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

        _orchestrator.DomainStateChanged += async (_, change) =>
        {
            try
            {
                await _hubContext.Clients.All.SendAsync("DomainStateChanged", change);
            }
            catch { }
        };
    }

    private async Task FlushPendingTelemetryAsync()
    {
        try
        {
            var t = Interlocked.Exchange(ref _pendingTelemetry, null);
            if (t != null)
            {
                _lastPushedStatus = t.Status;
                _lastPushedEventId = t.ActivePlaybackEventId;
                _lastPushedCartCount = t.ActiveCarts?.Count ?? 0;
                Interlocked.Exchange(ref _lastTelemetryPushTick, Environment.TickCount64);
                await _hubContext.Clients.All.SendAsync("TelemetryUpdated", t);
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _telemetryPumpActive, 0);
        }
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
                await _orchestrator.ExecuteSchedulerTickAsync(_orchestrator.StationClock.Now, stoppingToken);

                rtmsTickCounter++;
                if (rtmsTickCounter >= 30) // Every ~30 seconds sync with Krystal RTMS & check maintenance schedules
                {
                    rtmsTickCounter = 0;
                    var syncRes = await _rtmsAdapter.SynchronizeAsync(stoppingToken);
                    _orchestrator.RtmsSyncStatus = syncRes.StatusMessage;
                    _orchestrator.PendingRtmsSyncCount = syncRes.PendingOutboundCount;
                    if (syncRes.Success && ((syncRes.RemovedQueueItemIds?.Count ?? 0) > 0 || (syncRes.CancelledEventIds?.Count ?? 0) > 0))
                    {
                        await _orchestrator.ReconcileCancelledEventsFromQueueAsync(syncRes.RemovedQueueItemIds, syncRes.CancelledEventIds, stoppingToken);
                        _orchestrator.NotifyDomainChanged("schedules", null, syncRes.StatusMessage);
                    }
                    else if (syncRes.Success && _repository.LastCommittedRundownVersion > _lastPushedRundownVersion)
                    {
                        await _orchestrator.PublishRundownSnapshotAsync(stoppingToken);
                    }
                    await _maintenance.ExecutePeriodicMaintenanceIfDueAsync(stoppingToken);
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
