# 05: Storage, CSI, Configuration, and Stateful Boundaries

Stateless containers can be killed and rescheduled onto any Availability Zone in seconds; the moment you attach configuration files, scratch buffers, or persistent disks, physics and topology come roaring back.
Engineers routinely get paged because a `ConfigMap` edit never reloaded inside `.NET` (due to a single `subPath` line in YAML), an in-memory `emptyDir` silently triggered `OOMKilled` (`137`), a `StatefulSet` pod hung forever in `ContainerCreating` after an Availability Zone outage because its Azure Disk was `LRS`-pinned to the dead zone, or a team tried to run a mission-critical relational database on `Azure Files` SMB shares.

This module covers safe configuration projection in `.NET`, how the **Container Storage Interface (`CSI`)** binds Azure storage across Availability Zones, and the Principal decision boundary between running stateful storage inside `AKS` versus consuming managed Azure PaaS data tiers.

> **Prerequisites & related fundamentals:** Builds on [Module 02](./02-containers-cgroups-and-dotnet-runtime-mechanics.md) and [Module 03](./03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md); see [`../principal-software-engineer/Module 07`](../principal-software-engineer/07-write-ahead-logs-and-storage-engines.md) for `fsync`/WAL storage-engine invariants, and [`../azure-essentials/Module 05`](../azure-essentials/05-storage-relational-databases-and-caching.md) & [`Module 06`](../azure-essentials/06-cosmos-db-partitioning-consistency-and-change-feed.md) for Azure managed storage and databases.

---

## 1. `ConfigMap` and `Secret` projection, the `subPath` trap, and immutable rollouts

Kubernetes offers two ways to inject `ConfigMap` and `Secret` key-value pairs into a `.NET` container, with sharply different update mechanics[^k8s-configmap]:
1. **Environment Variables (`env` / `envFrom`)**: Static for the entire lifetime of the container process. Editing the `ConfigMap` does nothing until a rollout replaces the Pod.
2. **Mounted Volumes**: `kubelet` projects each key as a file inside a timestamped directory (`..2026_12_05_...`) pointed to by a **`..data` symlink**. When a `ConfigMap` changes, `kubelet` writes a fresh directory on its periodic sync loop (~`60 to 90 seconds`) and executes an **atomic `rename()` swap of the `..data` symlink** so readers never observe half-written files.

Watch out for two classic traps when pairing mounted `ConfigMap`s with ASP.NET Core:
- **The `subPath` Inode Trap**: If you mount only a single file into `/app/appsettings.Production.json` using **`subPath: appsettings.Production.json`**, Linux bind-mounts that single file's original inode directly. When `kubelet` later swaps `..data`, the bind-mounted inode never updates: **mounted `subPath` files NEVER receive live `ConfigMap` or `Secret` updates.** Mount the whole directory (for example at `/mnt/config`) and load it via `AddKeyPerFile` (or `AddJsonFile` bound to `IOptionsMonitor<T>`):

```csharp
namespace Meridian.Ingest.Configuration;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

public static class ConfigMountExtensions
{
    public static WebApplicationBuilder AddMountedDirectoryConfig(this WebApplicationBuilder builder)
    {
        // Mount the entire directory (/mnt/config), never a single subPath file, so kubelet ..data swaps fire FileSystemWatcher.
        if (Directory.Exists("/mnt/config"))
        {
            builder.Configuration.AddKeyPerFile(directoryPath: "/mnt/config", optional: false, reloadOnChange: true);
        }

        builder.Services.Configure<IngestRateLimitOptions>(builder.Configuration.GetSection("RateLimits"));
        return builder;
    }
}
```

- **Live Cluster-Wide Flips vs Safe Deployment Practices**: Even when live reload works, mutating one shared `ConfigMap` in place flips all `60` pods across all three Availability Zones within `90 seconds` with zero canary bake. For behavior-changing settings, prefer **immutable versioned `ConfigMap`s** (`immutable: true`, with Kustomize `configMapGenerator` appending a content hash like `meridian-cfg-8f2a9c`), triggering a normal `Deployment` rolling update gated by readiness and canary checks. Also remember that `ConfigMap` and `Secret` objects share **`etcd`'s strict `1 MiB` per-object limit**: large tenant rule bundles belong in `ZRS` Blob Storage, never `etcd`[^k8s-configmap].

---

## 2. `PV`, `PVC`, `StorageClass`, `emptyDir` `tmpfs`, and AKS CSI drivers

Before attaching remote disks, check ephemeral scratch storage (`emptyDir`):
- **`emptyDir: {}` (Default Disk-Backed)**: Lives on the node's ephemeral OS/temp disk, cleared on Pod removal, and counted against `ephemeral-storage` limits (`kubelet` evicts the Pod if logs + `emptyDir` exhaust node disk).
- **`emptyDir: { medium: Memory, sizeLimit: 128Mi }` (`tmpfs`)**: Backed by Linux RAM. Crucially, **every byte written to a `Memory` `emptyDir` counts directly against the container's `cgroups v2` `limits.memory`**. Writing a `300 MiB` temp archive into `tmpfs` inside a `1 GiB` `.NET` container steals straight from your `25%` non-GC headroom and triggers `OOMKilled` (`Exit Code 137`)[^k8s-volumes].

For durable storage across Pod restarts, workloads request a **`PersistentVolumeClaim` (`PVC`)** referencing a **`StorageClass`**, which dynamically provisions an Azure backing resource and a **`PersistentVolume` (`PV`)** via out-of-tree **Container Storage Interface (`CSI`)** drivers[^aks-csi]:

```text
[ Pod + PVC (StorageClass: managed-csi-zrs, volumeBindingMode: WaitForFirstConsumer) ]
         |
         |  1. kube-scheduler picks Node in AZ 2 FIRST (WaitForFirstConsumer prevents AZ mismatch)
         v
[ CSI Controller (disk.csi.azure.com) ] ---> 2. Creates & attaches Premium_ZRS Disk to VMSS Node in AZ 2
         |
         v
[ Node kubelet CSI Plugin ] ------------> 3. Formats ext4/xfs & bind-mounts LUN into Container mount ns
```

Compare AKS's storage options across access modes, latency, and zone failure behavior[^aks-csi][^aks-storage]:

| Storage Option | Access Mode | Backing Azure Tech & Latency | Zone Failure & Operational Guardrails |
| --- | --- | --- | --- |
| **Azure Disk CSI (`managed-csi` / `PremiumV2`)** | **`ReadWriteOnce` (`RWO`)** (single node) | Managed Block SSD (`ext4`/`xfs`); `< 1-2 ms`, high IOPS | **`LRS` disks (`Premium_LRS`, `PremiumV2_LRS`) cannot attach across AZs.** Use **`Premium_ZRS` / `StandardSSD_ZRS`** if a single pod must reschedule to AZ 2 when AZ 1 fails, and check VM SKU **max data disk count** (`8-32` disks/node). |
| **Azure Files CSI (`azurefile-csi`)** | **`ReadWriteMany` (`RWX`)** (many nodes) | Shared `SMB 3.1.1` or Premium **`NFS v4.1`** (`ZRS` available) | Great for shared Dropboxes, config artifacts, or legacy file shares. **Never put SQLite, RocksDB, or high-IOPS database WALs on SMB/NFS** (network lock & metadata latency). |
| **Azure Blob CSI (`blob.csi.azure.com`)** | **`RWX`** (FUSE `BlobFuse2` or `NFS v3`) | Object storage streamed via local cache | Ideal for read-heavy ML weights or bulk log archival; **not POSIX-atomic for random in-place database writes**. |
| **Local Ephemeral NVMe / Azure Container Storage** | Node-local (`RWO`) or pooled SAN | Physical NVMe SSDs on `Lsv3` / `Edsv5` VMs (`< 100 us`) | Blistering IOPS for rebuildable shard caches or app-replicated engines; **node termination destroys un-replicated local NVMe data**. |

### Two Classic `Azure Disk CSI` Production Outages

1. **The `LRS` + Multi-AZ `StatefulSet` Deadlock**: If a `StorageClass` uses `Premium_LRS` (`volumeBindingMode: Immediate`), Azure creates the disk in say `AZ 1`. If `AZ 1` suffers a power outage, `kube-scheduler` cannot schedule that Pod onto healthy nodes in `AZ 2` or `AZ 3` (`volume node affinity conflict`). Always set **`volumeBindingMode: WaitForFirstConsumer`**, and choose either **`ZRS` managed disks** (so Azure detaches and re-attaches the disk into `AZ 2` on node loss) or application-level quorum replication across three `LRS`-backed replicas pinned one per AZ:

```yaml
apiVersion: storage.k8s.io/v1
kind: StorageClass
metadata:
  name: meridian-premium-zrs
provisioner: disk.csi.azure.com
parameters:
  skuName: Premium_ZRS           # Synchronously replicated across AZs 1, 2, 3; attaches across zones on node loss
reclaimPolicy: Retain            # Protects production data against accidental PVC deletion
allowVolumeExpansion: true
volumeBindingMode: WaitForFirstConsumer
```

2. **Stuck Multi-Attach Errors (`Multi-Attach error for volume`)**: Because `Azure Disk` is `RWO`, if a worker node freezes due to a kernel panic or network partition, Kubernetes refuses to detach/re-attach the disk to a new node until `kube-controller-manager` confirms the old node is dead or fenced (~`5-6 minutes` default timeout), protecting your `ext4` filesystem from catastrophic dual-write corruption.

---

## 3. Principal decision framework: stateful workloads in AKS vs Azure PaaS

"Can Kubernetes run stateful databases via Operators (`CloudNativePG`, Strimzi, Elastic)?" **Yes.**
"Should your product engineering team run its primary customer billing database inside `AKS`?" **Almost always no.**

Use this boundary when defending architecture choices[^aks-storage]:
- **Default to Managed Azure PaaS (`PostgreSQL Flexible Server`, `Azure SQL`, `Cosmos DB`, `Azure Managed Redis`, `Event Hubs`, `Blob Storage`)** over Private Endpoints for **durable systems of record**. Azure owns cross-AZ synchronous quorum replication, continuous WAL archival and Point-in-Time Restore (`PITR`) testing, storage auto-grow, OS/engine security patching, and split-brain fencing without consuming your cluster upgrade error budget.
- **Run Stateful Storage Inside `AKS` (`StatefulSet` + Local NVMe or `ZRS` Disk CSI)** when **colocation physics or specialized engines demand it**:
  1. **Rebuildable Derived State & Hot Shard Caches**: Partitioned RocksDB, Lucene, or memory-mapped vector/rule indexes (`meridian-rule-engine`) mounted on local NVMe SSDs for `< 100 us` lookups, where `ZRS` Blob Storage or `Event Hubs` remains the authoritative source of truth.
  2. **Stateful Stream Processing Checkpoints**: Low-latency sliding-window state stores periodically snapshotted to Azure Blob Storage.
  3. **Cloud-Portable Regulated Appliances**: Customer-hosted / sovereign edge deployments where Azure PaaS services do not exist.

---

## 4. Storage and stateful boundaries in `Meridian`

**`Meridian`** keeps all authoritative customer state in managed Azure PaaS (`PostgreSQL Flexible Server`, `Cosmos DB`, `Event Hubs`, and `ZRS Blob Storage`) accessed privately over **Azure Private Link**.
Inside `AKS`, `meridian-rule-engine` runs as a `StatefulSet` across `AZ 1, 2, 3` backed by **local ephemeral NVMe disks** holding compiled RocksDB tenant rule shards hydrated at startup from `ZRS Blob Storage` (giving sub-millisecond evaluation with zero `LRS` cross-zone lock-in because any lost pod rebuilds from Blob snapshots in seconds).
All `.NET` services receive runtime config via **immutable hash-suffixed `ConfigMap`s** rolled out progressively rather than `subPath` mounts.

---

## Before you move on

- **Never use `subPath` if you expect live `ConfigMap` / `Secret` volume reloads**, keep objects well below `etcd`'s `1 MiB` ceiling, and prefer **immutable hash-named `ConfigMap` rollouts** for behavioral config changes.
- **Remember `emptyDir: { medium: Memory }` counts against `cgroups v2` `limits.memory` (`OOMKilled` `137`)**, always set `WaitForFirstConsumer` on `StorageClass`es, and never assume an **`LRS` Azure Disk** can fail over across Availability Zones (use **`ZRS` disks** or app-layer AZ replication).
- **Keep authoritative systems of record in managed Azure PaaS (`PostgreSQL`, `Cosmos DB`, `Blob`)** while reserving `AKS` `StatefulSet`s and local NVMe/`ZRS` CSI disks for derived indexes, low-latency caches, and stream state.

Quick self-check before moving on: an engineer deploys a single-replica `.NET` job coordinator on a 3-AZ `AKS` cluster with a `PVC` using `managed-csi-premium` (`Premium_LRS`), mounts its TLS certificate via `subPath: tls.crt` from a `Secret` rotated monthly by `cert-manager`, and writes `400 MiB` of scratch CSVs to an `emptyDir: { medium: Memory }` inside a `1Gi` memory-limited pod.
Predict all **three** ticking time bombs (on cert renewal, peak CSV batch, and AZ outage) and state the exact architectural fix for each.
Revisit Sections 1 and 2 if needed, then continue to [Module 06: Identity, RBAC, Pod Security, and Workload Identity](./06-identity-rbac-pod-security-and-workload-identity.md).

---

### Sources

[^k8s-configmap]: **Kubernetes Documentation, *ConfigMaps & Secrets***: Kubelet atomic `..data` symlink projection, `subPath` update limitation, and `1 MiB` `etcd` size limit ([https://kubernetes.io/docs/concepts/configuration/configmap/](https://kubernetes.io/docs/concepts/configuration/configmap/)).
[^k8s-volumes]: **Kubernetes Documentation, *Volumes (`emptyDir` and Persistent Volumes)***: Disk-backed vs `medium: Memory` (`tmpfs` charged against container memory limit) and `WaitForFirstConsumer` topology binding ([https://kubernetes.io/docs/concepts/storage/volumes/#emptydir](https://kubernetes.io/docs/concepts/storage/volumes/#emptydir)).
[^aks-csi]: **Microsoft Learn, *Container Storage Interface (CSI) Drivers on AKS***: `Azure Disks CSI`, `Azure Files CSI`, and `Azure Blob Storage CSI` drivers, capabilities, and attach limits ([https://learn.microsoft.com/azure/aks/csi-storage-drivers](https://learn.microsoft.com/azure/aks/csi-storage-drivers)).
[^aks-storage]: **Microsoft Learn, *Storage Options for Applications in AKS***: `LRS` vs `ZRS` disk zone residency, ephemeral OS/NVMe disks, SMB vs NFS `Azure Files`, and stateful workload guidance ([https://learn.microsoft.com/azure/aks/concepts-storage](https://learn.microsoft.com/azure/aks/concepts-storage)).
