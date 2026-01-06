using System.Collections.Concurrent;
using System.Diagnostics;
using Argus.Configuration;
using Argus.Services.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Argus.Services.CentralTimer;

/// <summary>
/// Central Timer Service - the system heartbeat.
/// Ticks every configured interval (default: 1 second), updating heartbeat timestamp
/// and executing registered callbacks.
/// </summary>
public class CentralTimerService : BackgroundService, ICentralTimerService
{
    private readonly ILogger<CentralTimerService> _logger;
    private readonly CentralTimerConfiguration _config;
    private readonly CoordinatorConfiguration _coordinatorConfig;
    private readonly IArgusMetrics _metrics;
    private readonly ConcurrentDictionary<string, CentralTimerCallback> _callbacks = new();

    private long _tickCount;
    private DateTime _heartbeatTimestamp;
    private volatile bool _isGracePeriodActive = true;
    private volatile bool _gracePeriodFired;

    public long TickCount => Interlocked.Read(ref _tickCount);
    public DateTime HeartbeatTimestamp => _heartbeatTimestamp;
    public bool IsGracePeriodActive => _isGracePeriodActive;
    public int TickIntervalSeconds => _config.TickIntervalSeconds;
    public int GracePeriodSeconds { get; }

    public CentralTimerService(
        ILogger<CentralTimerService> logger,
        IArgusMetrics metrics,
        IOptions<ArgusConfiguration> config)
    {
        _logger = logger;
        _metrics = metrics;
        _config = config.Value.CentralTimer;
        _coordinatorConfig = config.Value.Coordinator;

        // Calculate grace period: SnapshotInterval * Multiplier
        GracePeriodSeconds = (int)(_coordinatorConfig.SnapshotIntervalSeconds *
            _coordinatorConfig.StartupGracePeriodMultiplier);

        _heartbeatTimestamp = DateTime.UtcNow;

        _logger.LogInformation(
            "CentralTimerService initialized. TickInterval={TickInterval}s, GracePeriod={GracePeriod}s",
            _config.TickIntervalSeconds, GracePeriodSeconds);
    }

    public void RegisterCallback(CentralTimerCallback callback)
    {
        if (_callbacks.TryAdd(callback.Name, callback))
        {
            _logger.LogInformation(
                "Callback registered: {Name}, Interval={Interval} ticks, GracePeriodAware={GracePeriodAware}",
                callback.Name, callback.IntervalTicks, callback.IsGracePeriodAware);
        }
        else
        {
            _logger.LogWarning("Callback already registered: {Name}", callback.Name);
        }
    }

    public bool UnregisterCallback(string name)
    {
        if (_callbacks.TryRemove(name, out _))
        {
            _logger.LogInformation("Callback unregistered: {Name}", name);
            return true;
        }
        return false;
    }

    public IReadOnlyList<string> GetRegisteredCallbacks()
    {
        return _callbacks.Keys.ToList();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "CentralTimerService starting. TickInterval={TickInterval}s, GracePeriod={GracePeriod}s",
            _config.TickIntervalSeconds, GracePeriodSeconds);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_config.TickIntervalSeconds));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await OnTickAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in central timer tick");
            }
        }

        _logger.LogInformation("CentralTimerService stopped");
    }

    private async Task OnTickAsync(CancellationToken stoppingToken)
    {
        var tick = Interlocked.Increment(ref _tickCount);
        _heartbeatTimestamp = DateTime.UtcNow;

        // Update tick count metric
        _metrics.SetCentralTimerTickCount(tick);

        // Check grace period expiration (fire once)
        CheckGracePeriodExpiration(tick);

        // Execute callbacks in parallel (non-blocking)
        var tasks = new List<Task>();

        foreach (var kvp in _callbacks)
        {
            var callback = kvp.Value;

            // Check if this tick should execute the callback
            if (tick % callback.IntervalTicks != 0)
                continue;

            // Skip grace period aware callbacks during grace period
            if (callback.IsGracePeriodAware && _isGracePeriodActive)
            {
                _logger.LogTrace(
                    "Skipping callback {Name} during grace period (tick {Tick})",
                    callback.Name, tick);
                continue;
            }

            // Execute callback async (fire-and-forget pattern with error handling)
            tasks.Add(ExecuteCallbackAsync(callback, tick, stoppingToken));
        }

        // Wait for all callbacks to complete (but don't block next tick)
        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks);
        }
    }

    private async Task ExecuteCallbackAsync(CentralTimerCallback callback, long tick, CancellationToken stoppingToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await callback.Callback(tick, stoppingToken);
            stopwatch.Stop();
            _metrics.RecordCallbackDuration(callback.Name, stopwatch.Elapsed);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during shutdown
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _metrics.RecordCallbackDuration(callback.Name, stopwatch.Elapsed);
            _metrics.IncrementCallbackError(callback.Name);
            _logger.LogError(ex, "Callback {Name} failed at tick {Tick}", callback.Name, tick);
        }
    }

    private void CheckGracePeriodExpiration(long tick)
    {
        if (_gracePeriodFired) return;

        var gracePeriodTicks = GracePeriodSeconds / _config.TickIntervalSeconds;
        if (tick >= gracePeriodTicks)
        {
            _isGracePeriodActive = false;
            _gracePeriodFired = true;

            _logger.LogInformation(
                "Grace period expired at tick {Tick}. GracePeriodAware callbacks now active.",
                tick);
        }
    }
}

