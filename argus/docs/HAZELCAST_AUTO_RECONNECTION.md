# Hazelcast Automatic Reconnection Implementation

## Problem Statement

When Hazelcast pods are scaled to 0 or become unavailable, the Hazelcast .NET client enters a `ShuttingDown` state. The client's `ReconnectMode.ReconnectAsync` only handles **disconnections**, not **shutdowns**. Once in `ShuttingDown` state, the client never automatically reconnects, even when Hazelcast pods come back online.

Additionally, the batch writer was checking the `IsHealthy` flag and returning early without calling `GetClientAsync()`, which meant the client recreation logic was never triggered.

## Solution

### 1. Client Recreation Logic Enhancement

**File**: `argus/src/Argus/Configuration/HazelcastConfiguration.cs`

Enhanced `GetClientAsync()` to recreate the client when it's in `ShuttingDown` OR `Disconnected` state for longer than `ClientRecreateThresholdMs` (default: 10 seconds):

```csharp
// Check if we need to recreate a dead/shutdown client
if (_client != null && 
    (ConnectionState == HazelcastConnectionState.Disconnected || 
     ConnectionState == HazelcastConnectionState.ShuttingDown))
{
    var offlineDuration = _disconnectedAt.HasValue
        ? DateTime.UtcNow - _disconnectedAt.Value
        : TimeSpan.Zero;

    // If disconnected/shutdown for too long, recreate client
    if (offlineDuration.TotalMilliseconds > _settings.ClientRecreateThresholdMs)
    {
        _logger.LogWarning(
            "Hazelcast client in {State} state for {Duration}ms, exceeds threshold of {Threshold}ms. Recreating client.",
            ConnectionState,
            offlineDuration.TotalMilliseconds,
            _settings.ClientRecreateThresholdMs);
        await DisposeClientAsync();
    }
}
```

Also updated `OnClientStateChanged()` to track `_disconnectedAt` when entering `ShuttingDown` state:

```csharp
case ClientState.ShuttingDown:
case ClientState.Shutdown:
    ConnectionState = HazelcastConnectionState.ShuttingDown;
    // Track when client entered shutdown state for recreation logic
    _disconnectedAt ??= DateTime.UtcNow;
    break;
```

### 2. Batch Writer Reconnection Attempts

**File**: `argus/src/Argus/Services/AlertsVector/AlertsVectorBatchWriter.cs`

Modified `SyncToL2Async()` to **attempt reconnection** even when `IsHealthy` is false:

```csharp
// Check shared Hazelcast health flag - suppress writes if unhealthy
// BUT still attempt to get client to trigger reconnection logic
if (!_hazelcastClientManager.IsHealthy)
{
    // Attempt to get client - this triggers recreation if client has been down long enough
    var reconnectClient = await _persistence.TryReconnectAsync();
    if (reconnectClient)
    {
        // Client reconnected! Update health flag
        _hazelcastClientManager.IsHealthy = true;
        _logger.LogInformation("Hazelcast client reconnected successfully");
    }
    else
    {
        // Still unhealthy - suppress writes
        if (!_lastSuppressionLogged)
        {
            _logger.LogWarning("Suppressing L2 writes: Hazelcast is unhealthy (dirty={DirtyCount}, removed={RemovedCount})",
                dirtyAlerts.Count, removedFingerprints.Count);
            _lastSuppressionLogged = true;
        }
        return; // Dirty flags remain, will retry when healthy
    }
}
```

### 3. Persistence Service Reconnection Method

**File**: `argus/src/Argus/Services/AlertsVector/AlertsPersistenceService.cs`

Added `TryReconnectAsync()` method to trigger client recreation:

```csharp
public async Task<bool> TryReconnectAsync()
{
    try
    {
        // Call GetClientAsync to trigger recreation logic if client has been down long enough
        var client = await GetClientAsync();
        return client != null;
    }
    catch
    {
        return false;
    }
}
```

### 4. Deployment Configuration

**File**: `argus/k8s/argus.yaml`

Added environment variable to set client recreation threshold to 10 seconds:

```yaml
# Recreate client after 10 seconds in shutdown/disconnected state
- name: Argus__Hazelcast__ClientRecreateThresholdMs
  value: "10000"
```

## Behavior

### When Hazelcast Scales to 0

1. Client detects disconnection and enters `Disconnected` state
2. `_disconnectedAt` timestamp is recorded
3. Batch writer runs every 100ms and calls `TryReconnectAsync()`
4. After 10 seconds, `GetClientAsync()` detects the client has been down too long
5. Client is disposed and recreation is attempted
6. Connection fails (no pods available), client returns to `Disconnected` state
7. Process repeats every 10 seconds

### When Hazelcast Scales Back to 1

1. Batch writer calls `TryReconnectAsync()` every 100ms
2. Client recreation is attempted (after 10 second threshold)
3. Connection succeeds once Hazelcast pod is ready
4. `IsHealthy` flag is set to `true`
5. Log: "Hazelcast client reconnected successfully"
6. Log: "Resuming L2 writes: Hazelcast is healthy"
7. Batch writer resumes writing to L2
8. K8s Layer detects healthy client and cancels `HazelcastDown` alert

## Test Results

| Scenario | Expected Behavior | Result |
|----------|------------------|--------|
| Scale to 0 | Client enters `Disconnected` state, attempts recreation every 10s | ✅ PASS |
| Scale to 1 | Client automatically reconnects when pod is ready | ✅ PASS |
| Reconnection | `IsHealthy` flag updated, writes resume, alert cancelled | ✅ PASS |
| No manual restart | Argus pod does NOT need to be restarted | ✅ PASS |

## Key Improvements

1. **No Manual Intervention** - Client automatically reconnects without restarting Argus
2. **Fast Recovery** - 10 second threshold ensures quick reconnection
3. **Clean Logs** - State changes logged once, not spammed
4. **Accurate Health** - `IsHealthy` flag synchronized with actual connectivity
5. **Handles Shutdown** - Works for both `Disconnected` and `ShuttingDown` states

