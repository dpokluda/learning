# 04: Partitioning, Cluster Resource Manager, and Load Balancing

A traditional Layer-7 load balancer keeps servers still and routes network packets toward idle capacity.
Service Fabric's **Cluster Resource Manager (`CRM`)** inverts that model: **because stateful requests must follow the partition's `Primary` replica, `CRM` balances the cluster by moving `Primary` and `Secondary` replicas across VMs so traffic follows them**[^sf-crm].

Getting horizontal scale right on Service Fabric requires two upfront decisions you cannot casually patch later: **choosing an immutable partition count and hash key that prevent hot shards**, and **reporting dynamic per-partition C# load metrics so `CRM` does not stack three noisy enterprise `Primary`s onto the same VM**.

> **Prerequisites & related fundamentals:** Builds on [Module 02](./02-programming-models-lifecycle-and-partition-routing.md) and [Module 03](./03-stateful-replication-reliable-collections-and-transactions.md); see [`../principal-software-engineer/Module 09`](../principal-software-engineer/09-data-partitioning-and-hashing-schemes.md) and [`Module 21`](../principal-software-engineer/21-multi-tenant-isolation-and-noisy-neighbor-economics.md).

---

## 1. Partitioning schemes and why partition counts are immutable

Every Service Fabric service declares one of three partitioning schemes at creation time[^sf-part]:

| Scheme | Manifest / Key Shape | Best Fit | Architectural Guardrail |
| --- | --- | --- | --- |
| **`UniformInt64Range`** | `PartitionCount = N`, `LowKey = Int64.MinValue`, `HighKey = Int64.MaxValue` | **Default for almost all Stateful Reliable Services** and `ActorService`s | Hash keys via deterministic `XxHash64` / `FNV-1a` (**never** `.NET`'s randomized per-process `string.GetHashCode()`). |
| **`Named`** | Explicit static list (`"us-east"`, `"eu-west"`, `"tier-vip"`) | Strict regulatory or business buckets with a fixed, permanently bounded list | You **cannot add or remove partition names** later without creating a brand-new service instance. |
| **`Singleton`** | `1` partition (no routing key) | **Default for Stateless Reliable Services** and tiny cluster-wide stateful coordinators | Caps write throughput and state size to a single `Primary` VM's CPU, RAM, and NVMe budget. |

### Sizing Up Front: Partition Counts Cannot Change In Place

Unlike `Cosmos DB` (which splits underlying physical partitions transparently behind logical partition keys), **a Service Fabric service's partition count is permanently immutable once created**[^sf-part][^cosmos-ref].
If you deploy `fabric:/Meridian.Quota/PolicyCoordinator` with `PartitionCount = 4` and customer growth pushes each partition to `150 GB` of disk state, scaling the `QuotaStateful` VMSS from `6` nodes to `30` nodes leaves `26` nodes with zero `Primary` replicas, while any node replacement forces a massive `150 GB` `InBuild` network copy.
Repartitioning requires deploying `PolicyCoordinatorV2` (`PartitionCount = 64`) side by side and running an application-level state migration.

Apply three Principal sizing rules up front[^sf-part]:
1. **Over-partition moderately from day one (`e.g., 32, 64, or 128` partitions)**: On a `10`-node cluster, `64` partitions simply place `6-7` `Primary`s per node today and spread cleanly as the VMSS scales to `32` or `64` nodes later, keeping individual partition checkpoints compact (`< 10-20 GB`) for fast failover builds.
2. **Do not create thousands of micro-partitions**: Every partition maintains `5` replica state managers, replicator queues, and file handles; `4,000` partitions (`20,000` replicas) burn gigabytes of idle cluster overhead.
3. **Sub-shard mega-tenants against hot keys**: Even with `128` partitions, hashing solely on `TenantId` pins a `50,000 RPS` whale customer onto one single `Primary`. Salt high-tier rate-limit buckets (`$"{tenantId}#bucket-{requestId % 8}"`) when sub-tenant slices can evaluate independently.

---

## 2. How the Cluster Resource Manager (`CRM`) places and rebalances replicas

`CRM` runs a continuous two-stage optimization engine (**Enforce Hard Rules -> Simulated Annealing Optimization**) over cluster topology[^sf-crm][^sf-crm-bal]:

```text
HARD CONSTRAINTS (Never Violated)               SOFT OPTIMIZATION (Simulated Annealing)
+-------------------------------------------+   +-----------------------------------------------+
| 1. FD (AZ) & UD separation across replicas|   | Score candidate Primary swaps & replica moves |
| 2. PlacementConstraints                   |-->| to minimize weighted metric std-deviation,    |
|    ("NodeTypeName == QuotaStateful")      |   | gated by BalancingThresholds, Activity        |
| 3. Node Capacities (sum(load) <= cap)     |   | Thresholds, MoveCost, and throttling timers.  |
+-------------------------------------------+   +-----------------------------------------------+
```

Two sets of thresholds prevent `CRM` from thrashing the cluster with constant `Primary` swaps on minor load ripples[^sf-crm-bal]:
- **`BalancingThresholds` (Ratio Gate)**: If `MeridianQuotaRps` has a `BalancingThreshold` of `2.0`, `CRM` only triggers rebalancing moves when the busiest node's load divided by the quietest node's load exceeds `2.0` (for example, `4,200 RPS` vs `1,800 RPS`).
- **`ActivityThresholds` (Floor Gate)**: Even if Node A has `10 RPS` and Node B has `1 RPS` (`ratio = 10.0 > 2.0`), an `ActivityThreshold` of `500` tells `CRM` to ignore the imbalance until at least one node crosses `500 RPS`, avoiding pointless state copies on an idle Sunday morning.

---

## 3. Default metrics vs custom C# `LoadMetric` reporting (`Partition.ReportLoad`)

Out of the box, when a service declares zero custom metrics, `CRM` balances three synthetic **Default Metrics**[^sf-metrics]:
- **`PrimaryCount` (`Weight = High`)**: Each `Primary` contributes `1`; secondaries and stateless instances contribute `0`.
- **`ReplicaCount` (`Weight = Medium`)**: Each stateful `Primary` or `Secondary` contributes `1`.
- **`Count` (`Weight = Low`)**: Every service replica or stateless instance contributes `1`.

Default metrics have a dangerous blind spot in multi-tenant systems: **they assume every `Primary` costs `1` unit of work**[^sf-metrics].
If `64` `PolicyCoordinator` partitions sit on `8` VMs (`8` `Primary`s per VM), `CRM` sees perfect `PrimaryCount = 8` symmetry even if three noisy enterprise partitions (`4,000 RPS` each) happen to sit on `Node 3` (`98%` CPU) while `Node 7`'s eight partitions sit at `2%` CPU.

### Fixing Noisy-Neighbor Skew Without Falling Into the Custom-Metric Trap

To make `CRM` swap hot `Primary`s onto cool VMs automatically, declare custom `ServiceLoadMetrics` (`MeridianQuotaRps`, `StateDiskMb`) and report live numbers from C# via **`Partition.ReportLoad`**[^sf-metrics].
Watch out for a subtle Service Fabric contract: **declaring even one custom metric on a service completely disables `PrimaryCount`, `ReplicaCount`, and `Count` for that service unless you explicitly re-add them to `ServiceLoadMetrics`**[^sf-metrics].
Always re-include `PrimaryCount` (`Medium`) and `ReplicaCount` (`Low`) alongside your `High`-weight custom metric so quiet partitions still distribute evenly at startup:

```csharp
namespace Meridian.Quota.PolicyCoordinator;

using System.Fabric;
using Microsoft.Extensions.Logging;

public sealed class PartitionLoadReporter
{
    private long _windowRequestCount;
    private readonly ILogger<PartitionLoadReporter> _logger;

    public PartitionLoadReporter(ILogger<PartitionLoadReporter> logger)
    {
        _logger = logger;
    }

    public void RecordRequest()
    {
        Interlocked.Increment(ref _windowRequestCount);
    }

    public async Task RunReportingLoopAsync(
        IServicePartition partition,
        Func<CancellationToken, Task<int>> estimateStateMbAsync,
        CancellationToken cancellationToken)
    {
        // Report every 30s (matching CRM's balancing cadence without flooding Health/Load channels).
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);

            long count = Interlocked.Exchange(ref _windowRequestCount, 0L);
            int observedRps = (int)Math.Clamp(count / 30L, 1L, 100_000L);
            int stateMb = await estimateStateMbAsync(cancellationToken);

            try
            {
                partition.ReportLoad(new List<LoadMetric>(2)
                {
                    new LoadMetric("MeridianQuotaRps", observedRps),
                    new LoadMetric("MeridianStateMb", stateMb)
                });
            }
            catch (FabricObjectClosedException)
            {
                return; // Expected if Primary is demoting or closing concurrently.
            }
            catch (FabricException ex)
            {
                _logger.LogWarning(ex, "Transient failure reporting partition load metrics to CRM.");
            }
        }
    }
}
```

Note how low-cost **`SwapPrimary`** moves work here: if `Node 3` already hosts two hot `Primary`s and `Node 7` already holds an `ActiveSecondary` for one of them, `CRM` simply promotes `Node 7`'s warm `ActiveSecondary` to `Primary` (`MoveCost.Low`) in milliseconds without copying gigabytes of disk state over the network[^sf-crm].

---

## Before you move on

- **Size `UniformInt64Range` partition counts generously up front (`e.g., 32-128`) and hash with deterministic `XxHash64`/`FNV-1a`**: partition counts are immutable after creation, and `.NET`'s `string.GetHashCode()` changes across process restarts, corrupting partition routing.
- **`CRM` moves stateful services rather than network packets**: hard constraints (`AZ`/`UD` domains, `NodeTypeName` placement rules, and node capacities) always beat soft simulated-annealing balancing, which is damped by `BalancingThresholds` and `ActivityThresholds`.
- **Report real tenant consumption via `Partition.ReportLoad`, and explicitly re-declare `PrimaryCount` and `ReplicaCount`** whenever you configure custom `ServiceLoadMetrics`.

Quick self-check before moving on: a team adds a custom `ActiveTenants` metric (`Weight = High`) to `PolicyCoordinator` in `ApplicationManifest.xml` without listing `PrimaryCount` or `ReplicaCount`, and deploys onto a brand-new cluster overnight while `ActiveTenants == 0` across all `64` partitions.
Where can all `64` `Primary` replicas end up before morning traffic hits, and why does pairing `ActivityThresholds` with explicit `PrimaryCount` (`Medium`) prevent both problems?
Continue to [Module 05: Safe Upgrades, Security, Observability, and Incident Triage](./05-safe-upgrades-security-observability-and-incident-triage.md).

---

### Sources

[^sf-crm]: **Microsoft Learn, *Introducing the Service Fabric Cluster Resource Manager***: Moving services vs network load balancing, constraint enforcement, and simulated-annealing optimization ([https://learn.microsoft.com/azure/service-fabric/service-fabric-cluster-resource-manager-introduction](https://learn.microsoft.com/azure/service-fabric/service-fabric-cluster-resource-manager-introduction)).
[^sf-part]: **Microsoft Learn, *Partition Service Fabric Reliable Services***: `UniformInt64Range`, `Named`, and `Singleton` schemes, deterministic hashing, and immutable partition counts ([https://learn.microsoft.com/azure/service-fabric/service-fabric-concepts-partitioning](https://learn.microsoft.com/azure/service-fabric/service-fabric-concepts-partitioning)).
[^cosmos-ref]: **Sibling Guide, *Azure Architecture Essentials, Module 06***: Contrast with `Cosmos DB` transparent physical partition splits ([`../azure-essentials/06-cosmos-db-partitioning-consistency-and-change-feed.md`](../azure-essentials/06-cosmos-db-partitioning-consistency-and-change-feed.md)).
[^sf-crm-bal]: **Microsoft Learn, *Balancing Your Service Fabric Cluster***: `BalancingThresholds`, `ActivityThresholds`, move costs, and balancing timers ([https://learn.microsoft.com/azure/service-fabric/service-fabric-cluster-resource-manager-balancing](https://learn.microsoft.com/azure/service-fabric/service-fabric-cluster-resource-manager-balancing)).
[^sf-metrics]: **Microsoft Learn, *Managing Resource Consumption and Load in Service Fabric with Metrics***: Default metrics (`PrimaryCount`, `ReplicaCount`, `Count`), custom metric override behavior, and dynamic `Partition.ReportLoad` ([https://learn.microsoft.com/azure/service-fabric/service-fabric-cluster-resource-manager-metrics](https://learn.microsoft.com/azure/service-fabric/service-fabric-cluster-resource-manager-metrics)).
