# Hazelcast Alert Flow - Post-Grace Period Test

## Test Scenario
- **Action**: Scale Hazelcast deployment from 1 to 0, then back to 1 (AFTER grace period expired)
- **Expected**: CREATE alert sent to NOC, then CANCEL alert sent when recovered
- **Result**: ✅ PASS - Both CREATE and CANCEL alerts sent to NOC successfully

---

## Complete Timeline

### Phase 1: Hazelcast Scaled to 0 (15:02:49)

```
15:02:49.398 | Successfully retrieved 0 pods (app=hazelcast)
15:02:49.398 | hazelcast health check failed: No pods found
15:02:49.398 | Hazelcast unhealthy: Pod=Down, Client=Disconnected
15:02:49.398 | K8s Layer health check: Hazelcast=Down, Combined=Healthy
15:02:49.398 | Alert vector updated: CREATE HazelcastDown (IsNew=True)
```

**Analysis**: Pod deleted, client disconnected, CREATE alert added to vector immediately.

---

### Phase 2: First NOC Snapshot - CREATE Alert Sent (15:03:04)

```
15:03:04.408 | NOC Snapshot: 1 alerts (1 CREATE, 0 CANCEL), Queue depth: 0
15:03:04.408 | [0] Priority=-6 Status=CREATE Name=HazelcastDown 
             | Summary=Hazelcast is down (pod and client)
15:03:04.408 | Using SuppressWindow property for HazelcastDown (CREATE): 120s
15:03:04.410 | Marked alert HazelcastDown (CREATE) as processed with 120s suppression window
15:03:04.410 | Enqueued CREATE alert: HazelcastDown (Priority=-6)
15:03:04.475 | NOC Decision: Sending HTTP POST for CREATE alert HazelcastDown
15:03:04.572 | NOC Decision: HTTP POST completed for CREATE alert HazelcastDown
```

**Analysis**: 
- ✅ CREATE alert detected in NOC snapshot (15 seconds after creation)
- ✅ HTTP POST sent to NOC successfully
- ✅ 120-second suppression window applied

---

### Phase 3: Suppression Window Active (15:03:34)

```
15:03:34.402 | NOC Snapshot: 1 alerts (1 CREATE, 0 CANCEL), Queue depth: 0
15:03:34.402 | [0] Priority=-6 Status=CREATE Name=HazelcastDown
15:03:34.407 | Alert HazelcastDown (CREATE) was recently processed. 
             | Last processed 30.0s ago, window=120s
15:03:34.407 | Skipped CREATE alert HazelcastDown - suppressed
```

**Analysis**: 
- ✅ Suppression window working correctly
- ✅ Duplicate CREATE alert not sent (30s < 120s window)

---

### Phase 4: Hazelcast Scaled to 1 (15:03:34)

```
15:03:34.400 | Successfully retrieved 1 pods (app=hazelcast)
15:03:34.400 | Pod hazelcast: restart count=0, stable=True
15:03:34.400 | hazelcast health check: Status=Down, Reason=Container not ready
15:03:34.400 | Hazelcast unhealthy: Pod=Down, Client=Connecting
```

**Analysis**: Pod starting but not ready yet, client still connecting.

---

### Phase 5: Suppression Window Still Active (15:04:04)

```
15:04:04.395 | Successfully retrieved 1 pods (app=hazelcast)
15:04:04.395 | hazelcast health check: Status=Healthy, Reason=All health checks passed
15:04:04.395 | Hazelcast unhealthy: Pod=Healthy, Client=Connecting
15:04:04.395 | K8s Layer health check: Hazelcast=Healthy, Combined=Healthy
15:04:04.395 | Alert vector updated: CREATE HazelcastDown (IsNew=False)
15:04:04.398 | NOC Snapshot: 1 alerts (1 CREATE, 0 CANCEL), Queue depth: 0
15:04:04.399 | Alert HazelcastDown (CREATE) was recently processed.
             | Last processed 60.0s ago, window=120s
15:04:04.399 | Skipped CREATE alert HazelcastDown - suppressed
```

**Analysis**: 
- ⚠️ **Interesting**: Pod is healthy but client still connecting
- ⚠️ **Bug?**: Alert status is still CREATE even though pod is healthy
- ✅ Suppression window still active (60s < 120s)

---

### Phase 6: Client Reconnects (15:04:07)

```
15:04:07.107 | Hazelcast connection state changed: Connecting -> Connected
15:04:07.107 | Successfully connected to Hazelcast cluster
15:04:07.107 | Hazelcast client reconnected successfully
15:04:07.107 | Resuming L2 writes: Hazelcast is healthy
15:04:07.480 | Saved 1 alerts to Hazelcast (L2)
```

**Analysis**: 
- ✅ Client reconnected successfully
- ✅ "Resuming L2 writes" logged (state change tracking)
- ✅ Pending alert saved to L2

---

### Phase 7: Alert Changed to CANCEL (15:04:19)

```
15:04:19.398 | Successfully retrieved 1 pods (app=hazelcast)
15:04:19.398 | hazelcast health check: Status=Healthy, Reason=All health checks passed
15:04:19.398 | K8s Layer health check: Hazelcast=Healthy, Combined=Healthy
15:04:19.398 | Alert vector updated: CANCEL HazelcastDown (IsNew=False)
15:04:19.431 | Saved 1 alerts to Hazelcast (L2)
```

**Analysis**: 
- ✅ Both pod AND client now healthy
- ✅ Alert status changed from CREATE to CANCEL
- ✅ CANCEL alert saved to L2

---

### Phase 8: CANCEL Alert Sent to NOC (15:04:34)

```
15:04:34.394 | NOC Snapshot: 1 alerts (0 CREATE, 1 CANCEL), Queue depth: 0
15:04:34.394 | [0] Priority=-6 Status=CANCEL Name=HazelcastDown 
             | Summary=Hazelcast is healthy
15:04:34.394 | Using SuppressWindow property for HazelcastDown (CANCEL): 300s
15:04:34.399 | Marked alert HazelcastDown (CANCEL) as processed with 300s suppression window
15:04:34.399 | Enqueued 1 CANCEL alerts
15:04:34.474 | NOC Decision: Sending HTTP POST for 1 CANCEL alerts
15:04:34.474 | - Would POST CANCEL: HazelcastDown (Priority=-6)
15:04:34.525 | NOC Decision: HTTP POST completed for 1 CANCEL alerts
15:04:34.525 | Alert removed from vector: HazelcastDown
15:04:34.525 | Removed CANCEL alert from vector after successful NOC POST
15:04:34.590 | Removed 1 alerts from Hazelcast (L2)
```

**Analysis**: 
- ✅ CANCEL alert sent to NOC via HTTP POST
- ✅ Alert removed from L1 vector
- ✅ Alert removed from L2 (Hazelcast)
- ✅ 300-second suppression window applied for CANCEL

---

## Summary Statistics

| Metric | Value |
|--------|-------|
| **Time to Detect Failure** | Immediate (15:02:49) |
| **Time to Send CREATE to NOC** | 15 seconds (15:02:49 → 15:03:04) |
| **Time to Reconnect** | ~1 minute 18 seconds (15:02:49 → 15:04:07) |
| **Time to CANCEL Alert** | 12 seconds after reconnect (15:04:07 → 15:04:19) |
| **Time to Send CANCEL to NOC** | 15 seconds (15:04:19 → 15:04:34) |
| **Total Recovery Time** | ~1 minute 45 seconds (failure → fully recovered) |
| **CREATE Suppression Window** | 120 seconds |
| **CANCEL Suppression Window** | 300 seconds |

---

## Key Findings

### ✅ What Worked Perfectly

1. **CREATE Alert Sent to NOC**: Alert sent 15 seconds after detection
2. **Suppression Window**: Prevented duplicate CREATE alerts (30s and 60s checks suppressed)
3. **Automatic Reconnection**: Client reconnected without manual intervention
4. **CANCEL Alert Sent to NOC**: Alert sent 15 seconds after status change
5. **L2 Synchronization**: Alerts saved/removed from Hazelcast correctly
6. **State Change Logging**: "Resuming L2 writes" logged once

### ⚠️ Potential Issue Detected

**Line 157-159 (15:04:04)**:
```
hazelcast health check: Status=Healthy, Reason=All health checks passed
Hazelcast unhealthy: Pod=Healthy, Client=Connecting
Alert vector updated: CREATE HazelcastDown (IsNew=False)
```

**Problem**: Pod is healthy, but alert is still CREATE because client is connecting.

**Question**: Should the alert change to CANCEL when pod is healthy, even if client is still connecting?

**Current Behavior**: Alert remains CREATE until BOTH pod AND client are healthy.

**This might be correct** - we want to ensure full connectivity before cancelling the alert.

---

## Comparison: Grace Period vs Post-Grace Period

| Aspect | During Grace Period | After Grace Period |
|--------|--------------------|--------------------|
| **CREATE Alert Created** | ✅ Yes (added to vector) | ✅ Yes (added to vector) |
| **CREATE Alert Sent to NOC** | ❌ No (suppressed) | ✅ Yes (sent via HTTP POST) |
| **CANCEL Alert Created** | ✅ Yes (added to vector) | ✅ Yes (added to vector) |
| **CANCEL Alert Sent to NOC** | ✅ Yes (after grace expires) | ✅ Yes (sent via HTTP POST) |
| **Suppression Window** | N/A (grace period) | ✅ 120s CREATE, 300s CANCEL |

---

## Conclusion

✅ **Test PASSED**: Both CREATE and CANCEL alerts were successfully sent to NOC after the grace period expired.

The system correctly:
1. Detected the failure immediately
2. Sent CREATE alert to NOC within 15 seconds
3. Applied suppression window to prevent duplicates
4. Automatically reconnected the client
5. Changed alert status to CANCEL when fully recovered
6. Sent CANCEL alert to NOC within 15 seconds
7. Cleaned up L1 and L2 storage

**The grace period is working as designed** - it prevents alert spam during startup, but allows normal alerting once the system is stable.

