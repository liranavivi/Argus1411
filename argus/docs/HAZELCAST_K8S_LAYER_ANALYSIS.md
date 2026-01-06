# Hazelcast K8s Layer Integration Analysis

## Current Architecture

### **Hazelcast Role: L2 Cache for Crash Recovery**
- **Purpose**: Persist alerts vector to survive Argus restarts
- **Monitoring**: Prometheus alerts (consumer of KSM metrics)
- **Priority**: 50-59 (higher than app infrastructure 100-199)
- **Resilience**: Circuit breaker + retries + graceful degradation

### **Current Flow**
```
Alerts Vector (L1 Memory)
    ↓ (write-behind, 100ms batch)
AlertsVectorBatchWriter
    ↓ (with retries + circuit breaker)
Hazelcast (L2 Persistence)
    ↓ (on startup)
Crash Recovery Mode
```

### **Hazelcast Failure Handling**
1. **Circuit Breaker**: Opens after 5 failures, prevents log flooding
2. **Retries**: 3 attempts with exponential backoff (50ms base)
3. **Graceful Degradation**: Argus continues without L2 if Hazelcast down
4. **Prometheus Alerts**: External monitoring via KSM metrics (priority 50-59)

---

## Proposed Architecture

### **Move Hazelcast to K8s Layer**
- **Monitoring**: K8s Layer polls Hazelcast pod health + connection test
- **Priority**: -6 (lowest in infrastructure group: -10, -9, -8, -7, -6)
- **Alert Source**: Argus generates alerts (not Prometheus)
- **Remove**: Circuit breaker, retries (rely on K8s Layer status)

### **Proposed Flow**
```
K8s Layer Polling (60s)
    ↓
Check: K8s API (-10), Prometheus (-9), KSM (-8), Hazelcast (-6)
    ↓
Generate Alerts → Alerts Vector
    ↓
Conditional L2 Write (only if Hazelcast healthy)
```

---

## Philosophy Analysis

### **Argus Design Principles**

#### **1. Separation of Concerns**
- **K8s Layer**: Infrastructure health monitoring (pods, API availability)
- **Alerts Vector**: Alert state management (L1 memory + L2 persistence)
- **Coordinator**: Orchestration (polling, snapshots, grace periods)

#### **2. Crash Recovery First**
- **Critical Feature**: Survive Argus restarts without losing alert state
- **L2 Persistence**: Essential for crash recovery mode
- **Startup Behavior**: Load from L2 → determine fresh start vs crash recovery

#### **3. Graceful Degradation**
- **Hazelcast Down**: Argus continues operating (L1 only)
- **K8s API Down**: Treat pod checks as "healthy" (avoid false positives)
- **Prometheus Down**: Critical alert, but Argus keeps running

#### **4. Resilience Patterns**
- **Circuit Breaker**: Prevent cascading failures, reduce log noise
- **Retries**: Handle transient failures (network blips)
- **Write-Behind**: Batch L2 writes (100ms window) for performance

---

## Comparison: Current vs Proposed

| Aspect | Current (Prometheus Consumer) | Proposed (K8s Layer) |
|--------|-------------------------------|----------------------|
| **Monitoring Source** | Prometheus (KSM metrics) | Argus K8s Layer |
| **Alert Generation** | Prometheus → Argus consumes | Argus generates directly |
| **Priority** | 50-59 (Prometheus range) | -6 (K8s Layer range) |
| **Resilience** | Circuit breaker + retries | K8s Layer status check |
| **L2 Write Logic** | Always attempt (with CB) | Conditional on health |
| **Failure Detection** | External (Prometheus) | Internal (Argus polling) |

---

## Deep Dive: Concerns & Trade-offs

### **✅ PROS of Moving to K8s Layer**

#### **1. Architectural Consistency**
- **Unified Infrastructure Monitoring**: All infrastructure pods (Prometheus, KSM, Hazelcast) in one place
- **Single Source of Truth**: K8s Layer owns all pod health checks
- **Cleaner Separation**: Prometheus monitors app metrics, not its own infrastructure

#### **2. Faster Failure Detection**
- **Current**: Prometheus scrape (15s) + evaluation (15s) + Argus poll (60s) = **~90s delay**
- **Proposed**: K8s Layer poll (60s) + direct check = **~60s delay**
- **Crash Recovery**: Immediate check on startup (no waiting for Prometheus)

#### **3. Simplified Alert Flow**
- **Current**: Prometheus generates → Argus consumes → Alerts Vector
- **Proposed**: K8s Layer checks → Argus generates → Alerts Vector
- **Benefit**: One less hop, consistent with other K8s Layer alerts

#### **4. Conditional L2 Writes**
- **Smart Behavior**: Don't attempt L2 writes when Hazelcast is known to be down
- **Reduced Noise**: No circuit breaker logs when we already know it's down
- **Efficiency**: Skip futile retry attempts

---

### **❌ CONS of Moving to K8s Layer**

#### **1. Loss of Resilience Mechanisms**

**Circuit Breaker Removal**
- **Current**: Prevents log flooding during prolonged Hazelcast outages
- **Proposed**: K8s Layer status is binary (healthy/down), no circuit breaker
- **Risk**: If K8s Layer says "healthy" but connection fails, we lose retry suppression

**Retry Logic Removal**
- **Current**: 3 retries with backoff handle transient failures (network blips, brief disconnects)
- **Proposed**: Single connection test per poll cycle
- **Risk**: Transient failures might be reported as "down" when Hazelcast is actually fine

**Example Scenario**:
```
T=0s:  K8s Layer poll → Hazelcast healthy → L2 write attempted
T=0.5s: Network blip (100ms) → L2 write fails
T=1s:  Without retries, write fails permanently
       With retries, 2nd attempt succeeds
```

#### **2. Crash Recovery Complexity**

**Current Behavior**:
- Argus starts → Attempts L2 load → Hazelcast down → Fresh start mode
- Circuit breaker prevents log spam during startup if Hazelcast is down

**Proposed Behavior**:
- Argus starts → K8s Layer poll → Hazelcast status unknown (first poll)
- Should we attempt L2 load before first poll completes?
- **Chicken-and-egg problem**: Need L2 data to determine crash recovery mode, but don't know if Hazelcast is healthy yet

#### **3. Write-Behind Pattern Mismatch**

**Current**:
- Batch writer runs every 100ms
- Circuit breaker provides fast-fail when Hazelcast is down
- Retries handle transient issues within the batch window

**Proposed**:
- K8s Layer polls every 60s
- Hazelcast could go down between polls (up to 60s stale status)
- Batch writer would attempt writes for 60s before K8s Layer detects failure

**Example**:
```
T=0s:   K8s Layer poll → Hazelcast healthy
T=5s:   Hazelcast crashes
T=5-65s: Batch writer attempts writes every 100ms (600 failed attempts!)
T=65s:  K8s Layer poll → Hazelcast down detected
```

#### **4. False Negatives from Pod Health vs Connection Health**

**Pod Healthy ≠ Connection Healthy**
- Pod running + container ready ≠ Hazelcast cluster accepting connections
- Network policies, service mesh issues, authentication failures
- K8s Layer checks pod status, not actual connection viability

**Current Approach**: Connection test on every write attempt (real-time)
**Proposed Approach**: Connection test every 60s (stale data)

---

## Recommendation: Hybrid Approach

### **Keep Current Architecture with Enhancements**

#### **Why Keep Prometheus Monitoring?**
1. **Resilience Mechanisms Work**: Circuit breaker + retries are battle-tested
2. **Real-Time Connection Testing**: Every write attempt validates connection
3. **No Crash Recovery Complexity**: L2 load happens independently of K8s Layer
4. **Handles Transient Failures**: Retries smooth over network blips

#### **Enhancements to Consider**

**1. Add Hazelcast Connection Health to K8s Layer (Informational)**
- K8s Layer polls Hazelcast pod health + connection test
- Generates alert with priority -6 (lowest in group)
- **Does NOT control L2 writes** (circuit breaker still does)
- Provides visibility in NOC snapshots alongside other infrastructure

**2. Expose Circuit Breaker State as Metric**
- Add Prometheus metric: `argus_l2_circuit_breaker_state{state="open|closed|half_open"}`
- Allows external monitoring of L2 health
- Can create Prometheus alert if circuit is open for too long

**3. Improve Circuit Breaker Logging**
- Add structured logging with correlation IDs
- Emit metric on circuit state transitions
- Better observability without changing architecture

---

## Alternative: Conditional Writes Based on K8s Layer

### **Middle Ground Approach**

**Keep**: Circuit breaker, retries, Prometheus alerts
**Add**: K8s Layer Hazelcast monitoring
**Change**: Use K8s Layer status as **hint** for L2 writes

#### **Implementation**
```csharp
// In AlertsVectorBatchWriter.SyncToL2Async()
private async Task SyncToL2Async()
{
    var (dirtyAlerts, removedFingerprints) = _alertsVector.GetPendingChanges();

    if (dirtyAlerts.Count == 0 && removedFingerprints.Count == 0)
        return;

    // Check K8s Layer Hazelcast status (if available)
    var hazelcastAlert = _alertsVector.GetAlert("k8s-layer-hazelcast");
    if (hazelcastAlert?.Status == AlertStatus.CREATE)
    {
        // K8s Layer says Hazelcast is down - skip write attempt
        // Circuit breaker will eventually open anyway, this just speeds it up
        _logger.LogDebug("Skipping L2 write: K8s Layer reports Hazelcast down");
        return;
    }

    // Proceed with normal write (circuit breaker + retries still active)
    if (dirtyAlerts.Count > 0)
    {
        var saveSuccess = await _persistence.SaveBatchAsync(dirtyAlerts);
        // ... rest of logic
    }
}
```

#### **Benefits**
- **Fast-fail**: Skip writes immediately when K8s Layer detects Hazelcast down
- **Resilience Preserved**: Circuit breaker + retries still handle edge cases
- **No Breaking Changes**: Existing crash recovery logic unchanged
- **Best of Both Worlds**: K8s Layer visibility + write-time resilience

#### **Trade-offs**
- **Complexity**: Two sources of truth (K8s Layer + circuit breaker)
- **Stale Data**: K8s Layer status could be up to 60s old
- **Potential Skip**: Might skip writes when Hazelcast is actually healthy (if K8s Layer is stale)

---

## Final Recommendation

### **Option A: Keep Current Architecture (RECOMMENDED)**
**Best for**: Stability, proven resilience, crash recovery reliability

**Rationale**:
1. **Crash recovery is critical** - don't risk breaking it
2. **Circuit breaker + retries are proven** - handle real-world failures well
3. **Prometheus monitoring works** - external validation is valuable
4. **No urgent problem to solve** - current architecture is working

**Action**: Add observability (metrics, better logging) but keep architecture

---

### **Option B: Hybrid Approach**
**Best for**: Improved visibility, faster failure detection

**Rationale**:
1. **K8s Layer monitoring adds value** - consistent with other infrastructure
2. **Conditional writes reduce noise** - skip futile attempts when down is known
3. **Preserve resilience** - keep circuit breaker + retries as safety net
4. **Incremental change** - lower risk than full rewrite

**Action**: Add Hazelcast to K8s Layer, use status as hint for writes

---

### **Option C: Full K8s Layer Migration (NOT RECOMMENDED)**
**Best for**: Architectural purity, consistency

**Rationale**:
1. **High risk** - crash recovery is too critical to refactor
2. **Loss of resilience** - circuit breaker + retries are valuable
3. **Write-behind mismatch** - 100ms batch vs 60s poll creates gaps
4. **No clear benefit** - doesn't solve a real problem

**Action**: Do not pursue without strong justification

---

## Decision Framework

### **Ask These Questions**

1. **Is crash recovery working reliably today?**
   - YES → Don't change it (Option A)
   - NO → Investigate root cause before architectural changes

2. **Do we have visibility problems with Hazelcast health?**
   - YES → Add K8s Layer monitoring (Option B)
   - NO → Keep current approach (Option A)

3. **Are circuit breaker logs causing operational issues?**
   - YES → Improve logging, add metrics (Option A enhancement)
   - NO → No action needed

4. **Do we need faster Hazelcast failure detection?**
   - YES → Consider Option B (K8s Layer as hint)
   - NO → Keep current approach (Option A)

5. **Is architectural consistency more important than resilience?**
   - YES → Consider Option C (but understand risks)
   - NO → Choose Option A or B

---

## Conclusion

**The current architecture is well-designed for its purpose.** Hazelcast is fundamentally different from Prometheus/KSM:

- **Prometheus/KSM**: Monitoring targets (Argus observes them)
- **Hazelcast**: Persistence layer (Argus depends on it for crash recovery)

**The circuit breaker + retry pattern is appropriate** because:
- L2 writes happen frequently (every 100ms batch)
- Transient failures are common (network, brief disconnects)
- Crash recovery cannot tolerate data loss

**If you want K8s Layer monitoring**, use **Option B (Hybrid)**:
- Add Hazelcast pod health check to K8s Layer (priority -6)
- Use status as hint to skip writes when known down
- Keep circuit breaker + retries as safety net
- Best of both worlds: visibility + resilience

**Do not pursue Option C (Full Migration)** unless crash recovery requirements change fundamentally.

