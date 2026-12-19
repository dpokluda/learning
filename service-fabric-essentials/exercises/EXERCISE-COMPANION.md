# Exercise Companion: Sections 01 to 06

> Read [`00-HOW-TO-USE.md`](./00-HOW-TO-USE.md) first.
> Work through **Part A** and **Part B** with the module closed before checking [`ANSWER-BOOK.md`](./ANSWER-BOOK.md).

## Section Index

| Section | Module | Core Principal skill practiced |
| --- | --- | --- |
| [Section 01](#section-01-cluster-architecture-rings-and-managed-clusters) | [01 Cluster Architecture & SFMC](../01-cluster-architecture-rings-and-managed-clusters.md) | Federation ring & lease fencing, `fabric:/System` services, `FD` vs `UD`, `SFMC` 3-AZ node isolation, `Code/Config/Data` |
| [Section 02](#section-02-programming-models-lifecycle-and-partition-routing) | [02 Models, Lifecycle & Routing](../02-programming-models-lifecycle-and-partition-routing.md) | Reliable Services vs Actors, `RunAsync` demotion, Kestrel `UseUniqueServiceUrl`, `ServicePartitionResolver` vs Reverse Proxy |
| [Section 03](#section-03-stateful-replication-reliable-collections-and-transactions) | [03 Replication & C# Transactions](../03-stateful-replication-reliable-collections-and-transactions.md) | `5/3` vs `3/2` quorum math, `Epoch` fencing, WAL/checkpoints, C# `ITransaction` 2PL locks, and reference immutability |
| [Section 04](#section-04-partitioning-cluster-resource-manager-and-load-balancing) | [04 Partitioning & CRM Balancing](../04-partitioning-cluster-resource-manager-and-load-balancing.md) | `UniformInt64Range` sizing, deterministic hashing, `CRM` simulated annealing, custom `ReportLoad` & default-metric trap |
| [Section 05](#section-05-safe-upgrades-security-observability-and-incident-triage) | [05 Upgrades, Security & Triage](../05-safe-upgrades-security-observability-and-incident-triage.md) | Monitored `UD` rollbacks, `ReportPartitionHealth`, `CN` cert rotation + Managed ID, `ReplicationQueueFull` & `QuorumLoss` |
| [Section 06](#section-06-architectural-tradeoffs-and-migrating-to-aks) | [06 Tradeoffs & Migrating to AKS](../06-architectural-tradeoffs-and-migrating-to-aks.md) | Co-located vs disaggregated matrix, `SF` vs `AKS` vs `Orleans`, `YARP` strangler, `Cosmos DB` `TransactionalBatch`, parity |

---

## Section 01: Cluster Architecture, Rings, and Managed Clusters

### Part A: Active Recall

1. How does Service Fabric's **Federation subsystem** organize nodes without an external store like `etcd`, and how does the kernel **Lease Agent** prevent split-brain token ownership during an asymmetric network partition?
2. State the exact responsibility of each core **`fabric:/System`** service: `Failover Manager (FM)`, `Cluster Manager (CM)`, `Health Manager (HM)`, `Naming Service`, and `Image Store`.
3. Contrast **Fault Domains (`FD`s)** with **Upgrade Domains (`UD`s)**, explaining how they interact as a 2D placement grid when an `SFMC` cluster spans three Azure Availability Zones.
4. Compare **Service Fabric Managed Clusters (`SFMC`) `Standard` SKU** against both `SFMC Basic` and classic `Microsoft.ServiceFabric/clusters`, including what is required to move an existing classic cluster to `SFMC`.
5. Why does `ServiceManifest.xml` version **`Code`**, **`Config`**, and **`Data`** packages independently, and how does a C# service absorb a `Config`-only upgrade with zero process restart or `Primary` swap?

### Part B: Design, C# Code Review & Troubleshooting Scenarios

1. **Architecture Review Scenario (`SFMC` Topology & Classic Migration Proposal)**: A platform team running a classic 5-node single-zone Service Fabric cluster proposes an "in-place weekend ARM template upgrade" to convert the cluster resource to `Microsoft.ServiceFabric/managedClusters` (`Basic` SKU, `4` nodes split `2 + 2` across `AZ 1` and `AZ 2`), hosting both `fabric:/System` and their public HTTPS gateway on that single node pool to minimize VM cost. Identify every architectural and platform defect in this plan and specify a production-ready `SFMC` design.
2. **Troubleshooting & Operations Scenario (Zero-Downtime Feature-Flag Rollout Causing Unexpected Failovers)**: `Meridian`'s stateful `PolicyCoordinator` stores rate-limit overrides inside `Config/Settings.xml`. Whenever on-call engineers update a single parameter in `Settings.xml`, every `UD` suffers a wave of Kestrel connection resets and `Primary` failovers across all `64` partitions. Diagnose the two ways teams accidentally trigger process restarts during config rollouts (`Code` version bumps or `ForceRestart`), and show the exact C# pattern needed to apply `Settings.xml` changes live in memory.

---

## Section 02: Programming Models, Lifecycle, and Partition Routing

### Part A: Active Recall

1. When should you pick a **Stateful Reliable Service** over **Reliable Actors**, and what are the three classic production anti-patterns that break Reliable Actor architectures?
2. Explain the tradeoff between `ActorReentrancyMode.LogicalCallContext` (the Reliable Actors default) and `ActorReentrancyMode.Disallowed` when Actor `A` calls Actor `B` and `B` calls back into `A`.
3. Trace the exact sequence of methods Service Fabric invokes on a C# `StatefulService` replica when it is **demoted from `Primary` to `ActiveSecondary`** during a load-balancing swap, contrasting `OnCloseAsync` with `Abort()`.
4. Why must an HTTP/gRPC `StatefulService` using `KestrelCommunicationListener` pass **`ServiceFabricIntegrationOptions.UseUniqueServiceUrl`**, and what exact bug happens on shared VM ports if you omit it?
5. Why should you never expose Service Fabric's built-in **Reverse Proxy** directly on a public Load Balancer, and why must a `ServicePartitionResolver` retry loop pass the stale `ResolvedServicePartition` (`ResolveAsync(previousRsp, ct)`) instead of calling `ResolveAsync(serviceUri, key, ct)` again?

### Part B: Design, C# Code Review & Troubleshooting Scenarios

1. **C# Lifecycle & Routing Code Review Scenario**: Audit the following C# `StatefulService` background loop and client call submitted in a pull request, and list every lifecycle, cancellation, and routing bug along with the corrected code:
   ```csharp
   // 1. Inside StatefulService:
   protected override async Task RunAsync(CancellationToken cancellationToken)
   {
       while (true)
       {
           try
           {
               await ProcessPendingBatchAsync();
               await Task.Delay(TimeSpan.FromSeconds(10));
           }
           catch (Exception ex)
           {
               _logger.LogError(ex, "Batch loop error; continuing.");
           }
       }
   }

   // 2. Inside Stateless Gateway calling StatefulService on failover:
   ResolvedServicePartition rsp = await _resolver.ResolveAsync(SvcUri, new ServicePartitionKey(key), ct);
   HttpResponseMessage resp = await _http.PostAsync(GetUrl(rsp), content, ct);
   if (resp.StatusCode == HttpStatusCode.Gone)
   {
       rsp = await _resolver.ResolveAsync(SvcUri, new ServicePartitionKey(key), ct);
       resp = await _http.PostAsync(GetUrl(rsp), content, ct);
   }
   ```
2. **Architecture & Troubleshooting Scenario (The Fleet Dashboard That Melted Actor Partitions)**: A team modeled `200,000` IoT collector agents as `DeviceSessionActor` instances. Individual agent heartbeats (`1` every `60s` per agent) ran smoothly for months, until a product feature added an admin dashboard endpoint that loops over `50,000` tenant `ActorId`s via `ActorProxy.Create<IDeviceSessionActor>(id).GetStatusAsync()` every `15 seconds`. Within minutes, cluster RAM spiked, actor turn latencies jumped from `3 ms` to `4,000 ms`, and garbage collection stopped reclaiming memory. Explain the exact Virtual Actor mechanics behind this collapse and redesign the query path cleanly.

---

## Section 03: Stateful Replication, Reliable Collections, and Transactions

### Part A: Active Recall

1. Distinguish `Primary`, `ActiveSecondary`, `IdleSecondary` (`InBuild`), and `None` replicas, stating which roles participate in write quorum and why reading from an `ActiveSecondary` can observe "false-progressed" data.
2. Prove step by step why **`TargetReplicaSetSize = 3, MinReplicaSetSize = 2`** wedges in `QuorumLoss` during `1` planned upgrade plus `1` unplanned crash (even after the first node reboots), whereas **`Target = 5, Min = 3`** survives `3` concurrent replica outages without `QuorumLoss`.
3. What are the two 64-bit integers inside **`System.Fabric.Epoch`**, when does each increment, and how does `Epoch` fence a zombie former `Primary`?
4. Compare default isolation levels and lock modes across `IReliableDictionary.TryGetValueAsync`, `IReliableDictionary.CreateEnumerableAsync`, `IReliableConcurrentQueue`, and legacy `IReliableQueue`.
5. Why must C# reference types stored in `IReliableDictionary` be treated as strictly **immutable**, and what happens in `Primary` RAM versus `ActiveSecondary` WALs if you mutate a property on `result.Value` without calling `SetAsync`?

### Part B: Design, C# Code Review & Troubleshooting Scenarios

1. **C# `ITransaction` Audit Scenario (Five Subtle Production Bugs in 25 Lines)**: Review this C# method on a `StatefulService` and identify all **five** distinct Reliable Collections / `ITransaction` bugs, explaining the exact production failure each causes and rewriting the method cleanly:
   ```csharp
   public sealed class WalletAccount
   {
       public decimal Balance { get; set; }
   }

   public async Task TransferAsync(string fromId, string toId, decimal amount, CancellationToken ct)
   {
       using (ITransaction tx = StateManager.CreateTransaction())
       {
           var accounts = await StateManager.GetOrAddAsync<IReliableDictionary<string, WalletAccount>>(tx, "accounts");
           var fromTask = accounts.TryGetValueAsync(tx, fromId);
           var toTask = accounts.TryGetValueAsync(tx, toId);
           await Task.WhenAll(fromTask, toTask);

           fromTask.Result.Value.Balance -= amount;
           toTask.Result.Value.Balance += amount;

           await _auditHttpClient.PostAsJsonAsync("https://audit.meridian.internal/log", new { fromId, toId, amount }, ct);
           await tx.CommitAsync();
       }
   }
   ```
2. **Troubleshooting Scenario (Unbounded Disk Growth & `TransactionFaultedException` Every Night at 01:00 UTC)**: Every night at `01:00 UTC`, an analytics export task calls `CreateEnumerableAsync(tx)` on a `20 GB` `IReliableDictionary` to stream records to Blob Storage over `45 minutes` (and on transient Blob errors, exits the helper method without disposing `tx`). Around `01:25 UTC`, live customer `CommitAsync()` calls start failing with `TransactionFaultedException` and NVMe disk usage climbs relentlessly until the replica restarts. Trace the exact WAL + checkpoint + `Snapshot` isolation interaction causing both symptoms, and design a safe export pattern.

---

## Section 04: Partitioning, Cluster Resource Manager, and Load Balancing

### Part A: Active Recall

1. Compare `UniformInt64Range`, `Named`, and `Singleton` partitioning schemes, and explain why calling `.NET`'s built-in `tenantId.GetHashCode()` to compute a `ServicePartitionKey(long)` causes catastrophic routing corruption across deployments and restarts.
2. Why is a Service Fabric service's **partition count immutable** after creation, and what sizing tradeoffs govern choosing `64` partitions versus `1` partition or `5,000` partitions?
3. How does the **Cluster Resource Manager (`CRM`)** differ fundamentally from a network load balancer, and in what priority order does `CRM` evaluate hard constraints (`FD`/`UD`, `PlacementConstraints`, capacities) versus soft simulated-annealing balancing?
4. What specific cluster thrashing problems do **`BalancingThresholds`** and **`ActivityThresholds`** each solve?
5. What are Service Fabric's three **Default Metrics** (and their weights), why do they fail under multi-tenant noisy-neighbor skew, and what hidden side effect occurs the moment you add a single custom metric to `ServiceLoadMetrics`?

### Part B: Design, C# Code Review & Troubleshooting Scenarios

1. **Capacity & Partition Design Scenario (Sizing for `10x` Enterprise Growth + Whale Tenants)**: You are designing `fabric:/Meridian.Quota/PolicyCoordinator` on an initial `8`-node `QuotaStateful` VMSS (`16` vCPU, `64 GiB` RAM, `1 TB` NVMe per VM). Total state today is `80 GB` across `2,000` tenants (`40,000 RPS` aggregate), projected to grow to `600 GB` and `300,000 RPS` across `40` VMs over two years, with two Fortune-50 whale customers generating `35%` of all RPS. Choose the partition scheme, partition count, hash function, hot-tenant mitigation, and C# `ReportLoad` metric configuration.
2. **Troubleshooting Scenario (The Custom Metric That Stacked 48 Primaries Onto Two VMs)**: To fix CPU hotspots, an engineer configured `ServiceLoadMetrics` on a `48`-partition stateful service with a single entry: `<LoadMetric Name="RequestsPerSec" Weight="High" PrimaryDefaultLoad="0" SecondaryDefaultLoad="0" />`. During a Saturday maintenance deployment when external traffic was temporarily drained (`0 RPS`), `CRM` moved `44` of the `48` `Primary` replicas onto just `2` of the `12` nodes; when traffic resumed at `08:00` Monday, those `2` VMs immediately pegged at `100%` CPU before `CRM` could swap replicas away. Explain why `CRM` stacked the `Primary`s and give the complete configuration + C# fix.

---

## Section 05: Safe Upgrades, Security, Observability, and Incident Triage

### Part A: Active Recall

1. Walk through the exact timers and gates of a **Monitored Rolling Upgrade** (`UpgradeReplicaSetCheckTimeout`, `HealthCheckWaitDuration`, `HealthCheckRetryTimeout`, `HealthCheckStableDuration`, `UpgradeDomainTimeout`, `UpgradeTimeout`), noting which two dangerous timeouts default to **Infinite**.
2. How does the Service Fabric **Health Store** hierarchy aggregate health states, why do `Warning` reports let bad upgrades roll forward by default, and how do `TimeToLive` + `RemoveWhenExpired` work on `HealthInformation`?
3. Why is pinning X.509 certificate **thumbprints** an operational anti-pattern in Service Fabric, and how does **Subject Common Name (`CN`) + Issuer pinning** alongside `SFMC` Managed Identity eliminate credential-rotation outages?
4. How should you combine Service Fabric's built-in system health/ETW events with **`.NET` OpenTelemetry** (`ActivitySource` and `IMeterFactory`), and what metric-tag mistake will blow up Azure Monitor / Prometheus series limits?
5. Contrast the root causes and safe first-response actions for **`ReplicationQueueFull`**, **stuck `InBuild` replicas**, and **`QuorumLoss`**, stating explicitly when `Repair-ServiceFabricPartition` (`StartDataLoss`) is forbidden.

### Part B: Design, C# Code Review & Troubleshooting Scenarios

1. **Upgrade & Security Hardening Scenario**: Review a production deployment script and `ApplicationManifest.xml` where the team runs `Start-ServiceFabricApplicationUpgrade -Monitored -FailureAction Manual` (leaving timeouts at defaults), stores a `Cosmos DB` primary key inside `Settings.xml` encrypted with an X.509 cert referenced by `<EndpointCertificate X509FindType="FindByThumbprint" X509FindValue="A1B2..." />`, and emits zero custom C# health reports. Detail every operational failure waiting to happen and specify the hardened `SFMC` replacement.
2. **2 AM Incident Triage Scenario (Cascading `ReplicationQueueFull` + `QuorumLoss` Temptation)**: At 02:30 AM, a developer rollout increases serialized `TenantQuotaSnapshot` values in `IReliableDictionary` from `4 KB` to `250 KB` by embedding raw audit arrays. Within `UD 0` (`ConsiderWarningAsError = false`), `System.Replicator` emits `ReplicationQueueFull` warnings, the upgrade rolls all the way to `UD 4`, GC LOH pauses spike, two VMs in an older `3/2` secondary service reboot under memory pressure putting `3` partitions into `QuorumLoss`, and an engineer prepares to run `Repair-ServiceFabricPartition -All`. Walk through your exact command-by-command triage sequence and long-term postmortem fixes.

---

## Section 06: Architectural Tradeoffs and Migrating to AKS

### Part A: Active Recall

1. State the core systems tradeoff between **Service Fabric (`SFMC` + Reliable Collections)** and **`AKS` + External Azure PaaS (`Cosmos DB` / `PostgreSQL` / `Managed Redis`)** across read/write latency, node-scaling elasticity, and ecosystem portability.
2. When migrating off Service Fabric, when is **`.NET Orleans` on `AKS`** (`Microsoft.Orleans.Hosting.Kubernetes`) a markedly better target than stateless ASP.NET Core pods hitting `Cosmos DB` directly on every request?
3. Why should every `SF`-to-`AKS` migration start by placing an L7 **Strangler Fig proxy (`YARP` / `Application Gateway`)** in front of `SFMC` rather than cutting over via DNS `CNAME` flips?
4. Map each of these four Service Fabric constructs to its idiomatic `AKS` + Azure cloud-native equivalent: (a) `StatelessService.RunAsync(ct)`, (b) `IReliableDictionary` with multi-row `ITransaction` + `LockMode.Update`, (c) `IReliableQueue` requiring strict per-tenant FIFO, and (d) `ActorReminder`.
5. Why is dual-writing / backfilling **`SFMC -> Cosmos DB`** alone insufficient for a safe stateful cutover, and what exact failure does **reverse synchronization (`Cosmos DB Change Feed -> SFMC`)** prevent during the canary bake window?

### Part B: Design, C# Code Review & Troubleshooting Scenarios

1. **End-to-End Migration Architecture Scenario (Migrating `fabric:/Meridian.Quota` With Zero Downtime)**: You are the Principal lead migrating `fabric:/Meridian.Quota` (`IngressGateway`, `64`-partition `PolicyCoordinator` handling `40,000 RPS` sub-millisecond admission checks + durable billing ledgers, and `250,000` `DeviceSessionActor` stateful agent watchdogs) from `SFMC` onto Meridian's regional `AKS Standard` stamps (`99.99%` availability target, zero lost billing records). Present a phased architecture and cutover plan covering edge routing, stateless lift, hot quota vs durable ledger decomposition, actor migration, parity validation, and instant rollback.
2. **C# Migration Code Review Scenario (Broken Disaggregated Quota Port on `AKS`)**: During Phase 2 of the migration, an engineer replaces Module 03's `StatefulService` `ITransaction` with the following `AKS` C# code against `Cosmos DB` and `Service Bus`, without `ETag` checks or outbox atomicity:
   ```csharp
   public async Task<bool> TryConsumeOnAksAsync(string tenantId, long units, CancellationToken ct)
   {
       QuotaDoc doc = await _cosmos.ReadItemAsync<QuotaDoc>(tenantId, new PartitionKey(tenantId), cancellationToken: ct);
       if (doc.Consumed + units > doc.Limit)
       {
           return false;
       }

       doc.Consumed += units;
       await _cosmos.UpsertItemAsync(doc, new PartitionKey(tenantId), cancellationToken: ct);
       await _serviceBusSender.SendMessageAsync(new ServiceBusMessage($"{tenantId}:{units}"), ct);
       return true;
   }
   ```
   Identify the **two severe distributed-consistency bugs** introduced when moving from in-process `ITransaction` to disaggregated network calls (lost updates under concurrency and dual-write partial failure), and show how to fix both cleanly on `AKS`.
