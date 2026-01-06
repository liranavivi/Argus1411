namespace Argus.Services.CentralTimer;

/// <summary>
/// Status of the central timer heartbeat.
/// </summary>
public enum HeartbeatStatus
{
    /// <summary>Heartbeat is fresh (within threshold)</summary>
    OK,
    
    /// <summary>Heartbeat is stale (exceeded threshold)</summary>
    Expired
}

/// <summary>
/// External Monitor Service - watches the Central Timer's heartbeat.
/// Runs on its own independent timer to detect if the Central Timer freezes.
/// Only the leader writes status files to the destination path.
/// </summary>
public interface IExternalMonitorService
{
    /// <summary>
    /// Current heartbeat status (OK or Expired).
    /// </summary>
    HeartbeatStatus Status { get; }

    /// <summary>
    /// Age of the heartbeat timestamp in seconds.
    /// </summary>
    double HeartbeatAgeSeconds { get; }

    /// <summary>
    /// Whether the expired file has already been sent (to avoid duplicates).
    /// </summary>
    bool ExpiredFileSent { get; }

    /// <summary>
    /// Count of status checks performed.
    /// </summary>
    long CheckCount { get; }
}

