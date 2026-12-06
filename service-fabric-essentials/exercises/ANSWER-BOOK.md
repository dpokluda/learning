# Answer Book: Sections 01 to 06

> Attempt each section in [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) from memory before reading these model answers.

**Jump to Section:**
[01](#section-01-cluster-architecture-rings-and-managed-clusters) ·
[02](#section-02-programming-models-lifecycle-and-partition-routing) ·
[03](#section-03-stateful-replication-reliable-collections-and-transactions) ·
[04](#section-04-partitioning-cluster-resource-manager-and-load-balancing) ·
[05](#section-05-safe-upgrades-security-observability-and-incident-triage) ·
[06](#section-06-architectural-tradeoffs-and-migrating-to-aks)

---

## Section 01: Cluster Architecture, Rings, and Managed Clusters

### Part A: Active Recall Answers

1. **Federation ring & Lease Agent split-brain protection.** Instead of relying on an external `etcd` cluster, Service Fabric's Federation subsystem hashes node IDs onto a **128-bit consistent-hashing ring** ($0$ to $2^{128}-1$), where each node owns its adjacent token range and routes messages in $O(\log N)$ hops via neighborhood pointers. Kernel-level **Lease Agents** maintain time-bounded mutual leases between neighbors (with a ring arbitrator breaking ties); if a node freezes or suffers an asymmetric partition, its Lease Agent **forcibly terminates local Service Fabric processes before its lease expires** on the surviving side, guaranteeing single token ownership.
2. **`fabric:/System` service roles.** **`Failover Manager (FM)`** tracks stateful replica sets (*Failover Units*) and drives reconfigurations when nodes fail or join; **`Cluster Manager (CM)`** governs application provisioning and rolling `UD` upgrades; **`Health Manager (HM)`** aggregates node/app/partition/replica health into a replicated store to gate upgrades; **`Naming Service`** resolves logical `fabric:/App/Svc` URIs and partition keys to physical replica endpoints; and **`Image Store`** replicates uploaded `Code/Config/Data` packages for worker nodes to download.
3. **Fault Domains (`FD`s) vs Upgrade Domains (`UD`s).** `FD`s model physical correlated failure boundaries (racks, or **Availability Zones `AZ 1`, `AZ 2`, `AZ 3`** in zone-spanning clusters), whereas `UD`s (`UD 0..N`) model logical rollout waves upgraded one at a time. Spreading replicas across the 2D `FD x UD` matrix ensures `1` `UD` offline for an upgrade plus `1` `FD`/AZ failure never takes down a majority of a 5-replica partition.
4. **`SFMC Standard` vs `Basic` vs Classic clusters.** Classic `Microsoft.ServiceFabric/clusters` expose ~1,000 lines of raw VMSS, Load Balancer, and Storage resources where admins can accidentally delete seed nodes or break thumbprint rollovers. **`SFMC`** encapsulates infrastructure behind one managed resource with 90-day cluster cert auto-rotation and seed-node safety: `Basic` (`>= 3` nodes, `1` node type, no AZs) is dev/test only, whereas **`Standard`** (`>= 5` nodes, up to `50` node types, `1,000` nodes/type, native **3-AZ zone-spanning**) is the production baseline. There is **no in-place conversion** from classic clusters to `SFMC`; teams deploy a new `SFMC` cluster side by side and cut traffic over.
5. **Independent `Code / Config / Data` versioning.** Separating `Code`, `Config`, and `Data` in `ServiceManifest.xml` allows operators to bump *only* the `Config` version (or override `ApplicationManifest.xml` parameters) without touching `Code`. Service Fabric distributes just the tiny `Settings.xml` delta per `UD` and fires `ICodePackageActivationContext.ConfigurationPackageModifiedEvent` in memory, avoiding `.NET` process restarts, socket drops, and stateful `Primary` failovers.

### Part B: Scenario Model Answers

1. **`SFMC` Topology & Classic Migration Proposal**:
   - **Four Critical Defects**:
     1. **Impossible in-place ARM conversion**: `Microsoft.ServiceFabric/clusters` cannot be mutated in place into `Microsoft.ServiceFabric/managedClusters`; attempting an ARM type swap fails outright.
     2. **`SFMC Basic` SKU in production**: `Basic` supports only `1` node type, caps scale, and **does not support Availability Zones**.
     3. **`2`-Zone (`2 + 2`) Quorum Trap**: Even if deployed on `Standard`, splitting `4` seed nodes `2 + 2` across `AZ 1` and `AZ 2` requires a majority quorum of $\lfloor 4/2 \rfloor + 1 = 3$ nodes; losing `AZ 1` leaves only `2` nodes, taking down `fabric:/System` and the entire cluster.
     4. **Public traffic on `Primary` seed nodes**: Co-locating internet-facing APIs on the `Primary` node type exposes `fabric:/System` seed VMs to noisy-neighbor CPU/memory exhaustion and public attack surface.
   - **Production Redesign**: Provision a side-by-side **`SFMC Standard`** cluster spanning **all three Availability Zones (`AZ 1`, `AZ 2`, `AZ 3`)** with a dedicated **`Primary` node type** (`>= 6` VMs, `2` per AZ, zero public Load Balancer rules) and one or more **`Secondary` node types** (`GatewayStateless` behind `Application Gateway` and `QuotaStateful` with `PlacementConstraints`), then strangler-cut traffic over from the classic cluster.
2. **Zero-Downtime Feature-Flag Rollout Causing Failovers**:
   - **Root Causes**: Either (a) the CI pipeline runs "Rebuild All" and bumps `Code` package versions alongside `Config` in `ServiceManifest.xml`, or (b) the deployment script passes `ForceRestart = true` on `Start-ServiceFabricApplicationUpgrade`, both of which kill the host `.NET` process per `UD` and trigger `SwapPrimary` failovers.
   - **Clean C# Fix**: Keep `Code` package version unchanged, omit `ForceRestart` (`ForceRestart = false`), parameterize the setting in `ApplicationManifest.xml` (`ApplicationParameter` upgrade), and subscribe to `ConfigurationPackageModifiedEvent` during service startup:
     ```csharp
     private void RegisterConfigurationReload(ServiceContext context)
     {
         ICodePackageActivationContext activation = context.CodePackageActivationContext;
         LoadQuotaSettings(activation.GetConfigurationPackageObject("Config").Settings);

         activation.ConfigurationPackageModifiedEvent += (_, args) =>
         {
             LoadQuotaSettings(args.NewPackageInstance.Settings);
         };
     }
     ```

---

## Section 02: Programming Models, Lifecycle, and Partition Routing

### Part A: Active Recall Answers

1. **Stateful Reliable Services vs Reliable Actors.** Choose **Stateful Reliable Services** whenever you need multi-key or multi-dictionary ACID transactions, secondary indexing/enumerations, or high-RPS throughput on shared keys. Choose **Reliable Actors** (`ActorService`) for large fleets of independent entities needing single-threaded turn concurrency and automatic idle RAM deactivation. The three classic Actor traps are: (a) **cross-actor call cycles** (`A -> B -> A` reentrancy corruption or turn-lock deadlocks), (b) **fan-out queries** looping over thousands of actors for dashboards, and (c) **hot singleton actors** serializing thousands of RPS behind single-turn disk replication (~`2-5 ms`/turn).
2. **Actor reentrancy modes.** With default `LogicalCallContext` reentrancy, `A -> B -> A` is allowed to re-enter `A` mid-turn while `A` is awaiting `B`; if `A` mutated fields or `IActorStateManager` before the `await`, the reentrant turn sees inconsistent intermediate invariants. With `ActorReentrancyMode.Disallowed`, `A`'s second turn blocks waiting for `A`'s first turn to finish, which is waiting on `B`, causing an guaranteed **`TimeoutException` deadlock**.
3. **Primary demotion sequence & `OnCloseAsync` vs `Abort()`.** On graceful demotion (`Primary -> ActiveSecondary`), Service Fabric (1) closes open `ICommunicationListener`s (reopening only `ListenOnSecondary = true` listeners), (2) revokes Reliable Collection write access and cancels `RunAsync(cancellationToken)`, **waiting for `RunAsync` to return**, and (3) calls `OnChangeRoleAsync(ActiveSecondary)` without destroying the C# replica instance. `OnCloseAsync(ct)` runs only on graceful full replica shutdown, whereas synchronous `Abort()` fires on ungraceful faults/timeouts for immediate best-effort resource cleanup.
4. **Why `UseUniqueServiceUrl` is mandatory on Kestrel.** Multiple replicas/partitions often share dynamic or static ports across node transitions. `ServiceFabricIntegrationOptions.UseUniqueServiceUrl` appends `/{PartitionId}/{ReplicaId}/{Guid}` to the published URL and validates incoming HTTP paths, returning **`HTTP 410 Gone`** if a client with a stale cache hits a port now bound by a different replica or secondary, preventing cross-tenant/cross-partition misrouting.
5. **Reverse Proxy hazard & `ResolveAsync(previousRsp)` mechanics.** Exposing Reverse Proxy (`:19081`) on a public Load Balancer lets external callers address *every* internal microservice in the cluster by URI path. In `ServicePartitionResolver`, calling `ResolveAsync(serviceUri, key, ct)` returns the **locally cached** endpoint immediately without querying `Naming Service`; passing the failed **`ResolvedServicePartition` (`ResolveAsync(previousRsp, ct)`)** compares versions against `Naming Service` and fetches the newly elected `Primary` endpoint.

### Part B: Scenario Model Answers

1. **C# Lifecycle & Routing Code Review**:
   - **Four Bugs Found**:
     1. `while (true)` ignores `cancellationToken.IsCancellationRequested`.
     2. `Task.Delay(TimeSpan.FromSeconds(10))` omits `cancellationToken`, stalling every `Primary` demotion by up to `10s`.
     3. `catch (Exception)` swallows `OperationCanceledException` and `FabricNotPrimaryException`, creating an **infinite un-cancellable loop** that hangs `SwapPrimary` and `UD` upgrades for `15 minutes` until forcible `Abort()`.
     4. On `HttpStatusCode.Gone`, the client calls `ResolveAsync(SvcUri, ...)` instead of `ResolveAsync(rsp, ct)`, immediately getting the **exact same stale cached endpoint** back from memory and failing again.
   - **Corrected C# Implementation**:
     ```csharp
     protected override async Task RunAsync(CancellationToken cancellationToken)
     {
         while (!cancellationToken.IsCancellationRequested)
         {
             try
             {
                 await ProcessPendingBatchAsync(cancellationToken);
                 await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
             }
             catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
             {
                 break; // Exit cleanly on Primary demotion or replica close.
             }
             catch (FabricNotPrimaryException)
             {
                 break; // Write status revoked during reconfiguration; stop immediately.
             }
             catch (Exception ex)
             {
                 _logger.LogError(ex, "Transient batch error; backing off.");
                 await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
             }
         }
     }

     // Client retry passing stale `rsp` so ServicePartitionResolver refreshes Naming cache:
     ResolvedServicePartition rsp = await _resolver.ResolveAsync(SvcUri, new ServicePartitionKey(key), ct);
     HttpResponseMessage resp = await _http.PostAsync(GetUrl(rsp), content, ct);
     if (resp.StatusCode == HttpStatusCode.Gone)
     {
         resp.Dispose();
         rsp = await _resolver.ResolveAsync(rsp, ct);
         resp = await _http.PostAsync(GetUrl(rsp), content, ct);
     }
     ```
2. **The Fleet Dashboard That Melted Actor Partitions**:
   - **Root Cause**: Under normal `60s` heartbeats, inactive actors deactivated cleanly via Actor Garbage Collection (`IdleTimeoutInSeconds`). Polling `50,000` `ActorId`s every `15s` forced `ActorService` to **deserialize and re-activate every idle actor off disk into RAM**, reset its idle timer on every poll (completely defeating Actor GC), saturate Service Remoting dispatch queues, and queue incoming agent heartbeats behind single-threaded actor turn locks.
   - **Architectural Fix**: Never run scatter-gather queries across Virtual Actors. Keep `DeviceSessionActor` strictly for per-agent heartbeat/command turns, and whenever an agent's status changes (`Healthy <-> Degraded`), emit an asynchronous event (or write to a partitioned **Stateful Reliable Service** summary dictionary / `Cosmos DB` materialized view) that serves the tenant dashboard in a single indexed read.

---

## Section 03: Stateful Replication, Reliable Collections, and Transactions

### Part A: Active Recall Answers

1. **Replica roles & false-progressed secondary reads.** `Primary` handles all writes and linearizable reads; `ActiveSecondary` receives and ACKs WAL records as part of **write quorum**; `IdleSecondary` (`InBuild`) copies a full checkpoint before catching up (**excluded** from write quorum); `None` has no state on the node. Because `Primary` streams operations to all `ActiveSecondary`s asynchronously before majority ACK completes, a single `ActiveSecondary` can briefly hold an operation that later gets rolled back if the `Primary` crashes before reaching quorum ("false progress").
2. **`3/2` vs `5/3` quorum math.** With `Target = 3, Min = 2`, replicas `{A, B, C}` start with quorum `2`. When `UD` maintenance stops `A`, Service Fabric downshifts the active view to `{B, C}` (quorum still `2`). If `B` crashes unexpectedly, only `C` (`1 < 2`) remains -> **`QuorumLoss`**; worse, if `A` reboots before `B`, `A` is no longer in `{B, C}`, so the partition stays wedged until `B` specifically recovers. With **`Target = 5, Min = 3`**, `3` concurrent failures (`1` upgrade + `2` crashes) shrink the view to its floor of `3` (`2` up, `1` down), and **$2\text{ of }3$ still satisfies majority quorum** with zero write interruption.
3. **`System.Fabric.Epoch` fencing.** `Epoch` contains **`DataLossNumber`** (incremented only when suspected data loss/quorum force-recovery occurs) and **`ConfigurationNumber`** (incremented on every primary change / replica-set reconfiguration). Secondaries persist the highest `Epoch` via `UpdateEpochAsync` and reject any replication message carrying a lower `Epoch`, fencing zombie former `Primary`s immediately.
4. **Isolation & lock defaults.** On `Primary`, single-key reads (`TryGetValueAsync`) default to **`RepeatableRead`** (`Shared` row lock, upgradeable via `LockMode.Update`), while multi-entity operations (`CreateEnumerableAsync`, `GetCountAsync`) default to lock-free **`Snapshot` isolation**. `IReliableDictionary` uses fine-grained row locks; `IReliableConcurrentQueue` allows concurrent enqueues/dequeues with best-effort ordering; legacy `IReliableQueue` enforces strict FIFO via coarse operation locks (where peeking/dequeueing an empty queue blocks `EnqueueAsync`).
5. **Immutability of stored reference types.** `TryGetValueAsync` returns a **raw pointer to the in-memory object** inside `IReliableDictionary`. Mutating `result.Value.Balance -= amount` alters `Primary` memory immediately (even if the transaction aborts) while **never serializing, logging to local WAL, or replicating to `ActiveSecondary`s** unless a deep copy / new `record` is passed to `SetAsync`, silently losing the mutation on the next `Primary` swap.

### Part B: Scenario Model Answers

1. **Five C# `ITransaction` Bugs in `TransferAsync`**:
   - **Five Defects**:
     1. **`GetOrAddAsync(tx, ...)` + `TryGetValueAsync(tx, ...)` in the same initial transaction**: Throws `InvalidOperationException` the very first time `"accounts"` is created because the dictionary is unregistered until the creating transaction commits.
     2. **Concurrent `Task.WhenAll` on one `ITransaction`**: `ITransaction` is strictly single-threaded sequential; parallel operations corrupt internal lock/memory state.
     3. **Deadlock double-whammy (`Shared` locks + unsorted `(fromId, toId)` order)**: Concurrent `Transfer("A", "B")` and `Transfer("B", "A")` (or two transfers on `"A"`) acquire `Shared` locks and deadlock trying to upgrade or cross-lock, throwing `TimeoutException` after `4s`.
     4. **In-place mutation of mutable `WalletAccount` class without `SetAsync`**: `Balance` changes in `Primary` RAM with zero balance validation, zero rollback safety, and **zero replication** to `ActiveSecondary`s.
     5. **External `_auditHttpClient.PostAsJsonAsync` inside `using (ITransaction)` before `CommitAsync()`**: Holds 2PL locks across slow network I/O, blocks WAL truncation, and risks sending an audit log for a transaction whose `CommitAsync()` subsequently fails.
   - **Corrected Idiomatic C# Implementation**:
     ```csharp
     public sealed record WalletAccount(decimal Balance);

     public async Task TransferAsync(string fromId, string toId, decimal amount, CancellationToken ct)
     {
         if (fromId == toId || amount <= 0m)
         {
             throw new ArgumentException("Invalid transfer parameters.");
         }

         IReliableDictionary<string, WalletAccount> accounts =
             await StateManager.GetOrAddAsync<IReliableDictionary<string, WalletAccount>>("accounts");

         // Deterministic ordinal lock order prevents A->B vs B->A AB-BA deadlocks:
         (string firstKey, string secondKey) = StringComparer.Ordinal.Compare(fromId, toId) < 0
             ? (fromId, toId)
             : (toId, fromId);

         using (ITransaction tx = StateManager.CreateTransaction())
         {
             // Sequential awaits + LockMode.Update prevent concurrent Shared->Exclusive upgrade deadlocks:
             ConditionalValue<WalletAccount> firstSnap = await accounts.TryGetValueAsync(
                 tx, firstKey, LockMode.Update, TimeSpan.FromSeconds(4), ct);
             ConditionalValue<WalletAccount> secondSnap = await accounts.TryGetValueAsync(
                 tx, secondKey, LockMode.Update, TimeSpan.FromSeconds(4), ct);

             ConditionalValue<WalletAccount> fromAccount = (firstKey == fromId) ? firstSnap : secondSnap;
             ConditionalValue<WalletAccount> toAccount = (firstKey == toId) ? firstSnap : secondSnap;

             if (!fromAccount.HasValue || !toAccount.HasValue || fromAccount.Value.Balance < amount)
             {
                 throw new InvalidOperationException("Missing account or insufficient funds.");
             }

             await accounts.SetAsync(tx, fromId, new WalletAccount(fromAccount.Value.Balance - amount), TimeSpan.FromSeconds(4), ct);
             await accounts.SetAsync(tx, toId, new WalletAccount(toAccount.Value.Balance + amount), TimeSpan.FromSeconds(4), ct);
             await tx.CommitAsync();
         }

         // Perform external HTTP audit AFTER CommitAsync() (or better, enqueue into an outbox ReliableConcurrentQueue inside tx).
         await _auditHttpClient.PostAsJsonAsync("https://audit.meridian.internal/log", new { fromId, toId, amount }, ct);
     }
     ```
2. **01:00 UTC Disk Bloat & `TransactionFaultedException`**:
   - **Mechanism**: `CreateEnumerableAsync(tx)` opens a **`Snapshot` transaction** that pins historical row versions in memory and **prevents the Reliable State Manager from truncating old WAL segments across checkpoints** for as long as `tx` remains alive (`45 minutes`, or forever when leaked on exception without `using`). Once un-truncated WAL growth crosses internal safety thresholds, Service Fabric aborts active transactions with **`TransactionFaultedException`** to protect node disk stability.
   - **Clean Fix**: Never hold a single `Snapshot` transaction across a 45-minute network upload. Either (a) use Service Fabric's built-in incremental/full **Partition Backup API** to Blob Storage, or (b) paginate `CreateEnumerableAsync(tx, keyFilter, EnumerationMode.Ordered)` in **short, bounded key-range chunks** (`e.g., 1,000 keys per short `using (ITransaction tx)` scope**, copying the batch to a C# `List<T>`, disposing `tx` immediately, and uploading to Blob Storage outside any transaction).

---

## Section 04: Partitioning, Cluster Resource Manager, and Load Balancing

### Part A: Active Recall Answers

1. **Partition schemes & the `string.GetHashCode()` trap.** `UniformInt64Range` divides `[LowKey..HighKey]` across $N$ hashed shards (standard for stateful services); `Named` maps fixed string buckets; `Singleton` uses `1` unkeyed partition (standard for stateless services). Modern `.NET` randomizes `string.GetHashCode()` per process startup to prevent hash-flooding DoS attacks, so two gateway pods (or the same pod before and after restart) will hash `"tenant-99"` to **completely different `Int64` partitions**, orphaning stateful data. Always use a deterministic algorithm such as `XxHash64` or `FNV-1a`.
2. **Immutable partition counts & sizing math.** Service Fabric cannot split or merge stateful partitions after service creation without deploying a new service and migrating data. `1` partition caps scale to `1` VM; `5,000` partitions waste gigabytes of idle replica/WAL overhead (`25,000` replicas); choosing **`64` or `128` partitions** keeps per-partition state compact (`< 10-20 GB` for fast `InBuild` copies) while scaling smoothly from `6` to `64+` VMs.
3. **`CRM` vs network load balancers & constraint priority.** A network load balancer routes packets to stationary processes; `CRM` **moves `Primary` and `Secondary` replicas across VMs** so client traffic follows the moved `Primary`s. `CRM` enforces **hard constraints** (`FD`/`UD` separation, `PlacementConstraints` like `NodeTypeName`, and node capacities) unconditionally first, then uses **simulated annealing** to minimize weighted load standard deviation across nodes.
4. **`BalancingThresholds` vs `ActivityThresholds`.** `BalancingThresholds` prevent replica-swap churn when relative skew is minor (e.g., skipping moves until `maxNodeLoad / minNodeLoad > 2.0`). `ActivityThresholds` suppress balancing even when the ratio is high if absolute load is tiny (e.g., `8 RPS` vs `1 RPS` overnight), preventing useless state movement on idle clusters.
5. **Default metrics & the custom-metric override trap.** Default metrics are `PrimaryCount` (`High`), `ReplicaCount` (`Medium`), and `Count` (`Low`). Because every `Primary` counts as `1`, default metrics are blind to noisy-neighbor RPS/RAM skew. Crucially, **defining even one custom metric in `ServiceLoadMetrics` erases all three default metrics** unless you explicitly re-declare `PrimaryCount` and `ReplicaCount` alongside your custom metric.

### Part B: Scenario Model Answers

1. **Sizing `PolicyCoordinator` for `600 GB`, `300,000 RPS`, and Two Whale Tenants**:
   - **Partition Scheme & Count**: Choose **`UniformInt64Range`** (`LowKey = Int64.MinValue`, `HighKey = Int64.MaxValue`) with **`PartitionCount = 128`**. At `8` initial VMs, each VM hosts `16` `Primary`s (`~625 MB`/partition today); at `40` VMs and `600 GB`, each VM hosts `3-4` `Primary`s and each partition holds **`~4.7 GB`** (recovering `InBuild` copies in seconds).
   - **Deterministic Hashing & Whale Salting**: Hash keys via `System.IO.Hashing.XxHash64`. Because two whale customers generate `35%` (`~105,000 RPS`), hashing raw `TenantId` would pin `52,500 RPS` onto a single partition; sub-shard enterprise-tier quota buckets across `16` salted keys (`$"{tenantId}#shard-{callerHash % 16}"`, dividing quota evenly or reconciling asynchronously) while keeping standard tenants on `1` key.
   - **CRM Metrics**: Report `MeridianQuotaRps` (`Weight = High`) and `MeridianStateMb` (`Weight = Medium`, paired with node capacity) every `30s` via `Partition.ReportLoad`, explicitly keeping `PrimaryCount` (`Medium`) and `ReplicaCount` (`Low`).
2. **The Custom Metric That Stacked 48 Primaries Onto Two VMs**:
   - **Root Cause**: Adding custom `RequestsPerSec` without re-declaring `PrimaryCount` and `ReplicaCount` wiped out `CRM`'s default replica-count awareness, and setting `PrimaryDefaultLoad = 0` (plus `0 RPS` during maintenance) made every `Primary` cost **`0` load**. To `CRM`'s simulated-annealing scorer, placing `44` zero-load `Primary`s on `2` VMs (`0 == 0`) looked completely balanced.
   - **Complete Fix**: (1) Explicitly include `PrimaryCount` (`Weight = Medium, PrimaryDefaultLoad = 1, SecondaryDefaultLoad = 0`) and `ReplicaCount` (`Weight = Low, PrimaryDefaultLoad = 1, SecondaryDefaultLoad = 1`) in `ServiceLoadMetrics`; (2) set a non-zero `PrimaryDefaultLoad` (e.g., `100`) and sensible `ActivityThreshold` (`500`) + `BalancingThreshold` (`1.5`) on `RequestsPerSec`; and (3) clamp `Partition.ReportLoad` in C# to at least `1` so active primaries never report zero cost.

---

## Section 05: Safe Upgrades, Security, Observability, and Incident Triage

### Part A: Active Recall Answers

1. **Monitored upgrade timers & Infinite defaults.** For each `UD`, Service Fabric upgrades replicas and waits for quorum (`UpgradeReplicaSetCheckTimeout`), pauses `HealthCheckWaitDuration`, evaluates the Health Store (retrying on failure up to `HealthCheckRetryTimeout`), requires continuous green health for **`HealthCheckStableDuration`**, and advances to the next `UD` (or triggers `FailureAction = Rollback`). Both **`UpgradeDomainTimeout`** and **`UpgradeTimeout`** default to **Infinite (`Never`)** and must be set explicitly so hung `RunAsync` cancellations fail fast and roll back.
2. **Health Store hierarchy, `Warning` behavior, and `TimeToLive`.** Health rolls up `Cluster <- Node <- DeployedApplication <- DeployedServicePackage` and `Cluster <- Application <- Service <- Partition <- Replica`. By default, `Warning` states (`ConsiderWarningAsError = false`) **do not stop monitored upgrades**; only `Error` states violate policy. Setting `TimeToLive` with `RemoveWhenExpired = true` on `Ok` heartbeats auto-cleans stale entries, while keeping `RemoveWhenExpired = false` (or refreshing periodically) on `Error` gates ensures a broken partition blocks `UD 0` until resolved or rolled back.
3. **Why thumbprint pinning fails & `CN` + Managed Identity replacement.** Renewing a certificate in Key Vault generates a brand-new SHA-1 thumbprint; manifests or cluster configs pinned by `FindByThumbprint` break TLS or Federation ring auth the moment old certs expire. Pinning **`CertificateCommonName` (`CN=...`) + `IssuerCertThumbprint`** lets VMSS Key Vault auto-rotation seamlessly swap renewed certs, while **User-Assigned Managed Identity** (`ManagedIdentityCredential` singleton) eliminates static DB/storage secrets in `Settings.xml`.
4. **System ETW + `.NET` OpenTelemetry & cardinality discipline.** Collect `System.Replicator` / `System.FM` / `System.RA` operational events via Azure Monitor Agent (`AMA`), and instrument C# business requests with `ActivitySource` (propagating `traceparent` across `IngressGateway -> PolicyCoordinator`) and `IMeterFactory` histograms. Tag metrics **only with bounded dimensions** (`sf.service.name`, `sf.partition.id`, `status_code`), never `TenantId` or `UserId` (put high-cardinality IDs on trace spans and structured logs).
5. **Triage of `ReplicationQueueFull`, `InBuild`, and `QuorumLoss`.** `ReplicationQueueFull` means the `Primary`'s replication buffer filled because secondaries lag on disk/network ACKs or items exceed `80 KB` (fix slow disks, shrink items, gate concurrent writers). Stuck `InBuild` means an `IdleSecondary` cannot finish checkpoint copy due to huge partitions, leaked `Snapshot` transactions, or blocked `ReplicatorEndpoint` ports. `QuorumLoss` means majority replicas are down; for persisted state, **recover the stopped VMs/disks first** and **never** run `Repair-ServiceFabricPartition` (`StartDataLoss`) unless those VMs/disks are permanently lost.

### Part B: Scenario Model Answers

1. **Hardening the Upgrade & Security Configuration**:
   - **Four Operational Landmines**:
     1. `-FailureAction Manual` pauses a broken 2 AM rollout mid-cluster in `UD 0` instead of automatically rolling back (`-FailureAction Rollback`).
     2. Default **Infinite** `UpgradeDomainTimeout` and `UpgradeTimeout` let a hung replica stall CI/CD forever.
     3. Storing a static `Cosmos DB` master key in `Settings.xml` creates a broad blast-radius secret that requires redeployments to rotate, and encrypting/binding by **`FindByThumbprint`** guarantees an outage on 90-day cert renewal.
     4. Zero C# `ReportPartitionHealth` checks allow application-level HTTP `500` regressions to pass `UD 0` health gates untouched.
   - **Hardened Replacement**: Switch to `-Monitored -FailureAction Rollback` with explicit `HealthCheckStableDurationSec = 180`, `UpgradeDomainTimeoutSec = 1200`, `UpgradeTimeoutSec = 3600`, `MaxPercentUnhealthyDeployedApplications = 0`; attach a **User-Assigned Managed Identity** to the `SFMC` node type (`CosmosClient` + singleton `ManagedIdentityCredential`, zero secrets in `Settings.xml`); switch all custom certificates to **`FindBySubjectName` (`CN`) + Issuer**; and emit SLO error-rate gates via `Partition.ReportPartitionHealth`.
2. **2 AM Cascading `ReplicationQueueFull` + `QuorumLoss` Triage**:
   - **Immediate Live-Site Sequence**:
     1. **STOP the engineer from running `Repair-ServiceFabricPartition -All`**: the two `3/2` VMs merely rebooted under memory pressure; their NVMe disks hold committed customer transactions, so forcing data loss would permanently destroy committed data.
     2. **Verify the rebooting VMs come back up** (checking `Get-ServiceFabricPartitionQuorumLossProgress` and bringing the specific `Min = 2` view member back if needed) so the `3` partitions exit `QuorumLoss` cleanly with **zero data loss**.
     3. **Roll back the `250 KB` value deployment** to the previous `ApplicationTypeVersion` via a monitored upgrade, immediately stopping `.NET` Large Object Heap (`> 85,000` byte) fragmentation and `ReplicationQueueFull` pressure.
   - **Structural Postmortem Fixes**: (a) Move raw `250 KB` audit arrays out of `IReliableDictionary` (keep dictionary rows `< 80 KB` and stream audit blobs to `Event Hubs` / `Blob Storage`); (b) set `ConsiderWarningAsError = true` (or emit `HealthState.Error` on sustained replication lag) so `UD 0` halts automatically next time; and (c) migrate the legacy `3/2` service to **`TargetReplicaSetSize = 5, MinReplicaSetSize = 3`**.

---

## Section 06: Architectural Tradeoffs and Migrating to AKS

### Part A: Active Recall Answers

1. **Co-located (`SFMC`) vs disaggregated (`AKS` + PaaS) physics.** `SFMC` co-locates C# compute with in-memory/NVMe Reliable Collections (`< 50 us` reads, `1-4 ms` quorum writes, zero per-request DB `RU` cost), at the price of heavy `InBuild` state copies during node scaling, immutable partition counts, and proprietary SDK coupling. `AKS` + Azure PaaS adds a `0.5-8 ms` VNet hop for state, **but** scales stateless Linux pods in seconds (`HPA`/`KEDA`) with zero data movement, isolates database durability from app crashes, and runs standard CNCF containers/GitOps.
2. **When `.NET Orleans` on `AKS` wins.** When migrating **`Reliable Actors`** (or hot stateful entity graphs with hundreds of thousands of active stateful objects and timers) where hitting `Cosmos DB` on every turn would inflate latency and `RU/s` cost `10x`, **`.NET Orleans` (`UseKubernetesHosting`)** preserves single-threaded C# Virtual Actor (`Grain`) semantics and in-memory state caching on standard `AKS` `Deployment` pods while persisting checkpoints and reminders to `Cosmos DB` or `Managed Redis`.
3. **Why an L7 Strangler Facade (`YARP` / `AGC`) beats DNS flips.** DNS `CNAME` cutovers are coarse-grained (`0%` or `100%` of a hostname) and suffer stubborn client/resolver TTL caching (`minutes to hours`) when rolling back a failed cutover. An L7 Strangler proxy routes per path and per `TenantId` hash (`1% -> 10% -> 100%`) and reverts to `SFMC` in **under one second** via config reload.
4. **Four Service Fabric -> `AKS` translations.** (a) `StatelessService.RunAsync(ct)` -> `.NET` **`BackgroundService.ExecuteAsync(ct)`** inside an `AKS` `Deployment` with coordinated `SIGTERM` draining; (b) `IReliableDictionary` + `ITransaction` (`LockMode.Update`) -> **`Cosmos DB`** partitioned by `TenantId` using **`TransactionalBatch`** + **`IfMatchEtag`** (`HTTP 412` retry); (c) strict-FIFO `IReliableQueue` -> **`Azure Service Bus` Session-enabled queue (`SessionId = TenantId`)** + `Peek-Lock` + `KEDA`; (d) `ActorReminder` -> **`.NET Orleans` `IGrainReminder`** (backed by `Cosmos DB` / `Redis`) or scheduled `Service Bus` messages.
5. **Why reverse sync (`Cosmos DB Change Feed -> SFMC`) is mandatory during cutover.** Forward dual-write/CDC (`SFMC -> Cosmos DB`) ensures `AKS` has fresh state when a tenant cuts over at $t = 0$. Once that tenant is live on `AKS` for three hours, **new mutations exist only in `Cosmos DB`**; without reverse sync feeding those writes back into `SFMC` during the bake window, flipping `YARP` back to `SFMC` on an incident silently wipes out three hours of committed customer writes.

### Part B: Scenario Model Answers

1. **End-to-End Zero-Downtime Migration Plan for `fabric:/Meridian.Quota`**:
   - **Step 1 (Edge Strangler & Stateless Lift)**: Deploy ASP.NET Core **`YARP`** (or `Application Gateway for Containers`) fronting both `SFMC` and the stamp's 3-AZ `AKS Standard` cluster, routing by `X-Tenant-Id` bucket. Lift `IngressGateway` first as a rootless `.NET 10` Ubuntu Chiseled `Deployment` on `AKS` with Entra Workload Identity and `5s` `SIGTERM` readiness draining.
   - **Step 2 (Hot Quota vs Durable Ledger Split)**: Separate `PolicyCoordinator`'s two concerns according to latency physics:
     - Move sub-millisecond `40,000 RPS` sliding-window admission counters into **zone-redundant `Azure Managed Redis` (Enterprise)** evaluated via a single atomic Lua script (`< 1 ms` p99, zero hot-key lock contention).
     - Move authoritative quota configs and durable `UsageLedgerDelta` records into **`Azure Cosmos DB`** (`PartitionKey = /TenantId`) using **`TransactionalBatch`** + **`Change Feed`** draining to billing consumers (`Service Bus` + `KEDA`).
   - **Step 3 (`DeviceSessionActor` -> `.NET Orleans` on `AKS`)**: Port `DeviceSessionActor` (`IActor` + `ActorReminder`) to **`.NET 10` `Orleans` Grains** hosted on an `AKS` `Deployment` (`Microsoft.Orleans.Hosting.Kubernetes` with `minReadySeconds` and `maxUnavailable: 0` rolling updates), backed by `Cosmos DB` grain persistence and reminder tables.
   - **Step 4 (Parity & Reversible Cutover)**: Backfill `SFMC` snapshots + CDC stream to `Cosmos DB`, run `AKS` in dark shadow-read mode until `meridian.migration.parity_mismatch == 0` for `7` days, keep **Change Feed reverse-sync (`Cosmos DB -> SFMC`)** running, shift tenants `1% -> 10% -> 50% -> 100%` via `YARP`, bake across a peak weekly cycle, and only then retire `SFMC`.
2. **Broken Disaggregated Quota Port on `AKS` (Two Distributed-Consistency Bugs)**:
   - **Bug 1 (Lost Updates via Unprotected Read-Modify-Write)**: `ReadItemAsync` followed by `UpsertItemAsync` without `IfMatchEtag` has **zero concurrency isolation**: `10` concurrent pods reading `Consumed = 90` (`Limit = 100`) all pass the `if` check and overwrite each other with `Consumed = 95`, letting tenants exceed quotas and corrupting usage totals.
   - **Bug 2 (Dual-Write Partial Failure Between `Cosmos DB` and `Service Bus`)**: If `UpsertItemAsync` succeeds and the pod crashes (`OOMKilled` / `SIGTERM` / transient network blip) before `_serviceBusSender.SendMessageAsync` completes, quota is deducted **with zero billing message ever emitted** (violating the zero-lost-billing-records requirement).
   - **Clean Fix (Optimistic Concurrency `IfMatchEtag` + Transactional Outbox)**: Keep both writes inside a **single atomic `Cosmos DB` `TransactionalBatch`** scoped to `PartitionKey(tenantId)`:
     1. Replace `UpsertItemAsync` with `batch.ReplaceItem(doc.id, updatedDoc, new TransactionalBatchItemRequestOptions { IfMatchEtag = readResponse.ETag })`, retrying on **`HttpStatusCode.PreconditionFailed` (`412`)**.
     2. Instead of calling `Service Bus` directly on the request thread, include `batch.CreateItem(billingOutboxEvent)` in that **exact same `TransactionalBatch`**, and let a resilient **`Cosmos DB` Change Feed processor** (`BackgroundService` on `AKS`) forward committed outbox events to `Service Bus` idempotently (`MessageId = outboxEvent.id` duplicate detection).
