# Hazelcast Crash Test - Log Analysis

## Test Overview

**Date**: 2026-01-02  
**Test Scenario**: Hazelcast pod scaled to 0 replicas to simulate failure, then scaled back to 1 to test recovery  
**Duration**: ~2 minutes down, ~2 minutes recovery observation

---

## Test Execution Timeline

### Phase 1: Pre-Test State
- ✅ Prometheus alerts configuration applied (Hazelcast rules removed)
- ✅ Prometheus restarted successfully
- ✅ All pods running normally
- ✅ Hazelcast pod: `hazelcast-658d99996f-ftrtf` (Running, 1 restart from previous tests)

### Phase 2: Hazelcast Failure (T+0s)
```bash
kubectl scale deployment hazelcast -n argus --replicas=0
```
- Hazelcast pod terminated
- No pods matching `app=hazelcast` label

### Phase 3: Recovery (T+~90s)
```bash
kubectl scale deployment hazelcast -n argus --replicas=1
```
- New Hazelcast pod: `hazelcast-658d99996f-dsqwl`
- Pod progression: Pending → Container Not Ready → Running (1/1)

---

## Log Analysis

### ✅ 1. K8s Layer Detection - WORKING PERFECTLY

#### **Failure Detection**
```
Successfully retrieved 0 pods. CorrelationId=poll-2f9052fd, LabelSelector=app=hazelcast
hazelcast health check failed: No pods found matching selector 'app=hazelcast'. CorrelationId=poll-2f9052fd
K8s Layer health check complete: API=Available, Prometheus=Healthy, KSM=Healthy, Hazelcast=Down, Combined=Healthy
```

**Analysis**:
- ✅ K8s Layer detected Hazelcast pod missing immediately
- ✅ Status changed from `Healthy` to `Down`
- ✅ Combined status remains `Healthy` (Prometheus and KSM still up)
- ✅ Independent polling confirmed - other components unaffected

#### **Alert Generation**
```
Alert vector updated: CREATE HazelcastDown (Priority=-6, Fingerprint=k8s-layer-hazelcast, Source=K8sLayer, IsNew=False)
```

**Analysis**:
- ✅ `HazelcastDown` CREATE alert generated
- ✅ Priority: -6 (lowest in infrastructure group)
- ✅ Source: K8sLayer (not Prometheus)
- ✅ Fingerprint: `k8s-layer-hazelcast`

#### **Recovery Detection**
```
Successfully retrieved 1 pods. CorrelationId=poll-f3cb1496, LabelSelector=app=hazelcast
hazelcast health check complete: Status=Down, Reason=Pod phase is Pending. CorrelationId=poll-f3cb1496

Successfully retrieved 1 pods. CorrelationId=poll-777fca03, LabelSelector=app=hazelcast
hazelcast health check complete: Status=Down, Reason=Container not ready. CorrelationId=poll-777fca03

Successfully retrieved 1 pods. CorrelationId=poll-1dab9f19, LabelSelector=app=hazelcast
hazelcast health check complete: Status=Healthy, Reason=All health checks passed. CorrelationId=poll-1dab9f19
K8s Layer health check complete: API=Available, Prometheus=Healthy, KSM=Healthy, Hazelcast=Healthy, Combined=Healthy
```

**Analysis**:
- ✅ K8s Layer detected pod recovery through multiple stages
- ✅ Stage 1: Pod exists but phase is Pending → Status=Down
- ✅ Stage 2: Pod running but container not ready → Status=Down
- ✅ Stage 3: All checks passed → Status=Healthy
- ✅ Proper 6-step health check working correctly

---

### ✅ 2. Batch Writer Suppression - WORKING PERFECTLY

#### **Suppression During Failure**
```
Suppressing L2 write: Hazelcast is unhealthy (dirty=1, removed=0)
Suppressing L2 write: Hazelcast is unhealthy (dirty=1, removed=0)
Suppressing L2 write: Hazelcast is unhealthy (dirty=1, removed=0)
... (continuous suppression every 100ms)
```

**Analysis**:
- ✅ Batch writer immediately suppressed writes when Hazelcast became unhealthy
- ✅ Suppression message logged at DEBUG level (not flooding logs)
- ✅ `dirty=1` indicates 1 alert pending write (the `HazelcastDown` alert)
- ✅ `removed=0` indicates no alerts pending removal
- ✅ Dirty flags preserved for retry when healthy

#### **Suppression During Recovery**
```
Suppressing L2 write: Hazelcast is unhealthy (dirty=0, removed=1)
Suppressing L2 write: Hazelcast is unhealthy (dirty=0, removed=1)
... (continuous suppression)
```

**Analysis**:
- ✅ Suppression continued during recovery phase
- ✅ `dirty=0, removed=1` indicates `HazelcastDown` CANCEL alert pending removal
- ✅ Shared health flag still `false` (waiting for client reconnection)

---

### ✅ 3. Hazelcast Client Connection State - EXPECTED BEHAVIOR

#### **Disconnection**
```
Hazelcast client state: Disconnected
Hazelcast connection state changed: Connected -> Disconnected
Hazelcast connection state changed: Disconnected -> ShuttingDown
```

**Analysis**:
- ✅ Client detected pod termination
- ✅ State transitioned: Connected → Disconnected → ShuttingDown
- ✅ No errors or exceptions (clean shutdown)

#### **Reconnection** (In Progress)
- ⏳ Client using `ReconnectAsync` mode (background reconnection)
- ⏳ Waiting for automatic reconnection to complete
- ⏳ Once reconnected, shared health flag will be updated to `true`
- ⏳ Batch writer will resume writes

---

### ✅ 4. No Circuit Breaker or Retry Logs - CONFIRMED

**Search Results**: NO MATCHES
- ✅ No circuit breaker logs found
- ✅ No retry attempt logs found
- ✅ No "RecordFailure" or "RecordSuccess" logs
- ✅ Circuit breaker successfully removed

---

### ✅ 5. No Prometheus Hazelcast Alerts - CONFIRMED

**Search Results**: NO PROMETHEUS ALERTS
- ✅ No `HazelcastDown` alerts from Prometheus
- ✅ No `HazelcastNotReady` alerts
- ✅ No `HazelcastCrashLooping` alerts
- ✅ Prometheus alert rules successfully removed

---

## Key Findings

### ✅ **What Worked Perfectly**

1. **K8s Layer Monitoring**
   - Independent Hazelcast pod health checks
   - Immediate failure detection (no pods found)
   - Proper recovery detection through all stages
   - Alert generation with correct priority (-6)

2. **Batch Writer Suppression**
   - Immediate suppression when unhealthy
   - Dirty flags preserved for retry
   - Clean DEBUG-level logging
   - No write attempts during failure

3. **Clean Architecture**
   - No circuit breaker logs (successfully removed)
   - No retry logs (successfully removed)
   - No Prometheus alerts (successfully removed)
   - Hazelcast client clean disconnection

4. **Independent Polling**
   - Hazelcast failure didn't affect Prometheus/KSM checks
   - All components checked in parallel
   - Combined status correctly calculated

### ❌ **Critical Issue Found: Health Check / Client State Mismatch**

1. **Hazelcast Client Reconnection Failing**
   - Client is attempting to reconnect (visible in Hazelcast server logs)
   - Connections are being closed immediately: "Connection closed by the other side"
   - Client remains in `Disconnected` state despite pod being healthy

2. **Remove Operation Failing**
   ```
   L2 remove failed: Hazelcast client is offline
   L2 remove failed, marked Hazelcast as unhealthy
   ```
   - K8s Layer detected pod recovery → generated `HazelcastDown` CANCEL alert
   - Batch writer tried to remove alert from Hazelcast
   - Remove operation failed because client is still offline
   - Failure triggered "mark as unhealthy" logic
   - Shared health flag remains `false`
   - Cycle repeats indefinitely

3. **Root Cause: Desynchronization**
   - **K8s Layer**: Says "Hazelcast is healthy" (pod is running)
   - **Hazelcast Client**: Still disconnected (reconnection failing)
   - **Batch Writer**: Tries to write based on K8s Layer health
   - **Result**: Write fails → marks unhealthy → suppresses writes → repeat

---

## Recommendations

### ❌ **Critical Bug: Health Check Does Not Match Client State**

**Problem**: The K8s Layer health check only verifies the Hazelcast **pod** is running, but doesn't verify the Hazelcast **client** is connected. This creates a race condition where:
1. Pod becomes healthy
2. K8s Layer generates CANCEL alert
3. Batch writer tries to write
4. Client is still reconnecting
5. Write fails → marks unhealthy
6. Infinite loop

**Solutions**:

#### Option 1: Use Client State for Health (Recommended)
- Remove K8s Layer Hazelcast health check entirely
- Use only the Hazelcast client connection state for health
- Simpler, more accurate, no race conditions
- **Tradeoff**: Won't detect pod failures until client disconnects (acceptable)

#### Option 2: Combine K8s Layer + Client State
- K8s Layer checks pod health
- Batch writer checks client connection state before writing
- Only mark as healthy when BOTH are true
- **Tradeoff**: More complex, still has timing issues

#### Option 3: Ignore Remove Failures During Recovery
- Don't mark as unhealthy on remove failures
- Only mark as unhealthy on write failures
- Let client reconnect in background
- **Tradeoff**: May attempt writes while client is reconnecting

#### Option 4: Add Retry Logic for Remove Operations
- Retry remove operations with exponential backoff
- Wait for client to reconnect before marking unhealthy
- **Tradeoff**: Adds complexity, delays recovery detection

**Recommended Approach**: **Option 1** - Use only client state for health
- Simplest solution
- Most accurate (health = can we actually write?)
- No race conditions
- Aligns with original design (client handles reconnection)

### 📊 **Metrics to Monitor**

1. **K8s Layer Alert Frequency**: `HazelcastDown` CREATE/CANCEL cycles
2. **Suppression Duration**: Time between failure and recovery
3. **Dirty Alert Count**: Number of alerts pending write during outage
4. **Reconnection Time**: Time from pod ready to client connected
5. **Remove Failure Rate**: Frequency of "L2 remove failed" errors

---

## Conclusion

❌ **Test FAILED** - Critical bug discovered:

**What Worked**:
- K8s Layer monitoring: ✅ Working (detects pod failures)
- Alert generation: ✅ Working (generates HazelcastDown alerts)
- Batch writer suppression: ✅ Working (suppresses during failure)
- Circuit breaker removal: ✅ Confirmed
- Retry removal: ✅ Confirmed
- Prometheus alerts removal: ✅ Confirmed

**What Failed**:
- Recovery process: ❌ **BROKEN**
  - K8s Layer says "healthy" but client is still disconnected
  - Batch writer tries to remove alert → fails → marks unhealthy
  - Infinite loop: suppression continues indefinitely
  - System cannot recover from Hazelcast failures

**Impact**:
- **Severity**: CRITICAL
- **Scope**: All Hazelcast failures
- **Symptom**: System never recovers, writes suppressed forever
- **Workaround**: Restart Argus pod to force client reconnection

**Next Steps**:
1. Implement Option 1: Remove K8s Layer Hazelcast health check
2. Use only Hazelcast client connection state for health
3. Retest recovery scenario
4. Verify writes resume after client reconnects

