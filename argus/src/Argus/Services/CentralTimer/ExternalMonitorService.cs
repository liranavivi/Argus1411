using System.Text.Json;
using Argus.Configuration;
using Argus.Services.LeaderElection;
using Argus.Services.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Argus.Services.CentralTimer;

/// <summary>
/// External Monitor Service - watches the Central Timer's heartbeat.
/// Runs on its own independent timer (default: 5 seconds).
/// Sends status files to destination path (leader only).
/// </summary>
public class ExternalMonitorService : BackgroundService, IExternalMonitorService
{
    private readonly ILogger<ExternalMonitorService> _logger;
    private readonly ICentralTimerService _centralTimer;
    private readonly ILeaderElectionService _leaderElection;
    private readonly IArgusMetrics _metrics;
    private readonly ExternalMonitorConfiguration _config;

    private HeartbeatStatus _status = HeartbeatStatus.OK;
    private double _heartbeatAgeSeconds;
    private bool _expiredFileSent;
    private long _checkCount;

    public HeartbeatStatus Status => _status;
    public double HeartbeatAgeSeconds => _heartbeatAgeSeconds;
    public bool ExpiredFileSent => _expiredFileSent;
    public long CheckCount => Interlocked.Read(ref _checkCount);

    public ExternalMonitorService(
        ILogger<ExternalMonitorService> logger,
        ICentralTimerService centralTimer,
        ILeaderElectionService leaderElection,
        IArgusMetrics metrics,
        IOptions<ArgusConfiguration> config)
    {
        _logger = logger;
        _centralTimer = centralTimer;
        _leaderElection = leaderElection;
        _metrics = metrics;
        _config = config.Value.CentralTimer.ExternalMonitor;

        _logger.LogInformation(
            "ExternalMonitorService initialized. CheckInterval={CheckInterval}s, " +
            "FreshnessThreshold={FreshnessThreshold}s, DestinationPath={DestinationPath}",
            _config.CheckIntervalSeconds, _config.FreshnessThresholdSeconds, _config.DestinationPath);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "ExternalMonitorService starting. CheckInterval={CheckInterval}s",
            _config.CheckIntervalSeconds);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_config.CheckIntervalSeconds));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await OnCheckAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in external monitor check");
            }
        }

        _logger.LogInformation("ExternalMonitorService stopped");
    }

    private async Task OnCheckAsync(CancellationToken stoppingToken)
    {
        var check = Interlocked.Increment(ref _checkCount);

        // Read heartbeat from central timer
        var heartbeatTimestamp = _centralTimer.HeartbeatTimestamp;
        var tickCount = _centralTimer.TickCount;
        var isGracePeriodActive = _centralTimer.IsGracePeriodActive;
        var checkTimestamp = DateTime.UtcNow;

        // Calculate age
        _heartbeatAgeSeconds = (checkTimestamp - heartbeatTimestamp).TotalSeconds;
        var isFresh = _heartbeatAgeSeconds <= _config.FreshnessThresholdSeconds;

        // Update metrics
        _metrics.SetExternalMonitorHeartbeatAge(_heartbeatAgeSeconds);
        _metrics.SetExternalMonitorStatus(isFresh);

        // Determine status and whether to send file
        bool shouldSendFile;
        string statusText;

        if (isFresh)
        {
            // HEALTHY: Send OK file every check
            _status = HeartbeatStatus.OK;
            shouldSendFile = true;
            statusText = "OK";
            _expiredFileSent = false; // Reset for next expiration
        }
        else if (!_expiredFileSent)
        {
            // JUST EXPIRED: Send EXPIRED file once
            _status = HeartbeatStatus.Expired;
            shouldSendFile = true;
            statusText = "EXPIRED";
            _expiredFileSent = true;

            _logger.LogWarning(
                "Central timer heartbeat EXPIRED. Age={Age:F1}s, Threshold={Threshold}s, TickCount={TickCount}",
                _heartbeatAgeSeconds, _config.FreshnessThresholdSeconds, tickCount);
        }
        else
        {
            // STILL EXPIRED: Don't send, wait silently
            shouldSendFile = false;
            statusText = "EXPIRED";
        }

        // Send file only if leader
        if (shouldSendFile && _leaderElection.IsLeader)
        {
            var correlationId = $"hb-{tickCount:D10}";
            await WriteStatusFileAsync(
                statusText, 
                heartbeatTimestamp, 
                checkTimestamp, 
                tickCount, 
                correlationId,
                isGracePeriodActive,
                stoppingToken);
        }

        _logger.LogDebug(
            "External monitor check #{Check}: Status={Status}, Age={Age:F1}s, IsLeader={IsLeader}, FileSent={FileSent}",
            check, statusText, _heartbeatAgeSeconds, _leaderElection.IsLeader, shouldSendFile && _leaderElection.IsLeader);
    }

    private async Task WriteStatusFileAsync(
        string status,
        DateTime heartbeatTimestamp,
        DateTime checkTimestamp,
        long tickCount,
        string correlationId,
        bool gracePeriodActive,
        CancellationToken stoppingToken)
    {
        var content = new
        {
            status,
            heartbeatTimestamp = heartbeatTimestamp.ToString("O"),
            checkTimestamp = checkTimestamp.ToString("O"),
            tickCount,
            correlationId,
            ageSeconds = Math.Round(_heartbeatAgeSeconds, 2),
            gracePeriodActive,
            podIdentity = _leaderElection.PodIdentity,
            reason = status == "EXPIRED" ? "Central timer heartbeat stale" : (string?)null
        };

        var json = JsonSerializer.Serialize(content, new JsonSerializerOptions { WriteIndented = true });

        try
        {
            // Ensure directory exists
            var directory = Path.GetDirectoryName(_config.DestinationPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // Atomic write: temp file + rename
            var tempPath = _config.DestinationPath + ".tmp";
            await File.WriteAllTextAsync(tempPath, json, stoppingToken);
            File.Move(tempPath, _config.DestinationPath, overwrite: true);

            _logger.LogDebug(
                "Status file written: {Path}, Status={Status}, CorrelationId={CorrelationId}",
                _config.DestinationPath, status, correlationId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, 
                "Failed to write status file to {Path}. Status={Status}, CorrelationId={CorrelationId}",
                _config.DestinationPath, status, correlationId);
        }
    }
}

