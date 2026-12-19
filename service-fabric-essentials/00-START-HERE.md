# 00: Start Here

Most modern cloud architectures disaggregate compute from state: stateless containers run on `AKS` or `Azure Container Apps` and make network hops over `Private Link` to `Cosmos DB`, `PostgreSQL`, `Managed Redis`, or `Service Bus`.
**Azure Service Fabric** starts from the opposite architectural premise: **what if your C# process and your quorum-replicated, disk-backed key-value store lived inside the exact same memory space on the same VM?**

When compute and replicated local state share a process, reads drop from milliseconds over TCP to microseconds in RAM, and multi-row ACID writes commit across a 3-zone replica set in single-digit milliseconds without external database serialization hops or per-request `RU/s` charges.
That co-location comes with sharp engineering obligations.
Your C# service code now shares responsibility for partition sizing, cooperative `Primary` demotion (`RunAsync` cancellation), two-phase locking order inside `ITransaction`, reference-type immutability, load-metric reporting to the Cluster Resource Manager (`CRM`), and upgrade health gates.
Understanding both why teams chose Service Fabric for ultra-low-latency control/data planes and how to operate or strangler-migrate those workloads cleanly onto `AKS` is a high-signal skill for any Principal engineer working in Azure and `.NET`.

## How this guide pairs with sibling books in this repository

This book reads completely standalone, and connects directly to three sibling guides in this repository:
- **[`../principal-software-engineer/`](../principal-software-engineer/)**: Covers vendor-neutral distributed-systems fundamentals (consistent-hashing rings, quorum intersection, lease split-brain and epoch fencing, WAL + checkpoint storage engines, 2PL vs Snapshot isolation, and cellular blast-radius boundaries).
- **[`../azure-essentials/`](../azure-essentials/)**: Covers the broader Azure platform (`Availability Zones`, `Front Door` / `Application Gateway` / `APIM`, `Entra ID` & `Key Vault`, `Cosmos DB`, `Managed Redis`, `Service Bus`, and `Deployment Stamps`).
- **[`../kubernetes-essentials/`](../kubernetes-essentials/)**: Covers production `AKS` + `.NET` architecture (`Gateway API` / `AGC`, `KEDA`, `PodDisruptionBudget`s, Entra Workload Identity, and C# `BackgroundService` lifecycles), forming the exact destination architecture for Module 06's migration playbook.

## How the modules are organized

The six teaching modules move from cluster ring physics and C# programming models into stateful replication, resource balancing, live-site operations, and `AKS` modernization.
Time estimates assume active reading plus completing each chapter's active-recall and scenario exercises in [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md) (expect ~3.5 to 4 hours for reading alone).

### Part I: Cluster Architecture, Programming Models, and Stateful Replicas

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| [01](./01-cluster-architecture-rings-and-managed-clusters.md) | Cluster architecture, rings, and Managed Clusters | Federation consistent-hashing ring & leases, `FD`s vs `UD`s, system services, `SFMC` vs classic clusters (3-AZ HA), and `Code/Config/Data` packages | 1.25 h |
| [02](./02-programming-models-lifecycle-and-partition-routing.md) | Programming models, lifecycle, and partition routing | Stateless vs Stateful Reliable Services vs Reliable Actors vs Containers, C# `RunAsync`/`OnCloseAsync`/`Abort`, Kestrel vs Remoting V2, and `ServicePartitionResolver` vs Reverse Proxy | 1.25 h |
| [03](./03-stateful-replication-reliable-collections-and-transactions.md) | Stateful replication, Reliable Collections, and transactions | `Primary`/`ActiveSecondary`/`IdleSecondary`, `5/3` vs `3/2` quorum math, Reconfiguration & `Epoch` fencing, `IReliableDictionary`/`IReliableConcurrentQueue`, and C# `ITransaction` ACID/2PL rules | 1.5 h |

**Part I subtotal: 4.0 hours.**

### Part II: Resource Management, Production Operations, and AKS Migration

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| [04](./04-partitioning-cluster-resource-manager-and-load-balancing.md) | Partitioning, Cluster Resource Manager, and load balancing | `UniformInt64Range` vs `Named` vs `Singleton`, immutable partition counts, hot keys, `CRM` simulated annealing, placement constraints, and C# `Partition.ReportLoad` | 1.25 h |
| [05](./05-safe-upgrades-security-observability-and-incident-triage.md) | Safe upgrades, security, observability, and incident triage | Monitored `UD` upgrades, hierarchical Health Model (`ReportPartitionHealth`), Entra ID + Managed Identity + cert `CN` rotation on `SFMC`, `.NET` OTel, and `ReplicationQueueFull`/`InBuild`/`QuorumLoss` triage | 1.25 h |
| [06](./06-architectural-tradeoffs-and-migrating-to-aks.md) | Architectural tradeoffs and migrating to AKS | Co-located vs disaggregated state matrix (`SF` vs `AKS` vs `ACA` vs `.NET Orleans` on `AKS`), and a step-by-step C# strangler playbook (`YARP`/`AGC`, `Cosmos DB`/`Redis`/`Service Bus`, dual-write parity) | 1.25 h |

**Part II subtotal: 3.75 hours.**

### Reference

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| [07](./07-reference.md) | Reference: matrices, C# transaction checklist, formulas, and failure modes | Model & migration selection matrices, quorum & upgrade formulas, C# `ITransaction` & `StatefulService` production checklist, and 2 AM failure modes & fixes | N/A |

**Total: 7.75 hours (roughly 7 to 8 hours with exercises, or ~3.5 to 4 hours reading only).**

## If you only have 30 minutes

If an architecture review, postmortem, or migration planning meeting starts in half an hour:
1. Scan the **C# `ITransaction` & `StatefulService` Production Checklist** and **2 AM Failure Modes & Fixes** in [Module 07](./07-reference.md) (10 minutes).
2. Review the `5/3` vs `3/2` quorum math, `Epoch` fencing, and reference-type immutability rules in [Module 03](./03-stateful-replication-reliable-collections-and-transactions.md) (10 minutes).
3. Read the **Co-Located vs Disaggregated Decision Matrix** and **Three-Phase Strangler Playbook** in [Module 06](./06-architectural-tradeoffs-and-migrating-to-aks.md) (10 minutes).

## Running example: `Meridian` stateful quota and agent coordination on `SFMC`

To connect every chapter to realistic production tradeoffs, this guide follows the same synthetic B2B SaaS platform used in `azure-essentials` and `kubernetes-essentials`: **`Meridian`**, a multi-region, multi-tenant operational telemetry and automated remediation platform on Azure.
While Meridian's newer stateless APIs and `KEDA` stream workers run on `AKS`, Meridian's foundational regional stamps run an **`fabric:/Meridian.Quota`** application on a 3-AZ **Service Fabric Managed Cluster (`SFMC` Standard SKU)** with three C#/`.NET` services:
1. **`fabric:/Meridian.Quota/IngressGateway`** (*Stateless Reliable Service* on a `Secondary` VMSS node type): Hosts ASP.NET Core Kestrel behind `Application Gateway`, resolves stateful partition owners via `ServicePartitionResolver`, and caches endpoints to forward requests directly to `Primary` replicas.
2. **`fabric:/Meridian.Quota/PolicyCoordinator`** (*Stateful Reliable Service*, `64` `UniformInt64Range` partitions, `TargetReplicaSetSize = 5`, `MinReplicaSetSize = 3`): Evaluates sub-millisecond per-tenant sliding-window admission quotas and billing usage ledgers inside `IReliableDictionary` and `IReliableConcurrentQueue`, reporting dynamic tenant RPS via `Partition.ReportLoad`.
3. **`fabric:/Meridian.Quota/DeviceSessionActorService`** (*Reliable Actors*): Tracks per-collector-agent heartbeat state and single-threaded remediation workflows across `250,000` customer edge agents, before Module 06 walks through Meridian's incremental strangler migration of these workloads onto `AKS`.

## Source authority tiers

Throughout each module's `### Sources` footnotes, distinguish three tiers of public technical evidence:
1. **Normative SDK & Manifest Contracts**: Official `.NET` API contracts (`System.Fabric`, `Microsoft.ServiceFabric.Services`, `Microsoft.ServiceFabric.Data`, `Microsoft.ServiceFabric.Actors`) and Service Fabric `ApplicationManifest.xml` / `ServiceManifest.xml` / `SFMC` ARM schemas.
2. **Versioned Platform & Runtime Behavior**: Documented Service Fabric subsystem behavior (`Federation`, `Replicator`, `Failover Manager`, `Cluster Resource Manager`, `Health Manager`) and `.NET` runtime interactions on `SFMC`.
3. **Architectural & Migration Guidance**: Azure Well-Architected Framework service guides for Service Fabric, Azure Architecture Center Strangler Fig patterns, `AKS` migration guidance, and `.NET Orleans` Kubernetes hosting documentation.

## How to read actively

Whenever a chapter introduces a Service Fabric mechanism (such as `MinReplicaSetSize = 3`, `LockMode.Update`, or `HealthCheckStableDuration`), pause and ask what production failure occurs when an engineer misconfigures or omits it.
After finishing each module, close the file, open [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md), and answer the five recall prompts and two Principal scenarios before checking [`exercises/ANSWER-BOOK.md`](./exercises/ANSWER-BOOK.md).

Begin with [Module 01: Cluster Architecture, Rings, and Managed Clusters](./01-cluster-architecture-rings-and-managed-clusters.md).
