# 09: Capstone: End-to-End Azure System Design

In a 60-minute system-design interview, success comes from driving a structured conversation: locking down requirements and scale math first, sketching a clean separation between Control Plane and cellular Data Planes, choosing the simplest Azure service that fits each access pattern, and proactively calling out failure modes before the interviewer has to poke holes in your drawing.

This capstone walks through our running example (**`Meridian`**) the way you would present and defend it on a whiteboard.

> **Related fundamentals:** Pair this walkthrough with the six-phase system-design framework in [`../principal-software-engineer/Module 27`](../principal-software-engineer/27-system-design-methodology-and-architecture-reviews.md).

---

## 1. The interview prompt, requirements, and back-of-the-envelope sizing

**Prompt**: *Design `Meridian`, a multi-region B2B SaaS platform on Azure that ingests operational and security telemetry from enterprise customer fleets, evaluates customer-defined alert/compliance rules in near real time, serves an interactive findings dashboard, and triggers ordered automated remediation workflows (webhooks and ticket actions).*

### Clarified Functional & Non-Functional Requirements

- **Scale**: `10,000` enterprise tenants (`workspaces`), streaming an aggregate **`500,000 events/sec` average (`1,200,000 events/sec` peak)** across `6` global Azure regions (including `italynorth`, an unpaired 3-AZ region). Average compressed event payload is `1 KB`.
- **Multi-Tenancy & Security**: Pooled multi-tenant SaaS by default, with support for (a) private customer VNet ingestion without public internet traversal, (b) optional **Customer-Managed Keys (`CMK`)** with a `<= 15 minute` key-revocation SLA, and (c) dedicated single-tenant stamps for regulated tier-1 banks.
- **Availability & Durability Targets**:
  - **Ingestion & Rule Evaluation Data Plane**: `99.99%` availability, **`RPO = 0`** for single Availability Zone loss inside a region, `< 2 second` end-to-end alert evaluation p99.
  - **Control Plane (Tenant Onboarding, Billing, Rule Editing)**: `99.9%` availability, strong consistency.
  - **Retention**: `30 days` of hot queryable compliance findings; `7 years` of immutable cold raw event archives for regulatory audits.

### Quick Capacity & Stamp Math

- **Bandwidth & Cold Storage**: `500,000 events/sec * 1 KB = 500 MB/sec` (`~43 TB/day` across 6 regions, or `~7 TB/day` per average region). With `4:1` columnar Parquet compression, cold archive growth is `~1.8 TB/day` per region.
- **Cellular Stamp Unit**: Rather than running one giant cluster per region, define a **Deployment Stamp** (`1 Azure Subscription`) sized for **`2,000` tenants** and **`100,000`–`150,000 events/sec`**. A large region runs `2 to 3` independent stamps; a new region launches with `1` stamp.
- **Operational Findings Store per Stamp**: Active findings (~1% of raw events generate or update a finding = `1,000–1,500 writes/sec` per stamp, `30-day TTL`, `~300 GB` indexed state per stamp, `~25,000 RU/s` peak) span **`6 to 8` Cosmos DB physical partitions**, well within comfortable stamp bounds while allowing large tenants to scale via Hierarchical Partition Keys.

---

## 2. High-level Azure architecture

Draw the boundary between the **Control Plane** and a **Regional Data Plane Stamp** explicitly on the whiteboard:

```text
                       [ Portal Users & Roaming Agents ]
                                       |
                                       v
           +-------------------------------------------------------+
           | Azure Front Door Premium (Global Anycast L7 + WAF)    |
           +---------------------------|---------------------------+
                                       |
         +-----------------------------+-----------------------------+
         | (Control/Portal CRUD)                                     | (Public Agent Ingest via Private Link)
         v                                                           v
+-----------------------------------------+     +---------------------------------------------------------------+
| CONTROL PLANE (Regional Active/Passive) |     | REGIONAL DATA PLANE STAMP (Dedicated Azure Subscription)      |
|  * APIM + Container Apps / App Service  |     |  * Deployed across AZ 1, AZ 2, AZ 3 (Zero Public IPs)         |
|  * PostgreSQL Flexible Server (ZRS HA   |     |                                                               |
|    + PgBouncer): Accounts, RBAC, Billing|     |  [ Customer VNet PE ] ==(Private Link)==> [ PLS + Internal LB]|
|  * Service Bus (Sessions): Provisioning |     |                                                     |         |
|    & Rule-Compilation Sagas             |     |                                                     v         |
+--------------------|--------------------+     |             [ AKS Gateways & Stream Evaluators ]              |
                     |                          |             (Workload Identity UAMI, Cached Rules & DEKs)     |
    (Async Snapshot Publish to Stamp Blob;      |               /              |               |             \  |
     ZERO Sync Control-Plane Calls on Hot Path) |              v               v               v              v |
                     +------------------------->|  [ Event Hubs ]    [ ZRS ADLS Gen2 ]  [ Cosmos DB ]  [ Service|
                                                |  (Partitioned      (Parquet Capture,  (HPK Findings   Bus FIFO|
                                                |   Stream)           Rule Snapshots)    + 30d TTL)     -> NAT) |
                                                +---------------------------------------------------------------+
                                                | Shared Stamp Services: Managed Redis (Rate Limits & Cache),   |
                                                | Customer Key Vault (CMK Wrap/Unwrap off hot path),            |
                                                | OpenTelemetry -> Azure Monitor + Azure Data Explorer          |
                                                +---------------------------------------------------------------+
```

---

## 3. Walking through the end-to-end flows

### Flow 1: Control Plane Onboarding and Statically Stable Rule Updates

1. Administrators manage accounts, billing plans, and team RBAC through **`APIM`** and **`Container Apps`** backed by Zone-Redundant **`Azure Database for PostgreSQL - Flexible Server`** (fronted by `PgBouncer` for connection pooling), because account/subscription/invoice entities benefit from strict multi-table relational ACID transactions.
2. When a tenant creates or edits a compliance rule, the Control Plane commits the change and enqueues a compilation job onto **`Service Bus`** (`SessionId = workspaceId` so rapid edits by the same tenant serialize cleanly).
3. A worker compiles that tenant's active rule bundle and writes it atomically into the home stamp's **`ZRS` Blob Storage** (`Stage Block` + `Commit Block List` with `If-Match` `ETag`), emitting an **`Event Grid`** notification (`BlobCreated`).
4. **Static Stability Win**: Regional `AKS` evaluator pods keep active rule bundles cached in local memory (refreshing on Event Grid delta events and periodic background polls). If the Control Plane or PostgreSQL goes completely offline for two hours, active telemetry ingestion and alerting across all regional stamps continue running at **100% availability**.

### Flow 2: High-Throughput Ingestion, Evaluation, and `CMK` Archiving

1. Roaming internet agents connect through **`Azure Front Door Premium + WAF`** (terminating TLS at the closest local PoP and tunneling over Private Link into the tenant's regional stamp). Regulated enterprise customers drop a **Private Endpoint** inside their own VNet pointing directly to the stamp's **Private Link Service**, bypassing the public internet with zero `10.x.x.x` CIDR conflicts.
2. Stateless `AKS` ingestion gateways verify caller tokens locally in RAM, check per-tenant sliding-window rate limits in **`Azure Managed Redis`**, and append validated batches into **`Azure Event Hubs`**.
3. **Cold 7-Year Compliance Lake**: **Event Hubs Capture** (or dedicated coalescing workers when per-tenant `CMK` envelope encryption is required) writes compressed **Parquet** files into **`ZRS` `ADLS Gen2`**, transitioning aging blobs automatically via Storage Lifecycle Management from `Hot -> Cool -> Cold/Archive`. For `CMK` tenants, workers wrap one local `AES-256-GCM` `DEK` every few minutes against the customer's **versionless Key Vault URI** and cache unwrapped `DEK`s for `15 minutes` (meeting the revocation SLA with near-zero Key Vault RPS).
4. **Real-Time Rule Evaluation & Findings Store**: `AKS` stream processors consume from Event Hubs (using Blob-leased `EventProcessorClient` with `OwnerLevel` epoch fencing), evaluate rules in memory, and upsert triggered findings into Zone-Redundant **`Cosmos DB`** configured with **`Session` consistency**, a 3-level **Hierarchical Partition Key `["/workspaceId", "/clusterId", "/findingId"]`**, a trimmed Indexing Policy, and native `30-day TTL`.

### Flow 3: Ordered Remediation Workflows and Safe Egress

1. Cosmos DB's **`ChangeFeedProcessor`** picks up new or escalated findings automatically (no polling outbox needed) and publishes remediation commands to **`Service Bus`**.
2. Setting `MessageId = findingVersionId` deduplicates retries at the broker, `SessionId = workspaceId` enforces per-tenant ordering where required, and deterministic customer webhook configuration errors move cleanly to **`$DeadLetterQueue`** without blocking other tenants.
3. Outbound webhook delivery workers reuse pooled singleton `HttpClient` instances with tight `5-second` per-try timeouts and egress through an **`Azure NAT Gateway`**, eliminating per-node `SNAT` port exhaustion even when thousands of alerts fire toward one enterprise SIEM endpoint.

---

## 4. Interview tradeoff and follow-up defense matrix

Expect the interviewer to challenge specific boxes on your diagram.
Here is how to defend each choice concisely while acknowledging when an alternative would make sense:

| Likely Interviewer Probe | Architectural Defense |
| --- | --- |
| *"Why use both `PostgreSQL` and `Cosmos DB`? Couldn't one database do everything?"* | Different access shapes: `PostgreSQL` handles low-QPS relational billing, plans, and org RBAC cleanly with joins and foreign keys; `Cosmos DB` absorbs high-throughput partitioned findings (`30-day TTL`, Change Feed, `HPK` past `20 GB`/tenant). At smaller startup scale (`< 5K writes/sec`), starting on `PostgreSQL` alone (partitioned tables) would be simpler and cheaper until write scale justifies splitting. |
| *"Why run ingestion/evaluators on `AKS` instead of `Azure Functions` or `Container Apps`?"* | Sustained `500K–1.2M events/sec` benefits from long-lived processes holding warm in-memory rule caches, cached `CMK` `DEK`s, and tuned compute node pools. If traffic were `10x` smaller or bursty without custom node needs, **`Container Apps`** would cut Kubernetes operational overhead substantially. |
| *"Why `ZRS` Storage instead of `GRS`? Doesn't `GRS` have more durability nines?"* | Plain `GRS` is only `LRS` in the primary region (a single datacenter cooling loss forces a disruptive regional failover with **`RPO > 0` data loss**), and **unpaired regions like `italynorth` do not have `GRS`**. `ZRS` commits synchronously across 3 AZs (`RPO = 0`), paired with explicit cross-region Object Replication where geo-DR is contractually required. |
| *"What stops one huge enterprise customer from exhausting a Cosmos DB partition or starving smaller tenants?"* | First, `HPK` (`workspaceId / clusterId / findingId`) lets one tenant's data split past `20 GB` and `10,000 RU/s` across multiple physical partitions while keeping prefix queries targeted. Second, `Managed Redis` rate-limits noisy tenants at ingress, and tier-1 mega-tenants can be placed on dedicated stamps. |
| *"Why use both `Event Hubs` and `Service Bus` instead of picking one?"* | `Event Hubs` is an append log built for `1M+ events/sec` replayable streaming and Parquet Capture; `Service Bus` is a transactional job broker built for per-message `Peek-Lock`, `$DeadLetterQueue` poison isolation, and `SessionId` FIFO convoys on lower-volume remediation actions. |
| *"What happens if a customer enables `CMK` in Key Vault and sends `50,000 events/sec`?"* | Key Vault never sits on the per-event path. Workers perform **envelope encryption**: one `wrapKey` call per tenant per 5-minute batch window, encrypting events locally in CPU (`AES-256-GCM`) and caching `DEK`s in RAM for `15 minutes`. |
| *"How do you prevent a bad rule-engine release or feature flag from taking down all 6 regions?"* | Subscription-isolated **Deployment Stamps** + **`SDP` progressive rings**: changes (including App Configuration flags) bake in Canary and single-AZ slices behind **time + request-volume + OpenTelemetry/Kusto SLO burn-rate gates**, with `>= 24h` separation across regions. |
| *"What happens during a 30-minute Entra ID token-issuance degradation?"* | Running pods use **singleton `WorkloadIdentityCredential`** instances that refresh cached multi-hour tokens proactively at `RefreshOn`; existing cached tokens remain valid until `ExpiresOn`, keeping Data Plane ingestion online. |

---

## Before you move on

Walk through the architecture diagram in **Section 2** once with the text scrolled out of view and practice explaining the entire design out loud in **under four minutes** (requirements -> Control vs Cellular Data Plane -> Ingress & Private Link -> Streaming & Storage split -> Safe Rollouts).
Then review [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md) Section 09, and keep [Module 10: Reference](./10-reference.md) bookmarked for pre-interview review.
