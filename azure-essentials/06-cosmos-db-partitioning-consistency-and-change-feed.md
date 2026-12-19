# 06: Cosmos DB Partitioning, Consistency, and Change Feed

**Azure Cosmos DB** (specifically the core NoSQL / document API) powers many of Microsoft's largest global services and comes up frequently in system-design interviews.
Used for the right workload, it gives you horizontal write scaling, single-digit-millisecond point reads and writes, turnkey multi-region replication (including active-active multi-region writes), and five formally specified consistency models.
Used like a traditional relational database without regard to partition keys or Request Units (`RUs`), it produces hot-partition `HTTP 429` throttling and runaway cloud bills.

This module explains when Cosmos DB is (and is not) the right choice, how **Logical vs Physical Partitions** and **Hierarchical Partition Keys (`HPK`)** actually work, how to reason about **`RU` economics** and the **five consistency levels**, and how **`TransactionalBatch` + Change Feed** replaces custom outbox plumbing.

> **Related fundamentals:** See [`../principal-software-engineer/Module 06`](../principal-software-engineer/06-consistency-and-transaction-isolation-models.md) and [`Module 09`](../principal-software-engineer/09-data-partitioning-and-hashing-schemes.md).

---

## 1. When to pick Cosmos DB (and when not to)

Before diving into partitioning mechanics, state clearly **why** a workload belongs in Cosmos DB rather than PostgreSQL or Azure SQL:

| Choose **Cosmos DB** When You Need... | Choose **Azure SQL / PostgreSQL** Instead When... |
| --- | --- |
| Massive horizontal write throughput (`tens of thousands to millions of writes/sec`) that outgrows a single relational primary node. | Your workload fits on one primary + read replicas (`< 10–20K write TPS`, `< 10–100 TB` with Hyperscale) and relies on relational schemas. |
| Turnkey **multi-region active-active writes** with low local write latency across continents, or automatic geo-replication across 3+ regions. | Writes happen in one primary region (or stamp-per-region) and multi-table **ACID joins / foreign keys** simplify domain logic. |
| Predictable `< 10 ms` p99 key-value / document lookups (`ReadItem` by `(partitionKey, id)`) and partition-scoped operational queries. | Users run **ad-hoc analytical queries, arbitrary cross-entity `JOIN`s, or unpartitioned `GROUP BY` scans** (use SQL or `ADLS Gen2` + Kusto/Spark). |

---

## 2. Logical vs Physical Partitions (and the `RU/s` dilution trap)

Instead of provisioning VM cores and IOPS directly, Cosmos DB meters throughput in **Request Units per second (`RU/s`)**, a normalized currency combining CPU, memory, and I/O where **`1 RU`** is the cost to read a `1 KB` document directly by its key[^cosmos-cons].

Every document in a Cosmos DB container is uniquely addressed by **`(PartitionKey, id)`**, and its `PartitionKey` value cannot be mutated in place.
Under the hood, Cosmos DB maps your application's **Logical Partitions** onto internal **Physical Partitions** (each backed by a 4-replica storage set)[^cosmos-part]:

```text
LOGICAL PARTITIONS (Your Key Values; 20 GB max each)     PHYSICAL PARTITIONS (Internal Replica Sets; 50 GB & 10,000 RU/s max)
====================================================     ====================================================================
  Tenant="Alpha" (7 GB)  \                               +------------------------------------------------------------------+
  Tenant="Bravo" (12 GB)  +--- Hash(PartitionKey) -----> | Physical Partition #1 (Receives 30,000 / 5 = 6,000 RU/s ceiling) |
  Tenant="Delta" (4 GB)  /                               +------------------------------------------------------------------+

  Tenant="MegaCorp" (18 GB, Spiking to 8,000 RU/s) ----> +------------------------------------------------------------------+
                                                         | Physical Partition #2 (Receives 30,000 / 5 = 6,000 RU/s ceiling) |
                                                         |   --> THROTTLES AT 6,000 RU/s (HTTP 429) WHILE P1, P3..P5 IDLE   |
                                                         +------------------------------------------------------------------+
  ... (Container provisioned at 30,000 RU/s across P = 5 Physical Partitions) ...
```

Three rules govern almost every Cosmos DB scaling question in interviews[^cosmos-part]:

1. **Physical Partition Ceilings (`50 GB` Storage and `10,000 RU/s`)**:
   A single physical partition holds at most **`50 GB`** and serves at most **`10,000 RU/s`**.
   Standard Logical Partitions never span across physical partitions, so a single logical partition key is capped at **`20 GB`** and **`10,000 RU/s`**[^cosmos-part].
2. **Provisioned `RU/s` Divides Evenly Across Physical Partitions (`R_total / P`)**:
   If your container has $P$ physical partitions and $R_{\text{total}}$ provisioned `RU/s`, **each physical partition receives at most $R_{\text{total}} / P$** (up to `10,000 RU/s`)[^cosmos-part].
3. **Physical Splits Are One-Way High-Water Marks**:
   When storage approaches `50 GB` on a partition or container throughput grows past `10,000 * P`, Cosmos DB splits physical partitions automatically online.
   Crucially, **physical partitions do not automatically merge back together if you later delete old data or lower `RU/s`**.
   Suppose a seasonal spike once grew a container to `500 GB`, creating $P = 10$ physical partitions, and later you purge old records down to `40 GB` and set autoscale max to `30,000 RU/s`.
   Each physical partition is now capped at `30,000 / 10 = 3,000 RU/s`.
   If one busy tenant bursts to `4,500 RU/s`, Cosmos DB returns **`HTTP 429`** even though overall container utilization reads just `15%` (`4,500 / 30,000`).
   *(How you spot it in production: inspect **`NormalizedRUConsumption` split by `PartitionKeyRangeId`**, where one physical partition sits at `100%` while the rest sit near `0%`.)*

### Solving Multi-Tenant Partitioning with Hierarchical Partition Keys (`HPK`)

Choosing a single partition key for multi-tenant SaaS used to force an ugly compromise:
- Partitioning by `/tenantId` keeps single-tenant queries fast (in-partition), **but any large enterprise customer exceeding `20 GB` or `10,000 RU/s` hits a hard wall**[^cosmos-hpk].
- Partitioning by `/itemId` spreads writes evenly forever, **but every query for one tenant (`WHERE c.tenantId = @t`) fans out across all $P$ physical partitions**, multiplying `RU` charges and tail latency[^cosmos-part].

**Hierarchical Partition Keys (`HPK`, subpartitioning up to 3 levels)** eliminate that tradeoff[^cosmos-hpk]:
Define an ordered key array at container creation time, such as **`["/tenantId", "/clusterId", "/findingId"]`**.
- Each full tuple forms a tiny leaf partition, allowing a single giant `tenantId` to **scale cleanly past `20 GB` and `10,000 RU/s` across multiple physical partitions** as data splits[^cosmos-hpk].
- Queries filtering by prefix (`WHERE c.tenantId = 'Contoso'`, or `tenantId + clusterId`) route **only to the handful of physical partitions holding that tenant's prefix** rather than fanning out across all 500 physical partitions in the container[^cosmos-hpk].

---

## 3. `RU` economics and the five consistency levels

### Three Levers That Cut Cosmos DB Cost by 50–80%

1. **Point Reads Over SQL Queries**: One Request Unit (`1 RU`) equals the cost of reading a `1 KB` document directly by `(PartitionKey, id)` (`ReadItemAsync`) under `Session` or `Eventual` consistency[^cosmos-cons]. Fetching that *exact same single document* via `SELECT * FROM c WHERE c.id = @id` invokes the query engine and costs roughly **`3x` as many `RUs`**. Always use point reads whenever you know `(PartitionKey, id)`.
2. **Custom Indexing Policies**: By default, Cosmos DB synchronously indexes **every property path (`/*`)** in every JSON document on every write. Excluding `/*` (or excluding large raw payload subtrees) and indexing **only** the few fields used in `WHERE` and `ORDER BY` clauses cuts write `RU` consumption dramatically.
3. **Built-In `TTL` Expiration Over `DELETE` Jobs**: Deleting expired rows with batch `DELETE` calls consumes foreground write `RUs`. Setting Cosmos DB's native per-container or per-document **`ttl`** lets the engine garbage-collect expired documents in the background using **leftover idle `RUs` at zero extra cost**.

### Choosing Among the Five Consistency Levels

Cosmos DB's spectrum between `Strong` and `Eventual` is a favorite interview topic because it makes `PACELC` concrete[^cosmos-cons]:

| Consistency Level | What It Guarantees | Relative Read `RU` Cost | When to Pick It & Key Interview Nuance |
| --- | --- | --- | --- |
| **1. `Strong`** | Linearizable reads; writes commit synchronously across regions before acknowledging. | **`2x`** (quorum read) | Global CP coordination (quotas, unique leases) when you can afford cross-region write RTT (`20–150 ms`). *(Uses dynamic quorum on 3+ regions.)* |
| **2. `Bounded Staleness`** | Reads lag writes by at most $K$ versions or $T$ seconds, in global write order. | **`2x`** (quorum read) | Single-writer global accounts needing strict global order and bounded cross-region `RPO` without synchronous write RTT. *(Throttles primary writes if replication lag exceeds $(K, T)$.)* |
| **3. `Session` (Default)** | Within a client session (`x-ms-session-token`), guarantees **Read-Your-Writes**, monotonic reads, and monotonic writes. | **`1x`** (single replica meeting `LSN`) | **Default for >90% of apps.** The session token carries the partition's **Log Sequence Number (`LSN`)** from the client's last write; if a user writes via stateless API Pod A and immediately reads via API Pod B without round-tripping `x-ms-session-token`, Pod B lacks that `LSN` barrier and can read stale data. |
| **4. `Consistent Prefix`** | Readers never see writes out of order (`if W1 -> W2, never see W2 without W1`), with no recency bound. | **`1x`** | Passive status feeds or timelines where causal order matters more than immediate freshness. |
| **5. `Eventual`** | Any replica answers immediately with no ordering or recency barrier (`0.5x` on some relaxed paths / `1x` standard). | **`1x`** | Non-critical counters, telemetry aggregations, or background views. |

*(Multi-Region Active-Active Note:* Enabling **Multi-Region Writes** gives local single-digit-ms write latency in every region, **but introduces concurrent write conflicts** on the same `(PartitionKey, id)`, resolved either via Last-Writer-Wins on `_ts`, custom merge stored procedures, or conflict feed resolution. Only enable multi-region writes when your data model is naturally conflict-free or partitioned by home region.)*

---

## 4. `TransactionalBatch` and the Change Feed

How do you update multiple documents atomically *and* trigger downstream microservices or search/cache updates without the dual-write bug?

1. **Single-Partition `TransactionalBatch`**: Operations sharing the **same logical partition key** (up to 100 operations / `2 MB` payload) can be grouped into one atomic ACID transaction with snapshot isolation and `If-Match` `ETag` optimistic concurrency checks. Cross-partition multi-document transactions are intentionally unsupported because coordinating `2PC` across physical partitions would break horizontal predictability.
2. **Cosmos DB Change Feed (`ChangeFeedProcessor`)**: Every committed write automatically appears in partition-LSN order on that container's persistent **Change Feed**[^cosmos-cf].
   - Stateless worker pods run `ChangeFeedProcessor` (coordinating partition ownership via a small `leases` container and scaling out automatically across physical partition splits).
   - **Soft-Delete + `TTL` Pattern**: Standard latest-version Change Feed modes coalesce rapid intermediate updates and do **not** emit hard `DELETE` operations cleanly unless All-Versions-and-Deletes mode is enabled. In practice, setting `"isDeleted": true` alongside `"ttl": 86400` turns deletions into explicit tombstones that every downstream Change Feed consumer (search indexers, caches, Event Hubs forwarders) processes reliably before background `TTL` cleans up the storage for free[^cosmos-cf].

In **`Meridian`**, regional stamps store active compliance findings in a Zone-Redundant Cosmos DB container using **`Session` consistency**, a 3-level **Hierarchical Partition Key `["/workspaceId", "/clusterId", "/findingId"]`**, a trimmed Indexing Policy that excludes raw JSON evidence blobs, `30-day` native `TTL`, and a **`ChangeFeedProcessor`** fleet that pushes finding state transitions downstream to notification queues.

---

## Before you move on

- Pick **Cosmos DB** when you need elastic horizontal write scale, single-digit-ms keyed operations, or turnkey multi-region replication; stick with **SQL / PostgreSQL** when relational joins and moderate single-primary scale fit cleanly.
- Remember that container **`RU/s` divides evenly across $P$ physical partitions (`50 GB` / `10,000 RU/s` max each)**, splits are one-way high-water marks, and **Hierarchical Partition Keys (`HPK`)** let individual large tenants scale past `20 GB` and `10,000 RU/s` without full cross-partition fan-out.
- Use **Point Reads** over SQL queries when `(PartitionKey, id)` is known, trim default `/*` **Indexing Policies**, propagate **`x-ms-session-token`** across stateless API pods for `Session` Read-Your-Writes, and pair **`TransactionalBatch` + Soft-Delete `TTL` + Change Feed** as a built-in transactional outbox.

Quick self-check before moving on: an interviewer describes a multi-tenant SaaS container provisioned at `40,000 RU/s` that grew to `400 GB` last holiday season (10 physical partitions), now holds `60 GB`, and throws `HTTP 429` errors whenever its largest enterprise customer (partitioned solely by `/tenantId`, currently at `19.5 GB`) runs a `5,000 RU/s` batch import.
Name the **two distinct limits** that customer is colliding with right now (`40,000 / 10 = 4,000 RU/s` per-physical-partition dilution AND the imminent `20 GB` single-logical-partition ceiling) and how **Hierarchical Partition Keys** solve both on a new migrated container.
Next up is [Module 07: Messaging: Event Hubs, Service Bus, and Event Grid](./07-messaging-event-hubs-service-bus-and-event-grid.md).

---

### Sources

[^cosmos-part]: **Microsoft Learn, *Partitioning and Horizontal Scaling in Azure Cosmos DB***: Logical (`20 GB`) vs Physical (`50 GB` / `10,000 RU/s`) partitions, even `RU/s` distribution across physical partitions, and cross-partition fan-out costs ([https://learn.microsoft.com/azure/cosmos-db/partitioning-overview](https://learn.microsoft.com/azure/cosmos-db/partitioning-overview)).
[^cosmos-hpk]: **Microsoft Learn, *Hierarchical Partition Keys in Azure Cosmos DB***: Multi-level subpartitioning past `20 GB` and `10,000 RU/s` per tenant prefix and targeted prefix routing ([https://learn.microsoft.com/azure/cosmos-db/hierarchical-partition-keys](https://learn.microsoft.com/azure/cosmos-db/hierarchical-partition-keys)).
[^cosmos-cons]: **Microsoft Learn, *Consistency Levels & Request Units in Azure Cosmos DB***: `Strong`, `Bounded Staleness`, `Session` (`x-ms-session-token` LSN barrier), `Consistent Prefix`, and `Eventual` tradeoffs, plus point-read vs query `RU` costs ([https://learn.microsoft.com/azure/cosmos-db/consistency-levels](https://learn.microsoft.com/azure/cosmos-db/consistency-levels)).
[^cosmos-cf]: **Microsoft Learn, *Change Feed in Azure Cosmos DB***: Partition-ordered mutation streaming, `ChangeFeedProcessor` lease coordination across splits, and deletion handling ([https://learn.microsoft.com/azure/cosmos-db/change-feed](https://learn.microsoft.com/azure/cosmos-db/change-feed)).
