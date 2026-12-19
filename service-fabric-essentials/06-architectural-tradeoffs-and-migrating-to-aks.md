# 06: Architectural Tradeoffs and Migrating to AKS

No architecture question around Service Fabric is more consequential at Principal scope than this one: **should this stateful `.NET` system stay on `SFMC`, move to disaggregated `AKS` + Azure PaaS stores, or rehost onto `.NET Orleans` on `AKS`?**
Answering honestly requires separating hype from systems physics.
Service Fabric's co-located state model eliminates network serialization hops on read/write hot paths, whereas `AKS` + Azure PaaS decouples compute scaling from storage durability, eliminates multi-gigabyte `InBuild` state-copy storms during VM churn, and unlocks standard Linux container, GitOps, and CNCF tooling.

This module provides a rigorous selection matrix across Azure's `.NET` hosting models and walks step by step through a **zero-downtime Strangler Fig migration playbook** from Service Fabric onto `AKS`.

> **Prerequisites & related fundamentals:** Synthesizes Modules 01 through 05 with [`../azure-essentials/Module 02`](../azure-essentials/02-compute-hosting-and-execution-models.md), [`Module 06`](../azure-essentials/06-cosmos-db-partitioning-consistency-and-change-feed.md), [`../kubernetes-essentials/Module 03`](../kubernetes-essentials/03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md), and [`Module 05`](../kubernetes-essentials/05-storage-csi-configuration-and-stateful-boundaries.md).

---

## 1. Co-located state vs disaggregated compute: the Principal decision matrix

Compare the four architectures Principal `.NET` engineers weigh for stateful and high-throughput Azure services[^compute-tree][^orleans-overview]:

| Dimension | Service Fabric (`SFMC`) + Reliable Collections | `AKS` + External PaaS (`Cosmos DB`, `PostgreSQL`, `Redis`, `Service Bus`) | `Azure Container Apps (`ACA`)` + External PaaS | `.NET Orleans` (`v8/9/10`) on `AKS` + PaaS Backing |
| --- | --- | --- | --- | --- |
| **State & Compute Topology** | **Tightly co-located** (in-process RAM + local NVMe WAL replicated across `5` VMs) | **Disaggregated** (stateless Linux pods + managed multi-AZ PaaS over `Private Link`) | **Disaggregated serverless** (managed K8s/Envoy/`KEDA` + PaaS) | **Hybrid in-memory grains**: stateful RAM cache on `AKS` pods + durable PaaS checkpoints |
| **Hot Read / Write Latency** | **`< 50 us` local read; `1-4 ms` quorum write** (zero external DB hop or per-op `RU` fee) | `0.5-2 ms` (`Redis`), `2-8 ms` (`Cosmos DB` / `PostgreSQL` over VNet) | Same as `AKS` when `minReplicas >= 1` | **`< 100 us` in-silo grain call**; `2-8 ms` when persisting grain state (`WriteStateAsync`) |
| **Elasticity & Node Churn Cost** | **Heavy**: scaling nodes triggers `InBuild` disk copies; partition count is **immutable** | **Fast & independent**: pods scale in seconds via `HPA`/`KEDA` with zero state movement | Fastest (`0..N` revisions with zero cluster ops) | **Fast**: silos scale as `AKS` `Deployment` pods; idle grains re-activate on surviving pods |
| **Ecosystem & Portability** | Proprietary SF SDK/manifests; smaller external hiring & OSS ecosystem | **Cloud-native standard**: OCI Chiseled Linux images, `Gateway API`, `Flux`/`Argo`, OTel | Opinionated subset of K8s/containers | Standard `.NET` NuGet (`UseOrleans` + `UseKubernetesHosting`) on standard `AKS` |
| **Principal Verdict** | Keep/optimize stable ultra-high-RPS stateful engines where network hops break latency/cost | **Default target for most enterprise & cloud-native `.NET` platforms** | Default when teams do not need custom K8s node pools/operators | **Best fit for migrating `Reliable Actors`** or hot in-memory entity graphs onto `AKS` |

---

## 2. Step-by-step `SF`-to-`AKS` Strangler Migration Playbook

Big-bang cluster cutovers fail because rewriting C# lifecycles, changing storage consistency models, and shifting production traffic all at once compounds risk.
Instead, execute an incremental **Strangler Fig** migration in three decoupled phases[^strangler][^aks-mig][^aks-zero]:

```text
               [ Azure Front Door / Application Gateway / YARP Strangler Proxy ]
                     |  Route by Path & X-Tenant-Id / Partition Bucket (1% -> 100%)
        +------------+---------------------------------------------------+
        v (Unmigrated Tenants)                                           v (Migrated Canary Tenants)
+------------------------------------------+      Dual-Write /    +------------------------------------------+
| SFMC Cluster (fabric:/Meridian.Quota)    |      CDC Sync        | AKS Stamp (Linux .NET 10 Chiseled Pods)  |
|  * IngressGateway (StatelessService)     | -------------------> |  * meridian-quota-api (ASP.NET + KEDA)   |
|  * PolicyCoordinator (ReliableDict/Queue)| <--- Reverse Sync -- |  * Orleans Silos (DeviceSession Grains)  |
|  * DeviceSessionActor (Reliable Actors)  |   (Rollback Safety)  |  * State: Cosmos DB + Redis + ServiceBus |
+------------------------------------------+                      +------------------------------------------+
```

### Phase 1: Insert an L7 Strangler Routing Facade & Lift Stateless Services First

1. **Front `SFMC` with an L7 Strangler Router**: Place `Application Gateway` / `Front Door` or an ASP.NET Core **`YARP`** (`Yet Another Reverse Proxy`) tier ahead of both `SFMC` and `AKS`[^strangler][^aks-mig]. Routing by path (`/api/v1/...`) and tenant bucket (`hash(TenantId) % 100 < canaryWeight`) gives instant `1%` canary shifting and single-second config rollback without waiting on client DNS TTLs.
2. **Lift `StatelessService` and Guest Executables onto `AKS` `Deployment`s**: Moving `IngressGateway` requires zero data migration:
   - Replace `StatelessService` + `KestrelCommunicationListener` with standard `.NET 10` `WebApplication.CreateBuilder(args)` on rootless Ubuntu Chiseled containers (`:8080`), wiring `/healthz/live` and `/healthz/ready` plus a `5s` `SIGTERM` readiness drain ([`kubernetes-essentials` Module 03](../kubernetes-essentials/03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md)).
   - Replace `StatelessService.RunAsync(CancellationToken)` loops with **`BackgroundService.ExecuteAsync(CancellationToken)`**, `Settings.xml` with `IConfiguration` over mounted `ConfigMap`s, and `SFMC` node identity with **Entra Workload Identity** (`WorkloadIdentityCredential` singleton).

### Phase 2: Decompose Stateful Reliable Collections & Reliable Actors

Map each stateful Service Fabric primitive deliberately onto the cloud-native primitive that matches its **latency, atomicity, and ordering invariant**[^cosmos-ref][^orleans-k8s]:

| Service Fabric Primitive | Target `AKS` + Azure Replacement | Exact Consistency & Concurrency Translation |
| --- | --- | --- |
| **`IReliableDictionary`** *(Authoritative transactional state)* | **`Azure Cosmos DB`** (or **`Azure PostgreSQL`**) | Partition by `TenantId` (or Hierarchical Partition Key); replace `LockMode.Update` + `ITransaction` with **`IfMatchEtag` optimistic concurrency** + **`TransactionalBatch`** (ACID within logical partition)[^cosmos-ref]. |
| **`IReliableDictionary`** *(Sub-ms ephemeral sliding-window counters)* | **`Azure Managed Redis`** (Enterprise/Active-Passive AZ) or **`AKS` Local NVMe** | Use single-roundtrip atomic Redis **Lua scripts** (`EVALSHA`) for sliding-window token buckets (`< 1 ms`), flushing billing rollups asynchronously. |
| **`IReliableConcurrentQueue` / `IReliableQueue`** | **`Azure Service Bus`** (or **`Event Hubs`** for pure log streams) | `Peek-Lock` replaces transactional dequeue rollback; **`SessionId = TenantId`** preserves strict `IReliableQueue` FIFO ordering; scale consumers with **`KEDA`**[^aks-keda]. |
| **`Reliable Actors`** (`Actor`, `IActorStateManager`, `ActorReminder`) | **`.NET Orleans` (`v9/v10`) on `AKS`** (`Microsoft.Orleans.Hosting.Kubernetes`) | `Actor` becomes `Grain` (`IGrainWithStringKey`); turn-based concurrency stays identical; back clustering, grain storage, and durable reminders with `Cosmos DB` or `Managed Redis`[^orleans-overview][^orleans-k8s]. |

---

## 3. Zero-data-loss state cutover: CDC dual writes, shadow parity, and C# `TransactionalBatch`

When migrating Meridian's stateful `PolicyCoordinator` from `IReliableDictionary` + `IReliableConcurrentQueue` to `AKS` + `Cosmos DB`, protect customer state with a four-step verification pipeline[^aks-zero][^strangler]:
1. **Backfill + Ordered Change Stream (`SFMC -> Cosmos DB`)**: Add a lightweight background drainer inside `PolicyCoordinator.RunAsync` that checkpoints existing `IReliableDictionary` rows via `Snapshot` enumeration and streams every committed mutation (stamped with `PartitionId` + monotonic sequence number) to `Cosmos DB` idempotently so stale retries never overwrite newer state.
2. **Dark Shadow Reads & Parity Metrics**: Route `100%` of live traffic to `SFMC` while mirroring read/evaluation requests asynchronously to `AKS`, emitting an OpenTelemetry `meridian.migration.parity_mismatch` counter until discrepancies hit **`0` across a full weekly traffic cycle**.
3. **Per-Tenant Cutover with Reverse-Sync Rollback Safety**: Shift `1% -> 10% -> 50% -> 100%` of tenant buckets onto `AKS` via `YARP`. Keep an asynchronous **reverse sync (`Cosmos DB Change Feed -> SFMC`)** active throughout the bake period: if a subtle production bug forces you to flip `YARP` back to `SFMC` six hours after cutover, `SFMC` already holds every quota mutation committed on `AKS`.
4. **Atomic C# Translation on `AKS`**: Compare how Module 03's `ITransaction` (dictionary update + ledger enqueue) translates cleanly onto `Cosmos DB` **`TransactionalBatch`** + **`IfMatchEtag`** with an embedded outbox item (picked up by Change Feed) so atomicity survives without distributed two-phase commit:

```csharp
namespace Meridian.Quota.AksEngine;

using System.Net;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;

public sealed record CosmosQuotaDoc(string id, string TenantId, long WindowStartUnixSec, long ConsumedUnits, long LimitUnits);

public sealed record CosmosLedgerEvent(string id, string TenantId, long DeltaUnits, long TimestampUnixSec);

public sealed class CosmosQuotaRepository
{
    private readonly Container _container;
    private readonly ILogger<CosmosQuotaRepository> _logger;

    public CosmosQuotaRepository(Container container, ILogger<CosmosQuotaRepository> logger)
    {
        _container = container;
        _logger = logger;
    }

    public async Task<bool> TryConsumeQuotaAsync(
        string tenantId,
        long requestedUnits,
        long currentWindowUnixSec,
        CancellationToken cancellationToken)
    {
        PartitionKey pk = new(tenantId);
        string quotaDocId = $"quota:{tenantId}";

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            ItemResponse<CosmosQuotaDoc> read = await _container.ReadItemAsync<CosmosQuotaDoc>(
                quotaDocId, pk, cancellationToken: cancellationToken);

            CosmosQuotaDoc current = read.Resource.WindowStartUnixSec == currentWindowUnixSec
                ? read.Resource
                : read.Resource with { WindowStartUnixSec = currentWindowUnixSec, ConsumedUnits = 0L };

            if (current.ConsumedUnits + requestedUnits > current.LimitUnits)
            {
                return false;
            }

            CosmosQuotaDoc updated = current with { ConsumedUnits = current.ConsumedUnits + requestedUnits };
            CosmosLedgerEvent ledger = new($"ledger:{Guid.NewGuid():N}", tenantId, requestedUnits, currentWindowUnixSec);

            // TransactionalBatch commits both documents atomically inside logical partition `tenantId`, guarded by ETag.
            TransactionalBatch batch = _container.CreateTransactionalBatch(pk)
                .ReplaceItem(quotaDocId, updated, new TransactionalBatchItemRequestOptions { IfMatchEtag = read.ETag })
                .CreateItem(ledger);

            using (TransactionalBatchResponse result = await batch.ExecuteAsync(cancellationToken))
            {
                if (result.IsSuccessStatusCode)
                {
                    return true;
                }

                if (result.StatusCode != HttpStatusCode.PreconditionFailed || attempt == 3)
                {
                    result.EnsureSuccessStatusCode();
                }

                _logger.LogDebug("ETag 412 conflict for {TenantId} on attempt {Attempt}; retrying.", tenantId, attempt);
            }
        }

        return false;
    }
}
```

---

## Before you move on

- **Respect the physics of co-located vs disaggregated state**: Service Fabric trades elastic pod scaling and cloud-native portability for sub-millisecond in-process state; `AKS` + Azure PaaS decouples compute from storage so pods scale in seconds without `InBuild` state-copy storms.
- **Migrate incrementally via an L7 Strangler Facade (`YARP` / `Application Gateway`)**: lift stateless services first, translate `IReliableDictionary` + `ITransaction` into `Cosmos DB` (`IfMatchEtag` + `TransactionalBatch` + Change Feed) or `Managed Redis`, map queues to `Service Bus` + `KEDA`, and map `Reliable Actors` to `.NET Orleans` on `AKS`.
- **Never cut stateful traffic over without shadow-read parity and reverse-sync rollback**: if rolling back `YARP` after `4` hours drops `4` hours of `AKS` writes, your cutover plan is one-way, not reversible.

Quick self-check before moving on: a team migrating `DeviceSessionActorService` (`250,000` stateful agent watchdogs with per-agent timers) onto `AKS` proposes storing all `250,000` actor states inside Kubernetes `ConfigMap`s reconciled by a custom C# Operator.
Using [`../kubernetes-essentials/Module 09`](../kubernetes-essentials/09-custom-resources-operators-and-csharp-controllers.md) and Section 2 above, explain why `etcd` will collapse under that design and compare **`.NET Orleans` on `AKS`** against **`Service Bus` Session workers + `Cosmos DB`**.
Finish by reviewing the consolidated checklists and 2 AM tables in [Module 07: Reference](./07-reference.md).

---

### Sources

[^compute-tree]: **Microsoft Azure Architecture Center, *Choose an Azure Compute Service***: Architectural comparison across AKS, Azure Container Apps, Service Fabric, App Service, and Functions ([https://learn.microsoft.com/azure/architecture/guide/technology-choices/compute-decision-tree](https://learn.microsoft.com/azure/architecture/guide/technology-choices/compute-decision-tree)).
[^orleans-overview]: **Microsoft Learn, *Microsoft Orleans Overview***: Virtual Actor grains, silos, in-memory state caching, durable reminders, and distributed ACID transactions on `.NET 8/9/10` ([https://learn.microsoft.com/dotnet/orleans/overview](https://learn.microsoft.com/dotnet/orleans/overview)).
[^strangler]: **Microsoft Azure Architecture Center, *Strangler Fig Pattern***: Phased facade routing, domain database extraction, CDC sync, and reversible cutover guardrails ([https://learn.microsoft.com/azure/architecture/patterns/strangler-fig](https://learn.microsoft.com/azure/architecture/patterns/strangler-fig)).
[^aks-mig]: **Microsoft Learn, *Migrate Legacy Applications to AKS***: Four-phase readiness assessment, strangler routing with Application Gateway for Containers, and Windows vs Linux `.NET` modernization ([https://learn.microsoft.com/azure/aks/aks-legacy-migration](https://learn.microsoft.com/azure/aks/aks-legacy-migration)).
[^aks-zero]: **Microsoft Learn, *Zero-Downtime Migration to Azure Kubernetes Service (AKS)***: Parallel environment operation, progressive traffic shifting, and stateful data synchronization ([https://learn.microsoft.com/azure/aks/zero-downtime-migration](https://learn.microsoft.com/azure/aks/zero-downtime-migration)).
[^cosmos-ref]: **Sibling Guide, *Azure Architecture Essentials, Module 06***: `Cosmos DB` logical/physical partitions, `ETag` optimistic concurrency, `TransactionalBatch`, and Change Feed outbox patterns ([`../azure-essentials/06-cosmos-db-partitioning-consistency-and-change-feed.md`](../azure-essentials/06-cosmos-db-partitioning-consistency-and-change-feed.md)).
[^orleans-k8s]: **Microsoft Learn, *Orleans Kubernetes Hosting***: `Microsoft.Orleans.Hosting.Kubernetes` (`UseKubernetesHosting`), pod labels, liveness probes, and graceful silo drain ([https://learn.microsoft.com/dotnet/orleans/deployment/kubernetes](https://learn.microsoft.com/dotnet/orleans/deployment/kubernetes)).
[^aks-keda]: **Sibling Guide, *Kubernetes Essentials, Module 07***: `KEDA` queue-driven autoscaling with Entra Workload Identity on `AKS` ([`../kubernetes-essentials/07-scheduling-topology-disruption-and-autoscaling.md`](../kubernetes-essentials/07-scheduling-topology-disruption-and-autoscaling.md)).
