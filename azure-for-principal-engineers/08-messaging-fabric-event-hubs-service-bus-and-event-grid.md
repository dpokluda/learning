# 08: Messaging Fabric: Event Hubs, Service Bus, and Event Grid

Walk into almost any Azure system-design interview or Principal architecture review and someone will draw a box labeled *"Queue / Event Bus"* between two services.
In Azure, there is no single general-purpose box with that name: Azure splits asynchronous communication across three distinct distributed engines: **Azure Event Hubs**, **Azure Service Bus**, and **Azure Event Grid**[^msg-compare].
Picking Service Bus to ingest `1,000,000` raw device heartbeats per second will bankrupt your budget and hit broker lock ceilings; picking Event Hubs to execute `5,000` per-item financial provisioning workflows where individual poison jobs must dead-letter without blocking healthy jobs will force your team to reinvent a broken queue broker on top of a log!
This module establishes the architectural invariants separating **Event Streams**, **Enterprise Brokered Messages**, and **Reactive State-Change Events**, and dives deep into the production mechanics that matter in C#: Event Hubs partition epochs and checkpointing, Service Bus `Peek-Lock` renewal traps, Dead-Letter Queues (`DLQ`), duplicate detection, and **Message Sessions (`Sequential Convoy`)**.

> **Prerequisite:** [Module 01: Azure Fabric Hierarchy and ARM Architecture](./01-azure-fabric-hierarchy-and-arm-architecture.md) (and [`../principal-software-engineer/Modules 15 & 19`](../principal-software-engineer/15-microservices-messaging-and-event-driven-architecture.md) for general messaging and partitioned-log theory).

---

## 1. Choosing the engine from first principles: Streams vs Queues vs Reactive Routers

Start from the contract between the publisher and the consumer[^msg-compare].
When `Microsoft.Meridian` agents stream `800,000` telemetry records per second, the agent emits a time-ordered series of facts and does not wait for per-message settlement; multiple independent pipelines (real-time anomaly scoring, cold Parquet archiving, billing aggregation) need to replay their own cursors over that stream.
Conversely, when ARM accepts a `ProvisionWorkspace` command, the control plane issues a high-value **Command Message** requiring individual lock ownership, per-message retry/abandon, dead-lettering on poison failure, and strict per-tenant ordering.
And when Key Vault rotates a certificate or Blob Storage commits a new stamp snapshot, Azure emits a discrete **Reactive Notification** to wake subscribers without idle polling.

Map every asynchronous boundary against Azure's three engines using their underlying storage physics[^msg-compare]:

| Architectural Dimension | Azure Event Hubs (Partitioned Append Log) | Azure Service Bus (Transactional Message Broker) | Azure Event Grid (Reactive Event Router) |
| --- | --- | --- | --- |
| **Mental Model & Wire Protocols** | Apache Kafka-compatible **append-only partitioned commit log** (`AMQP 1.0`, `Kafka`, `HTTPS`)[^msg-compare]. | Enterprise **competing-consumer queue & pub/sub topic broker** (`AMQP 1.0`, `HTTPS`)[^msg-compare]. | Serverless **CloudEvents pub/sub router** (`HTTP Push` webhooks + `HTTP Pull` namespaces, `MQTT`)[^msg-compare]. |
| **Throughput Profile** | **Millions of events/sec** (`MB/s` to `GB/s` via Throughput/Processing Units). | Moderate-to-high (`thousands to tens of thousands msgs/sec` via Messaging Units in Premium). | Massive bursty fan-out (`tens of millions events/sec`) for discrete notifications. |
| **Consumption Cursor** | **Client-owned Partition Offset** (broker never deletes on read; replayable up to retention window!). | **Broker-owned Per-Message State** (`Complete`, `Abandon`, `Defer`, `DeadLetter` under `Peek-Lock`). | Per-event delivery with exponential 24h retry + Blob Dead-Lettering. |
| **Ordering Guarantee** | Strict FIFO **within a single Partition** (keyed by `PartitionKey`). | Strict FIFO **per `SessionId`** via **Message Sessions**[^msg-compare]. | **No ordering guarantee**[^msg-compare]. |
| **Deduplication & Transactions** | Idempotent Kafka producer / consumer-side dedup; no cross-entity broker transactions. | **Native Broker Duplicate Detection** (`MessageId` window) & **cross-queue atomic send-via transactions**[^msg-compare]. | At-least-once delivery; consumers must be idempotent (`event.id`). |
| **Native Lakehouse Offload** | **Event Hubs Capture** writes raw stream batches directly to Blob / ADLS Gen2 in **Parquet / Avro**! | None (not a time-series log). | Event Grid routing to Event Hubs / Storage. |

---

## 2. Azure Event Hubs internals: Partition Parallelism, `EventProcessorClient`, and `OwnerLevel` Epochs

Like Apache Kafka (`../principal-software-engineer/Module 19`), an Event Hub divides its stream into $P$ ordered **Partitions** (`e.g., 32 partitions` on Standard, up to `100+` on Premium/Dedicated).
Three operational invariants govern every C# Event Hubs consumer (`Azure.Messaging.EventHubs.Processor.EventProcessorClient`):

1. **Partition Count Caps Per-Consumer-Group Parallelism**: Inside any single **Consumer Group** (`$Default`, `cg-anomaly`, `cg-billing`), **at most one active consumer worker holds a given partition at a time** so events inside that partition process sequentially. `EventProcessorClient` coordinates partition leases across your AKS pods automatically using **Azure Blob Storage leases** (Module 06)!
2. **Fencing Zombie Consumers with `OwnerLevel` (`Epoch` Receivers)**: What happens during a pod rebalance if old Pod A pauses in GC while new Pod B acquires the Blob Lease for Partition `7`, causing both pods to pull and process Partition `7` simultaneously? When `EventProcessorClient` opens its AMQP receiver link to Event Hubs, it passes a monotonically increasing **`OwnerLevel` (Epoch)** integer! The Event Hubs broker enforces `OwnerLevel` natively at the AMQP link layer: the instant Pod B connects with `OwnerLevel = 12`, the broker **immediately severs Pod A's `OwnerLevel = 11` AMQP link (`ConsumerDisconnectedException`)**, fencing off split-brain stream readers!
3. **Checkpoint-After-Sink Rule (At-Least-Once Durability)**: Calling `await args.UpdateCheckpointAsync()` writes the current partition offset to Blob Storage. **Never checkpoint before your downstream batch write (e.g., to Cosmos DB or Parquet) has durably committed**, and do not call `UpdateCheckpointAsync` on *every single event* at `100,000 events/sec` (which will hammer Blob Storage with `100,000` blob writes/sec!); checkpoint once per flushed micro-batch (`every N events or every 5 seconds`) and design downstream writes to be idempotent!

---

## 3. Azure Service Bus internals: `Peek-Lock` Renewal Traps, `DLQ`, and Message Sessions (`Sequential Convoy`)

When orchestrating provisioning sagas, billing jobs, or customer remediation commands, **Azure Service Bus Premium** provides four broker guarantees that a raw log cannot match[^msg-compare]:

```
Producer ---> [ Service Bus Queue (Duplicate Detection Window on MessageId) ]
                     |
                     +---> Session "tenant-A" (Pinned to Worker Pod 1): [ Cmd 1 ] -> [ Cmd 2 ] -> [ Cmd 3 ] (Strict FIFO!)
                     |
                     +---> Session "tenant-B" (Pinned to Worker Pod 2): [ Cmd 1 ] --(Fails 10x MaxDeliveryCount)--> [ $DeadLetterQueue ]
                                                                                     (Does NOT block tenant-A!)
```

### 1. The `Peek-Lock` Expiration Trap (Why Processing Succeeds Yet Runs Twice!)

Never use `ReceiveAndDelete` mode for commands whose loss matters (if the worker pod crashes 1 ms after receiving the message, the command is gone forever!).
Always use **`Peek-Lock`** (`ServiceBusReceiveMode.PeekLock`), which hides the message on the broker behind a `LockToken` for **`LockDuration` (`default 30–60 seconds`, max `5 minutes`)**:
- **The Classic Production Bug**: A background job takes `7 minutes` to provision a customer resource. Even if you leave `LockDuration = 1 minute`, `ServiceBusProcessor` only auto-renews the lock in the background up to **`MaxAutoLockRenewalDuration` (`default = 5 minutes`)**!
  At `5 minutes and 1 second`, the broker's lock expires, **the message immediately reappears on the queue and starts executing a second time on Pod B**, and when Pod A finishes at minute `7` and calls `CompleteMessageAsync`, Service Bus throws `ServiceBusException (MessageLockLost)`!
- **The Fix**: Set `MaxAutoLockRenewalDuration` explicitly above your worst-case execution timeout (paired with a `CancellationToken` cancelled slightly earlier if lock renewal fails!), keep long multi-step workflows broken into short idempotent saga steps, and remember that `MaxAutoLockRenewalDuration` runs on a client timer (if Pod A freezes in a 90-second GC pause, the lock still expires, so downstream mutations must always enforce idempotency or fencing tokens!).

### 2. Poison Messages and the `$DeadLetterQueue` (`DLQ`)

In a partitioned log like Event Hubs or Kafka, if message `#402` has a corrupt schema that throws an exception, the consumer cannot advance its single partition offset past `#402` without either halting the entire partition or writing a custom retry/dead-letter side topic.
In Service Bus, every queue and subscription has a built-in subqueue (`{queuePath}/$DeadLetterQueue`).
Whenever a message fails and is abandoned `MaxDeliveryCount` times (default `10`), **or** when your C# handler catches a permanent validation error and calls `await args.DeadLetterMessageAsync(args.Message, "InvalidSchema", details)` directly on attempt `#1`, the broker moves *only* that poison message into `$DeadLetterQueue` while continuing to process subsequent messages at full speed!

### 3. Per-Tenant FIFO Ordering via Message Sessions (`Sequential Convoy`)

What if `50` Service Bus worker pods consume from one shared `workspace-mutations` queue concurrently, and Tenant A submits `1. CreatePolicy("p1")` followed `50 ms` later by `2. UpdatePolicy("p1")`?
Without sessions, Pod 1 picks up `CreatePolicy`, hits a brief JIT/network stall, and Pod 2 picks up `UpdatePolicy` and fails because `"p1"` does not exist yet!
Setting `RequiresSession = true` on the queue and setting **`message.SessionId = tenantId`** enables the **Sequential Convoy** pattern[^msg-compare]:
Service Bus pins an exclusive session lock on `SessionId = "tenant-A"` to **Pod 1**, delivering `CreatePolicy` and `UpdatePolicy` strictly in FIFO order to Pod 1 while **Pod 2 through Pod 50 process thousands of other `SessionId`s concurrently**!

Let us implement a deterministic in-memory C# **Service Bus `Peek-Lock` + `MaxDeliveryCount` Dead-Letter + Exclusive `SessionId` Convoy Broker** to verify all three guarantees:

```csharp
public sealed record BrokeredCommand(string MessageId, string SessionId, string Payload);

public sealed record LockedDelivery(
    BrokeredCommand Message,
    string LockToken,
    int DeliveryCount,
    long LockedUntilMs);

public sealed class SimulatedServiceBusSessionQueue
{
    private readonly int _maxDeliveryCount;
    private readonly long _lockDurationMs;
    private readonly HashSet<string> _dedupWindow = new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<(BrokeredCommand Msg, int Attempts)>> _sessionQueues =
        new Dictionary<string, Queue<(BrokeredCommand, int)>>(StringComparer.Ordinal);
    private readonly Dictionary<string, (string WorkerId, long ExpiresAtMs)> _sessionOwners =
        new Dictionary<string, (string, long)>(StringComparer.Ordinal);
    private readonly Dictionary<string, (string SessionId, BrokeredCommand Msg, int Attempts, long LockedUntilMs)> _inFlight =
        new Dictionary<string, (string, BrokeredCommand, int, long)>(StringComparer.Ordinal);
    private readonly List<(BrokeredCommand Message, string Reason)> _deadLetterQueue =
        new List<(BrokeredCommand, string)>();

    public IReadOnlyList<(BrokeredCommand Message, string Reason)> DeadLetterQueue => _deadLetterQueue;

    public SimulatedServiceBusSessionQueue(int maxDeliveryCount = 3, long lockDurationMs = 30_000)
    {
        _maxDeliveryCount = maxDeliveryCount;
        _lockDurationMs = lockDurationMs;
    }

    public bool Send(BrokeredCommand command)
    {
        // Native Broker Duplicate Detection by MessageId
        if (!_dedupWindow.Add(command.MessageId))
        {
            return false;
        }

        if (!_sessionQueues.TryGetValue(command.SessionId, out Queue<(BrokeredCommand, int)>? q))
        {
            q = new Queue<(BrokeredCommand, int)>();
            _sessionQueues[command.SessionId] = q;
        }

        q.Enqueue((command, 0));
        return true;
    }

    public bool TryAcceptSessionAndReceive(string sessionId, string workerId, long nowMs, out LockedDelivery? delivery)
    {
        ReclaimExpiredLocks(nowMs);
        delivery = null;

        if (_sessionOwners.TryGetValue(sessionId, out (string WorkerId, long ExpiresAtMs) owner) &&
            nowMs < owner.ExpiresAtMs &&
            !string.Equals(owner.WorkerId, workerId, StringComparison.Ordinal))
        {
            return false; // Another worker holds exclusive lock on this SessionId!
        }

        if (!_sessionQueues.TryGetValue(sessionId, out Queue<(BrokeredCommand Msg, int Attempts)>? q) || q.Count == 0)
        {
            return false;
        }

        // Prevent interleaving a second message from the same session while an earlier message in that session is uncompleted
        foreach ((string activeSessionId, _, _, _) in _inFlight.Values)
        {
            if (string.Equals(activeSessionId, sessionId, StringComparison.Ordinal))
            {
                return false;
            }
        }

        (BrokeredCommand msg, int prevAttempts) = q.Dequeue();
        int currentAttempt = prevAttempts + 1;
        long until = nowMs + _lockDurationMs;
        string token = Guid.NewGuid().ToString("N");

        _sessionOwners[sessionId] = (workerId, until);
        _inFlight[token] = (sessionId, msg, currentAttempt, until);
        delivery = new LockedDelivery(msg, token, currentAttempt, until);
        return true;
    }

    public bool Complete(string lockToken, long nowMs)
    {
        ReclaimExpiredLocks(nowMs);
        return _inFlight.Remove(lockToken);
    }

    public void Abandon(string lockToken, long nowMs)
    {
        if (!_inFlight.Remove(lockToken, out (string SessionId, BrokeredCommand Msg, int Attempts, long LockedUntilMs) item))
        {
            return;
        }

        RequeueOrDeadLetter(item.SessionId, item.Msg, item.Attempts, "MaxDeliveryCountExceeded");
    }

    private void ReclaimExpiredLocks(long nowMs)
    {
        List<string> expired = new List<string>();
        foreach ((string token, (_, _, _, long until)) in _inFlight)
        {
            if (nowMs >= until)
            {
                expired.Add(token);
            }
        }

        foreach (string token in expired)
        {
            if (_inFlight.Remove(token, out (string SessionId, BrokeredCommand Msg, int Attempts, long LockedUntilMs) item))
            {
                RequeueOrDeadLetter(item.SessionId, item.Msg, item.Attempts, "LockExpiredMaxDeliveryExceeded");
            }
        }
    }

    private void RequeueOrDeadLetter(string sessionId, BrokeredCommand msg, int attempts, string reason)
    {
        if (attempts >= _maxDeliveryCount)
        {
            _deadLetterQueue.Add((msg, reason));
            return;
        }

        // Push back at head of session queue to preserve FIFO retry order
        Queue<(BrokeredCommand, int)> oldQueue = _sessionQueues[sessionId];
        Queue<(BrokeredCommand, int)> rebuilt = new Queue<(BrokeredCommand, int)>(oldQueue.Count + 1);
        rebuilt.Enqueue((msg, attempts));
        while (oldQueue.Count > 0)
        {
            rebuilt.Enqueue(oldQueue.Dequeue());
        }

        _sessionQueues[sessionId] = rebuilt;
    }
}
```

---

## 4. Messaging architecture in `Microsoft.Meridian`

**`Microsoft.Meridian`** uses all three Azure messaging services side by side, each strictly in its sweet spot[^msg-compare]:
- **Event Hubs Premium (`64` Partitions + Capture)** absorbs the `800,000 events/sec` raw agent telemetry stream over `AMQP`, feeding real-time `EventProcessorClient` rule evaluators (protected by `OwnerLevel` epoch receivers) while **Event Hubs Capture** writes raw compressed Parquet archives directly into `ZRS` ADLS Gen2 with zero custom archiver code.
- **Service Bus Premium (Zone-Redundant, Session-Enabled)** drives all control-plane workspace provisioning sagas (`MessageId = armOperationId` for native broker duplicate detection, `SessionId = workspaceId` for strict per-workspace FIFO ordering) and dispatches customer remediation commands where poison payloads isolate cleanly into `$DeadLetterQueue`.
- **Event Grid** routes discrete Key Vault `CertificateNearExpiry` and Blob `BlobCreated` (new stamp snapshot published) notifications to stamp hydration queues without wasteful polling loops.

---

## Before you move on

Azure separates high-volume replayable event streams (**Event Hubs**, partitioned append logs with client offsets, `OwnerLevel` epoch fencing, and Parquet Capture), high-value transactional commands (**Service Bus**, broker-managed `Peek-Lock` with `MaxAutoLockRenewalDuration`, `$DeadLetterQueue`, `MessageId` duplicate detection, and `SessionId` FIFO Sequential Convoys), and serverless discrete state-change routing (**Event Grid**, push/pull CloudEvents with no ordering guarantee).

Test your architectural judgment on a changed design proposal before moving to Part III (Production Operations, Safe Deployment, and Capstone): a teammate proposes replacing Azure Service Bus with a 32-partition Azure Event Hub for an asynchronous **Customer Billing Invoice Generator** (`500 invoices/sec`), arguing that Event Hubs costs less per million operations.
Suppose invoice `#18` in Partition `4` triggers a deterministic tax-calculation bug for one misconfigured customer account while `50,000` healthy invoices sit behind `#18` in Partition `4`, and simultaneously an upstream API retry publishes duplicate invoice command `#19`.
Name the **three broker mechanisms** you immediately lose by moving this workflow from Service Bus to Event Hubs (`per-message Peek-Lock + native $DeadLetterQueue` without stalling Partition `4`, `native MessageId duplicate detection`, and `fine-grained per-customer SessionId locking beyond 32 coarse partitions`).
If any of those trade-offs is fuzzy, revisit **Section 1** and **Section 3** before starting [Module 09: Safe Deployment Practices, Stamps, and Sovereign Clouds](./09-safe-deployment-practices-stamps-and-sovereign-clouds.md).

---

### Sources

[^msg-compare]: **Tier 1: Microsoft Learn, *Choose Between Azure Event Grid, Event Hubs, and Service Bus***: Normative feature, protocol (`AMQP`, `Kafka`, `MQTT`, `HTTP`), ordering, transaction, duplicate-detection, dead-lettering, and Event Hubs Capture comparison across Azure's three messaging platforms ([https://learn.microsoft.com/azure/service-bus-messaging/compare-messaging-services](https://learn.microsoft.com/azure/service-bus-messaging/compare-messaging-services)).
