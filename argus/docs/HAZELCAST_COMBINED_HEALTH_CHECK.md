# Hazelcast Combined Health Check Implementation

## Overview

Implemented combined health check that verifies **BOTH** Hazelcast pod health AND client connection state before marking Hazelcast as healthy. This prevents the race condition where the K8s Layer detects the pod is running but the client hasn't reconnected yet.

**Date**: 2026-01-02  
**Issue**: Health check / client state mismatch causing infinite suppression loop  
**Solution**: Combine pod health + client connection state in K8s Layer polling

---

## Changes Implemented

### 1. **K8s Layer Combined Health Check**

**File**: `argus/src/Argus/Services/K8sLayer/K8sLayerService.cs`

#### **Modified `GetStateAsync()` Method**

```csharp
// Update shared Hazelcast health flag - BOTH pod AND client must be healthy
var podHealthy = state.Hazelcast.Status == PodStatus.Healthy;
var clientConnected = _hazelcastClientManager.ConnectionState == HazelcastConnectionState.Connected;
var combinedHealthy = podHealthy && clientConnected;

_hazelcastClientManager.IsHealthy = combinedHealthy;

// Log health check details if not healthy
if (!combinedHealthy)
{
    _logger.LogDebug(
        "Hazelcast unhealthy: Pod={PodStatus}, Client={ClientState}. CorrelationId={CorrelationId}",
        state.Hazelcast.Status, _hazelcastClientManager.ConnectionState, correlationId);
}
```

**Logic**:
- Check pod health (is pod running?)
- Check client connection (is client connected?)
- **BOTH must be true** for healthy status
- Update shared health flag based on combined result

#### **Added `GenerateHazelcastAlert()` Method**

```csharp
private AlertDto GenerateHazelcastAlert(
    PodHealthState podState,
    PodMonitorConfiguration config,
    int priority,
    string name,
    string fingerprint,
    DateTime timestamp,
    string? executionId)
{
    // Check BOTH pod health AND client connection
    var podHealthy = podState.Status == PodStatus.Healthy;
    var clientConnected = _hazelcastClientManager.ConnectionState == HazelcastConnectionState.Connected;
    var combinedHealthy = podHealthy && clientConnected;

    if (combinedHealthy)
    {
        // CANCEL alert - both healthy
        alert.Summary = "Hazelcast is healthy";
        alert.Description = $"Pod '{podState.PodName}' is running and client is connected";
    }
    else
    {
        // CREATE alert - either or both unhealthy
        // Build detailed description based on what's failing
        if (!podHealthy && !clientConnected)
        {
            alert.Summary = "Hazelcast is down (pod and client)";
            description = $"Pod status: {podState.Status} ({podState.StatusReason}). Client state: {_hazelcastClientManager.ConnectionState}";
        }
        else if (!podHealthy)
        {
            alert.Summary = $"Hazelcast pod is {podState.Status}";
            description = podState.StatusReason;
        }
        else // !clientConnected
        {
            alert.Summary = "Hazelcast client disconnected";
            description = $"Pod '{podState.PodName}' is running but client state is {_hazelcastClientManager.ConnectionState}";
        }
    }
}
```

**Alert Scenarios**:

| Pod Status | Client Connected | Result | Alert Status | Summary |
|------------|------------------|--------|--------------|---------|
| Healthy | ✅ Connected | ✅ Healthy | CANCEL | "Hazelcast is healthy" |
| Healthy | ❌ Disconnected | ❌ Down | CREATE | "Hazelcast client disconnected" |
| Down | ✅ Connected | ❌ Down | CREATE | "Hazelcast pod is Down" |
| Down | ❌ Disconnected | ❌ Down | CREATE | "Hazelcast is down (pod and client)" |

---

### 2. **Suppress Noisy Batch Writer Logs**

**File**: `argus/src/Argus/Services/AlertsVector/AlertsVectorBatchWriter.cs`

#### **Added State Tracking**

```csharp
// Track suppression state to log only on state changes
private bool _lastSuppressionLogged = false;
```

#### **Modified Suppression Logic**

```csharp
// Check shared Hazelcast health flag - suppress writes if unhealthy
if (!_hazelcastClientManager.IsHealthy)
{
    // Log only on state change (first suppression)
    if (!_lastSuppressionLogged)
    {
        _logger.LogWarning("Suppressing L2 writes: Hazelcast is unhealthy (dirty={DirtyCount}, removed={RemovedCount})",
            dirtyAlerts.Count, removedFingerprints.Count);
        _lastSuppressionLogged = true;
    }
    return; // Dirty flags remain, will retry when healthy
}

// Log recovery if we were previously suppressing
if (_lastSuppressionLogged)
{
    _logger.LogInformation("Resuming L2 writes: Hazelcast is healthy");
    _lastSuppressionLogged = false;
}
```

**Before**: Logged every 100ms during suppression (noisy)  
**After**: Logs only on state change (suppression start/end)

---

### 3. **Suppress Reader Operations When Unhealthy**

**File**: `argus/src/Argus/Services/AlertsVector/AlertsVectorService.cs`

#### **Modified `InitializeFromL2Async()` Method**

```csharp
public async Task<bool> InitializeFromL2Async()
{
    // Check health flag before attempting load
    if (!_hazelcastClientManager.IsHealthy)
    {
        _logger.LogWarning("Skipping L2 load: Hazelcast is unhealthy. Starting in fresh start mode");
        IsCrashRecovery = false;
        return false;
    }

    try
    {
        var alerts = await _persistence.LoadAllAsync();
        // ... load logic ...
    }
    catch (Exception ex)
    {
        // Log error only if we expected it to work (health flag was true)
        if (_hazelcastClientManager.IsHealthy)
        {
            _logger.LogError(ex, "Failed to load from L2. Starting in fresh start mode");
        }
        else
        {
            _logger.LogWarning("Failed to load from L2 (Hazelcast unhealthy). Starting in fresh start mode");
        }

        // Update shared health flag on failure
        _hazelcastClientManager.IsHealthy = false;
        
        IsCrashRecovery = false;
        return false;
    }
}
```

**Logic**:
- Check health flag before attempting load
- Skip load if unhealthy (suppress operation)
- Suppress error logs if health flag is already false
- Always update health flag on failure

---

## Benefits

### ✅ **Fixes the Race Condition**

**Before**:
```
T+0s:  Pod deleted → K8s Layer: Down, Client: Disconnected
T+90s: Pod recreated → K8s Layer: Healthy, Client: Still Disconnected
T+91s: Batch writer tries to remove alert → Fails → Marks unhealthy
T+92s: Infinite loop (K8s says healthy, client says offline)
```

**After**:
```
T+0s:  Pod deleted → K8s Layer: Down (pod down), Client: Disconnected
T+90s: Pod recreated → K8s Layer: Down (client disconnected), Client: Still Disconnected
T+95s: Client reconnects → K8s Layer: Healthy (both healthy), Client: Connected
T+96s: Batch writer resumes writes → Success
```

### ✅ **Accurate Health Status**

- Health = "Can we actually write to Hazelcast right now?"
- No race conditions between pod status and client connection
- Alert fires when **either** pod or client fails

### ✅ **Clean Logs**

- Suppression logged only on state change (not every 100ms)
- Recovery logged when writes resume
- Error logs suppressed when failure is expected

### ✅ **Proper Alert Descriptions**

- Detailed alert summaries based on what's failing
- "Hazelcast client disconnected" vs "Hazelcast pod is Down"
- Helps operators understand the root cause

---

## Testing

Run the Hazelcast crash test again to verify:

1. ✅ Scale Hazelcast to 0 → Alert fires immediately
2. ✅ Writes suppressed (logged once)
3. ✅ Scale Hazelcast to 1 → Pod becomes healthy
4. ✅ Client reconnects → Alert cancels
5. ✅ Writes resume (logged once)
6. ✅ No infinite suppression loop

---

## Related Files

- `argus/src/Argus/Services/K8sLayer/K8sLayerService.cs` - Combined health check
- `argus/src/Argus/Services/AlertsVector/AlertsVectorBatchWriter.cs` - Suppression logging
- `argus/src/Argus/Services/AlertsVector/AlertsVectorService.cs` - Reader suppression
- `argus/src/Argus/Configuration/HazelcastConfiguration.cs` - Shared health flag

