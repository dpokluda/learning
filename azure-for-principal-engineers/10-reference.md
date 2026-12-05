# 10: Reference: Service Matrices, Limits, Failure Modes, and Links

Use this module as a 15-minute pre-interview refresher.
It distills the architectural decision tables, order-of-magnitude platform boundaries, and high-signal Azure production failure modes from Modules 01 through 09.

---

## 1. Rapid service selection matrices

### Compute Hosting ([Module 02](./02-compute-hosting-and-execution-models.md))

| Service | Reach For It When... | Avoid / Watch Out When... |
| --- | --- | --- |
| **Azure Container Apps (`ACA`)** | Default for containerized microservices, APIs, and `KEDA` queue/stream workers **without** managing K8s clusters. | You need custom K8s Operators, DaemonSets, eBPF/raw L4 networking, or complex multi-SKU node bin-packing. |
| **Azure Kubernetes Service (`AKS`)** | Large multi-service platforms, custom node pools/GPUs, DaemonSets, strict tail-latency streaming, or cloud portability. | Small team (`< 8-10` engineers) building a handful of standard APIs where cluster upgrade/CNI ops is pure overhead. |
| **Azure App Service** | Straightforward always-warm web apps, portals, and HTTP APIs needing zero-downtime deployment-slot swaps. | Polyglot container meshes or fine-grained scale-to-zero event workers. |
| **Azure Functions** | Bursty event glue, webhooks, timers, and lightweight `Durable Functions` workflows (use **Flex Consumption** or **Premium** for VNet/no cold start). | Sustained 24/7 high-QPS streaming (costly vs warm containers) or unbounded fan-out into unpooled SQL databases. |
| **VM Scale Sets (`VMSS`)** | Custom OS kernels, specialized network/storage appliances, or lift-and-shift workloads. | Standard cloud-native services where OS patching and image baking slow delivery. |

### Ingress, Routing, and API Gateways ([Module 03](./03-networking-ingress-and-private-connectivity.md))

| Service | Scope & Layer | Primary Role in System Design |
| --- | --- | --- |
| **Azure Front Door (`AFD`)** | Global L7 (HTTP/HTTPS Anycast) | Global edge entry point: split-TCP TLS termination, CDN caching, global WAF, cross-region failover, and Private Link origin tunneling. |
| **Traffic Manager** | Global DNS | Only when routing **non-HTTP** protocols globally via DNS health checks (DNS TTL delays failover vs Front Door). |
| **Application Gateway** | Regional L7 (VNet) | Regional HTTP reverse proxy + WAF inside a single VNet when global Front Door or custom K8s ingress is not handling L7 routing. |
| **API Management (`APIM`)** | L7 API Facade | External/partner B2B API product layer: JWT/OAuth validation, per-tenant rate limits/quotas, versioning, and LLM token gateways. |
| **Azure Load Balancer** | Regional L4 (TCP/UDP) | High-throughput, sub-millisecond pass-through VIP for TCP/UDP flows and internal Private Link Service backends. |

### Stateful Storage and Databases ([Modules 05](./05-storage-relational-databases-and-caching.md) & [06](./06-cosmos-db-partitioning-consistency-and-change-feed.md))

| Service | Data Model & Consistency | Sweet Spot | Key Design Guardrail |
| --- | --- | --- | --- |
| **Blob Storage / `ADLS Gen2`** | Strongly consistent (`CP`) object & hierarchical lake store | Raw archives (`Parquet`), large media/Claim-Check files, atomic config snapshots | Prefer **`ZRS`** (`RPO = 0` across 3 AZs, works in unpaired regions) over plain `GRS`; use `Stage Block` + `Commit Block List` and `User Delegation SAS`. |
| **PostgreSQL Flexible Server / Azure SQL** | Relational `ACID` (`B+Tree`, joins, foreign keys) | SaaS control planes, billing, orders, accounts (`Hyperscale` up to `100+ TB` + fast read replicas) | Enforce **connection pooling (`PgBouncer`)** so autoscaled pods/functions never exhaust database connections. |
| **Azure Managed Redis** | Clustered in-memory key-value / data structures (`async` replica copy) | Sub-ms cache-aside, session state, sliding-window rate limiters | Cross-zone failover is **async (`RPO > 0`)**; add TTL jitter + stampede coalescing, and never treat Redis as sole durable truth. |
| **Azure Cosmos DB (NoSQL)** | Horizontally partitioned document store (`5` consistency levels) | High-write operational state, `< 10 ms` point lookups, turnkey multi-region replication | Use **Hierarchical Partition Keys (`HPK`)**, **Point Reads** over queries, trimmed **Indexing Policies**, and propagate `x-ms-session-token`. |
| **Azure Data Explorer (`Kusto`)** | Immutable columnar + inverted term-index engine | High-volume operational logs, security telemetry, time-series analytics (`KQL`) | Append-only analytical store (not for OLTP row updates); filter `Timestamp` first and use `has`/`==`. |

### Asynchronous Messaging ([Module 07](./07-messaging-event-hubs-service-bus-and-event-grid.md))

| Service | Mental Model | Choose It When You Need... |
| --- | --- | --- |
| **Azure Event Hubs** | Partitioned append-only commit log (Kafka-compatible) | `100K–1M+ events/sec` telemetry ingestion, independent replayable consumer groups, and zero-code **Capture to Parquet**. |
| **Azure Service Bus** | Transactional enterprise message broker | Per-job **`Peek-Lock`**, poison isolation via **`$DeadLetterQueue`**, broker **`MessageId` dedup**, and per-tenant **`SessionId` FIFO**. |
| **Azure Event Grid** | Serverless reactive CloudEvents router | Discrete state-change notifications (`BlobCreated`, `CertificateNearExpiry`) pushed to webhooks or pulled without idle polling. |

---

## 2. Key architectural boundaries and scaling limits

These order-of-magnitude platform boundaries shape how Azure systems partition data, isolate tenants, and handle failover:

| Boundary | Order-of-Magnitude Rule | Why It Shapes Architecture |
| --- | --- | --- |
| **Availability Zone RTT** | **`< 2 ms`** inside a region vs **`20–150 ms`** cross-region | Synchronous `RPO = 0` quorum writes work cleanly across **3 AZs**, whereas cross-region DR is normally asynchronous (`RPO > 0`). |
| **Modern Unpaired Regions** | Newer regions (`italynorth`, `polandcentral`, `spaincentral`) have **3 AZs and NO pair** | Never hardcode reliance on platform-paired regions or `GRS`; use **`ZRS`** locally + explicit multi-region topology. |
| **Subscription Quotas** | ARM token buckets & Key Vault regional caps apply **per Subscription** | Isolate each **Deployment Stamp** into its own **Azure Subscription** so quotas scale linearly and blast radius stays bounded. |
| **Key Vault Throughput** | Hundreds to low thousands of HSM ops/sec per vault (with regional subscription caps) | Never call Key Vault per request; use **Envelope Encryption** (`KEK` wraps cached in-memory `AES-GCM` `DEK`s). |
| **Outbound `SNAT` Ports** | Static Load Balancer rules slice ports per VM; **NAT Gateway** pools **~64K ports/IP** dynamically | Combine singleton HTTP connection pooling with a subnet **Azure NAT Gateway** to prevent single-node outbound timeouts. |
| **Cosmos DB Partitions** | **`20 GB`** per Logical Partition; **`50 GB` & `10,000 RU/s`** per Physical Partition ($R_{\text{total}} / P$) | Physical splits never auto-merge (historical spikes dilute `RU/s` per partition); use **Hierarchical Partition Keys (`HPK`)** for large tenants. |
| **Service Bus Locks & Size** | `Peek-Lock` auto-renews for **`5 min` by default**; compact messages (`<= 256 KB–1 MB`) perform best | Configure renewal/timeouts explicitly on long jobs, and offload multi-MB payloads to Blob Storage (**Claim-Check**). |

---

## 3. High-signal Azure production failure modes & fixes

| Symptom in an Interview or Postmortem | Underlying Azure Root Cause | Clean Principal Fix |
| --- | --- | --- |
| **Entra / `IMDS` returns `HTTP 429`, or transient host blips cause auth failures** | Creating `DefaultAzureCredential` / `ManagedIdentityCredential` per request (bypassing MSAL cache) or running in `0-retry` probe mode. | Register explicit **`ManagedIdentityCredential` / `WorkloadIdentityCredential`** and SDK clients as **Singletons** (proactive `RefreshOn` caching, [Module 04](./04-entra-id-managed-identities-and-key-vault.md)). |
| **CI/CD deployments fail with ARM `HTTP 429` across a shared subscription** | Fleet monitoring agents or operators are polling hundreds of ARM `GET` URLs in tight loops, draining subscription read buckets. | Replace ARM polling with **Azure Resource Graph (`ARG`)** queries or **Event Grid** resource notifications, and split stamps into separate subscriptions ([Module 01](./01-azure-hierarchy-regions-and-arm-fundamentals.md)). |
| **Outbound HTTPS calls time out on 1 AKS node while 29 other nodes are healthy** | Unpooled `HttpClient` churn exhausted that single VM's static Load Balancer **SNAT port preallocation**. | Pool outbound `HttpClient` sockets as singletons and attach an **Azure NAT Gateway** to the egress subnet ([Module 03](./03-networking-ingress-and-private-connectivity.md)). |
| **VNet reaches its own Private Endpoint Storage fine, but gets `NXDOMAIN` on a partner's public Storage Account** | VNet links `privatelink.blob.core.windows.net`, and the partner's account has a Private Endpoint in *their* VNet (aliasing public DNS to `privatelink.*`). | Enable **`Fallback to Internet` (`NxDomainRedirect`)** on the Private DNS Zone's VNet link ([Module 03](./03-networking-ingress-and-private-connectivity.md)). |
| **Cosmos DB throws `HTTP 429` even though total container `RU` chart sits at `15%`** | Hot partition key (`NormalizedRUConsumption = 100%` on one `PartitionKeyRangeId`), exacerbated by $R_{\text{total}} / P$ dilution across physical partitions. | Redesign partition key using **Hierarchical Partition Keys (`HPK`)** so tenant load spreads across physical partitions ([Module 06](./06-cosmos-db-partitioning-consistency-and-change-feed.md)). |
| **Users occasionally see stale data right after saving in a Cosmos DB `Session`-consistency web app** | Stateless API Pod B served the read without receiving the `x-ms-session-token` returned by API Pod A's write. | Round-trip **`x-ms-session-token`** via response/request headers or client session state across stateless API instances ([Module 06](./06-cosmos-db-partitioning-consistency-and-change-feed.md)). |
| **Background Service Bus job runs twice concurrently and throws `MessageLockLost`** | Job exceeded default 5-minute **`MaxAutoLockRenewalDuration`**, expiring the broker `Peek-Lock` while the first worker was still running. | Break work into shorter idempotent saga steps, tune `MaxAutoLockRenewalDuration`, and enforce idempotency/fencing on downstream writes ([Module 07](./07-messaging-event-hubs-service-bus-and-event-grid.md)). |
| **Canary deployment passes overnight bake with `0%` errors, then breaks production Monday morning** | Time-only promotion gate passed on near-zero weekend traffic (or someone flipped a global feature flag outside ring rollout). | Gate `SDP` rings on **both bake duration AND minimum request volume** (backed by synthetic canary probes), and roll flags out ring-by-ring ([Module 08](./08-deployment-stamps-safe-rollouts-and-observability.md)). |

---

## 4. `KQL` triage mental model ([Module 08](./08-deployment-stamps-safe-rollouts-and-observability.md))

1. **Filter `Timestamp` on line 1** (`where Timestamp between (ago(30m) .. now())`) to prune columnar extents before touching data.
2. **Use `==` and `has` (whole-token inverted index)** instead of `=~` or substring `contains`.
3. **Pre-filter `dynamic` JSON columns with `has "value"`** before calling `parse_json(...)` or extracting nested fields.
4. **Put the smaller table on the left of `join`** (or use `lookup`), and use `arg_max(Timestamp, *) by EntityId` to pick the latest state per entity.

---

## 5. Official documentation links

1. **Azure Well-Architected Framework (Regions, AZs, & Safe Deployments)**: [https://learn.microsoft.com/azure/well-architected/](https://learn.microsoft.com/azure/well-architected/)
2. **Choose an Azure Compute Service (Architecture Center)**: [https://learn.microsoft.com/azure/architecture/guide/technology-choices/compute-decision-tree](https://learn.microsoft.com/azure/architecture/guide/technology-choices/compute-decision-tree)
3. **Comparing Azure Container Apps with AKS & Other Options**: [https://learn.microsoft.com/azure/container-apps/compare-options](https://learn.microsoft.com/azure/container-apps/compare-options)
4. **Load-Balancing Options in Azure (`Front Door`, `App Gateway`, `LB`)**: [https://learn.microsoft.com/azure/architecture/guide/technology-choices/load-balancing-overview](https://learn.microsoft.com/azure/architecture/guide/technology-choices/load-balancing-overview)
5. **Azure Private Link & Split-Horizon DNS Configuration**: [https://learn.microsoft.com/azure/private-link/private-endpoint-dns](https://learn.microsoft.com/azure/private-link/private-endpoint-dns)
6. **SNAT Port Scaling with Azure NAT Gateway**: [https://learn.microsoft.com/azure/nat-gateway/nat-gateway-snat](https://learn.microsoft.com/azure/nat-gateway/nat-gateway-snat)
7. **Managed Identities & `Azure.Identity` Production Best Practices**: [https://learn.microsoft.com/dotnet/azure/sdk/authentication/best-practices](https://learn.microsoft.com/dotnet/azure/sdk/authentication/best-practices)
8. **Azure Key Vault Throttling & Envelope Encryption Guidance**: [https://learn.microsoft.com/azure/key-vault/general/overview-throttling](https://learn.microsoft.com/azure/key-vault/general/overview-throttling)
9. **Azure Storage Redundancy (`LRS`, `ZRS`, `GRS`, `GZRS`)**: [https://learn.microsoft.com/azure/storage/common/storage-redundancy](https://learn.microsoft.com/azure/storage/common/storage-redundancy)
10. **Azure SQL Database Service Tiers & Hyperscale Architecture**: [https://learn.microsoft.com/azure/azure-sql/database/service-tiers-sql-database-vcore](https://learn.microsoft.com/azure/azure-sql/database/service-tiers-sql-database-vcore)
11. **Partitioning & Hierarchical Partition Keys in Cosmos DB**: [https://learn.microsoft.com/azure/cosmos-db/hierarchical-partition-keys](https://learn.microsoft.com/azure/cosmos-db/hierarchical-partition-keys)
12. **Consistency Levels in Azure Cosmos DB**: [https://learn.microsoft.com/azure/cosmos-db/consistency-levels](https://learn.microsoft.com/azure/cosmos-db/consistency-levels)
13. **Compare Azure Event Grid, Event Hubs, and Service Bus**: [https://learn.microsoft.com/azure/service-bus-messaging/compare-messaging-services](https://learn.microsoft.com/azure/service-bus-messaging/compare-messaging-services)
14. **Deployment Stamps Pattern (Azure Architecture Center)**: [https://learn.microsoft.com/azure/architecture/patterns/deployment-stamp](https://learn.microsoft.com/azure/architecture/patterns/deployment-stamp)
15. **Kusto Query Language (`KQL`) Performance Best Practices**: [https://learn.microsoft.com/kusto/query/best-practices](https://learn.microsoft.com/kusto/query/best-practices)
