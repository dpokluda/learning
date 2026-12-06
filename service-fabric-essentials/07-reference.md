# 07: Reference: Matrices, C# Transaction Checklist, Formulas, and Failure Modes

Use this module as a rapid pre-review, pre-migration, or 2 AM on-call reference.
It consolidates the programming-model and `AKS` migration matrices, quorum and upgrade formulas, canonical C# `StatefulService` + `ITransaction` checklist, and top production failure modes from Modules 01 through 06.

---

## 1. Rapid selection & `SF`-to-`AKS` decomposition matrices

### Service Fabric Programming Models ([Module 02](./02-programming-models-lifecycle-and-partition-routing.md))

| Model | Reach For It When... | Avoid / Watch Out When... |
| --- | --- | --- |
| **Stateless Reliable Service** | Front-door Kestrel gateways (`IngressGateway`), protocol adapters, and stateless workers needing `ServicePartitionResolver` + zero-restart `Config` updates. | Storing un-replicated per-tenant session state in process RAM. |
| **Stateful Reliable Service** | Sub-millisecond co-located reads, multi-key/multi-dictionary ACID transactions, range scans, and high-RPS partitioned state (`PolicyCoordinator`). | Partition count is undersized (immutable after creation) or values exceed `80 KB` (`LOH`). |
| **Reliable Actors** | Hundreds of thousands of independent, low-RPS entities (`DeviceSessionActor`) benefiting from single-threaded turns, durable reminders, and idle RAM GC. | Cross-actor fan-out aggregations, call cycles (`A -> B -> A` reentrancy/deadlocks), or hot singletons. |
| **Containers & Guest Executables** | Hosting existing binaries, polyglot tools, or containerized `.NET` services slated for near-term lift onto `AKS`. | Expecting direct in-process `IReliableStateManager` access. |

### Decomposing Service Fabric Primitives onto `AKS` + Azure PaaS ([Module 06](./06-architectural-tradeoffs-and-migrating-to-aks.md))

| Service Fabric Source | Cloud-Native Target (`AKS` Stamp) | Key Engineering Translation |
| --- | --- | --- |
| **`SFMC` `Primary` / `Secondary` Node Types** | **`AKS Standard`** (`System` + `User` VMSS / `NAP` across 3 AZs) | Replace `PlacementConstraints` with node taints/affinities + `topologySpreadConstraints`. |
| **`StatelessService` + `KestrelCommunicationListener`** | **`Deployment` + `Gateway API` (`AGC`) / Headless gRPC** | Move `RunAsync(ct)` into `BackgroundService.ExecuteAsync(ct)` + `5s` `SIGTERM` drain delay. |
| **`Settings.xml` + `ConfigurationPackageModifiedEvent`** | **Immutable/Mounted `ConfigMap` + `Azure App Configuration`** | Avoid `subPath` volume mounts if using `IOptionsMonitor<T>` live reloads. |
| **`IReliableDictionary` (System of Record)** | **`Cosmos DB`** (`TransactionalBatch` + `IfMatchEtag` + Change Feed) or **`PostgreSQL`** | Replace `2PL` `LockMode.Update` locks with `ETag` (`HTTP 412`) optimistic concurrency retries. |
| **`IReliableDictionary` (Hot Counters / Leases)** | **`Azure Managed Redis`** (Lua scripts) or **`AKS` Local NVMe** | Keep sub-millisecond rate-limit math atomic inside a single Redis `EVALSHA` call. |
| **`IReliableConcurrentQueue` / `IReliableQueue`** | **`Azure Service Bus`** (`Peek-Lock` + `SessionId`) or **`Event Hubs`** + **`KEDA`** | Use `SessionId` when strict `IReliableQueue` FIFO ordering is required per tenant. |
| **`Reliable Actors` (`ActorService`)** | **`.NET Orleans` (`v8/9/10`) on `AKS`** (`UseKubernetesHosting`) | Map `Actor` -> `Grain`, `ActorReminder` -> `IGrainReminder` backed by `Cosmos DB` / `Redis`. |

---

## 2. Key Service Fabric numbers, quorum math, and upgrade formulas

| Parameter / Concept | Production Standard / Formula | Why It Matters |
| --- | --- | --- |
| **Write Quorum Size** | $Q = \lfloor V / 2 \rfloor + 1$ (where $V \in [\text{MinReplicaSetSize}, \text{TargetReplicaSetSize}]$) | Majority of current view $V$ must ACK WAL append before `CommitAsync()` completes. |
| **Production Stateful Replica Set** | **`TargetReplicaSetSize = 5`, `MinReplicaSetSize = 3`** (across `3` AZs, `>= 5` `UD`s) | Survives `1` planned `UD` upgrade + `2` unplanned node faults without `QuorumLoss`; **never use `3 / 2`**. |
| **`SFMC Standard` Cluster Floor** | **`>= 5` nodes (`>= 6` recommended: `2` per AZ across `AZ 1, 2, 3`)** on dedicated `Primary` pool | `Basic` SKU (`3` nodes, `1` node type, no AZs) is strictly non-production; **no in-place classic->`SFMC` conversion**. |
| **`System.Fabric.Epoch`** | `(DataLossNumber, ConfigurationNumber)` monotonic 128-bit pair | Fences zombie former `Primary`s on every reconfiguration (`ConfigurationNumber++`) or data-loss recovery (`DataLossNumber++`). |
| **`ITransaction` Default Lock Timeout** | **`4 seconds`** (never pass `TimeSpan.MaxValue`) | Bounds 2PL deadlock detection (`TimeoutException`) and stalled replication waits. |
| **Reliable Dictionary Item Size** | **`< 80 KB`** (`TKey + TValue` serialized) | Avoids `.NET` Large Object Heap (`LOH`) fragmentation and `ReplicationQueueFull` stalls. |
| **`CheckpointThresholdInMB`** | **`>= 2x` max tx size**, tuned to checkpoint every **`30-120 seconds`** | Too tiny (`1 MB` default under heavy writes) thrashes disk checkpoints; too huge delays crash recovery. |
| **`RunAsync` Cancellation Deadline** | Return in **`< 1-5 seconds`** (hard forcible kill at **`15 minutes`**) | Service Fabric blocks `SwapPrimary` and `UD` upgrades until `RunAsync(cancellationToken)` exits. |
| **Monitored Upgrade Timers** | Set finite **`UpgradeDomainTimeout` (`~20m`)**, **`UpgradeTimeout` (`~90m`)**, **`HealthCheckStableDuration` (`>= 120-180s`)** | `UpgradeDomainTimeout` and `UpgradeTimeout` default to **Infinite**; always pair with `FailureAction = Rollback`. |

---

## 3. Canonical C# `StatefulService` & `ITransaction` production checklist

Before merging any stateful Service Fabric PR, verify all ten invariants:
1. **Immutable Value Types (`sealed record`)**: Values read via `TryGetValueAsync` or `TryPeekAsync` are **never mutated in place**; updates allocate a new instance (`with` / deep copy) and pass it to `SetAsync` / `AddOrUpdateAsync`.
2. **Deadlock-Free Locking**: Read-then-write paths pass **`LockMode.Update`** to `TryGetValueAsync`, and transactions touching multiple keys or dictionaries acquire locks in **strict deterministic (`StringComparer.Ordinal`) order**.
3. **Sequential Single-Threaded `ITransaction`**: Zero `Task.WhenAll` or `Parallel.ForEachAsync` sharing an `ITransaction`, zero nested `CreateTransaction()` scopes, and `StateManager.GetOrAddAsync` is never mixed into the first data-mutation transaction.
4. **Zero I/O Inside `using (ITransaction)`**: External HTTP, gRPC, SQL, or Blob calls execute **before** `CreateTransaction()` or **after** `await tx.CommitAsync()`, never while holding 2PL locks and pinning WAL truncation.
5. **Guaranteed Transaction Disposal**: Every `ITransaction` (especially `Snapshot` `CreateEnumerableAsync` loops) is wrapped in an explicit `using (ITransaction tx = ...)` block and enumerated strictly *inside* that scope before disposal.
6. **Prompt `RunAsync(CancellationToken)` Exit**: Every loop and `Task.Delay` passes `cancellationToken`, and catch blocks rethrow `OperationCanceledException` and exit cleanly on `FabricNotPrimaryException` or `FabricObjectClosedException`.
7. **Deterministic Partition Hashing**: `UniformInt64Range` clients hash tenant/entity IDs with `XxHash64` or `FNV-1a`, **never** `string.GetHashCode()`.
8. **Port-Safe Kestrel & Cached Resolution**: `KestrelCommunicationListener` enables `ServiceFabricIntegrationOptions.UseUniqueServiceUrl`, and `ServicePartitionResolver` retries pass the stale `ResolvedServicePartition` (`ResolveAsync(previousRsp, ct)`).
9. **Custom Load Metrics Preserve Defaults**: `Partition.ReportLoad` runs on a ~30s timer, and `ServiceLoadMetrics` explicitly re-declares `PrimaryCount` (`Medium`) and `ReplicaCount` (`Low`) alongside custom `High`-weight metrics.
10. **Zero-Secret & `CN`-Pinned Security**: No secrets in `Settings.xml` (Managed Identity only), certificates pinned by **Subject `CN` + Issuer**, and semantic SLO breaches reported via `Partition.ReportPartitionHealth`.

---

## 4. High-signal Service Fabric + `.NET` 2 AM failure modes & fixes

| 2 AM Production Symptom | Underlying Service Fabric / `.NET` Root Cause | Safe Mitigation & Architectural Fix |
| --- | --- | --- |
| **Tenant balance resets to an older value right after a `Primary` failover** | C# code mutated a property on the class reference returned by `TryGetValueAsync` without calling `SetAsync`, updating `Primary` RAM while replicating **zero bytes** to WAL/secondaries. | Convert stored values to immutable `sealed record`s and always write back via `SetAsync` / `AddOrUpdateAsync` ([Module 03](./03-stateful-replication-reliable-collections-and-transactions.md)). |
| **Spikes of `TimeoutException` (`4s`) on `TryGetValueAsync` / `SetAsync` under concurrency** | Two transactions took default `Shared` locks (`RepeatableRead`) on the same key and deadlocked upgrading to `Exclusive`, or locked keys `(K1, K2)` vs `(K2, K1)`. | Pass `LockMode.Update` on read-for-update calls and sort multi-key/dictionary operations deterministically ([Module 03](./03-stateful-replication-reliable-collections-and-transactions.md)). |
| **Disk fills up & writes fail with `TransactionFaultedException` (`log truncation blocked`)** | A background job created a `Snapshot` transaction (`CreateEnumerableAsync`) without disposing it, or held an `ITransaction` open across a hung external HTTP call. | Wrap every transaction in `using`, enumerate inside the `using` scope, move I/O outside `ITransaction`, and tune `CheckpointThresholdInMB` ([Module 03](./03-stateful-replication-reliable-collections-and-transactions.md)). |
| **Monitored upgrade hangs on `UD 0` for `15` minutes, then aborts/rolls back** | `StatefulService.RunAsync(ct)` swallowed `OperationCanceledException` or ignored `ct`, blocking `Phase0 Demote` during `SwapPrimary`. | Pass `cancellationToken` to every async call in `RunAsync` and exit immediately on cancellation or `FabricNotPrimaryException` ([Module 02](./02-programming-models-lifecycle-and-partition-routing.md)). |
| **Clients receive wrong tenant's data (`HTTP 200`) briefly during replica movement** | Multiple HTTP replicas share host ports without `UseUniqueServiceUrl`, or `ServicePartitionResolver` retried `ResolveAsync(uri, key)` instead of `ResolveAsync(staleRsp)`. | Enable `ServiceFabricIntegrationOptions.UseUniqueServiceUrl` (`410 Gone` guard) and pass `staleRsp` on re-resolve ([Module 02](./02-programming-models-lifecycle-and-partition-routing.md)). |
| **Partition wedged in `QuorumLoss` during routine upgrade + single VM reboot** | Service was configured with `TargetReplicaSetSize = 3, MinReplicaSetSize = 2`; downshifted `{B, C}` view lost `B`, and `A` rebooting cannot satisfy `{B, C}` quorum. | Recover `Node B` (do **not** run `Repair-ServiceFabricPartition` prematurely), then reconfigure to **`Target = 5, Min = 3`** ([Modules 03](./03-stateful-replication-reliable-collections-and-transactions.md) & [05](./05-safe-upgrades-security-observability-and-incident-triage.md)). |
| **`System.Replicator` warns `ReplicationQueueFull` and write p99 jumps `100x`** | Slow secondary disk I/O or oversized (`> 80 KB` `LOH`) values exhausted `MaxPrimaryReplicationQueueMemorySize`. | Inspect lagging secondary `LSN`s, split values `< 80 KB`, gate concurrent C# commits (`SemaphoreSlim`), and use NVMe/Premium SSDs ([Module 05](./05-safe-upgrades-security-observability-and-incident-triage.md)). |
| **One VM runs at `95%` CPU while 7 sibling VMs sit at `15%` CPU, yet `CRM` is idle** | Relying solely on default `PrimaryCount` (`1 = 1`), or custom `ReportLoad` metric sits below `ActivityThresholds` / `BalancingThresholds`. | Report live RPS/memory via `Partition.ReportLoad`, re-declare `PrimaryCount`/`ReplicaCount`, and salt mega-tenant hot keys ([Module 04](./04-partitioning-cluster-resource-manager-and-load-balancing.md)). |
| **Adding one custom metric caused all `64` idle `Primary`s to pile onto `2` VMs at boot** | Defining any custom `ServiceLoadMetrics` silently disables default `PrimaryCount` and `ReplicaCount` balancing. | Explicitly include `PrimaryCount` (`Medium`) and `ReplicaCount` (`Low`) in `ServiceLoadMetrics` ([Module 04](./04-partitioning-cluster-resource-manager-and-load-balancing.md)). |
| **Reliable Actor methods suddenly throw `TimeoutException` under partner callback traffic** | Actor `A` called Actor `B` which called back into `A` with `ActorReentrancyMode.Disallowed` (or `A <-> B` crossed simultaneously), deadlocking turn locks. | Break cyclic actor call graphs using one-way events/queues, or move coupled state into a `StatefulService` ([Module 02](./02-programming-models-lifecycle-and-partition-routing.md)). |
| **Cluster nodes fail to form Federation ring or HTTPS drops after 90-day Key Vault renewal** | Cluster or endpoint manifest pinned X.509 certificate **SHA-1 thumbprint** instead of Subject Common Name (`CN`). | Migrate to `SFMC` 90-day managed cluster certs and declare custom certs by **`CertificateCommonName` + Issuer** ([Module 05](./05-safe-upgrades-security-observability-and-incident-triage.md)). |
| **Requests route to random partitions after `.NET` client pods restart** | Client computed `ServicePartitionKey(long)` using `.NET`'s randomized per-process `string.GetHashCode()`. | Replace with deterministic cross-process hashing (`System.IO.Hashing.XxHash64` or `FNV-1a`) ([Module 04](./04-partitioning-cluster-resource-manager-and-load-balancing.md)). |

---

## 5. Official documentation links

1. **Service Fabric Architecture (Federation Ring, Lease Agent, Reliability, Management)**: [https://learn.microsoft.com/azure/service-fabric/service-fabric-architecture](https://learn.microsoft.com/azure/service-fabric/service-fabric-architecture)
2. **Service Fabric Managed Clusters (`SFMC`) Overview & 3-AZ Topology**: [https://learn.microsoft.com/azure/service-fabric/overview-managed-cluster](https://learn.microsoft.com/azure/service-fabric/overview-managed-cluster) · [https://learn.microsoft.com/azure/service-fabric/how-to-managed-cluster-availability-zones](https://learn.microsoft.com/azure/service-fabric/how-to-managed-cluster-availability-zones)
3. **Reliable Services Lifecycle (`RunAsync`, `OnCloseAsync`, `Abort`, Primary Swaps)**: [https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-lifecycle](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-lifecycle)
4. **ASP.NET Core `KestrelCommunicationListener` & `ServicePartitionResolver`**: [https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-communication-aspnetcore](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-communication-aspnetcore)
5. **Reliable Actors (Virtual Actors, Turn Concurrency, Reentrancy, GC)**: [https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-actors-introduction](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-actors-introduction)
6. **Stateful Replica Set Sizing (`5/3` vs `3/2`) & Reconfiguration (`Epoch`)**: [https://learn.microsoft.com/azure/service-fabric/service-fabric-best-practices-replica-set-size-configuration](https://learn.microsoft.com/azure/service-fabric/service-fabric-best-practices-replica-set-size-configuration) · [https://learn.microsoft.com/azure/service-fabric/service-fabric-concepts-reconfiguration](https://learn.microsoft.com/azure/service-fabric/service-fabric-concepts-reconfiguration)
7. **Reliable Collections Transactions, 2PL Locks (`LockMode.Update`), and Guidelines**: [https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-reliable-collections-transactions-locks](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-reliable-collections-transactions-locks) · [https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-reliable-collections-guidelines](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-reliable-collections-guidelines)
8. **Partitioning & Cluster Resource Manager (`CRM` Metrics & `ReportLoad`)**: [https://learn.microsoft.com/azure/service-fabric/service-fabric-concepts-partitioning](https://learn.microsoft.com/azure/service-fabric/service-fabric-concepts-partitioning) · [https://learn.microsoft.com/azure/service-fabric/service-fabric-cluster-resource-manager-metrics](https://learn.microsoft.com/azure/service-fabric/service-fabric-cluster-resource-manager-metrics)
9. **Monitored Application Upgrades, Health Model, and System Health Troubleshooting**: [https://learn.microsoft.com/azure/service-fabric/service-fabric-application-upgrade-parameters](https://learn.microsoft.com/azure/service-fabric/service-fabric-application-upgrade-parameters) · [https://learn.microsoft.com/azure/service-fabric/service-fabric-understand-and-troubleshoot-with-system-health-reports](https://learn.microsoft.com/azure/service-fabric/service-fabric-understand-and-troubleshoot-with-system-health-reports)
10. **Managed Identity & Common Name (`CN`) Certificates on `SFMC`**: [https://learn.microsoft.com/azure/service-fabric/how-to-managed-identity-managed-cluster-virtual-machine-scale-sets](https://learn.microsoft.com/azure/service-fabric/how-to-managed-identity-managed-cluster-virtual-machine-scale-sets) · [https://learn.microsoft.com/azure/service-fabric/service-fabric-create-cluster-using-cert-cn](https://learn.microsoft.com/azure/service-fabric/service-fabric-create-cluster-using-cert-cn)
11. **Strangler Fig Migration to `AKS` & `.NET Orleans` Kubernetes Hosting**: [https://learn.microsoft.com/azure/architecture/patterns/strangler-fig](https://learn.microsoft.com/azure/architecture/patterns/strangler-fig) · [https://learn.microsoft.com/azure/aks/zero-downtime-migration](https://learn.microsoft.com/azure/aks/zero-downtime-migration) · [https://learn.microsoft.com/dotnet/orleans/deployment/kubernetes](https://learn.microsoft.com/dotnet/orleans/deployment/kubernetes)
