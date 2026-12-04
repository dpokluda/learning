# 11: Capstone: Designing `Microsoft.Meridian` End to End

Across Modules 01 through 10 we examined each layer of Azure's internal engineering machinery separately: ARM's regional token-bucket front door, declarative RP idempotency and `HTTP 202` `Azure-AsyncOperation` contracts, Entra ID Service Principals and resilient `ManagedIdentityCredential` caching, Key Vault's weighted 10-second HSM budgets and versionless `CMK` envelope encryption, Private Link `privatelink.*` split-horizon DNS and NAT Gateway `SNAT` pools, `ZRS` staged Block Blobs and User Delegation SAS, Cosmos DB's `50 GB / 10K RU` physical splits and Hierarchical Partition Keys, Event Hubs vs Service Bus Sessions, `SDP` deployment stamps, Sovereign Cloud endpoint injection, and `Azure.Core` / `KQL` operations.

In a Principal architecture review or system-design loop at Microsoft, your job is to **compose all ten layers into a single coherent service without hidden quota cliffs, single-AZ failure modes, or control-plane/data-plane coupling**.
This capstone walks through the complete Principal blueprint for **`Microsoft.Meridian`**, traces both its Control Plane provisioning flow and its `800,000 events/sec` Data Plane hot path, and closes with an adversarial Principal Review Defense Matrix.

> **Prerequisite:** [Modules 01](./01-azure-fabric-hierarchy-and-arm-architecture.md) through [10](./10-azure-sdk-for-net-resiliency-and-kql-observability.md).

---

## 1. Requirements, SLAs, and quantitative Azure capacity sizing

Let us lock the functional and non-functional requirements for **`Microsoft.Meridian`** first (applying the 6-phase Principal methodology from [`../principal-software-engineer/Module 27`](../principal-software-engineer/27-system-design-methodology-and-architecture-reviews.md)):

1. **Functional Scope**:
   - Customers provision `Microsoft.Meridian/workspaces/{name}` and child `policies/{policyName}` declaratively via Bicep/ARM (`Standard` multi-tenant stamp tier or `Isolated` customer-hosted **Managed Resource Group** tier).
   - Enterprise customers optionally attach customer-owned **Private Endpoints** (blocking all public network ingress) and **Customer-Managed Keys (`CMK`)** in their own Key Vault / Managed HSM.
   - Customer workloads stream `800,000 security/compliance events/sec` (`1 KB` compressed average) across `8` global Azure regions (including `italynorth`, an **unpaired** 3-AZ region, and `usgovvirginia` in **Azure US Government**), evaluate active workspace policies in `< 50 ms`, query findings via portal/API, and receive ordered remediation webhooks.
2. **SLOs & Availability Posture**:
   - **Control Plane (`ARM RP`)**: `99.9%` availability (`PC / EC` strong consistency), `p99 < 250 ms` synchronous validation + `HTTP 201 / 202` `Azure-AsyncOperation` completion in `< 60s`.
   - **Data Plane (`Regional Stamps`)**: **`99.99%` availability (`PA / EL` statically stable)**, `RPO = 0` across single Availability Zone failures, `<= 15 minute` `CMK` revocation SLA.
3. **Azure Quota & Stamp Capacity Math**:
   - **Regional Load**: Average `100,000 events/sec` (`100 MB/s`) per region; peak `250,000 events/sec` (`250 MB/s`).
   - **Stamp Sizing (`Subscription-per-Stamp`)**: Each stamp hosts up to `2,500` workspaces inside its own dedicated Azure Subscription (`sub-meridian-{region}-stamp{NN}`), isolating ARM (`3,750` read burst / `3,000` write burst) and Key Vault (`5x` vault ceiling) subscription quotas cleanly (Modules 01, 04, & 09)[^stamps-arch].
   - **Cosmos DB Findings Store per Stamp**: Suppose one stamp holds `400 GB` of indexed active findings (`30-day TTL`) and needs `40,000 RU/s` peak. It spans $\max(\lceil 400 / 50 \rceil, \lceil 40{,}000 / 10{,}000 \rceil) = \mathbf{8\text{ physical partitions}}$, giving each physical partition `5,000 RU/s`. Using a 3-level **Hierarchical Partition Key `["/workspaceId", "/clusterId", "/findingId"]`** allows a mega-tenant workspace with `80 GB` of findings to span multiple physical partitions seamlessly without hitting the `20 GB` single-logical-partition wall (Module 07)[^cosmos-hpk]!

---

## 2. End-to-end Azure architecture (`Control Plane` vs `Dark Cellular Data Plane`)

```
                    [ Customer Bicep / Terraform / Portal ]
                                      |
              (1. PUT .../providers/Microsoft.Meridian/workspaces/ws-01)
                                      v
      +-----------------------------------------------------------------------+
      | AZURE RESOURCE MANAGER (Regional Front Door: AuthN, RBAC, Policy,     |
      |   200-Write / 250-Read Token Bucket, mTLS Client-Cert Forwarding)     |
      +-------------------------------|---------------------------------------+
                                      v (mTLS Only)
      +-----------------------------------------------------------------------+
      | MERIDIAN RP CONTROL PLANE (Zonal Pods + Cosmos DB Session + ChangeFeed)|
      |  * Persists provisioningState="Accepted" + ETag, returns 201 +        |
      |    Azure-AsyncOperation + Retry-After: 10                             |
      |  * Enqueues Saga to Service Bus Premium (SessionId = workspaceId)     |
      +-------------------------------|---------------------------------------+
                                      | (Async Snapshot + Delta Hydration; ZERO Sync Data-Plane Calls!)
======================================|========================================
                                      v
      +-----------------------------------------------------------------------+
      | REGIONAL DATA PLANE STAMP (Dedicated Sub: sub-meridian-weu-stamp01)   |
      |   * Deployed across AZ 1, AZ 2, AZ 3 (Zero Paired-Region Assumption!) |
      |                                                                       |
      |  [ Roaming Agents ] -> [ Azure Front Door Premium + WAF ] \           |
      |                                                            v          |
      |  [ Customer VNet PE ] ===(Azure Backbone)===> [ Private Link Service ]|
      |                                                       |               |
      |                                                       v               |
      |                                      [ Internal Standard LB -> AKS ]  |
      |                                      (Workload Identity UAMI, Local   |
      |                                       RAM Policy Snapshot + Cached    |
      |                                       CMK DEKs, Singleton Azure.Core) |
      |                                       /               |               \
      |          (800K/s AMQP Stream)        /     (HPK Point/Prefix)          \ (Outbound Webhooks)
      |                   v                 v                 v                 v
      |     [ Event Hubs Premium ]   [ ZRS ADLS Gen2 ]  [ Cosmos DB ZRS ]  [ NAT Gateway ]
      |     (64 Partitions, Epoch     (Staged Blocks,    (HPK: ws/cluster   (4 Public IPs =
      |      Owners + Parquet Capture) User Deleg. SAS)   /id + ChangeFeed)  258K SNAT Ports)
      +-----------------------------------------------------------------------+
```

---

## 3. Tracing the two critical lifecycles

### Flow A: Asynchronous Workspace Provisioning (`PUT` -> `Service Bus Session` -> `Succeeded`)

1. ARM validates the caller's Entra token, `Microsoft.Meridian/workspaces/write` RBAC action, and customer Azure Policies, then forwards `PUT` over mTLS to Meridian's regional RP endpoint (Module 01).
2. Meridian verifies ARM's mTLS certificate, checks `If-Match` `ETag` preconditions (`412` on mismatch) and in-flight exclusivity (`409` if non-terminal), writes `provisioningState = "Accepted"` inside a Cosmos DB `TransactionalBatch`, and returns **`HTTP 201 Created`** in `40 ms` with `Azure-AsyncOperation: .../locations/{region}/operationStatuses/{opId}` and `Retry-After: 10` (Module 02)[^arm-lro].
3. Cosmos DB's **`ChangeFeedProcessor`** publishes `ProvisionWorkspace` into **Service Bus Premium** with `MessageId = opId` (broker duplicate detection) and `SessionId = workspaceId` (per-workspace FIFO Sequential Convoy, Modules 07 & 08).
4. The provisioning worker assigns the workspace to a healthy regional stamp (`stamp01`), validates the customer's **User-Assigned Managed Identity** against their **versionless `CMK` Key Vault URI** (verifying Soft Delete and Purge Protection are enabled, Modules 03 & 04), approves any linked Private Endpoint, writes the compiled workspace config to `stamp01`'s `ZRS` Blob change feed, and marks `operationStatuses/{opId}` and `provisioningState` as **`"Succeeded"`**! *(For `Isolated` Tier-4 banking customers, this saga instead reconciles an isolated container + Cosmos + Storage footprint inside a customer-owned **Managed Resource Group** protected by a `denyAssignment`, Module 03.)*

### Flow B: Statically Stable `800,000 events/sec` Data Plane Evaluation

1. Customer workloads inside private VNets resolve `ws-01.weu.ingest.meridian.azure.com` via `CNAME` to `ws-01.privatelink.weu.ingest.meridian.azure.com` (`10.0.2.8` Private Endpoint, with `NxDomainRedirect` internet fallback enabled on their Private DNS Zone link, Module 05).
2. Meridian's AKS gateway pods (authenticating via singleton **`WorkloadIdentityCredential`** with proactive `RefreshOn` caching, Module 03) evaluate active workspace rules **100% out of local RAM** hydrated from stamp-local **`ZRS` Staged Block Snapshots + Event Grid/Queue Deltas** (Modules 06 & 09). If ARM or Meridian's Control Plane goes completely down for four hours, active ingestion and evaluation continue at **`100%` capacity**!
3. Validated events append to **Event Hubs Premium** (archived automatically to `ZRS` ADLS Gen2 Parquet via Capture and encrypted under cached `15-minute` `AES-256-GCM` `DEK`s wrapped by the customer's `CMK`, Modules 04 & 08), compliance findings land in **HPK-partitioned Cosmos DB**, and outbound customer SIEM webhooks egress through **Azure NAT Gateway** using pooled singleton `HttpClient` sockets (Modules 05, 07, & 10).

---

## 4. Principal architecture review defense matrix

| Reviewer Challenge | Principal Azure Service-Builder Defense |
| --- | --- |
| *"Why deploy `ZRS` Storage and Zone-Redundant Cosmos DB instead of relying on `GRS` region-pair failover for datacenter outages?"* | Plain `GRS` uses `LRS` inside one datacenter in the primary region and replicates *asynchronously* (`RPO > 0` data loss on unplanned failover), and **newer Azure regions (`italynorth`, `polandcentral`) have 3 AZs and NO paired region** (Modules 01 & 06). `ZRS` commits synchronously across 3 AZs (`RPO = 0`) everywhere. |
| *"What happens if a customer configures an `RSA-4096 HSM` Customer-Managed Key and sends `50,000 events/sec`?"* | Calling Key Vault per event would hit `HTTP 429` at `25 ops/sec` (`250 / 10s` weighted limit, Module 04). Meridian wraps one local `AES-256-GCM` `DEK` every 5 minutes against the customer's **versionless `CMK` URI** (`0.003 ops/sec`) and caches unwrapped `DEK`s for `15 minutes` keyed by the **versioned `KeyId`** stored in the envelope header. |
| *"Why put each stamp in its own Azure Subscription instead of tagging resource groups inside one big production subscription?"* | Resource Groups are metadata containers; **throttling and quota ceilings are enforced at the Subscription scope** (`15x` ARM regional buckets and `5x` Key Vault regional budgets, Modules 01, 04, & 09). Subscription-per-stamp scales quotas linearly and isolates blast radius. |
| *"How do you launch `Microsoft.Meridian` in `Azure US Government` without maintaining a forked codebase?"* | Zero hardcoded `.azure.com`, `.windows.net`, `.azure.net`, or `microsoftonline.com` strings exist in code (enforced in CI); Bicep injects full endpoint URIs and `SovereignCloudCatalog` binds `AzureAuthorityHosts.AzureGovernment` at startup (Module 09). |

---

## Before you move on

You have now connected every layer of the Azure platform into one working service architecture.
In the Capstone C# drill (`Chapter11.cs` in [`exercises/`](./exercises/00-HOW-TO-USE.md)), you will wire an end-to-end **`MeridianPlatformCoordinator`** uniting sovereign-cloud endpoint resolution, idempotent ARM `HTTP 201` + `Azure-AsyncOperation` workspace provisioning, versionless `CMK` envelope encryption, Cosmos DB physical-partition `RU` budgeting, and `SDP` ring promotion gates into a single passing verification test.

Before opening [`12-reference.md`](./12-reference.md) and completing the Capstone drill, walk through one final end-to-end failure trace from memory: suppose `Azure US Government` (`usgovvirginia`) suffers a sudden power loss in **Availability Zone 2** at the exact same moment **Microsoft Entra ID's token issuance endpoint** experiences a 20-minute regional degradation *and* an automated CI/CD pipeline attempts to promote a brand-new `Meridian v2.4` build from `Ring 0` into `usgovvirginia`.
Trace step by step why (1) existing `usgovvirginia` customer traffic continues succeeding with `RPO = 0` across AZ 1 and AZ 3 (`ZRS` + Private Link), (2) running Meridian pods do **not** fail authentication during the 20-minute Entra blip (`singleton WorkloadIdentityCredential` serving cached multi-hour tokens inside their `RefreshOn..ExpiresOn` cushion), and (3) the `SDP` gate automatically holds the `v2.4` rollout away from the degraded region.
Once you can articulate all three mechanisms fluently, you are thinking like an Azure Principal Engineer.

---

### Sources

[^stamps-arch]: **Tier 2: Microsoft Azure Architecture Center, *Deployment Stamps Pattern***: Subscription-isolated regional scale units, control/data plane decoupling, and cell blast-radius bounds ([https://learn.microsoft.com/azure/architecture/patterns/deployment-stamp](https://learn.microsoft.com/azure/architecture/patterns/deployment-stamp)).
[^arm-lro]: **Tier 1: Microsoft Learn, *Track Asynchronous Azure Operations* & *ARM Request Limits***: Declarative RP and LRO wire contracts ([https://learn.microsoft.com/azure/azure-resource-manager/management/async-operations](https://learn.microsoft.com/azure/azure-resource-manager/management/async-operations)).
[^cosmos-hpk]: **Tier 1: Microsoft Learn, *Hierarchical Partition Keys & Partitioning in Azure Cosmos DB***: Multi-tenant partitioning past `20 GB` and physical `RU/s` budgeting ([https://learn.microsoft.com/azure/cosmos-db/hierarchical-partition-keys](https://learn.microsoft.com/azure/cosmos-db/hierarchical-partition-keys)).
