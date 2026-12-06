# 03: Stateful Replication, Reliable Collections, and Transactions

Co-locating your C# business logic with its replicated key-value store delivers extraordinary throughput, **because reads hit in-process `.NET` memory and writes stream sequentially to local NVMe logs and peer replicas without external database hops**.
That speed comes with zero safety net if your C# code violates Service Fabric's replication or locking contracts.
Undersizing `TargetReplicaSetSize`, mutating a C# class property after `TryGetValueAsync` without calling `SetAsync`, acquiring dictionary locks in inconsistent order, or awaiting an HTTP call before `CommitAsync()` will either wedge your partition in `QuorumLoss`, deadlock worker threads, or silently diverge `Primary` RAM from `ActiveSecondary` replicas.

> **Prerequisites & related fundamentals:** Builds on [Module 01](./01-cluster-architecture-rings-and-managed-clusters.md) and [Module 02](./02-programming-models-lifecycle-and-partition-routing.md); see [`../principal-software-engineer/Module 04`](../principal-software-engineer/04-replication-quorums-and-anti-entropy.md), [`Module 06`](../principal-software-engineer/06-consistency-and-transaction-isolation-models.md), and [`Module 07`](../principal-software-engineer/07-write-ahead-logs-and-storage-engines.md).

---

## 1. Replica roles, `5/3` vs `3/2` quorum math, and `Epoch` fencing

Inside every stateful partition (*Failover Unit*), replicas occupy one of four lifecycle roles[^sf-reconfig][^sf-quorum]:
- **`Primary` (`1` per partition)**: Serves all transactional writes and linearizable reads, streaming ordered log operations to secondaries.
- **`ActiveSecondary` ($N - 1$ replicas)**: Receives, acknowledges, and persists replicated log records into its own local WAL, participating in **write quorum** ($\lfloor V / 2 \rfloor + 1$, where $V$ is the current replica-set view size). Reads on secondaries (`ListenOnSecondary = true`) are off by default because a single secondary can return uncommitted ("false-progressed") operations[^sf-rc-guide].
- **`IdleSecondary` (`InBuild`)**: A newly placed replica receiving a full checkpoint copy from the `Primary` before catching up to the replication stream; it **does not count toward write quorum** until promoted to `ActiveSecondary`.
- **`None`**: A replica whose state has been dropped from the node.

### Why Production Stateful Services Use `Target = 5, Min = 3` (Never `3 / 2`)

Service Fabric maintains a dynamic view of the replica set that shrinks during failures down to `MinReplicaSetSize`, requiring a strict majority of the current view to commit writes[^sf-quorum]:

| Replica Configuration | Steady Write Quorum | What Happens During `1` Planned Upgrade + `1` Unplanned Node Crash | Production Verdict |
| --- | --- | --- | --- |
| **`Target = 3, Min = 2`** | $2\text{ of }3$ | Replica `A` goes down -> view downshifts to `{B, C}` (quorum $= 2$). Replica `B` crashes -> **`QuorumLoss`**. Worse: if `A` reboots before `B`, partition **stays stuck in `QuorumLoss`** because `A` is outside `{B, C}`[^sf-quorum]. | **Avoid in production** (fragile order-dependent recovery). |
| **`Target = 3, Min = 3`** | $2\text{ of }3$ | `A` + `B` down -> **`QuorumLoss`** ($1 < 2$), though *either* `A` or `B` returning restores quorum. | Acceptable only for non-critical dev/test. |
| **`Target = 5, Min = 3`** | $3\text{ of }5$ | Survives `1` planned `UD` upgrade + **`2` concurrent unplanned faults** (`3` total down): view floors at `3` (`2` up, `1` down), and $2\text{ of }3$ still satisfies majority quorum with **zero outage**[^sf-quorum]. | **Production standard** across 3 AZs. |

### Reconfiguration Phases and `Epoch(DataLossNumber, ConfigurationNumber)` Fencing

When a `Primary` crashes (*Failover*) or moves cleanly (*SwapPrimary*), `Failover Manager` drives a multi-phase **Reconfiguration**[^sf-reconfig][^sf-epoch]:

```text
SwapPrimary Only : [Phase0 Demote] Old Primary revokes writes, cancels RunAsync, drains ops to target
Failover Election: [Phase1 GetLSN] Probe surviving replicas for highest replicated Log Sequence Number
Quorum Sync      : [Phase2 Catchup] Ensure majority of Current Configuration (CC) holds all winning LSNs
Activation       : Increment Epoch(DataLossNumber, ConfigurationNumber++) -> Promote new Primary
```

`System.Fabric.Epoch` is Service Fabric's **monotonic fencing token** (`DataLossNumber` increments only when suspected quorum/data loss occurs; `ConfigurationNumber` increments on every replica-set change)[^sf-epoch].
Every secondary records the latest `Epoch` via `UpdateEpochAsync`.
If an isolated "zombie" former `Primary` wakes up from a GC or network stall and sends late replication packets stamped with an older `Epoch`, every `ActiveSecondary` immediately rejects them, preventing split-brain log corruption[^sf-epoch][^pse-fencing].

---

## 2. `IReliableStateManager`, WAL + checkpoints, and choosing Reliable Collections

When your C# code calls `await tx.CommitAsync()`, `IReliableStateManager` serializes the mutated keys/values, **simultaneously appends the record to the `Primary`'s local disk Write-Ahead Log (`WAL`) and streams it to `ActiveSecondary` logs**, and returns as soon as a majority quorum flushes[^sf-rc-guide].
In the background, once accumulated log bytes exceed `CheckpointThresholdInMB` (tune so checkpoints fire every `30-120s` and stay `>= 2x` your largest transaction), the state manager merges committed rows into sorted disk checkpoints and truncates old WAL segments[^sf-rc-guide].
*(Remember from `SETUP.md` that `HasPersistedState` is service-wide and immutable: persisted and volatile collections cannot be mixed, and changing the flag requires recreating the service[^sf-rc-guide].)*

Choose between the three collection types based on ordering and lock granularity[^sf-tx-locks][^sf-rc-guide]:
- **`IReliableDictionary<TKey, TValue>`**: Workhorse sorted key-value store with **row-level locking**. Keep serialized `TKey + TValue < 80 KB` to stay off the `.NET` Large Object Heap (`LOH`) and minimize network replication bytes, and ensure `TKey` is immutable with deterministic `Equals`, `GetHashCode`, and `IComparable<TKey>` (beware that `string` keys sort via `CurrentCulture` rather than `Ordinal`)[^sf-rc-guide].
- **`IReliableConcurrentQueue<T>`**: High-throughput concurrent work queue allowing multiple simultaneous `EnqueueAsync` and `TryDequeueAsync` transactions by relaxing strict FIFO ordering to best-effort ordering[^sf-rc-guide].
- **`IReliableQueue<T>`**: Legacy strict-FIFO queue that takes **coarse operation-level locks** (`1` enqueuer + `1` dequeuer max, and peeking/dequeueing an empty queue blocks `EnqueueAsync`). Prefer `IReliableConcurrentQueue<T>` unless strict single-stream FIFO is mandatory[^sf-tx-locks].

---

## 3. C# `ITransaction` ACID rules, 2PL deadlocks, and reference-type immutability

Reliable Collections enforce **rigorous Two-Phase Locking (`2PL`)** (locks hold until commit or abort) paired with automatic isolation selection on the `Primary`: single-entity reads (`TryGetValueAsync`) default to **`RepeatableRead` (`Shared` lock)**, whereas enumerations (`CreateEnumerableAsync`) and `GetCountAsync` default to lock-free **`Snapshot` isolation**[^sf-tx-locks].

Four C# engineering rules separate rock-solid `StatefulService` code from 2 AM outages[^sf-tx-locks][^sf-rc-guide]:
1. **Treat stored reference types as strictly immutable (`sealed record`)**: `TryGetValueAsync` returns a **direct pointer to the cached in-memory C# object**, not a copy. Mutating `entry.UsedUnits += delta` without allocating a new instance and calling `SetAsync` mutates `Primary` RAM outside `ITransaction` (breaking rollback and concurrent readers) while **replicating zero bytes to `ActiveSecondary`s or the disk WAL**, causing silent data loss on the next failover[^sf-rc-guide].
2. **Acquire `LockMode.Update` on read-then-write and sort multi-key locks deterministically**: If two concurrent transactions call default `TryGetValueAsync` (`Shared` lock) on `"tenant-42"` and both call `SetAsync` (`Exclusive` lock), neither can upgrade its lock, stalling until the `4s` deadlock `TimeoutException` fires. Passing `LockMode.Update` serializes updaters cleanly without deadlocking[^sf-tx-locks][^sf-rc-guide].
3. **Never run `Task.WhenAll` on one `ITransaction`, and never do network I/O inside `using (ITransaction)`**: A single `ITransaction` supports strictly sequential single-threaded `await` calls, and holding open transactions across external HTTP/SQL calls blocks 2PL row locks and prevents WAL checkpoint truncation (`TransactionFaultedException`)[^sf-rc-guide].
4. **Always `Dispose` transactions (especially `Snapshot` enumerations)**: Undisposed snapshot transactions pin historical versions in RAM and block checkpoint cleanup indefinitely[^sf-rc-guide].

Here is Meridian's `PolicyCoordinator` implementing those exact invariants in idiomatic C#:

```csharp
namespace Meridian.Quota.PolicyCoordinator;

using System.Fabric;
using Microsoft.Extensions.Logging;
using Microsoft.ServiceFabric.Data;
using Microsoft.ServiceFabric.Data.Collections;
using Microsoft.ServiceFabric.Services.Runtime;

public sealed record TenantQuotaSnapshot(long WindowStartUnixSec, long ConsumedUnits, long LimitUnits);

public sealed record UsageLedgerDelta(string TenantId, long DeltaUnits, long TimestampUnixSec);

public sealed class PolicyCoordinatorService : StatefulService
{
    private readonly ILogger<PolicyCoordinatorService> _logger;

    public PolicyCoordinatorService(StatefulServiceContext context, ILogger<PolicyCoordinatorService> logger)
        : base(context)
    {
        _logger = logger;
    }

    public async Task<bool> TryConsumeQuotaAsync(
        string tenantId,
        long requestedUnits,
        long currentWindowUnixSec,
        CancellationToken cancellationToken)
    {
        // GetOrAddAsync runs outside the data-mutation transaction so first-time creation commits cleanly.
        IReliableDictionary<string, TenantQuotaSnapshot> quotas =
            await StateManager.GetOrAddAsync<IReliableDictionary<string, TenantQuotaSnapshot>>("tenant-quotas");
        IReliableConcurrentQueue<UsageLedgerDelta> ledgerQueue =
            await StateManager.GetOrAddAsync<IReliableConcurrentQueue<UsageLedgerDelta>>("billing-ledger");

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using (ITransaction tx = StateManager.CreateTransaction())
                {
                    // LockMode.Update prevents Shared->Exclusive upgrade deadlocks across concurrent requests.
                    ConditionalValue<TenantQuotaSnapshot> existing = await quotas.TryGetValueAsync(
                        tx, tenantId, LockMode.Update, TimeSpan.FromSeconds(4), cancellationToken);

                    TenantQuotaSnapshot current = existing.HasValue && existing.Value.WindowStartUnixSec == currentWindowUnixSec
                        ? existing.Value
                        : new TenantQuotaSnapshot(currentWindowUnixSec, 0L, existing.HasValue ? existing.Value.LimitUnits : 10_000L);

                    if (current.ConsumedUnits + requestedUnits > current.LimitUnits)
                    {
                        return false; // Disposing uncommitted tx releases Update lock cleanly with zero WAL write.
                    }

                    // Allocate a new immutable record (`with`) and pass to SetAsync so WAL + secondaries replicate it.
                    TenantQuotaSnapshot updated = current with { ConsumedUnits = current.ConsumedUnits + requestedUnits };
                    await quotas.SetAsync(tx, tenantId, updated, TimeSpan.FromSeconds(4), cancellationToken);
                    await ledgerQueue.EnqueueAsync(
                        tx, new UsageLedgerDelta(tenantId, requestedUnits, currentWindowUnixSec), cancellationToken);

                    await tx.CommitAsync();
                    return true;
                }
            }
            catch (TimeoutException ex) when (attempt < 3)
            {
                _logger.LogWarning(ex, "Lock or replication timeout for {TenantId} on attempt {Attempt}.", tenantId, attempt);
                await Task.Delay(TimeSpan.FromMilliseconds(25 * attempt), cancellationToken);
            }
        }

        throw new FabricTransientException($"Quota transaction timed out after retries for tenant {tenantId}.");
    }
}
```

---

## Before you move on

- **Configure production stateful services with `TargetReplicaSetSize = 5` and `MinReplicaSetSize = 3`**: never ship `3 / 2`, which drops into order-dependent `QuorumLoss` whenever one planned upgrade coincides with one node crash, and rely on `Epoch` fencing to reject stale zombie `Primary` writes.
- **Model Reliable Dictionary values as immutable C# `sealed record`s (< `80 KB`)**: mutating a reference returned by `TryGetValueAsync` without deep-copying and calling `SetAsync` silently diverges `Primary` memory from replicated disk state.
- **Keep `ITransaction` short, sequential, and deadlock-free**: use `LockMode.Update` for read-modify-write paths, sort multi-key locks consistently, never `Task.WhenAll` on one `ITransaction`, and never perform external network I/O before `CommitAsync()`.

Quick self-check before moving on: a developer writes an endpoint that transfers quota between `sourceTenantId` and `targetTenantId` inside one `ITransaction` by locking `sourceTenantId` first and `targetTenantId` second, then calls an external billing webhook over `HttpClient` right before `await tx.CommitAsync()`.
Name **both** failure modes that trigger under concurrent transfers (`A -> B` and `B -> A`) and during a partner webhook slowdown, and state the exact C# fix for each.
Next, continue to [Module 04: Partitioning, Cluster Resource Manager, and Load Balancing](./04-partitioning-cluster-resource-manager-and-load-balancing.md).

---

### Sources

[^sf-reconfig]: **Microsoft Learn, *Reconfiguration in Azure Service Fabric***: Replica configurations, `Failover` vs `SwapPrimary`, and `Phase0` through `Phase2` catchup mechanics ([https://learn.microsoft.com/azure/service-fabric/service-fabric-concepts-reconfiguration](https://learn.microsoft.com/azure/service-fabric/service-fabric-concepts-reconfiguration)).
[^sf-quorum]: **Microsoft Learn, *Stateful Service Replica Set Size Configuration***: Majority quorum math on `MinReplicaSetSize`, why `3/2` wedges in `QuorumLoss`, and why `5/3` survives concurrent planned and unplanned faults ([https://learn.microsoft.com/azure/service-fabric/service-fabric-best-practices-replica-set-size-configuration](https://learn.microsoft.com/azure/service-fabric/service-fabric-best-practices-replica-set-size-configuration)).
[^sf-rc-guide]: **Microsoft Learn, *Guidelines and Recommendations for Reliable Collections***: Reference-type immutability, sequential `ITransaction` rules, `80 KB` LOH threshold, `CheckpointThresholdInMB`, and `HasPersistedState` immutability ([https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-reliable-collections-guidelines](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-reliable-collections-guidelines)).
[^sf-epoch]: **Microsoft Learn, *`System.Fabric.Epoch` Struct Reference***: `DataLossNumber` and `ConfigurationNumber` monotonic primary fencing across replica reconfigurations ([https://learn.microsoft.com/dotnet/api/system.fabric.epoch](https://learn.microsoft.com/dotnet/api/system.fabric.epoch)).
[^pse-fencing]: **Sibling Guide, *Principal Software Engineer, Module 05***: Fencing tokens versus advisory leases ([`../principal-software-engineer/05-consensus-leases-and-split-brain.md`](../principal-software-engineer/05-consensus-leases-and-split-brain.md)).
[^sf-tx-locks]: **Microsoft Learn, *Transactions and Lock Modes in Reliable Collections***: ACID guarantees, `RepeatableRead` vs `Snapshot` defaults, rigorous 2PL, `LockMode.Update`, and `IReliableQueue` vs `IReliableConcurrentQueue` ([https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-reliable-collections-transactions-locks](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-reliable-collections-transactions-locks)).
