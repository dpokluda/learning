# 05: Blob Storage, Relational Databases, and Caching

Most cloud systems rely on a combination of four storage shapes: an **object/lake store** for large blobs and analytical files, a **relational database** for normalized transactional state, an **in-memory cache** for hot reads and transient coordination, and (when horizontal write scale or active-active global distribution demands it) a **partitioned NoSQL store** like Cosmos DB (covered in Module 06).

In interviews, candidates often spend ten minutes debating consensus algorithms and then wave casually at *"we'll put that in Azure SQL or Blob Storage with GRS."*
Knowing how Azure's object storage redundancy modes, managed SQL/PostgreSQL tiers (especially **Hyperscale**), and **Azure Managed Redis** behave during zone failures and traffic spikes lets you make crisp, defensible data-tier choices.

> **Related fundamentals:** See [`../principal-software-engineer/Module 07`](../principal-software-engineer/07-write-ahead-logs-and-storage-engines.md), [`Module 08`](../principal-software-engineer/08-indexes-and-data-modeling-sql-vs-nosql.md), and [`Module 13`](../principal-software-engineer/13-caching-architectures-and-failure-modes.md).

---

## 1. Azure Blob Storage and Data Lake Storage (`ADLS Gen2`)

Inside its primary region, **Azure Blob Storage** (and **Azure Data Lake Storage Gen2**, or **`ADLS Gen2`**, which layers a hierarchical directory namespace onto Blob Storage) is a **strongly consistent (`CP`)** object store: as soon as a write or delete returns `HTTP 200 / 201`, every subsequent read in the primary region immediately sees the new state[^storage-red].

### Redundancy Modes: Why `ZRS` Beats Plain `GRS` for Datacenter Outages

Azure Storage offers four core redundancy modes: **Locally Redundant (`LRS`)**, **Zone-Redundant (`ZRS`)**, **Geo-Redundant (`GRS`)**, and **Geo-Zone-Redundant (`GZRS`)**, plus **Read-Access (`RA-GRS` / `RA-GZRS`)** variants that expose a read-only `-secondary` endpoint in the backup region[^storage-red].
A common interview misconception is assuming `GRS` is strictly safer than `ZRS`[^storage-red]:

| Redundancy Tier | Primary Region Quorum | Cross-Region Copy | Survives Single-AZ Loss with `RPO = 0`? | Unplanned Regional Failover `RPO` |
| --- | --- | --- | --- | --- |
| **`LRS`** | Sync across 3 replicas in **1 datacenter** | None | **No** (offline if that DC loses power/cooling) | N/A |
| **`ZRS`** | Sync across **3 Availability Zones** | None (works in **unpaired** regions) | **Yes (`RPO = 0`, transparent routing)** | N/A |
| **`GRS` / `RA-GRS`** | `LRS` in primary (**1 datacenter**) | **Async** to fixed paired region | **No** (requires disruptive regional failover) | **`RPO > 0` (in-flight writes lost)** |
| **`GZRS` / `RA-GZRS`** | `ZRS` in primary (**3 AZs**) | **Async** to fixed paired region | **Yes (`RPO = 0` on single-AZ failure)** | **`RPO > 0` on full region loss** (`-secondary` read endpoint on `RA-*`) |

Look at why **`ZRS`** (or **`GZRS`** when paired-region geo-backup is available and needed) is the production baseline:
- Plain `GRS` keeps only `LRS` in your primary region; if one datacenter suffers a cooling failure, you are down unless you trigger a regional account failover that **loses recent asynchronous writes (`RPO > 0`)**[^storage-red].
- `ZRS` commits synchronously across three Availability Zones (`RPO = 0`) and works in modern unpaired multi-AZ regions (where `GRS` and `GZRS` do not exist; for cross-region copies in unpaired regions, pair `ZRS` accounts with asynchronous **Blob Object Replication**).
- **When to Enable `ADLS Gen2` (Hierarchical Namespace)**: Standard Blob Storage emulates folders via `/` key prefixes, meaning renaming a directory of `50,000` Parquet files copies and deletes `50,000` blobs (`O(N)`). Enabling **Hierarchical Namespace (`ADLS Gen2`)** adds a true directory metadata tree so directory renames and ACL checks run as **`O(1)` atomic operations**, making it the default for Parquet/Delta/Iceberg data lakes.

### Atomic Uploads, Concurrency Guards, and `User Delegation SAS`

Three built-in Blob Storage primitives solve distributed coordination problems cleanly without extra infrastructure[^put-block-list]:
1. **Two-Phase Atomic Uploads (`Stage Block` + `Commit Block List`)**: Workers upload multi-megabyte or multi-gigabyte chunks in parallel as uncommitted blocks that remain **invisible to readers** until a single final `Commit Block List` call atomically swaps the blob version[^put-block-list]. Readers never see half-written files.
2. **Optimistic Concurrency (`ETag`) and Bounded Blob Leases**: Passing `If-Match: <etag>` turns blob updates into atomic Compare-And-Swap (`HTTP 412 Precondition Failed` on concurrent modification), `If-None-Match: "*"` enforces create-once idempotency, and **Blob Leases (`15 to 60 seconds`)** provide lightweight bounded exclusive locks.
3. **`User Delegation SAS` (Secretless Valet Key)**: When clients need to upload or download large files directly against Blob Storage without proxying gigabytes through your API servers, Azure uses time-limited signed capability URLs called **Shared Access Signatures (`SAS`)**. Rather than signing URLs with a static Storage Account Master Key (which hardened environments disable via `allowSharedKeyAccess: false`), mint a short-lived, single-blob **User Delegation SAS** signed using temporary credentials issued to your service's Entra Managed Identity[^put-block-list].

---

## 2. Managed relational databases: `Azure SQL` and `Azure Database for PostgreSQL`

Do not reach for NoSQL out of reflex when your domain has strong relational invariants, multi-entity ACID transactions, complex ad-hoc filtering, and fits comfortably within a few terabytes and tens of thousands of QPS.
On Azure, the two primary managed relational choices are **Azure SQL Database** and **Azure Database for PostgreSQL - Flexible Server**[^sql-tiers].

Understanding how Azure architectures relational storage tiers gives you a strong edge in system-design discussions[^sql-tiers]:

```text
1. General Purpose / Flexible Server (Zone-Redundant):
   [ Primary Compute (AZ 1) ] ======> [ Shared Remote ZRS Premium Storage (Sync across AZ 1, 2, 3) ]
   (On AZ 1 failure: Standby/new compute attaches to ZRS storage; RTO ~ tens of seconds)

2. Business Critical (Azure SQL):
   [ Primary Node + Local SSD (AZ 1) ] ===(Sync Log Quorum)===> [ Hot Secondary Nodes + Local SSD (AZ 2, AZ 3) ]
   (Lowest I/O latency; fast replica promotion in seconds + 1 built-in read replica)

3. Hyperscale (Log-Separated Cloud-Native Engine, up to 100+ TB):
   [ Primary Compute ] ---> [ Distributed Log Service ] ---> [ Sharded Page Servers + Blob Storage ]
                                                                   ^
                                                    [ Up to 4+ Fast Read Replicas (Share Page Servers) ]
```

Compare when each relational option fits best:

| Option / Tier | Key Architectural Property | Best Interview Use Case |
| --- | --- | --- |
| **PostgreSQL Flexible Server (Zone-Redundant + Read Replicas)** | Open-source Postgres engine, synchronous HA standby in a second AZ, built-in **`PgBouncer`** connection pooling, and `pgvector` / JSONB support. | Default cloud-portable relational choice for SaaS control planes, billing, tenant metadata, and moderate OLTP workloads (`up to ~16–32 TB`). |
| **Azure SQL General Purpose (Zone-Redundant)** | Compute backed by remote `ZRS` storage; budget-friendly HA with slightly higher I/O latency and failover time. | Internal enterprise apps and moderate-QPS relational services deeply invested in SQL Server / .NET tooling. |
| **Azure SQL Business Critical** | Always On availability group over local NVMe SSDs across AZs (`~1-2 ms` commits, fast failover). | Latency-sensitive financial/transactional OLTP under `4 TB` needing maximum single-node IOPS. |
| **Azure SQL Hyperscale** | Separates compute, transaction log, and `Page Servers` (similar to AWS Aurora); scales past `100 TB` with near-instant backups and zero-copy read replicas[^sql-tiers]. | Very large single-database relational workloads (`10–100 TB`) or heavy read-replica fan-out before committing to manual horizontal SQL sharding. |

*(Horizontal Relational Sharding Note:* If a relational workload outgrows single-writer CPU/write IOPS rather than just storage size, you either shard at the application layer by `tenantId` across regional stamps, use **Azure Cosmos DB for PostgreSQL** [managed Citus distributed tables], or move the high-write entity stream to **Cosmos DB**.)*

**The #1 Relational Outage Pattern in Cloud Designs (`Connection Exhaustion`)**:
Relational engines allocate memory per active backend connection and degrade sharply past a few hundred to a few thousand concurrent connections.
Whenever hundreds of microservice pods or bursty serverless functions talk to PostgreSQL or SQL, require **connection pooling** (such as enabling the built-in **`PgBouncer`** proxy on PostgreSQL Flexible Server to multiplex thousands of client sockets onto a small pool of database connections) and route read-heavy dashboards or reports to asynchronous **Read Replicas**.

---

## 3. In-memory caching: `Azure Managed Redis`

**Azure Managed Redis** (built on Redis Enterprise, succeeding legacy Azure Cache for Redis tiers) sits beside your relational or NoSQL stores to serve sub-millisecond hot reads, distributed rate-limiting counters, and short-lived session state[^redis-arch].

Keep four architectural realities in mind when placing Redis on a whiteboard:
1. **Zone-Redundant Clustering**: Production deployments run primary and replica shards spread across **Availability Zones** with hash-slot clustering across multiple vCPUs so throughput scales horizontally beyond Redis's single-threaded shard model[^redis-arch].
2. **Replication to Replicas Is Asynchronous (`RPO > 0` on Failover)**: Just like open-source Redis, writes acknowledge from the primary shard before asynchronously replicating to standby shards across zones. If the primary AZ loses power, a replica promotes automatically in seconds, **but recently acknowledged keys or rate-limit increments not yet replicated can be lost**. Never use Redis alone for durable financial locks or irrecoverable state (`../principal-software-engineer/Module 05`).
3. **Cache-Aside + Stampede Protection**: Populate hot tenant configurations or expensive query results via **Cache-Aside** with explicit TTL jitter (so 50,000 keys from a morning batch never expire on the exact same second) and request coalescing (`singleflight` / short soft-TTL refresh) so a cold cache key does not unleash a thundering herd onto SQL or Cosmos DB (`../principal-software-engineer/Module 13`).
4. **Network & Auth**: Place Managed Redis behind a **Private Endpoint**, authenticate via **Entra Managed Identity** where supported, and reuse a **singleton multiplexed client** (`ConnectionMultiplexer` in .NET) rather than opening connections per request.

---

## 4. Storage, relational, and cache tiers in `Meridian`

Each storage engine in **`Meridian`** owns the workload shape it was built for:
- **`ZRS` `ADLS Gen2` Blob Storage**: Stores immutable compressed Parquet telemetry archives, large diagnostic uploads via 15-minute **User Delegation SAS** URLs, and atomically committed (`Stage Block` + `Commit Block List`) tenant rule snapshots hydrated by regional gateway pods.
- **Zone-Redundant `Azure Database for PostgreSQL - Flexible Server` (with `PgBouncer`)**: Stores relational SaaS account subscriptions, RBAC team memberships, invoice ledgers, and audit trails where multi-table ACID transactions and relational integrity matter far more than massive write ingestion.
- **Zone-Redundant `Azure Managed Redis`**: Caches hot portal dashboard aggregations and enforces sliding-window per-tenant API rate limits at the regional gateway tier.

---

## Before you move on

- In **Azure Storage**, **`ZRS`** provides synchronous `RPO = 0` durability across 3 AZs (and works in unpaired regions), whereas **`GRS`** is only `LRS` locally and loses in-flight data (`RPO > 0`) on unplanned regional failover; use **`ADLS Gen2`** for analytical lakes, **`Stage Block` + `Commit Block List` + `ETag`** for atomic updates, and **`User Delegation SAS`** instead of shared account keys.
- In **Relational Databases (`Azure SQL` / `PostgreSQL Flexible Server`)**, know the progression from **Zone-Redundant General Purpose** to **Business Critical** (local SSD quorum) to **Hyperscale** (log-separated `100+ TB` storage + fast read replicas), and always guard against **connection exhaustion** (`PgBouncer` / connection pooling).
- Treat **Azure Managed Redis** as a fast, clustered, zone-redundant cache and rate-limit store whose cross-zone replication is asynchronous (`RPO > 0`), never as your sole durable source of truth.

Quick self-check before moving on: an interviewer asks why you chose **PostgreSQL Flexible Server** for tenant billing/subscription state alongside **ZRS ADLS Gen2** for raw event archives, rather than putting everything in Blob Storage or everything in PostgreSQL, and then asks what breaks if 300 autoscaled worker pods open 20 Postgres connections each without `PgBouncer`.
If your two-sentence answer is crisp, continue to [Module 06: Cosmos DB Partitioning, Consistency, and Change Feed](./06-cosmos-db-partitioning-consistency-and-change-feed.md).

---

### Sources

[^storage-red]: **Microsoft Learn, *Azure Storage Redundancy***: Primary-region strong consistency, `LRS` vs `ZRS` (`RPO = 0` across 3 AZs) vs asynchronous `GRS`/`GZRS` (`RPO > 0`) tradeoffs ([https://learn.microsoft.com/azure/storage/common/storage-redundancy](https://learn.microsoft.com/azure/storage/common/storage-redundancy)).
[^put-block-list]: **Microsoft Learn, *Put Block List* & *Authorize with User Delegation SAS***: Atomic two-phase block commits, `ETag`/Lease concurrency preconditions, and Entra-signed User Delegation SAS tokens ([https://learn.microsoft.com/azure/storage/blobs/storage-blob-user-delegation-sas-create-cli](https://learn.microsoft.com/azure/storage/blobs/storage-blob-user-delegation-sas-create-cli)).
[^sql-tiers]: **Microsoft Learn, *Azure SQL Database Service Tiers (General Purpose, Business Critical, Hyperscale)* & *Azure Database for PostgreSQL Flexible Server High Availability***: Storage/compute architectures, zone-redundant failover, Hyperscale page servers, and `PgBouncer` connection pooling ([https://learn.microsoft.com/azure/azure-sql/database/service-tiers-sql-database-vcore](https://learn.microsoft.com/azure/azure-sql/database/service-tiers-sql-database-vcore)).
[^redis-arch]: **Microsoft Learn, *Azure Managed Redis Architecture & High Availability***: Zone-redundant shard replication, clustering, and client connection reuse ([https://learn.microsoft.com/azure/redis/overview](https://learn.microsoft.com/azure/redis/overview)).
