# 07: Messaging: Event Hubs, Service Bus, and Event Grid

In almost every system-design interview, you draw an asynchronous buffer between two services.
On Azure, naming that box accurately matters because Azure divides asynchronous messaging across **three fundamentally different storage and delivery engines**: **Azure Event Hubs**, **Azure Service Bus**, and **Azure Event Grid**[^msg-compare].

Using `Service Bus` to ingest a million raw telemetry heartbeats per second blows past broker lock budgets and costs a fortune.
Using `Event Hubs` to dispatch financial provisioning jobs where poison messages must dead-letter individually without blocking healthy work forces your team to re-invent a fragile queue broker on top of an append log.
This module gives you a clean decision framework across all three services and covers the operational details interviewers probe in follow-up questions.

> **Related fundamentals:** See [`../principal-software-engineer/Module 15`](../principal-software-engineer/15-microservices-messaging-and-event-driven-architecture.md) and [`Module 19`](../principal-software-engineer/19-distributed-streaming-and-log-centric-systems-kafka.md).

---

## 1. Streams vs enterprise queues vs reactive event routers

Start by asking **what contract exists between producer and consumer**[^msg-compare]:
- **Telemetry / Event Stream (`Event Hubs`)**: Producers emit a continuous time-ordered stream of facts ("CPU hit 88%", "User clicked checkout") and do not care who reads them. Multiple independent consumer teams want to replay their own cursors over the same historical log.
- **Transactional Command / Work Queue (`Service Bus`)**: Producers send high-value discrete work items ("Charge invoice #912", "Provision tenant workspace") where each item must be locked by one worker, retried individually on failure, isolated into a dead-letter queue if corrupt, or processed in strict per-tenant FIFO order.
- **Discrete State-Change Notification (`Event Grid`)**: A resource or app emits a lightweight "something just changed" notification ("Blob `report.parquet` created", "Certificate `v2` nearing expiry") to wake up downstream handlers via webhooks or pull queues without idle polling.

Compare their underlying mechanics side by side[^msg-compare]:

| Dimension | Azure Event Hubs | Azure Service Bus | Azure Event Grid |
| --- | --- | --- | --- |
| **Underlying Engine & Protocols** | Partitioned **append-only commit log** (`AMQP`, **Apache Kafka wire-compatible**, `HTTPS`) | Transactional **competing-consumer queue & topic broker** (`AMQP`, `HTTPS`) | Serverless **CloudEvents pub/sub router** (`HTTP Push` webhooks, `HTTP Pull` namespaces, `MQTT`) |
| **Throughput Sweet Spot** | Hundreds of thousands to **millions of events/sec** (`MB/s` to `GB/s`) | Thousands to **tens of thousands of messages/sec** | Massive bursty fan-out of lightweight discrete notifications |
| **Cursor & Retention** | **Client-owned partition offset**; reading never deletes events; replayable for days/weeks | **Broker-owned per-message lock**; message deleted upon `Complete` | Per-subscription delivery with exponential 24h retry + Blob dead-lettering |
| **Ordering Guarantee** | Strict FIFO **within a partition** (by `PartitionKey`) | Strict FIFO **per `SessionId`** (Message Sessions) | **No ordering guarantee** |
| **Poison-Message Handling** | Consumer must skip or write to a custom side topic (single offset per partition) | Built-in **`$DeadLetterQueue` (`DLQ`)** per queue/subscription | Built-in dead-lettering to Blob Storage after retry exhaustion |
| **Deduplication & Lake Offload** | Consumer-side dedup; **Event Hubs Capture** writes raw Avro/Parquet directly to Blob/`ADLS Gen2` | **Native broker duplicate detection** (`MessageId` time window) | At-least-once delivery; handlers deduplicate on `event.id` |

---

## 2. Azure Event Hubs: partitions, consumer groups, and epoch fencing

If you already understand Apache Kafka (`../principal-software-engineer/Module 19`), you already understand 90% of **Azure Event Hubs** (in fact, existing Kafka clients can point directly at an Event Hubs namespace without changing application code)[^msg-compare]:

```text
Producers ---> [ Event Hub (e.g., 32 Ordered Partitions) ]
                     |
                     +---> Consumer Group "cg-realtime-rules" ---> Up to 32 active workers (1 per partition, Blob lease + Epoch)
                     |
                     +---> Consumer Group "cg-billing" ----------> Independent offsets reading the exact same stream
                     |
                     +---> Event Hubs Capture -------------------> Writes micro-batched Parquet files straight to ZRS ADLS Gen2
```

Keep three production details ready for follow-up questions:
1. **Partition Count Caps Per-Consumer-Group Parallelism**: Inside one Consumer Group, at most one worker reads a given partition at a time to preserve partition ordering. Scaling past `32` concurrent workers in one Consumer Group requires more partitions.
2. **Blob Leases + `OwnerLevel` (Epoch) Fencing**: Standard SDK consumers (`EventProcessorClient`) coordinate partition ownership using **Azure Blob Storage leases** (Module 05). To prevent split-brain processing when a GC-paused pod loses its lease while another pod takes over, the new consumer attaches a monotonically increasing **`OwnerLevel` (epoch)** on its AMQP link, causing the Event Hubs broker to disconnect the stale consumer immediately.
3. **Checkpoint-After-Sink in Batches**: Checkpointing writes the latest processed offset to Blob Storage. Always flush your downstream database or batch sink **before** advancing the checkpoint (giving at-least-once delivery, paired with idempotent sinks), and checkpoint per micro-batch (every few seconds or N hundred events) rather than per event so you do not bottleneck on Blob Storage writes.

---

## 3. Azure Service Bus: `Peek-Lock`, `DLQ`, and Message Sessions (`Sequential Convoy`)

When reliability per command matters more than raw log streaming, **Azure Service Bus** (especially the Zone-Redundant Premium tier for predictable isolation and Private Link support) provides four capabilities that simplify distributed workflows dramatically[^msg-compare]:

```text
Producer ---> [ Service Bus Queue (Duplicate Detection on MessageId) ]
                     |
                     +---> Session "tenant-A" (Locked to Pod 1): [ CreatePolicy ] -> [ UpdatePolicy ] (Strict per-tenant FIFO)
                     |
                     +---> Session "tenant-B" (Locked to Pod 2): [ BadPayload ] --(Exceeds MaxDeliveryCount)--> [ $DeadLetterQueue ]
                                                                                  (Healthy tenants never stall)
```

1. **`Peek-Lock` Mode and the Lock-Renewal Trap**:
   Always consume critical jobs in **`Peek-Lock`** mode (never `ReceiveAndDelete`, which loses the job permanently if the worker crashes mid-execution).
   Under `Peek-Lock`, the broker hides the message for `LockDuration` (typically `30–60s`, max `5m`), and the SDK processor renews that lock automatically in the background up to **`MaxAutoLockRenewalDuration` (default `5 minutes`)**.
   - *Classic Outage Trap:* If a background handler takes `8 minutes` and leaves `MaxAutoLockRenewalDuration` at its 5-minute default, the lock expires at minute 5, **a second worker picks up and executes the same job concurrently**, and the first worker throws `MessageLockLost` when finishing at minute 8. Keep individual workflow steps short and idempotent, and configure lock renewal + cancellation timeouts explicitly.
2. **Built-In `$DeadLetterQueue` (`DLQ`) Isolation**:
   Every queue and topic subscription includes an automatic `$DeadLetterQueue` subqueue.
   If a message fails `MaxDeliveryCount` times (default `10`) or fails deterministic schema validation on attempt 1, it moves cleanly to the `DLQ` (recording the dead-letter reason) without blocking any subsequent messages behind it.
3. **Per-Tenant FIFO via Message Sessions (`Sequential Convoy`)**:
   Suppose `50` competing worker pods share one queue, yet commands for any *single* tenant (`1. CreateWorkspace`, `2. AttachPolicy`, `3. EnableAlert`) must never execute out of order.
   Enabling **Message Sessions** (`SessionId = tenantId`) gives one worker an exclusive lock on `"tenant-A"`'s stream while 49 sibling workers process thousands of other `SessionId`s concurrently, giving you unbounded logical FIFO streams without provisioning thousands of separate queues[^msg-compare].
4. **Handling Large Payloads (`Claim-Check` Pattern)**:
   Message brokers are optimized for compact control envelopes (up to `256 KB` in Standard, `1 MB` or `100 MB` in Premium, though multi-megabyte messages hurt broker throughput). For large files or diagnostic bundles, write the payload to **Blob Storage** first and pass only the blob URI inside the Service Bus message.

---

## 4. How `Meridian` combines all three

- **`Event Hubs` (with Capture)**: Absorbs high-volume raw telemetry from customer agents, feeding independent real-time rule-evaluation and anomaly-detection consumer groups while **Event Hubs Capture** lands compressed Parquet files directly into `ZRS ADLS Gen2` for cold compliance queries.
- **`Service Bus` (Zone-Redundant Premium, Session-Enabled)**: Orchestrates asynchronous tenant provisioning sagas and outbound customer remediation jobs (`MessageId` deduplicates producer retries; `SessionId = workspaceId` guarantees per-tenant command ordering; poison jobs isolate into `$DeadLetterQueue`).
- **`Event Grid`**: Delivers discrete `BlobCreated` (new compiled rule snapshot ready) and `KeyVault.CertificateNearExpiry` notifications to lightweight operational handlers without polling loops.

---

## Before you move on

- Pick **`Event Hubs`** for high-throughput, replayable partitioned event streams and native Parquet lake capture; **`Service Bus`** for transactional commands needing `Peek-Lock`, `$DeadLetterQueue`, `MessageId` deduplication, and `SessionId` per-tenant FIFO; and **`Event Grid`** for reactive state-change notifications.
- In **Event Hubs**, parallelism per consumer group is bounded by partition count, `OwnerLevel` epochs fence zombie readers, and checkpoints always follow durable batch sinks.
- In **Service Bus**, watch **`MaxAutoLockRenewalDuration`** on long-running `Peek-Lock` handlers so jobs never double-execute on lock timeout, and use **Claim-Check** via Blob Storage for large payloads.

Quick self-check before moving on: an interviewer proposes replacing **Service Bus** with **Event Hubs** for an order-fulfillment workflow (`800 orders/sec`) to save money.
What three concrete problems will that team have to solve manually on day two when order `#402` has a corrupt address that throws an exception, an API gateway retry sends order `#403` twice, and updates for a single `orderId` must stay strictly ordered across 40 workers?
Continue to [Module 08: Deployment Stamps, Safe Rollouts, and Observability](./08-deployment-stamps-safe-rollouts-and-observability.md).

---

### Sources

[^msg-compare]: **Microsoft Learn, *Choose Between Azure Event Grid, Event Hubs, and Service Bus***: Architectural comparison of streaming logs, enterprise message brokers, and reactive event routers across throughput, ordering, lock semantics, deduplication, and dead-lettering ([https://learn.microsoft.com/azure/service-bus-messaging/compare-messaging-services](https://learn.microsoft.com/azure/service-bus-messaging/compare-messaging-services)).
