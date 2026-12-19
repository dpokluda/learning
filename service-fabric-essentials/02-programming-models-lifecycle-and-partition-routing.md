# 02: Programming Models, Lifecycle, and Partition Routing

Service Fabric gives C# engineers four distinct ways to host code on the same cluster, ranging from raw OCI containers to fine-grained virtual actors.
In architecture reviews, most long-term Service Fabric pain traces back to two early mistakes: **picking Reliable Actors when a partitioned Stateful Reliable Service was the right fit**, or **ignoring cooperative `Primary` demotion and partition-endpoint caching in C#**.

This module establishes a clean selection matrix across the four programming models, traces exact C# replica lifecycle hooks (`RunAsync`, `OnCloseAsync`, `Abort`) during failovers and rebalances, and contrasts `ServicePartitionResolver` direct routing against Reverse Proxy anti-patterns.

> **Prerequisites & related fundamentals:** Builds on [Module 01](./01-cluster-architecture-rings-and-managed-clusters.md) (`Naming Service` and `SFMC` node types); compare graceful shutdown mechanics with [`../kubernetes-essentials/Module 03`](../kubernetes-essentials/03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md).

---

## 1. Choosing cleanly across Service Fabric's four programming models

Every workload on Service Fabric maps onto one of four hosting abstractions[^sf-models]:

| Model | State & Concurrency Model | Strengths | Principal Anti-Patterns & Traps |
| --- | --- | --- | --- |
| **Stateless Reliable Service** (`StatelessService`) | External PaaS state; multi-threaded async C# (`InstanceCount = -1` for every node, or $N$) | Full C# lifecycle hooks, Naming registration, zero-restart `Config` updates, front-door Kestrel gateways | Holding un-replicated in-memory state across requests without sticky routing |
| **Stateful Reliable Service** (`StatefulService`) | Co-located disk/RAM **Reliable Collections**; multi-threaded **ACID `ITransaction`** | Sub-ms local reads, multi-key/multi-dictionary ACID transactions, rich range queries & queue draining | Partition-count undersizing, in-place C# object mutation, holding `ITransaction` across HTTP calls |
| **Reliable Actors** (`Actor` on `ActorService`) | Per-`ActorId` isolated state (`IActorStateManager`); **single-threaded turn-based** execution | Zero explicit lock code per entity, automatic idle RAM deactivation (GC), durable `ActorReminder`s | **Cross-actor fan-out queries**, call-cycle deadlocks, high-QPS hot single actor bottlenecks |
| **Containers & Guest Executables** | External PaaS state; OS/process-isolated binary or OCI container | Runs unmodified `.NET`/non-`.NET` binaries or containers; **easiest future lift to `AKS`** | Zero direct access to in-process Reliable Collections without wrapping a separate stateful tier |

### Reliable Actors: Virtual Actor Mechanics and Three Classic Traps

Under the hood, **Reliable Actors** (`Microsoft.ServiceFabric.Actors`) are not a separate storage engine; the framework compiles an `ActorService` that inherits from **`StatefulService`** and hashes millions of logical `ActorId`s across `UniformInt64Range` partitions[^sf-actors][^sf-actors-reentrancy].
Actors follow the **Virtual Actor** pattern pioneered by Microsoft Research (`Orleans`): actors perpetually exist logically, activate into RAM automatically on first call, execute strictly **one turn (method call) at a time per `ActorId`**, and deactivate out of RAM via **Actor Garbage Collection** (`IdleTimeoutInSeconds`, `ScanIntervalInSeconds`) while leaving persisted state safely on disk[^sf-actors-gc].

Push back immediately in design reviews when teams misuse Reliable Actors in three ways[^sf-actors][^sf-actors-reentrancy]:
1. **Cross-Actor Call Cycles and Reentrancy Traps**: By default, Reliable Actors enable call-context **reentrancy** (`ActorReentrancyMode.LogicalCallContext`), allowing `Actor A -> Actor B -> Actor A` to re-enter `Actor A` before `A`'s first turn finishes. If `Actor A` mutated state into a half-updated state before `await actorB.NotifyAsync()`, the reentrant call observes broken invariants; conversely, setting `[Reentrant(ActorReentrancyMode.Disallowed)]` turns any `A -> B -> A` cycle (or simultaneous `A <-> B` calls) into an instant **`TimeoutException` turn-lock deadlock**.
2. **Fleet-Wide Aggregation / Fan-Out**: Actors encapsulate isolated single-key state; they have no secondary index. Looping over `100,000` actor proxies to compute a tenant dashboard saturates remoting threads and wakes cold actors off disk. Push state deltas asynchronously from actors into a **Stateful Reliable Service** (or external `Cosmos DB` / `PostgreSQL` store) for queries.
3. **High-Contention Singleton Actors**: Because one `ActorId` processes turns strictly serially, routing `5,000 RPS` of tenant telemetry through one `TenantActor` serializes every call behind disk replication latency (~`2-5 ms`/turn, capping throughput at ~`200-500 RPS`). Use a **Stateful Reliable Service** with `IReliableDictionary` row-level concurrency instead.

---

## 2. C# replica lifecycle (`RunAsync`, `OnCloseAsync`, `Abort`) and Kestrel vs Remoting V2

Unlike a stateless container that starts once and dies on `SIGTERM`, a `StatefulService` replica stays alive in memory across **Primary swaps** (`Primary <-> ActiveSecondary`) triggered by rolling upgrades or `CRM` load balancing[^sf-lifecycle]:

```text
STARTUP (New Replica)     : Construct -> OnOpenAsync -> CreateServiceReplicaListeners (called ONCE)
PROMOTED (-> Primary)     : Open Listeners  +  OnChangeRoleAsync(Primary)  +  RunAsync(cancellationToken)
DEMOTED  (Primary -> Sec) : Close Listeners -> Cancel RunAsync Token & AWAIT return -> OnChangeRoleAsync(ActiveSecondary)
GRACEFUL SHUTDOWN         : Close Listeners -> Cancel RunAsync & AWAIT -> OnCloseAsync(ct) -> Destruct
UNGRACEFUL FAULT / CRASH  : Abort() [synchronous, best-effort cleanup, no async I/O]
```

Memorize two operational consequences of this state machine[^sf-lifecycle]:
- **`RunAsync(CancellationToken)` MUST exit promptly on cancellation**: The instant `Failover Manager` initiates a `SwapPrimary` (for an upgrade or node balance), write permission on Reliable Collections is revoked (`FabricNotPrimaryException`) and `cancellationToken` fires. Service Fabric **waits for `RunAsync` to return** before completing demotion (up to a `15`-minute forcible kill timeout). Code that catches `(Exception)` broadly and swallows `OperationCanceledException` (or calls `await Task.Delay(5000)` without passing `cancellationToken`) stalls `UD` upgrades until rollback.
- **`UseUniqueServiceUrl` is mandatory when sharing ports on Kestrel**: Multiple stateful replicas or partitions of the same service often land on the same VM. While **Service Remoting V2** (`Microsoft.ServiceFabric.Services.Remoting`) multiplexes strongly typed C# RPC interfaces safely for internal cluster calls, HTTP/gRPC endpoints using **`KestrelCommunicationListener`** must enable **`ServiceFabricIntegrationOptions.UseUniqueServiceUrl`**[^sf-kestrel]. That middleware appends `/{PartitionId}/{ReplicaId}/{Guid}` to the published Naming URL and returns **`HTTP 410 Gone`** if a client with a stale cache hits a port after the `Primary` moved away, preventing accidental cross-partition data corruption.

---

## 3. Client-side partition resolution (`ServicePartitionResolver`) vs Reverse Proxy

Because stateful `Primary` replicas move dynamically across nodes, an external L4 Load Balancer cannot blindly round-robin TCP traffic to stateful partitions.
Service Fabric offers two routing paths, and choosing wrong creates both performance and security hazards[^sf-comm][^sf-rproxy]:
- **Built-in Reverse Proxy (`:19081`)**: Convenient for quick prototyping, **but** forces an extra L7 proxy hop on every call and exposes **every** HTTP endpoint in the cluster to anyone who can reach the proxy port. **Never expose Reverse Proxy directly on an internet-facing Load Balancer**[^sf-rproxy].
- **`ServicePartitionResolver` (Production Default)**: Meridian's stateless `IngressGateway` resolves the target partition's `Primary` URL once via `Naming Service`, **caches the endpoint locally in RAM for zero-hop direct HTTP/gRPC calls**, and re-resolves *only* when a failover triggers `HTTP 410 Gone` or `HttpRequestException` by passing the stale `ResolvedServicePartition` into `ResolveAsync`[^sf-comm]:

```csharp
namespace Meridian.Quota.IngressGateway;

using System.Fabric;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.ServiceFabric.Services.Client;

public sealed class PolicyPartitionClient
{
    private static readonly Uri ServiceUri = new("fabric:/Meridian.Quota/PolicyCoordinator");
    private readonly HttpClient _httpClient;
    private readonly ServicePartitionResolver _resolver;
    private readonly ILogger<PolicyPartitionClient> _logger;

    public PolicyPartitionClient(
        HttpClient httpClient,
        ServicePartitionResolver resolver,
        ILogger<PolicyPartitionClient> logger)
    {
        _httpClient = httpClient;
        _resolver = resolver;
        _logger = logger;
    }

    public async Task<HttpResponseMessage> PostQuotaCheckAsync(
        long partitionHashKey,
        HttpContent payload,
        CancellationToken cancellationToken)
    {
        ServicePartitionKey partitionKey = new(partitionHashKey);
        ResolvedServicePartition? currentRsp = null;

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            if (currentRsp is null)
            {
                currentRsp = await _resolver.ResolveAsync(ServiceUri, partitionKey, cancellationToken);
            }
            else
            {
                // Passing stale currentRsp forces Naming cache refresh rather than returning the dead endpoint.
                currentRsp = await _resolver.ResolveAsync(currentRsp, cancellationToken);
            }

            string primaryBaseUrl = ExtractPrimaryHttpUrl(currentRsp);
            try
            {
                HttpResponseMessage response = await _httpClient.PostAsync(
                    $"{primaryBaseUrl}/api/v1/quotas/evaluate",
                    payload,
                    cancellationToken);

                if (response.StatusCode != HttpStatusCode.Gone && response.StatusCode != HttpStatusCode.ServiceUnavailable)
                {
                    return response;
                }

                response.Dispose();
                _logger.LogInformation("Primary moved on attempt {Attempt}; refreshing partition endpoint.", attempt);
            }
            catch (HttpRequestException ex) when (attempt < 3)
            {
                _logger.LogWarning(ex, "Transient socket fault reaching Primary on attempt {Attempt}.", attempt);
            }
        }

        throw new FabricTransientException("Exhausted partition resolution retries during Primary failover.");
    }

    private static string ExtractPrimaryHttpUrl(ResolvedServicePartition rsp)
    {
        ResolvedServiceEndpoint endpoint = rsp.GetEndpoint();
        // Kestrel publishes JSON {"Endpoints":{"ServiceEndpoint":"http://10.0.1.5:30012/pId/rId/guid"}}; parse or extract URL.
        return EndpointJsonParser.ReadFirstUrl(endpoint.Address);
    }
}
```

---

## Before you move on

- **Default to Stateful Reliable Services over Reliable Actors for multi-entity queries and high-RPS hot keys**: reserve Reliable Actors for millions of independent, low-RPS state machines where single-threaded turns and automatic RAM deactivation fit naturally.
- **Honor `RunAsync(CancellationToken)` unconditionally**: blocking `RunAsync` exit stalls `SwapPrimary` reconfigurations, breaks `CRM` load balancing, and forces monitored upgrades to time out and roll back.
- **Pair `ServicePartitionResolver` (passing stale `ResolvedServicePartition` on retry) with `UseUniqueServiceUrl` on Kestrel**: keep Reverse Proxy strictly off public Load Balancers.

Quick self-check before moving on: during a rolling upgrade, `IngressGateway` calls `ResolveAsync(ServiceUri, partitionKey, ct)` inside its `catch (HttpRequestException)` block instead of passing the previous `ResolvedServicePartition` overload, and intermittently fails for several seconds even after the new `Primary` is ready.
Why does the `Uri` overload keep returning the old node's IP, and what happens if `UseUniqueServiceUrl` was also omitted when another replica reuses that port?
If clear, continue to [Module 03: Stateful Replication, Reliable Collections, and Transactions](./03-stateful-replication-reliable-collections-and-transactions.md).

---

### Sources

[^sf-models]: **Microsoft Learn, *Service Fabric Programming Model Overview***: Choosing across Guest Executables, Containers, Reliable Services, and Reliable Actors ([https://learn.microsoft.com/azure/service-fabric/service-fabric-choose-framework](https://learn.microsoft.com/azure/service-fabric/service-fabric-choose-framework)).
[^sf-actors]: **Microsoft Learn, *Introduction to Service Fabric Reliable Actors***: Virtual Actor pattern, `ActorService` partitioning, turn-based concurrency, and design best practices ([https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-actors-introduction](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-actors-introduction)).
[^sf-actors-reentrancy]: **Microsoft Learn, *Reliable Actors Reentrancy***: `LogicalCallContext` default reentrancy vs `Disallowed` deadlocks on cyclic actor calls ([https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-actors-reentrancy](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-actors-reentrancy)).
[^sf-actors-gc]: **Microsoft Learn, *Actor Lifecycle, Automatic Garbage Collection, and Manual Delete***: `IdleTimeoutInSeconds`, `ScanIntervalInSeconds`, and RAM deactivation vs persisted state ([https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-actors-lifecycle](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-actors-lifecycle)).
[^sf-lifecycle]: **Microsoft Learn, *Reliable Services Lifecycle Overview***: Exact ordering of `CreateServiceReplicaListeners`, `RunAsync`, `OnCloseAsync`, `Abort`, and `Primary` swap demotion/promotion ([https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-lifecycle](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-lifecycle)).
[^sf-kestrel]: **Microsoft Learn, *ASP.NET Core in Azure Service Fabric Reliable Services***: `KestrelCommunicationListener` and `ServiceFabricIntegrationOptions.UseUniqueServiceUrl` ([https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-communication-aspnetcore](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-communication-aspnetcore)).
[^sf-comm]: **Microsoft Learn, *Connect and Communicate with Services in Service Fabric***: `ServicePartitionResolver` caching and stale-endpoint re-resolution ([https://learn.microsoft.com/azure/service-fabric/service-fabric-connect-and-communicate-with-services](https://learn.microsoft.com/azure/service-fabric/service-fabric-connect-and-communicate-with-services)).
[^sf-rproxy]: **Microsoft Learn, *Reverse Proxy in Azure Service Fabric***: Port-sharing `410 Gone` requirements and security risks of public exposure ([https://learn.microsoft.com/azure/service-fabric/service-fabric-reverseproxy](https://learn.microsoft.com/azure/service-fabric/service-fabric-reverseproxy)).
