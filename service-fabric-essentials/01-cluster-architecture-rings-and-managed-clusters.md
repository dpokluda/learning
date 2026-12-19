# 01: Cluster Architecture, Rings, and Managed Clusters

If you come to Azure Service Fabric from Kubernetes, your first instinct is to ask where the `etcd` cluster and `kube-apiserver` live.
Service Fabric has no external coordination store: **the cluster nodes themselves form a self-healing consistent-hashing ring, and the cluster control plane is built as a set of partitioned Stateful Reliable Services running on that exact same engine**.
Once you understand how the **Federation ring**, **Lease Agent**, **`fabric:/System` services**, and **Fault/Upgrade Domains** fit together, both Service Fabric's sub-second failover speed and the operational guardrails of **Service Fabric Managed Clusters (`SFMC`)** click into place.

> **Prerequisites & related fundamentals:** Assumes familiarity with consistent hashing, consensus leases, and Azure Availability Zones; see [`../principal-software-engineer/Module 05`](../principal-software-engineer/05-consensus-leases-and-split-brain.md), [`Module 09`](../principal-software-engineer/09-data-partitioning-and-hashing-schemes.md), and [`../azure-essentials/Module 01`](../azure-essentials/01-azure-hierarchy-regions-and-arm-fundamentals.md).

---

## 1. The Federation ring, neighborhood routing, and lease-agent split-brain fencing

At the bottom of Service Fabric's layered architecture, the **Transport subsystem** provides mutually authenticated point-to-point channels (secured via X.509 certificates), and the **Federation subsystem** stitches individual VMs into a single distributed cluster over a **128-bit consistent-hashing token space** ($0$ to $2^{128} - 1$)[^sf-arch]:

```text
         128-BIT FEDERATION RING + LAYERED SUBSYSTEMS
                 [ Node A (Token 0x10..) ]
                   ^                   ^
      Kernel Lease |                   | Kernel Lease
     & Heartbeats  v                   v  & Heartbeats
     [ Node E (0xD4..) ]           [ Node B (0x48..) ]
            ^                                 ^
            |         fabric:/System          |
            v    (FM, CM, HM, Naming, Image)  v
     [ Node D (0x9C..) ] <-------> [ Node C (0x7F..) ]

  Application Models  [ Reliable Services | Reliable Actors | Containers ]
  Management & Comm   [ Cluster Mgr | Health Mgr | Image Store | Naming  ]
  Reliability & Host  [ Replicator  | Failover Mgr & CRM | Node Hosting  ]
  Federation & Wire   [ 128-Bit Token Ring + Lease Agent | X.509 Channel ]
```

Rather than broadcasting full-mesh heartbeats ($O(N^2)$ traffic) across a thousand VMs, each node hashes its identity onto the 128-bit ring, owns the token arc to its immediate neighbors, and maintains routing pointers that resolve any token owner in $O(\log N)$ hops[^sf-arch].
Intricate join and departure protocols guarantee that **at most one live node owns any token range at a time**.

To detect crashes rapidly without false split-brain elections, every node runs a kernel-level **Lease Agent** that maintains time-bounded mutual leases with its ring neighbors[^sf-arch].
If a VM suffers an asymmetric network partition or freezes during an OS stall while another side of the ring cannot renew its lease, a neutral **lease arbitrator** settles which side survives.
The losing node's Lease Agent **forcibly terminates local Service Fabric host processes** before its lease expires on the surviving side, guaranteeing that an isolated node yields leadership before a replacement owner takes over[^sf-arch][^pse-leases].

---

## 2. `fabric:/System` services and Fault Domains (`FD`) vs Upgrade Domains (`UD`)

Layered directly above Federation and the **Reliability subsystem** (Replicator, Failover Manager, and Cluster Resource Manager), Service Fabric runs its own control plane as partitioned stateful **`fabric:/System`** services hosted on the cluster's `Primary` node type[^sf-arch][^sf-terms]:
- **Failover Manager (`FM`) & Cluster Resource Manager (`CRM`)**: `FM` tracks every partition's replica set (*Failover Unit*) and triggers reconfigurations when nodes join or fail, while `CRM` places and rebalances replicas across failure boundaries and load metrics.
- **Cluster Manager (`CM`) & Health Manager (`HM`)**: `CM` orchestrates application provisioning and rolling upgrades across Upgrade Domains, consulting `HM`'s replicated health store after each wave to decide whether to advance or roll back.
- **Naming Service & Image Store**: Naming acts as the cluster's strongly consistent directory mapping logical URIs (`fabric:/Meridian.Quota/PolicyCoordinator`) and partition keys to physical replica endpoints, while Image Store distributes uploaded application packages to worker nodes.

To survive hardware failures and rollouts simultaneously, Service Fabric maps nodes across a two-dimensional grid of **Fault Domains (`FD`s)** and **Upgrade Domains (`UD`s)**[^sf-az]:
- **Fault Domains (`FD`s)** reflect correlated physical failure boundaries: top-of-rack switches inside a single datacenter, or **Availability Zones (`AZ 1`, `AZ 2`, `AZ 3`)** in a zone-spanning regional cluster.
- **Upgrade Domains (`UD`s)** are logical rollout slices (`UD 0`, `UD 1`, `UD 2`, and so on). Both Azure OS maintenance and monitored application upgrades step through **one `UD` at a time**.

Placing a 5-replica stateful partition across a `3 FD (AZ) x 5 UD` matrix guarantees that one `UD` taken offline for a rolling upgrade plus an entire Availability Zone failing unexpectedly still leaves a strict majority of replicas online.

---

## 3. Service Fabric Managed Clusters (`SFMC`) vs classic clusters

Historically, deploying a classic `Microsoft.ServiceFabric/clusters` resource forced platform teams to wire together ~1,000 lines of fragile ARM templates spanning Virtual Machine Scale Sets (`VMSS`), Load Balancers, Storage Accounts, NICs, seed-node durability tiers, and manual certificate thumbprints[^sf-sfmc].
**Service Fabric Managed Clusters (`SFMC`, `Microsoft.ServiceFabric/managedClusters`)** encapsulate that infrastructure behind a single managed resource provider at zero surcharge beyond underlying VM, storage, and networking resources[^sf-sfmc]:

| Dimension | Classic Cluster (`clusters`) | Managed Cluster `Basic` SKU | Managed Cluster `Standard` SKU (Production Default) |
| --- | --- | --- | --- |
| **Infrastructure Model** | Customer wires raw `VMSS`, `LB`, `VNet`, Storage (`~1,000` JSON lines) | Single encapsulated resource; `1` node type (`3-100` nodes) | Single encapsulated resource; up to **`50` node types** (`5-1,000` nodes/type) |
| **Availability Zones** | Complex manual multi-VMSS cross-zone wiring | Not supported (dev/test only) | **Native 3-AZ zone-spanning** (`AZ 1`, `AZ 2`, `AZ 3`) on `Primary` & `Secondary` pools |
| **Seed Node & Cert Safety** | Easy to accidentally delete seed VMs or brick thumbprint rollovers | Blocks unsafe seed ops; **90-day managed cluster cert auto-rotation** | Blocks unsafe seed ops; **90-day managed cluster cert auto-rotation** + auto OS upgrades |
| **Migration Path** | Legacy baseline | Recreate side by side | **No in-place conversion** from classic; migrate side by side via edge cutover |

Two `SFMC` architecture rules matter in every production design review[^sf-sfmc][^sf-az]:
1. **Span `Primary` node types across all three Availability Zones (`AZ 1`, `AZ 2`, `AZ 3`) with `>= 6` nodes (`2` per AZ)**: Spanning only two zones cannot form an independent tie-breaking majority when one zone goes dark; `3` AZs give `fabric:/System` services true `RPO = 0` zonal resilience.
2. **Isolate the `Primary` node type from application workloads**: Dedicate the `Primary` node type (`isPrimary: true`) exclusively to `fabric:/System` seed nodes with zero public Load Balancer rules, and run all customer APIs and stateful partitions on dedicated **`Secondary` node types** (`isPrimary: false`) that can scale independently via placement constraints.

---

## 4. The `ApplicationType` / `ServiceType` and `Code + Config + Data` package model

Whether you deploy compiled `.NET` Reliable Services or OCI containers, Service Fabric enforces a two-tier template/instance hierarchy (`ApplicationType` -> named `fabric:/App` instances, and `ServiceType` -> named `fabric:/App/Svc` instances) backed by an explicit disk package layout[^sf-model]:

```text
MeridianQuotaAppPkg/
├── ApplicationManifest.xml        # Declares parameters, ServiceManifestImports (+ version pins), policies
└── PolicyCoordinatorPkg/
    ├── ServiceManifest.xml        # Declares StatefulServiceType, Endpoints, and package versions
    ├── Code/   (v1.4.2)           # Meridian.PolicyCoordinator.dll + .NET runtime assemblies
    ├── Config/ (v1.4.5)           # Settings.xml (overridable per environment in ApplicationManifest.xml)
    └── Data/   (v1.0.0)           # Read-only static lookup tables / bootstrap schemas
```

Notice why `Code`, `Config`, and `Data` carry **independent version numbers**[^sf-model].
If an operator updates a rate-limit multiplier by bumping *only* `Config` from `1.4.4` to `1.4.5` (or running an `ApplicationParameter`-only upgrade), Service Fabric copies just the tiny `Config` delta across Upgrade Domains and fires `ICodePackageActivationContext.ConfigurationPackageModifiedEvent` inside your running C# process **without restarting the `.NET` process, dropping Kestrel sockets, or triggering a stateful `Primary` failover**:

```csharp
private void OnConfigurationPackageModified(object? sender, PackageModifiedEventArgs<ConfigurationPackage> e)
{
    ConfigurationSection quotaSection = e.NewPackageInstance.Settings.Sections["QuotaPolicy"];
    string rawMultiplier = quotaSection.Parameters["BurstMultiplier"].Value;
    if (double.TryParse(rawMultiplier, out double parsedMultiplier))
    {
        Volatile.Write(ref _burstMultiplier, parsedMultiplier);
    }
}
```

By contrast, packaging a service as an OCI container image (`ContainerHost` in `ServiceManifest.xml`) unifies dependencies cleanly across `SF` and `AKS`, at the cost of replacing the whole container on every image or environment-variable change.

In **`Meridian`**, each foundational regional quota stamp runs an **`SFMC Standard`** cluster across `AZ 1`, `AZ 2`, and `AZ 3` with three node types:
- **`SystemPrimary` (`isPrimary: true`)**: `6` `Standard_D4s_v5` VMs (`2` per AZ) dedicated exclusively to `fabric:/System` with zero public Load Balancer rules.
- **`GatewayStateless` (`isPrimary: false`)**: Compute-optimized `Secondary` VMSS behind `Application Gateway` hosting `fabric:/Meridian.Quota/IngressGateway`.
- **`QuotaStateful` (`isPrimary: false`)**: NVMe-backed `Secondary` VMSS (`PlacementConstraints: "NodeTypeName == QuotaStateful"`) hosting `PolicyCoordinator` and `DeviceSessionActorService`.

---

## Before you move on

- **Service Fabric is ring-native, not `etcd`-backed**: the Federation subsystem forms a 128-bit consistent-hashing ring with kernel Lease Agents that forcibly terminate partitioned nodes before lease expiry, while `fabric:/System` runs `FM`, `CM`, `HM`, `Naming`, and `Image Store` as stateful services on `Primary` nodes.
- **Choose `SFMC Standard` across `3` Availability Zones for production**: separate `Primary` system nodes (`>= 6` across 3 AZs) from `Secondary` application node types, and remember there is **no in-place ARM conversion** from classic clusters to `SFMC`.
- **Splitting `Code`, `Config`, and `Data` packages enables zero-restart config rollouts**: C# services subscribing to `ConfigurationPackageModifiedEvent` absorb `Settings.xml` updates across `UD`s without `Primary` swaps.

Quick self-check before moving on: a team proposes saving cost on a new `SFMC` production cluster by deploying a `Primary` node type of `4` VMs split `2 + 2` across `AZ 1` and `AZ 2`, placing their internet-facing ASP.NET Core API directly on that `Primary` node type.
Explain why losing `AZ 1` breaks system-service quorum ($4/2 + 1 = 3$ required, only $2$ left), and why placing public workloads on `Primary` nodes violates seed-node isolation.
When that math is clear, continue to [Module 02: Programming Models, Lifecycle, and Partition Routing](./02-programming-models-lifecycle-and-partition-routing.md).

---

### Sources

[^sf-arch]: **Microsoft Learn, *Service Fabric Architecture***: Transport, Federation (128-bit consistent-hashing ring and lease arbitration), Reliability, Management, Hosting, and Communication subsystems ([https://learn.microsoft.com/azure/service-fabric/service-fabric-architecture](https://learn.microsoft.com/azure/service-fabric/service-fabric-architecture)).
[^pse-leases]: **Sibling Guide, *Principal Software Engineer, Module 05***: Consensus, time-bounded leases, and split-brain fencing ([`../principal-software-engineer/05-consensus-leases-and-split-brain.md`](../principal-software-engineer/05-consensus-leases-and-split-brain.md)).
[^sf-terms]: **Microsoft Learn, *Service Fabric Terminology Overview***: System services (`Failover Manager`, `Cluster Manager`, `Naming Service`, `Image Store`) and application concepts ([https://learn.microsoft.com/azure/service-fabric/service-fabric-technical-overview](https://learn.microsoft.com/azure/service-fabric/service-fabric-technical-overview)).
[^sf-az]: **Microsoft Learn, *Deploy a Service Fabric Managed Cluster Across Availability Zones***: Fault Domains, Upgrade Domains, and why zone resilience requires spanning three Availability Zones ([https://learn.microsoft.com/azure/service-fabric/how-to-managed-cluster-availability-zones](https://learn.microsoft.com/azure/service-fabric/how-to-managed-cluster-availability-zones)).
[^sf-sfmc]: **Microsoft Learn, *Service Fabric Managed Clusters Overview***: Encapsulated resource model vs classic clusters, `Basic` vs `Standard` SKUs, 90-day certificate auto-rotation, and side-by-side migration requirement ([https://learn.microsoft.com/azure/service-fabric/overview-managed-cluster](https://learn.microsoft.com/azure/service-fabric/overview-managed-cluster)).
[^sf-model]: **Microsoft Learn, *Model an Application in Service Fabric***: `ApplicationType`, `ServiceType`, `ApplicationManifest.xml`, `ServiceManifest.xml`, and independent `Code`, `Config`, and `Data` package versioning ([https://learn.microsoft.com/azure/service-fabric/service-fabric-application-model](https://learn.microsoft.com/azure/service-fabric/service-fabric-application-model)).
