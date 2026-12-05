# Answer Book: Sections 01 to 09

> Attempt each section in [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) from memory before reading these model answers.

**Jump to Section:**
[01](#section-01-azure-hierarchy-regions-and-arm-fundamentals) ·
[02](#section-02-compute-hosting-and-execution-models) ·
[03](#section-03-networking-ingress-and-private-connectivity) ·
[04](#section-04-entra-id-managed-identities-and-key-vault) ·
[05](#section-05-blob-storage-relational-databases-and-caching) ·
[06](#section-06-cosmos-db-partitioning-consistency-and-change-feed) ·
[07](#section-07-messaging-event-hubs-service-bus-and-event-grid) ·
[08](#section-08-deployment-stamps-safe-rollouts-and-observability) ·
[09](#section-09-capstone-end-to-end-azure-system-design)

---

## Section 01: Azure Hierarchy, Regions, and ARM Fundamentals

### Part A: Active Recall Answers

1. **Intra-region AZs vs cross-region RTT.** Availability Zones inside an Azure region are connected by metropolitan fiber with `< 2 ms` round-trip latency while isolating power, cooling, and network paths, making synchronous quorum commits (`RPO = 0`) practical. Cross-region distances add `20 to 150 ms` of speed-of-light latency, forcing most services to replicate asynchronously across regions (`RPO > 0`) to protect write throughput and latency.
2. **Unpaired modern regions.** Newer Azure regions (such as `italynorth`, `polandcentral`, `spaincentral`, and `mexicocentral`) launch with three Availability Zones and **no paired region**. Architectures must rely on 3-AZ Zone Redundancy (`ZRS`) for intra-region HA and configure multi-region disaster recovery explicitly across two chosen regions rather than assuming native platform pairs or `GRS` exist everywhere.
3. **Subscriptions vs Resource Groups.** Resource Groups are logical lifecycle containers that share their parent subscription's quotas. Major Azure rate limits and resource ceilings (ARM read/write token buckets, Key Vault regional transaction caps, VNet/compute quotas) are enforced **per Subscription**, so isolating production stamps into dedicated Subscriptions scales quotas linearly and contains blast radius.
4. **Resource Group `location`.** The Resource Group's `location` determines which region stores ARM's control-plane metadata and deployment journal for that group. Co-locate each regional stamp's Resource Group in the same region as its resources so a control-plane outage in another region never blocks stamp deployments.
5. **Keeping ARM off the Data Plane & inventorying safely.** ARM is a low-QPS governance control plane (`RBAC`, `Policy`, `Locks`); calling it on runtime paths destroys latency and breaks static stability if ARM degrades. For cross-subscription resource inventory, query **Azure Resource Graph (`ARG`)** or subscribe to **Event Grid** resource notifications instead of polling ARM `GET` URLs.

### Part B: Scenario Model Answers

1. **Unpaired European Expansion (`Italy North`)**:
   - **Intra-Region HA (`RPO = 0`)**: Deploy compute (`AKS` / `ACA`), databases (`PostgreSQL` / `Cosmos DB`), messaging (`Service Bus`), and storage (`Standard_ZRS`) across all **three Availability Zones** in `italynorth`. Because `italynorth` is unpaired, replace any `GRS`/`GZRS` template SKUs (which will fail deployment) with **`ZRS`**.
   - **Cross-Region EU DR**: Select an explicit second EU region (such as `westeurope` or `germanywestcentral`), replicate blobs asynchronously via **Blob Object Replication**, use Cosmos DB / database geo-replicas, and front both regions with **Azure Front Door** health-probed failover (acknowledging `RPO > 0` for catastrophic full-region loss unless dual-writing).
2. **Subscription-Wide Deployment Brownout**:
   - **Mechanism**: Thirty operators polling 500 ARM `GET` endpoints every 3 seconds (`5,000 GET/sec`) blew past the shared subscription's regional ARM read token-bucket ceiling, causing `HTTP 429` responses across all principals in that subscription regardless of Resource Group boundaries.
   - **Immediate & Structural Fix**: Immediately scale down or increase the operator's poll interval; replace the `GET` loop with bulk **Azure Resource Graph** queries + **Event Grid** change events; and long-term, split production workloads across multiple **Azure Landing Zone / Stamp Subscriptions**.

---

## Section 02: Compute Hosting and Execution Models

### Part A: Active Recall Answers

1. **`ACA` internals & when to choose `AKS`.** `Container Apps` runs on Microsoft-managed AKS, `KEDA` autoscaling, and `Envoy` ingress. Graduate to **`AKS`** when you need custom node-pool SKU mixes (GPUs, high-memory, spot), DaemonSets/custom Operators, raw Layer-4 / eBPF / service-mesh control, high-density platform bin-packing, or portable K8s manifests across clouds.
2. **Pod scale vs Node scale latency.** Scaling pods onto warm spare node capacity takes **seconds** (container start + readiness probe). Once nodes fill, provisioning new Azure VMs via Cluster Autoscaler / Karpenter and pulling large images takes **1 to 3 minutes**, so latency-sensitive workloads keep warm headroom or overprovisioning buffers.
3. **`System` vs `User` node pools.** Tainting a dedicated `System` node pool for `CoreDNS`, metrics, and control agents prevents an application memory leak, CPU saturation, or noisy neighbor on `User` nodes from taking down cluster DNS and kube-system health.
4. **When `App Service` wins.** Standard HTTP web applications, portals, and REST APIs with steady traffic where always-warm instances, built-in deployment slots (instant VIP swap), and minimal container/orchestrator ceremony maximize team velocity.
5. **Azure Functions pitfalls & production plans.** Basic Consumption plans introduce cold-start latency spikes, lack VNet private networking, and can overwhelm unpooled downstream databases on sudden bursts; sustained 24/7 high-RPS workloads also cost more per invocation than warm containers. Use **Flex Consumption** (with always-ready baselines) or **Functions Premium** when VNet integration and predictable warm latency are required.

### Part B: Scenario Model Answers

1. **Right-Sizing Compute for a 12-Person Team**:
   - **Recommendation**: Standardize all three workloads onto **Azure Container Apps (`ACA`)** inside one VNet-integrated Container Apps Environment: APIs run as HTTP-scaled apps (`minReplicas >= 2` across AZs for zero cold start), queue workers run with `KEDA` `Service Bus` queue-length scalers (`minReplicas = 1..2`, bursting automatically at top-of-hour), and the nightly task runs as an **`ACA` Scheduled Job**.
   - **Why & Tradeoff**: One container deployment model with zero Kubernetes upgrade toil. Move to **`AKS`** later only if the team needs custom node hardware/GPUs, DaemonSets, or grows into a multi-team platform where direct cluster bin-packing saves significant compute spend.
2. **Serverless Burst Melts the Database**:
   - **Root Cause**: Unbounded synchronous fan-out (`300` Function instances opening hundreds of direct TCP connections) saturated PostgreSQL's connection/memory ceiling.
   - **Redesign**: (1) Decouple ingestion: accept webhooks rapidly into **Service Bus** (or **Event Hubs**) and return `202 Accepted`; (2) cap consumer concurrency (`maxConcurrentCalls` / bounded `KEDA` max replicas) so workers drain the queue at a pace the database handles effortlessly; and (3) enable **`PgBouncer`** connection pooling in front of PostgreSQL.

---

## Section 03: Networking, Ingress, and Private Connectivity

### Part A: Active Recall Answers

1. **Ingress matrix.** **Front Door** = Global L7 HTTP Anycast edge (split-TCP, CDN, WAF, cross-region routing). **Application Gateway** = Regional L7 reverse proxy/WAF inside a VNet. **`APIM`** = API product gateway (auth, tenant rate limits/quotas, versioning, transformations). **Load Balancer** = Regional L4 TCP/UDP pass-through VIP.
2. **Avoiding proxy bloat & dark origins.** Every extra L7 hop adds latency, TLS overhead, cost, and config drift. **Front Door Premium** can connect directly into a regional backend's internal Load Balancer / ingress over **Azure Private Link**, keeping regional VNets free of public IPs without needing a redundant middle Application Gateway.
3. **Private Link vs VNet Peering.** VNet Peering breaks when enterprise customers have overlapping `RFC 1918` CIDRs (`10.0.0.0/16`) and exposes broad L3 routing. **Private Link** NAT-translates traffic cleanly across identical CIDRs, allows strictly unidirectional customer-to-provider connections, and scopes access to one approved resource.
4. **Split-horizon `privatelink.*` DNS.** Public DNS aliases `service.domain` via `CNAME` to `service.privatelink.domain`. Inside the VNet, a linked **Private DNS Zone** for `privatelink.domain` resolves that record to the local Private Endpoint IP (`10.0.2.8`), while the client still sends the original public hostname in TLS SNI and HTTP `Host` headers.
5. **Outbound `SNAT` exhaustion.** Default Load Balancer outbound rules preallocate a fixed slice of SNAT ports per node; unpooled outbound socket churn to one external `IP:Port` exhausts a busy node's slice while other nodes sit idle. Fix **both** by pooling singleton `HttpClient` connections in code and attaching a subnet **Azure NAT Gateway** (dynamic ~64K ports/IP pool).

### Part B: Scenario Model Answers

1. **Zero-Public-Internet Bank Onboarding**:
   - Expose your regional stamp's Internal Standard Load Balancer behind an **Azure Private Link Service (`PLS`)** (with dedicated NAT subnet IPs, so both sides using `10.0.0.0/16` never conflict).
   - The bank creates a **Private Endpoint** in their VNet (`10.0.2.x`), which you approve on the control plane, plus a `privatelink` Private DNS record so TLS hostnames match cleanly.
   - Traffic flows unidirectionally (Bank -> SaaS only) over the Azure backbone; locking down internet egress via NSGs in the bank's subnet ensures bank VMs can reach *only* their approved resource endpoint, blocking tenant-hopping data exfiltration.
2. **The Broken Partner Storage Lookup (`NXDOMAIN`)**:
   - **Why it broke**: Because the vendor happened to attach a Private Endpoint to `stvendor` inside *their* own network, Azure public DNS aliases `stvendor.blob.core.windows.net` via `CNAME` to `stvendor.privatelink.blob.core.windows.net`. Your VNet has an authoritative Private DNS Zone linked for `privatelink.blob.core.windows.net` (containing only `stinternal`), so Azure DNS looks up `stvendor` there, misses, and returns `NXDOMAIN` instead of recursing to public DNS.
   - **Fix**: Enable **`Fallback to Internet` (`NxDomainRedirect`)** on your Private DNS Zone's Virtual Network Link so unresolved `privatelink.*` names fall back to public DNS resolution.

---

## Section 04: Entra ID, Managed Identities, and Key Vault

### Part A: Active Recall Answers

1. **App Object vs Service Principal.** The **Application Object (`appId`)** is the single global manifest in the developer's home tenant; a **Service Principal (`ObjectId`)** is the local projection created inside each tenant that uses the app. Azure RBAC role assignments always target the tenant-local **Service Principal `ObjectId`**.
2. **`actions` vs `dataActions`.** `Contributor` grants ARM control-plane `actions` (manage/delete the resource envelope) but **no** `dataActions` (read secrets, blobs, or documents). Data access requires explicit data-plane RBAC roles such as `Key Vault Secrets User` or `Storage Blob Data Reader`.
3. **`UAMI` + Workload Identity Federation.** A **User-Assigned Managed Identity** has an independent lifecycle, so RBAC stays intact across blue/green compute replacements. On `AKS`, **Workload Identity Federation** exchanges pod-scoped Kubernetes ServiceAccount OIDC tokens directly with Entra ID so pods on a shared node do not share a single VM-wide `IMDS` identity.
4. **Singleton explicit credentials.** Creating `DefaultAzureCredential` per request bypasses MSAL's in-memory token cache (causing `HTTP 429` Entra/`IMDS` throttling) and runs managed identity probing in `0-retry` fail-fast mode (with risk of unintended fallback on dirty hosts). A **singleton `ManagedIdentityCredential` / `WorkloadIdentityCredential`** caches tokens across threads, retries transiently, and refreshes proactively at `RefreshOn`.
5. **Envelope Encryption.** Workers wrap/unwrap a symmetric `256-bit` Data Encryption Key (`DEK`) once per batch/window via Key Vault (using a **versionless key URI** on write and storing the **versioned `KeyId`** in ciphertext metadata for read), perform bulk `AES-GCM` encryption locally in CPU RAM at zero Key Vault QPS, and bound in-memory `DEK` cache TTL (`e.g., 15m`) to honor customer revocation SLAs.

### Part B: Scenario Model Answers

1. **Customer-Managed Keys (`CMK`) with Zero-Downtime Autorotation**:
   - **Onboarding & Governance**: Require **Soft Delete** and **Purge Protection** on the customer's Key Vault (RBAC mode). Customer creates a **User-Assigned Managed Identity** in their tenant/subscription granted `Key Vault Crypto Service Encryption User` (`wrapKey`, `unwrapKey`, `get`) on that specific key, and registers the **versionless key URI** with your SaaS.
   - **Write & Read Paths**: Ingestion workers generate a local `AES-256-GCM` `DEK` every 5 minutes, call `wrapKey` against the **versionless URI** (automatically picking up rotated `v2`/`v3` keys with zero config edits), and store `(VersionedKeyId, WrappedDEK)` in the blob/record header. Readers unwrap using the exact `VersionedKeyId` from the header and cache `(VersionedKeyId, Hash(WrappedDEK)) -> PlaintextDEK` in RAM with a strict **15-minute TTL** so revoking customer vault RBAC halts decryption within 15 minutes.
2. **Auth Collapse + Confused Deputy Fix**:
   - **`429` Fix**: Register `WorkloadIdentityCredential` / `ManagedIdentityCredential` and downstream Azure SDK clients once in DI as **Singletons** so all `3,000 RPS` share cached tokens renewed quietly in the background at `RefreshOn`.
   - **Confused Deputy Fix**: Never fetch user-scoped resources using the service's omnipotent Managed Identity without enforcing user permissions. Either exchange the inbound user JWT via Entra **On-Behalf-Of (`OBO`)** so the downstream service enforces that user's identity, or explicitly authorize the user's tenant/object ACL before querying with a service identity.

---

## Section 05: Blob Storage, Relational Databases, and Caching

### Part A: Active Recall Answers

1. **`ZRS` vs `GRS`.** `ZRS` replicates **synchronously** across 3 Availability Zones (`RPO = 0` and transparent routing when one datacenter fails, even in unpaired regions). Plain `GRS` keeps only single-datacenter `LRS` in the primary region and copies **asynchronously** to a paired region, meaning a single-datacenter loss forces a regional failover that loses recent writes (`RPO > 0`).
2. **`ADLS Gen2` & Staged Blocks.** Enable Hierarchical Namespace (`ADLS Gen2`) for analytical lakes (`Parquet`/`Delta`) needing `O(1)` atomic directory renames and POSIX ACLs. `Stage Block` uploads uncommitted chunks invisibly in parallel, and `Commit Block List` atomically flips the visible blob pointer so readers never see partial files.
3. **`User Delegation SAS`.** With `allowSharedKeyAccess: false`, your service uses its Entra Managed Identity to fetch a short-lived `UserDelegationKey` (cached in memory) and signs narrow, time-bounded (`e.g., 15m`), single-blob **User Delegation SAS** URLs for direct client uploads/downloads without any shared master account key.
4. **Relational tiers (`General Purpose` vs `Business Critical` vs `Hyperscale`).** General Purpose uses remote `ZRS` storage; Business Critical replicates across local NVMe SSDs in an Always On quorum for lowest latency; **Hyperscale** decouples compute from a distributed log service and sharded `Page Servers` over blob storage, enabling `100+ TB` databases, constant-time backups, and rapid zero-copy read replicas.
5. **Managed Redis durability.** Cross-zone replication from a primary Redis shard to replica shards is **asynchronous (`RPO > 0`)**; if the primary AZ loses power, keys written milliseconds before failover can be lost. Keep durable truth in SQL/Cosmos/Storage.

### Part B: Scenario Model Answers

1. **Multi-Gigabyte Config Bundle Distribution**:
   - Store bundles in **`ZRS` Blob Storage**. The compiler reads the current manifest/blob `ETag`, uploads `600 MB` in parallel `8–16 MB` chunks via **`Stage Block`** (completely invisible to gateway readers), and commits via **`Commit Block List`** with **`If-Match: <previousETag>`** (or coordinates single-active compilation with a `30–60s` **Blob Lease** plus `ETag` verification).
   - If a second compiler raced, `Commit Block List` fails cleanly with `412 Precondition Failed` instead of corrupting or silently overwriting state; gateway pods receive an **Event Grid** notification (or poll `ETag` conditionally via `If-None-Match`) to swap the new snapshot in memory.
2. **Cache Stampede & Connection Starvation**:
   - **Mechanisms**: Synchronized key expiration triggered a classic **cache stampede** (`20,000` cold misses hitting PostgreSQL simultaneously), which in turn exhausted PostgreSQL's connection pool and starved login transactions.
   - **Fixes**: (1) Add random **TTL jitter** (`e.g., 55–65 min`) + `singleflight` request coalescing (or background proactive refresh before hard expiry) on Managed Redis; (2) place **`PgBouncer`** in front of PostgreSQL Flexible Server with separate connection pools/bulkheads so dashboard reads can never starve critical login writes, and route dashboard queries to a **Read Replica**.

---

## Section 06: Cosmos DB Partitioning, Consistency, and Change Feed

### Part A: Active Recall Answers

1. **SQL/PostgreSQL vs Cosmos DB.** Pick SQL/PostgreSQL for relational schemas, multi-table ACID joins, ad-hoc filters, and workloads fitting one primary (`+ Hyperscale / read replicas`). Pick **Cosmos DB** when you need elastic horizontal write sharding (`10K–1M+ writes/sec`), predictable `< 10 ms` keyed reads/writes, or turnkey active-active multi-region writes.
2. **Logical vs Physical Partitions & `RU` dilution.** Logical Partitions (`20 GB` limit unless using `HPK`) hash onto Physical Partitions (`50 GB` and `10,000 RU/s` hard limits). Container `RU/s` divides **evenly across all $P$ physical partitions ($R_{\text{total}} / P$)**, and physical splits **never auto-merge**, so past size/throughput spikes permanently increase $P$ and lower per-partition burst capacity.
3. **Hierarchical Partition Keys (`HPK`).** Defining a multi-level key like `["/tenantId", "/workspaceId", "/itemId"]` lets one mega-tenant's leaf items split across multiple physical partitions past `20 GB` and `10,000 RU/s`, while prefix queries (`WHERE c.tenantId = @t`) still route only to the few physical partitions holding that tenant rather than fanning out to the whole container.
4. **Point reads, indexing, and `TTL`.** A `ReadItem(id, pk)` point read bypasses the query parser (`1 RU` per `1 KB` vs `~3 RUs` for `SELECT`), custom Indexing Policies excluding unused JSON paths slash write `RU` amplification, and native **`TTL`** deletes expired documents in the background using leftover `RUs` for free.
5. **Consistency levels & `Session` token trap.** `Strong` does synchronous cross-region quorum commits (`2x` read `RUs`, cross-region write RTT); `Bounded Staleness` bounds lag within $(K, T)$ (`2x` read `RUs`, throttles writes if replication lags); **`Session`** (`1x` read `RU`) guarantees Read-Your-Writes via an `LSN` token (`x-ms-session-token`). If Pod A writes and Pod B serves the next read without receiving Pod A's `x-ms-session-token` via the client/header, Pod B can serve stale replica state.

### Part B: Scenario Model Answers

1. **Multi-Tenant Activity & Outbox Store**:
   - Configure a Zone-Redundant Cosmos DB container in **`Session` consistency** (propagating `x-ms-session-token` on interactive API responses) with a 3-level **Hierarchical Partition Key `["/tenantId", "/workspaceId", "/eventId"]`** so the 15 Fortune 100 tenants (`150 GB`, `15K RU/s` each) span multiple physical partitions cleanly while small tenants pack efficiently and prefix queries stay targeted.
   - Exclude large unqueried payload fields from the **Indexing Policy**, enable **`90-day` container `TTL`** (plus `"isDeleted": true` soft-deletes for explicit removals), use single-partition `TransactionalBatch` where multi-item atomic updates are needed, and run **`ChangeFeedProcessor`** workers to stream every committed mutation into Azure AI Search / downstream queues with zero dual-write risk.
2. **Mystery `429`s at `12%` Utilization**:
   - **60-Second Diagnosis**: Check Azure Monitor **`NormalizedRUConsumption` split by `PartitionKeyRangeId`** (plus top partition keys in diagnostic logs). One physical partition sits at `100%` while the rest sit near `0%` (for instance, `10` physical partitions give each partition only `50,000 / 10 = 5,000 RU/s`, and one hot key is demanding `6,000 RU/s`).
   - **Why slight `RU` bumps fail & Permanent Fix**: Raising `50K -> 60K RU/s` wastes `9x` unused `RUs` across idle partitions (and past `10K * P` merely triggers more splits). Migrate the container to a **Hierarchical Partition Key** (or higher-cardinality key) and cache hot repeated reads in memory / Managed Redis.

---

## Section 07: Messaging: Event Hubs, Service Bus, and Event Grid

### Part A: Active Recall Answers

1. **Three-way comparison.** **Event Hubs** = replayable partitioned append log with client-owned offsets for high-volume telemetry streams. **Service Bus** = transactional message broker with broker-owned per-message locks, `DLQ`, dedup, and `SessionId` FIFO for commands/workflows. **Event Grid** = serverless CloudEvents router pushing/pulling discrete state-change notifications.
2. **Event Hubs consumer mechanics.** At most one active worker per partition per Consumer Group (`partition count` caps parallelism). `EventProcessorClient` uses Blob Leases plus a monotonic AMQP **`OwnerLevel` (epoch)** that immediately disconnects stale zombie consumers on rebalance. Always checkpoint **after** flushing a micro-batch to the downstream sink.
3. **Service Bus `Peek-Lock` renewal trap.** By default, `ServiceBusProcessor` auto-renews message locks for **`5 minutes` (`MaxAutoLockRenewalDuration`)**. At minute 5, the broker lock expires, a second worker receives and runs the same job, and the first worker fails with `MessageLockLost` at minute 8. Raise `MaxAutoLockRenewalDuration`, split long jobs into short idempotent saga steps, and pass cancellation tokens.
4. **Message Sessions (`Sequential Convoy`).** Setting `RequiresSession = true` and `SessionId = tenantId` lets Service Bus grant one worker an exclusive lock on all queued messages for `"tenant-A"` in strict FIFO order while sibling workers concurrently process thousands of other `SessionId`s on the same queue.
5. **Large payloads (`Claim-Check`).** Upload the `40 MB` PDF to **ZRS Blob Storage** and send only the compact metadata + blob reference URI inside the Service Bus message.

### Part B: Scenario Model Answers

1. **IoT Telemetry + Command Dispatch**:
   - **Ingestion, Replay & Lake (`Event Hubs` + `Capture`)**: Route the `400,000/sec` sensor stream into **Azure Event Hubs** with separate Consumer Groups (`cg-anomaly`, `cg-ml-replay` with 7-day retention) and enable **Event Hubs Capture** to write compressed Parquet files straight into `ZRS ADLS Gen2`.
   - **Factory Shutoff Workflows (`Service Bus` Premium with Sessions)**: Publish confirmed anomaly commands to **Service Bus** (`MessageId = anomalyId` for dedup, `SessionId = factoryId` for strict per-factory ordering, `Peek-Lock` retries for transient ERP hiccups, and **`$DeadLetterQueue`** isolation for malformed commands). Event Hubs lacks per-message `DLQ` and fine-grained `SessionId` locking; Service Bus would be prohibitively expensive and slow at `400K/sec` raw telemetry.
2. **Stalled Partition vs Duplicate Execution**:
   - **Team A (Event Hubs)**: Because a partitioned log tracks one offset cursor per partition, throwing on message `#1` halts the entire partition behind it; transactional per-item invoices belong on **Service Bus** (with native `$DeadLetterQueue`), or the stream consumer must catch permanent validation errors and write poison items to a dedicated dead-letter sink before advancing the offset.
   - **Team B (Service Bus)**: Their 6-minute jobs exceeded the default 5-minute `MaxAutoLockRenewalDuration`; configure renewal above worst-case execution time, break VM provisioning into short async step transitions, and make downstream ARM/DB writes idempotent.

---

## Section 08: Deployment Stamps, Safe Rollouts, and Observability

### Part A: Active Recall Answers

1. **`Subscription-per-Stamp` benefits.** (1) **Linear quota scaling**: ARM read/write buckets, Key Vault regional transaction ceilings, and networking quotas reset per subscription instead of contending globally. (2) **Hard blast-radius isolation**: a runaway script, policy mistake, or RBAC misassignment inside one stamp subscription cannot impact other stamps.
2. **Pooled vs Single-Tenant from one blueprint.** Because a stamp is a self-contained parameterized `Bicep`/`Terraform` module, you deploy the exact same template with multi-tenant routing for pooled SaaS stamps and deploy dedicated stamp instances (in your subscription or a customer **Managed Resource Group**) for regulated enterprise silos.
3. **Config and flags as code.** Flipping a global feature flag across all regions simultaneously bypasses canary bake gates and causes instant global outages if the new code path has a bug or load regression; flags and IaC must roll out stamp-by-stamp across the exact same **`SDP` rings** as binaries.
4. **Trustworthy `SDP` promotion gates.** Time alone passes on idle weekend canaries. Add (1) a **minimum request-volume threshold** (backed by continuous synthetic canary transactions exercising critical paths) and (2) **multi-window SLO error/latency burn-rate checks** wired to automatic rollback.
5. **Four `KQL` selectivity rules.** (1) Filter **`Timestamp` first** to prune columnar shards; (2) use case-sensitive **`==` and `has`** (whole-token inverted index) instead of `=~` or `contains`; (3) pre-filter `dynamic` JSON columns with **`has`** before calling `parse_json`; (4) place the **smaller table on the left** of `join` (or use `lookup`).

### Part B: Scenario Model Answers

1. **Global `SDP` Rollout Pipeline**:
   - **Rings**: `Ring 0` (`Canary` stamp with synthetic load) -> `Ring 1` (`AZ 1` of 1 small prod stamp, then `AZ 2`, then `AZ 3` sequentially) -> `Ring 2` (2 medium stamps in non-paired / independent regions) -> `Ring 3 & 4` (remaining fleet waves, keeping primary and failover regions separated by **`>= 24 hours`**).
   - **Scope & Gates**: Bundle container image digests, `Bicep` specs, and **Azure App Configuration** flag rollouts under one pipeline where every ring transition requires `BakeTime >= 12–24h`, `SampleCount >= N`, and zero Kusto/Azure Monitor SLO burn alerts, automatically reverting to the prior immutable digest on breach.
2. **Slow Incident Triage & Hung Threads**:
   - **SDK Client Fix**: Default `Azure.Core` HTTP `Retry.NetworkTimeout` (`100s` x `4` tries `> 400s`) stalled threads on blackholed storage sockets; tighten per-try `NetworkTimeout` (`2–3s`), pass a bounded per-request `CancellationToken`, and ensure clients are singletons.
   - **`KQL` Fix**: Rewrite to prune time and term indexes *before* JSON parsing: `Logs | where Timestamp > ago(1h) | where Body has "contoso" | where parse_json(Body).TenantId == "contoso"`.

---

## Section 09: Capstone: End-to-End Azure System Design

### Part A: Active Recall Answers

1. **60-Minute interview structure.** (1) Clarify functional scope, scale, latency, `RPO/RTO`, and security constraints (`5m`); (2) Back-of-the-envelope QPS, bandwidth, storage, and stamp math (`5m`); (3) High-level Control Plane vs Regional Data Plane Stamp sketch (`10m`); (4) Deep dive into data partitioning, streaming, and ingress (`20m`); (5) Failure modes, `SDP` rollouts, and tradeoff defense (`15m`).
2. **Control vs Data Plane static stability.** Never read Control Plane APIs or central relational databases synchronously on Data Plane requests; compile tenant config/rules asynchronously into stamp-local **`ZRS` Blob snapshots + Event Grid/queue deltas** cached in worker RAM so stamps survive a complete Control Plane outage.
3. **Polyglot persistence vs simplicity.** Combining PostgreSQL (relational accounts/billing), Cosmos DB (high-write partitioned operational state), and `ZRS ADLS Gen2` (cheap Parquet cold archive) fits high-scale SaaS where no single engine handles all three well; at early/moderate scale (`< 5K writes/sec`), starting with PostgreSQL + `ZRS` Blob Storage avoids operating Cosmos DB prematurely.
4. **Dark regional stamp networking.** Public users enter **Azure Front Door Premium + WAF** (tunneling via Private Link to the stamp's Private Link Service), enterprise VNets connect via customer **Private Endpoints** to that same Private Link Service, internal PaaS stores use Private Endpoints, and outbound webhooks egress via **Azure NAT Gateway** with pooled HTTP sockets.
5. **Active-Passive vs Active-Active DR.** **Active-Passive** avoids multi-region write conflicts and halves idle compute cost (using `ZRS` locally for `RPO = 0` on zone loss, and async cross-region replication with `RPO > 0` / minutes `RTO` for full region loss). **Active-Active** gives instant Front Door failover and local write latency globally, at the cost of cross-region conflict resolution (`Cosmos DB` LWW/CRDTs or home-stamp tenant pinning) and higher multi-region baseline spend.

### Part B: Scenario Model Answers

1. **Multi-Region Enterprise AI Gateway & Audit Platform (`40,000 RPS`)**:
   - **Edge & Private Connectivity**: **Azure Front Door Premium + WAF** globally, plus regional **Private Link Services** for bank VNet Private Endpoints, routing into regional **Deployment Stamps** (`1 Subscription per Stamp` in US and EU geographies).
   - **Gateway & Token Quotas**: **AKS** (or **APIM** + **Container Apps** for custom streaming proxy logic) authenticating via singleton **Workload Identity**, enforcing per-tenant sliding-window token/minute quotas in **Zone-Redundant Azure Managed Redis**, and load-balancing across regional/cross-region **Azure OpenAI** PTU/pay-go pools with tight per-try timeouts and circuit breakers.
   - **Audit & Analytics (`Zero Data Loss` + `CMK`)**: Gateways publish audit records synchronously (`acks=all` / zone-redundant quorum) to **Azure Event Hubs**; workers encrypt batches using cached `15-minute` **Envelope Encryption `DEK`s** wrapped by customer **Key Vault** versionless `CMK` URIs and write immutable WORM-locked Parquet files to **`ZRS ADLS Gen2`** (`7-year` lifecycle tiering), while streaming usage counters into **Azure Data Explorer (`Kusto`)** / **Cosmos DB (`HPK` by `tenantId / appId / day`)** for real-time cost dashboards. Tenant accounts, API policies, and billing live in **PostgreSQL Flexible Server (`PgBouncer`)** pushed asynchronously to stamp memory caches.
2. **8-Week, 5-Engineer v1 Scope Cut (`200 RPS`, 50 Tenants)**:
   - **What to Simplify Immediately**: Run **1 regional multi-AZ deployment** (plus async backup to a second region) instead of multi-stamp fleets; replace `AKS` + `Cosmos DB` + `Kusto` with **Azure Container Apps**, **PostgreSQL Flexible Server** (handling both tenant config and `200 RPS` partitioned usage aggregations easily), **Managed Redis** for token rate limits, and **Event Hubs Capture -> `ZRS` Blob Storage** for durable audit logs.
   - **What NOT to Cut in v1**: Keep **Availability Zones (`ZRS`)**, **Managed Identities + Key Vault** (zero static secrets), **Private Link readiness**, **Control/Data Plane logical separation**, and **cloud-agnostic config** because retrofitting security, secretless auth, and private networking onto enterprise pilot customers later is painful, whereas splitting `Container Apps -> AKS` or `Postgres -> Cosmos DB / Stamps` when traffic grows `100x` is straightforward behind clean service boundaries.
