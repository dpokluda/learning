# 07: Cosmos DB Partitioning, RU Economics, and Change Feed

**Azure Cosmos DB** is the foundational globally distributed, multi-tenant operational database behind dozens of Microsoft's own Tier-0 control and data planes.
When designed around its physical invariants, Cosmos DB delivers single-digit millisecond point reads and writes at virtually any scale with turnkey multi-region replication and five TLA+-verified consistency models.
When designed like a relational SQL database (ignoring partition-key cardinality, assuming a `50,000 RU/s` container lets one partition burst to `50,000 RU/s`, running unpartitioned `WHERE` filters across `200` physical partitions, or losing `Session` tokens across stateless load-balanced instances), Cosmos DB rewards you with `HTTP 429` hot-partition throttling and tenfold higher monthly bills.
This module opens the hood of Cosmos DB's **Logical vs Physical Partition** engine, derives the **RU dilution formula across physical splits**, applies **Hierarchical Partition Keys (`HPK`)**, maps the **five consistency levels** (`Strong` dynamic quorum through `Session` tokens), and wires reliable event pipelines with **`TransactionalBatch` and the Change Feed**.

> **Prerequisite:** [Module 01: Azure Fabric Hierarchy and ARM Architecture](./01-azure-fabric-hierarchy-and-arm-architecture.md) (and [`../principal-software-engineer/Modules 06-09`](../principal-software-engineer/06-consistency-and-transaction-isolation-models.md) for general PACELC and sharding theory).

---

## 1. Logical vs Physical Partitions (and why `RU/s` divides evenly across physical splits!)

Every item stored in a Cosmos DB for NoSQL container is uniquely identified by the tuple **`(PartitionKey, id)`**, where `PartitionKey` is **strictly immutable** once created (moving an item to a new partition key requires creating a new item and deleting the old one, which cannot execute atomically across partitions)[^cosmos-part].

To size and debug Cosmos DB accurately, keep **Logical Partitions** and **Physical Partitions** razor-sharp in your head[^cosmos-part]:

```
LOGICAL PARTITIONS (App-Visible Key Values, Max 20 GB each)     PHYSICAL PARTITIONS (Internal 4-Replica Sets: Max 50 GB & 10,000 RU/s!)
===========================================================     =======================================================================
  Tenant="A" (8 GB)  \                                           +-------------------------------------------------------------------+
  Tenant="B" (14 GB)  +--- Hash(PartitionKey) -----------------> | Physical Partition #1 (Allocated: 30,000 / 5 = 6,000 RU/s MAX!)   |
  Tenant="C" (3 GB)  /                                           +-------------------------------------------------------------------+
                                                                 +-------------------------------------------------------------------+
  Tenant="MegaCorp" (19 GB, Spiking at 9,000 RU/s!) -----------> | Physical Partition #2 (Allocated: 30,000 / 5 = 6,000 RU/s MAX!)   |
                                                                 |  --> THROTTLES AT 6,000 RU/s (HTTP 429) EVEN THOUGH P1..P5 IDLE!  |
                                                                 +-------------------------------------------------------------------+
  ... (Across 5 Physical Partitions total on a 30,000 RU/s Container) ...
```

Memorize the **three iron laws of Cosmos DB Physical Partitions**[^cosmos-part]:
1. **Hard Ceiling per Physical Partition (`50 GB` Storage and `10,000 RU/s` Throughput)**: Each physical partition is backed by a dedicated 4-replica set hosting the storage engine, capped at **`50 GB` of data** and **`10,000 RU/s`** (which also caps any single standard **Logical Partition** at **`20 GB`** and `10,000 RU/s` because one logical partition never spans multiple physical partitions unless Hierarchical Partition Keys are used)[^cosmos-part].
2. **Automatic Physical Partition Splits Are One-Way (`High-Water Mark` Dilution!)**: Whenever a container's provisioned throughput exceeds `10,000 RU/s * P` *or* a physical partition's storage approaches `50 GB`, Cosmos DB transparently splits physical partitions online with zero downtime. **Crucially, physical partitions do not automatically merge back together if you later delete data or lower provisioned `RU/s`!**
3. **The Even RU Division Law**: Provisioned container throughput $R_{\text{total}}$ is **divided evenly across all $P$ physical partitions**[^cosmos-part]:
   $$
   R_{\text{per\_physical\_partition}} = \min\!\left(10{,}000, \;\; \frac{R_{\text{total}}}{P}\right)
   $$
   Trace the infamous production outage this formula explains:
   Suppose your container grew during a historical backfill to `400 GB` of data, creating $P = 10$ physical partitions. Later you clean up old data down to `50 GB` and set container autoscale max to $R_{\text{total}} = 30{,}000\text{ RU/s}$.
   Because $P$ is still **`10` physical partitions**, **every physical partition receives at most $\frac{30{,}000}{10} = \mathbf{3{,}000\text{ RU/s}}$**!
   When `Tenant="MegaCorp"` bursts to `4,500 RU/s`, **Cosmos DB immediately returns `HTTP 429` (`x-ms-substatus: 3200`)** even though your Azure Monitor chart shows total container consumption sitting at `15%` (`4,500 / 30,000 RU/s`)! You diagnose hot partitions in seconds by plotting **`NormalizedRUConsumption` grouped by `PartitionKeyRangeId`** (which hits `100%` on Partition #2 while sitting at `2%` on Partitions #1 and #3..#10!).

---

## 2. Hierarchical Partition Keys (`HPK`): breaking past `20 GB` per tenant cleanly

In a multi-tenant service like `Microsoft.Meridian`, what single partition key should you pick for workspace compliance findings?
- If you partition solely by **`/tenantId`**, all queries for one tenant hit a single partition, **but any enterprise tenant exceeding `20 GB` of findings hits a hard write wall (`403 PartitionKeyReachedMaximumSize`)**[^cosmos-hpk]!
- If you partition solely by **`/resourceId` or `/id`**, writes spread evenly forever, **but every tenant dashboard query (`WHERE c.tenantId = @tid`) becomes a full cross-partition fan-out query** hitting all $P$ physical partitions (paying an extra `2 to 3 RU` per physical partition plus worst-of-$P$ tail latency)[^cosmos-part]!
- If you concatenate a synthetic string **`/tenantUser = "{tenantId}#{clusterId}"`**, querying by `tenantId` *alone* still cannot route to a prefix and fans out to all $P$ partitions[^cosmos-part]!

**Hierarchical Partition Keys (`HPK`, Subpartitioning up to 3 levels)** solve all three problems natively[^cosmos-hpk]:
You configure an ordered key-path array at container creation time (as `HPK` cannot be added to an existing container in place without a container copy job):
`["/tenantId", "/clusterId", "/findingId"]`[^cosmos-hpk].
- Each distinct leaf combination `(tenantId, clusterId, findingId)` forms its own micro-logical partition, so **a single `tenantId` prefix can scale seamlessly past `20 GB` and `10,000 RU/s` across multiple physical partitions** as physical partitions split at `50 GB`[^cosmos-hpk]!
- Even better, Cosmos DB colocates subpartitions sharing the same `/tenantId` prefix onto minimal physical partitions: if your container has **`1,000` physical partitions** total and `Contoso`'s `120 GB` of data spans **`5` physical partitions**, a prefix query `WHERE c.tenantId = 'Contoso'` routes **only to those `5` physical partitions** instead of fanning out to all `1,000`[^cosmos-hpk]!
- *(Ingestion Caution from Microsoft's HPK specification[^cosmos-hpk]:* Because Cosmos DB colocates matching Level-1 keys initially onto one physical partition until `50 GB` splits occur [which can take `4 to 6 hours`], if your Level-1 key has tiny cardinality like `5` enum values and needs `80,000 RU/s` write burst on minute one, use a synthetic key instead; when Level-1 has thousands of tenants, `HPK` is ideal!)*

---

## 3. Request Unit (`RU`) physics, Indexing Policies, and the Five Consistency Levels

### Point Reads vs Queries and Custom Indexing Policies

One **Request Unit (`1 RU`)** is the normalized CPU, RAM, and IOPS cost to perform a **`ReadItemAsync<T>(id, partitionKey)` point read** of a **`1 KB` item** under `Session` or `Eventual` consistency[^cosmos-cons].
Compare how API choices change `RU` burn on that exact same `1 KB` document:
- **`container.ReadItemAsync<Doc>(id, new PartitionKey(pk))` (`Point Read`)**: Bypasses the SQL query parser and index engine completely, hitting the storage key directly for **`1.0 RU`** (`0.5 RU` if `Eventual` vs `2.0 RU` if `Strong` consistency, which reads from two local replicas or quorum!).
- **`SELECT * FROM c WHERE c.id = @id AND c.pk = @pk` (`SQL Query`)**: Invokes the query engine and inverted index, costing **`~2.8 to 3.2 RUs`** ($3\times$ more expensive for the exact same single document!). Always use `ReadItemAsync` whenever you know `(id, pk)`!
- **Write Amplification from Default `/*` Indexing**: By default, Cosmos DB synchronously indexes **every single JSON property path (`/*`)** on every write. If your `8 KB` telemetry document has 60 diagnostic properties that you *never* filter on in `WHERE` or `ORDER BY` clauses, default indexing doubles or triples your `CreateItemAsync` `RU` charge! Set an explicit **Indexing Policy** excluding `"/*"` and including **only** the 3 or 4 properties used in query predicates (plus Composite Indexes for multi-column `ORDER BY`).

### The Five TLA+-Verified Consistency Levels

Cosmos DB replicates writes across a 4-replica set inside each region and across regions according to five well-defined consistency contracts[^cosmos-cons]:

| Consistency Level | Intra-Region & Cross-Region Mechanism | Read Cost (`1 KB`) | Principal Use Case & Nuance |
| --- | --- | --- | --- |
| **1. `Strong`** | Linearizable synchronous commit across regions (**Dynamic Quorum** in `3+` region accounts drops a slow/dead region from quorum automatically while fencing reads there[^cosmos-cons]!). | `2 RUs` (`2`-replica quorum read) | Cross-region CP locks/quotas when cross-region RTT on writes (`50-150 ms`) is acceptable. |
| **2. `Bounded Staleness`** | Reads lag behind writes by at most $K$ versions or $T$ seconds; **throttles primary writes if cross-region replication lag hits $(K, T)$**[^cosmos-cons]. *(Anti-pattern on multi-region write accounts!)* | `2 RUs` | Single-writer global accounts needing monotonic global order with bounded RPO. |
| **3. `Session` (Default)** | Local 3-of-4 majority write; client passes partition-bound **`x-ms-session-token`** (`LSN` minimum-version barrier) guaranteeing **Read-Your-Writes** & monotonic reads[^cosmos-cons]. | **`1 RU`** (`1` replica meeting LSN) | **95% of workloads!** *Trap:* If stateless web pods don't round-trip `x-ms-session-token` via the caller header/cookie, Pod B lacks Pod A's session token and falls back to `Eventual`[^cosmos-cons]! |
| **4. `Consistent Prefix`** | Guarantees readers never see out-of-order writes (`if W1 then W2, never see W2 without W1`), without bounding lag. | `1 RU` | Ordered audit/status feeds read by passive observers. |
| **5. `Eventual`** | Reads from any single replica with zero ordering or recency wait. | `1 RU` | High-throughput telemetry counters, non-critical caches. |

---

## 4. `TransactionalBatch` + Change Feed (`Transactional Outbox` Built In!)

How do you update three documents atomically *and* publish a downstream event to Event Hubs or Service Bus in Azure without the Dual-Write bug?
In Cosmos DB, you **do not even need to poll a custom SQL Outbox table**:
1. **Atomic Single-Partition `TransactionalBatch`**: Group up to `100` operations (`CreateItem`, `ReplaceItem` with `IfMatchEtag`, `UpsertItem`, `DeleteItem` within a `2 MB` payload limit) sharing the **exact same logical partition key** (`container.CreateTransactionalBatch(partitionKey)`). They commit or roll back atomically with snapshot isolation in a single round trip!
2. **Cosmos DB Change Feed (`ChangeFeedProcessor`)**: Every committed write or `TransactionalBatch` automatically appends in exact partition-LSN order to that physical partition's persistent **Change Feed**!
   - A fleet of stateless C# worker pods runs the `ChangeFeedProcessor`, coordinating partition ownership automatically via a small **`leases` container** (when Cosmos DB splits Physical Partition #2 into #2A and #2B at `50 GB`, the Change Feed Processor detects the split, spawns child leases, and scales out across your pods seamlessly without dropping a single mutation!).
   - *Design Nuance:* Latest-version Change Feed modes coalesce rapid intermediate updates to the same item if the consumer lags, and omit deletes unless **Soft-Delete (`ttl: 86400` + `"isDeleted": true`)** or All-Versions-and-Deletes mode is used. Wearing Principal glasses: **always implement soft-delete with Cosmos DB's free background `TTL` expiration** so downstream Change Feed consumers observe explicit deletion tombstones cleanly!

Let us implement a deterministic C# **Cosmos DB Physical Partition Split & `RU/s` Dilution Simulator** paired with a **Partition-Bound `Session Token` (`LSN`) Replica Router**:

```csharp
public sealed class CosmosContainerThroughputModel
{
    private const int MaxRuPerPhysicalPartition = 10_000;
    private const double MaxGbPerPhysicalPartition = 50.0;

    public int PhysicalPartitionCount { get; private set; } = 1;

    public int ProvisionedContainerRu { get; private set; }

    public CosmosContainerThroughputModel(int initialContainerRu, double initialDataGb)
    {
        ProvisionedContainerRu = initialContainerRu;
        RecalculateSplits(initialContainerRu, initialDataGb);
    }

    public int MaxRuPerSinglePartition =>
        Math.Min(MaxRuPerPhysicalPartition, ProvisionedContainerRu / PhysicalPartitionCount);

    public void UpdateScale(int newContainerRu, double currentDataGb)
    {
        ProvisionedContainerRu = newContainerRu;
        RecalculateSplits(newContainerRu, currentDataGb);
    }

    public bool TryConsumePartitionRu(int requestedRu)
    {
        return requestedRu <= MaxRuPerSinglePartition;
    }

    private void RecalculateSplits(int containerRu, double dataGb)
    {
        int neededForRu = (int)Math.Ceiling((double)containerRu / MaxRuPerPhysicalPartition);
        int neededForStorage = (int)Math.Ceiling(dataGb / MaxGbPerPhysicalPartition);
        int required = Math.Max(1, Math.Max(neededForRu, neededForStorage));

        // Physical partition splits are monotonic high-water marks: shrinking data/RU later does NOT merge partitions!
        if (required > PhysicalPartitionCount)
        {
            PhysicalPartitionCount = required;
        }
    }
}
```

---

## 5. Cosmos DB in `Microsoft.Meridian`

In **`Microsoft.Meridian`**, each regional stamp hosts a Zone-Redundant Cosmos DB for NoSQL account configured for **`Session` consistency**:
- The `Findings` container uses a 3-level **Hierarchical Partition Key `["/tenantId", "/clusterId", "/findingId"]`** with a custom Indexing Policy that excludes `/rawEvidenceJson/*`, allowing Fortune 100 tenants to store `500+ GB` of findings across subpartitions while keeping single-tenant queries scoped to `1–4` physical partitions and saving `45%` on write `RUs`.
- Control-plane policy approvals use `CreateTransactionalBatch(tenantPk)` with `IfMatchEtag` optimistic concurrency and **Soft-Delete + `TTL`**, feeding a **`ChangeFeedProcessor`** worker fleet that compiles updated policies into the stamp's `ZRS` Blob snapshot andincremental delta feed (Module 09).

---

## Before you move on

Cosmos DB maps **Logical Partitions** (`20 GB` limit unless subpartitioned via **Hierarchical Partition Keys [`HPK`]** up to 3 levels) onto **Physical Partitions** (`50 GB` and `10,000 RU/s` hard limits), dividing total container `RU/s` **evenly across all $P$ physical partitions** without merging partitions after historical splits.
Point reads (`ReadItemAsync(id, pk)`) cost `1 RU` per `1 KB` (`3x` cheaper than SQL queries), custom Indexing Policies slash write `RU` amplification, **`Session` consistency** relies on propagating partition-bound **`x-ms-session-token`** `LSN` barriers across stateless callers, and **`TransactionalBatch` + `ChangeFeedProcessor` (with Soft-Delete `TTL`)** gives you turnkey transactional event streaming.

Test your intuition on two subtle Cosmos DB production cases before moving on: first, suppose a container once held `900 GB` of seasonal data ($P = \lceil 900 / 50 \rceil = 18$ physical partitions), was later purged down to `20 GB`, and now has **`36,000 RU/s`** provisioned; why does a single hot tenant hit `HTTP 429` throttling at **`2,000 RU/s`** (`36,000 / 18`) despite `34,000 RU/s` sitting idle?
Second, suppose a browser SPA writes a profile update via stateless API Pod 1 (which holds a singleton `CosmosClient` in `Session` consistency) and `10 ms` later refreshes the page via stateless API Pod 2 (whose `CosmosClient` has never written to that user's partition); why can Pod 2 return **stale pre-update data** unless your API forwards `response.Headers.Session` (`x-ms-session-token`) back to the client and passes `RequestOptions { SessionToken = ... }` on Pod 2's read?
If either answer surprises you, review **Section 1** and **Section 3** before starting [Module 08: Messaging Fabric: Event Hubs, Service Bus, and Event Grid](./08-messaging-fabric-event-hubs-service-bus-and-event-grid.md).

---

### Sources

[^cosmos-part]: **Tier 1: Microsoft Learn, *Partitioning and Horizontal Scaling in Azure Cosmos DB***: Logical (`20 GB`) vs Physical (`50 GB` / `10,000 RU/s`) partitions, immutable partition keys, 4-replica sets, even `RU/s` division across physical partitions, and `2-3 RU` cross-partition fan-out overhead ([https://learn.microsoft.com/azure/cosmos-db/partitioning-overview](https://learn.microsoft.com/azure/cosmos-db/partitioning-overview)).
[^cosmos-hpk]: **Tier 1: Microsoft Learn, *Hierarchical Partition Keys in Azure Cosmos DB***: Up to 3-level subpartitioning past `20 GB` and `10,000 RU/s` per prefix, targeted prefix query routing, and Level-1 cardinality ingestion trade-offs ([https://learn.microsoft.com/azure/cosmos-db/hierarchical-partition-keys](https://learn.microsoft.com/azure/cosmos-db/hierarchical-partition-keys)).
[^cosmos-cons]: **Tier 1: Microsoft Learn, *Consistency Levels in Azure Cosmos DB***: TLA+-specified `Strong` (with `3+` region Dynamic Quorum), `Bounded Staleness`, `Session` (partition-bound `Session Token` minimum-version barrier), `Consistent Prefix`, and `Eventual` semantics ([https://learn.microsoft.com/azure/cosmos-db/consistency-levels](https://learn.microsoft.com/azure/cosmos-db/consistency-levels)).
