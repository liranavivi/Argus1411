# Hazelcast Alert Flow - Complete Test Summary

## Overview

Two tests were performed to validate the Hazelcast alert creation and cancellation flow:

1. **Test 1**: Hazelcast down/up **during grace period** (14:49-14:51)
2. **Test 2**: Hazelcast down/up **after grace period** (15:02-15:04)

---

## Test Results Comparison

| Aspect | Test 1 (During Grace) | Test 2 (After Grace) |
|--------|----------------------|---------------------|
| **Hazelcast Scaled Down** | 14:49:08 | 15:02:49 |
| **CREATE Alert Created** | ✅ 14:49:19 (in vector) | ✅ 15:02:49 (in vector) |
| **CREATE Alert Sent to NOC** | ❌ No (grace period) | ✅ 15:03:04 (HTTP POST) |
| **Hazelcast Scaled Up** | 14:49:49 | 15:03:34 |
| **Client Reconnected** | ✅ 14:50:21 | ✅ 15:04:07 |
| **CANCEL Alert Created** | ✅ 14:50:34 (in vector) | ✅ 15:04:19 (in vector) |
| **CANCEL Alert Sent to NOC** | ✅ 14:51:34 (HTTP POST) | ✅ 15:04:34 (HTTP POST) |
| **Alert Removed from Vector** | ✅ 14:51:34 | ✅ 15:04:34 |
| **Alert Removed from L2** | ✅ 14:51:34 | ✅ 15:04:34 |

---

## Key Findings

### ✅ Grace Period Behavior (Test 1)

**Purpose**: Prevent false alarms during startup/initialization

**What Happened**:
- CREATE alert was added to the vector but **NOT sent to NOC**
- Alert self-healed before grace period expired
- Only CANCEL alert was sent to NOC (after grace period ended)

**Why This is Correct**:
- Prevents alert spam during pod initialization
- Allows transient issues to resolve themselves
- Reduces noise in NOC system

**Timeline**:
```
14:48:34 | Grace period starts (180 seconds)
14:49:19 | CREATE alert (suppressed by grace period)
14:50:34 | CANCEL alert (suppressed by grace period)
14:51:34 | Grace period expires
14:51:34 | CANCEL alert sent to NOC
```

---

### ✅ Post-Grace Period Behavior (Test 2)

**Purpose**: Normal alerting after system is stable

**What Happened**:
- CREATE alert was added to vector **AND sent to NOC**
- Suppression window (120s) prevented duplicate CREATE alerts
- CANCEL alert was sent to NOC when system recovered
- Suppression window (300s) applied to CANCEL alert

**Timeline**:
```
15:02:49 | CREATE alert created
15:03:04 | CREATE alert sent to NOC (15s later)
15:03:34 | CREATE alert suppressed (30s < 120s window)
15:04:04 | CREATE alert suppressed (60s < 120s window)
15:04:19 | CANCEL alert created
15:04:34 | CANCEL alert sent to NOC (15s later)
```

---

## Alert Lifecycle - Complete Flow

### During Grace Period
```
┌─────────────────────────────────────────────────────────────┐
│ Grace Period Active (180s)                                  │
├─────────────────────────────────────────────────────────────┤
│                                                             │
│  Failure Detected                                           │
│       ↓                                                     │
│  CREATE Alert → Added to Vector                            │
│       ↓                                                     │
│  NOC Snapshot → Suppressed (grace period)                  │
│       ↓                                                     │
│  System Recovers                                            │
│       ↓                                                     │
│  CANCEL Alert → Added to Vector                            │
│       ↓                                                     │
│  NOC Snapshot → Suppressed (grace period)                  │
│       ↓                                                     │
│  Grace Period Expires                                       │
│       ↓                                                     │
│  NOC Snapshot → CANCEL Alert Sent to NOC                   │
│       ↓                                                     │
│  Alert Removed from Vector & L2                            │
│                                                             │
└─────────────────────────────────────────────────────────────┘
```

### After Grace Period
```
┌─────────────────────────────────────────────────────────────┐
│ Normal Operation (Grace Period Expired)                     │
├─────────────────────────────────────────────────────────────┤
│                                                             │
│  Failure Detected                                           │
│       ↓                                                     │
│  CREATE Alert → Added to Vector                            │
│       ↓                                                     │
│  NOC Snapshot (15s) → CREATE Alert Sent to NOC ✅          │
│       ↓                                                     │
│  Suppression Window Applied (120s)                         │
│       ↓                                                     │
│  NOC Snapshot (30s) → Suppressed (within window)           │
│       ↓                                                     │
│  NOC Snapshot (60s) → Suppressed (within window)           │
│       ↓                                                     │
│  System Recovers                                            │
│       ↓                                                     │
│  CANCEL Alert → Added to Vector                            │
│       ↓                                                     │
│  NOC Snapshot (15s) → CANCEL Alert Sent to NOC ✅          │
│       ↓                                                     │
│  Alert Removed from Vector & L2                            │
│       ↓                                                     │
│  Suppression Window Applied (300s)                         │
│                                                             │
└─────────────────────────────────────────────────────────────┘
```

---

## Suppression Windows

| Alert Type | Suppression Window | Purpose |
|------------|-------------------|---------|
| **CREATE** | 120 seconds | Prevent duplicate CREATE alerts during flapping |
| **CANCEL** | 300 seconds | Prevent duplicate CANCEL alerts during recovery |

**How It Works**:
- First alert of a type is sent immediately
- Subsequent alerts of the same type are suppressed for the window duration
- Prevents alert spam during unstable conditions

---

## Health Check Logic

### Combined Health Check
```
Hazelcast is HEALTHY if:
  ✅ Pod is Running AND Ready
  ✅ Client is Connected

Hazelcast is DOWN if:
  ❌ Pod is not found OR not ready
  OR
  ❌ Client is Disconnected/Shutdown
```

### Alert Status Determination
```
CREATE Alert:
  - Pod=Down, Client=Disconnected  → "Hazelcast is down (pod and client)"
  - Pod=Down, Client=Connecting    → "Hazelcast is down (pod and client)"
  - Pod=Healthy, Client=Connecting → "Hazelcast client disconnected"

CANCEL Alert:
  - Pod=Healthy, Client=Connected  → "Hazelcast is healthy"
```

---

## L2 (Hazelcast) Synchronization

### State Change Tracking

**Suppressing L2 Writes** (logged ONCE when transitioning to unhealthy):
```
15:02:49 | Hazelcast client reconnected successfully
15:02:49 | L2 write failed: Hazelcast client is offline
15:02:49 | L2 write failed, marked Hazelcast as unhealthy
```

**Resuming L2 Writes** (logged ONCE when transitioning to healthy):
```
15:04:07 | Hazelcast client reconnected successfully
15:04:07 | Resuming L2 writes: Hazelcast is healthy
15:04:07 | Saved 1 alerts to Hazelcast (L2)
```

### L2 Operations

| Event | L2 Operation |
|-------|-------------|
| **CREATE Alert Created** | Save to L2 (if healthy) |
| **Client Disconnected** | Suppress L2 writes |
| **Client Reconnected** | Resume L2 writes, save pending alerts |
| **CANCEL Alert Created** | Save to L2 |
| **CANCEL Alert Sent to NOC** | Remove from L2 |

---

## Automatic Client Recreation

**Trigger**: Client disconnected for > 10 seconds

**Process**:
1. Detect disconnection duration exceeds threshold
2. Shutdown existing client
3. Create new client
4. Attempt connection (10s timeout)
5. Retry every 10s until successful

**Example**:
```
14:49:19.614 | Hazelcast client in Disconnected state for 11328.71ms, exceeds threshold of 10000ms
14:49:19.614 | Recreating client
14:49:19.635 | Hazelcast client state: ShuttingDown
14:49:25.662 | Hazelcast client state: Shutdown
14:49:25.677 | Hazelcast connection state changed: ShuttingDown -> Connecting
14:50:21.203 | Hazelcast connection state changed: Connecting -> Connected
```

---

## Conclusion

### ✅ All Tests Passed

1. **Grace Period**: Correctly suppresses alerts during startup
2. **Post-Grace Period**: Correctly sends CREATE and CANCEL alerts to NOC
3. **Suppression Windows**: Correctly prevents duplicate alerts
4. **Automatic Recovery**: Client reconnects without manual intervention
5. **L2 Synchronization**: Alerts saved/removed correctly
6. **State Change Logging**: Logged once per transition

### 🎯 System is Production Ready

The Hazelcast alert system is working as designed:
- Prevents false alarms during startup
- Sends timely alerts during normal operation
- Prevents alert spam with suppression windows
- Automatically recovers from failures
- Maintains data consistency in L1 and L2 storage

