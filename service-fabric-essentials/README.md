# Azure Service Fabric Essentials for .NET Engineers

A concise, self-paced guide to understanding, operating, troubleshooting, and modernizing distributed systems on **Azure Service Fabric** with C# and `.NET`.
Written for Senior, Staff, and Principal software engineers working on Azure cloud platforms, leading architecture reviews, or planning zero-downtime migrations to `AKS`.
Seven modules (six focused narrative chapters plus a consolidated reference) paired with a six-section companion of active-recall prompts, C# code reviews, live-site incident diagnoses, and migration scenarios with complete model answers.

**Start reading:** [`00-START-HERE.md`](./00-START-HERE.md) · **Setup note:** [`SETUP.md`](./SETUP.md)

---

## Purpose and scope

This guide is the **stateful runtime and Service Fabric companion** to [`../principal-software-engineer/`](../principal-software-engineer/), [`../azure-essentials/`](../azure-essentials/), and [`../kubernetes-essentials/`](../kubernetes-essentials/).
Even in organizations standardizing greenfield services on `AKS` or `Azure Container Apps`, Principal engineers working on Azure and `.NET` encounter Service Fabric for three high-leverage reasons:
1. **Operating and reviewing critical existing control and data planes**: Many high-throughput, low-latency Azure and enterprise `.NET` systems run on Reliable Services, Reliable Collections, and Reliable Actors, where misunderstanding quorum math, `ITransaction` locking, or `RunAsync` cancellation triggers severe production outages.
2. **Mastering a foundational distributed-systems tradeoff**: Service Fabric embodies **co-located compute and replicated local state** (bringing compute to in-memory/NVMe-backed state for sub-millisecond reads and local ACID writes), whereas `AKS` plus `Cosmos DB` or `PostgreSQL` embodies **disaggregated stateless compute and external PaaS storage**. Understanding both models sharpens every architecture review you lead.
3. **Leading safe, incremental Service Fabric to `AKS` migrations**: Decomposing `IReliableDictionary`, `IReliableConcurrentQueue`, and `Reliable Actors` into cloud-native primitives without data loss, split-brain writes, or cutover downtime requires deep command of how Service Fabric actually works under the hood.

This book is deliberately **not** a classic `1,000`-line ARM template reference, a Visual Studio click-through tutorial, or an exhaustive XML manifest catalog.
Instead, it focuses tightly on the cluster ring mechanics, `SFMC` topology, C# replica lifecycles, ACID transaction invariants, Cluster Resource Manager (`CRM`) placement heuristics, health-gated rollouts, 2 AM incident triage, and `SF`-to-`AKS` strangler patterns that matter at Principal scope.

## What you will be able to do

By the end of this guide you will be able to reason from first principles about how Service Fabric clusters and `.NET` stateful replicas behave under load, upgrades, node failures, and platform migrations.
Specifically, you will be able to explain how the Federation consistent-hashing ring, lease agents, and system services (`Failover Manager`, `Cluster Manager`, `Naming Service`) detect split-brain and coordinate placement; design 3-AZ **Service Fabric Managed Clusters (`SFMC`)** with isolated `Primary` and `Secondary` node types; choose cleanly across Stateless Reliable Services, Stateful Reliable Services, Reliable Actors, and Containers; write bug-free C# `StatefulService` lifecycles, `ServicePartitionResolver` loops, and deadlock-free `ITransaction` code over `IReliableDictionary` and `IReliableConcurrentQueue`; size immutable partition counts and report custom C# `LoadMetric`s to `CRM`; configure monitored upgrades, custom health rollups, and Common Name (`CN`) certificate auto-rotation; triage `ReplicationQueueFull`, `InBuild`, and `QuorumLoss` incidents at 2 AM; and lead a phased strangler migration from Service Fabric onto `AKS` and Azure PaaS stores (or `.NET Orleans` on `AKS`).

## Prerequisites

If Service Fabric is outside your specialty, start with [Service Fabric Foundations](../cloud-foundations/service-fabric/README.md).
If you're unsure whether you need it, try its [readiness exercise using this book's cluster diagram and quota service](../cloud-foundations/service-fabric/06-read-the-essentials-diagram.md).

You should be comfortable with C# and `.NET` (`async`/`await`, `CancellationToken`, ASP.NET Core Kestrel, dependency injection, and serialization) and core distributed-systems concepts.
Chapters cross-link directly to [`../principal-software-engineer/`](../principal-software-engineer/), [`../azure-essentials/`](../azure-essentials/), and [`../kubernetes-essentials/`](../kubernetes-essentials/) where deeper background is helpful, while remaining completely self-contained.

No local Service Fabric SDK, Windows or Linux cluster, `.csproj` build, or Azure subscription is required; see [`SETUP.md`](./SETUP.md).

## Module index

Time estimates assume active reading, tracing the ASCII state machines and C# SDK listings, and working through both Part A (active recall) and Part B (design, C# review, troubleshooting, and migration scenarios) in [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md).
If you read the chapters straight through without writing out the exercises, expect roughly half the time (~3.5 to 4 hours total).

### Part I: Cluster Architecture, Programming Models, and Stateful Replicas

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| 01 | [Cluster architecture, rings, and Managed Clusters](./01-cluster-architecture-rings-and-managed-clusters.md) | Federation consistent-hashing ring & leases, `FD`s vs `UD`s, system services, `SFMC` vs classic clusters (3-AZ HA), and `Code/Config/Data` packages | 1.25 h |
| 02 | [Programming models, lifecycle, and partition routing](./02-programming-models-lifecycle-and-partition-routing.md) | Stateless vs Stateful Reliable Services vs Reliable Actors vs Containers, C# `RunAsync`/`OnCloseAsync`/`Abort`, Kestrel vs Remoting V2, and `ServicePartitionResolver` vs Reverse Proxy | 1.25 h |
| 03 | [Stateful replication, Reliable Collections, and transactions](./03-stateful-replication-reliable-collections-and-transactions.md) | `Primary`/`ActiveSecondary`/`IdleSecondary`, `5/3` vs `3/2` quorum math, Reconfiguration & `Epoch` fencing, `IReliableDictionary`/`IReliableConcurrentQueue`, and C# `ITransaction` ACID/2PL rules | 1.5 h |

**Part I subtotal: 4.0 hours.**

### Part II: Resource Management, Production Operations, and AKS Migration

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| 04 | [Partitioning, Cluster Resource Manager, and load balancing](./04-partitioning-cluster-resource-manager-and-load-balancing.md) | `UniformInt64Range` vs `Named` vs `Singleton`, immutable partition counts, hot keys, `CRM` simulated annealing, placement constraints, and C# `Partition.ReportLoad` | 1.25 h |
| 05 | [Safe upgrades, security, observability, and incident triage](./05-safe-upgrades-security-observability-and-incident-triage.md) | Monitored `UD` upgrades, hierarchical Health Model (`ReportPartitionHealth`), Entra ID + Managed Identity + cert `CN` rotation on `SFMC`, `.NET` OTel, and `ReplicationQueueFull`/`InBuild`/`QuorumLoss` triage | 1.25 h |
| 06 | [Architectural tradeoffs and migrating to AKS](./06-architectural-tradeoffs-and-migrating-to-aks.md) | Co-located vs disaggregated state matrix (`SF` vs `AKS` vs `ACA` vs `.NET Orleans` on `AKS`), and a step-by-step C# strangler playbook (`YARP`/`AGC`, `Cosmos DB`/`Redis`/`Service Bus`, dual-write parity) | 1.25 h |

**Part II subtotal: 3.75 hours.**

### Reference

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| 07 | [Reference: matrices, C# transaction checklist, formulas, and failure modes](./07-reference.md) | Model & migration selection matrices, quorum & upgrade formulas, C# `ITransaction` & `StatefulService` production checklist, and 2 AM failure modes & fixes | N/A |

**Total: 7.75 hours (roughly 7 to 8 hours of active study with exercises, or ~3.5 to 4 hours reading only; at 1.5 hours per weeknight, you will finish in five evenings).**

## The exercise companion

Every teaching chapter (`01` through `06`) has a matching section in [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md) and complete worked model answers in [`exercises/ANSWER-BOOK.md`](./exercises/ANSWER-BOOK.md):
- **Part A (Active Recall)**: Five concise conceptual and architectural questions per chapter (`30` total) testing whether you can explain Service Fabric internals and C# state invariants from memory.
- **Part B (Design, C# Code Review & Troubleshooting/Migration Scenarios)**: Two Principal-grade scenarios per chapter (`12` total) covering stateful C# PR audits, 2 AM quorum/replication incidents, and zero-downtime `SF`-to-`AKS` strangler designs.

Read [`exercises/00-HOW-TO-USE.md`](./exercises/00-HOW-TO-USE.md) for the recommended practice loop.

## Suggested pacing

1. **Five-Evening Thorough Track (~1.5 hours/evening)**: Complete Part I across Evenings 1 to 3 (`01`, `02`, `03`) and Part II across Evenings 4 to 5 (`04-05`, then `06` plus [`07-reference.md`](./07-reference.md)), writing out your answers to all Part A and Part B prompts before checking [`exercises/ANSWER-BOOK.md`](./exercises/ANSWER-BOOK.md). Give extra care to Module `03` (`ITransaction` locking and immutability) and Module `06` (`AKS` decomposition).
2. **Weekend Intensive Prep (~4 hours/day over Saturday and Sunday)**: Cover Part I on Saturday and Part II plus [`07-reference.md`](./07-reference.md) on Sunday, completing Part A aloud and sketching structured outlines for each Part B scenario.
3. **Half-Day Survey or Pre-Review Refresher (~3.5 to 4 hours, reading only)**: Read [`00-START-HERE.md`](./00-START-HERE.md) and Modules `01` through `06` straight through, using each chapter's `Before you move on` self-check, or jump directly to `Module 03` before reviewing stateful C# code, `Module 05` before on-call rotation, or `Module 06` before an `AKS` modernization review.

## Sources and public-corpus notice

All technical descriptions, SDK contracts, operational parameters, and migration patterns in this guide are grounded strictly in authoritative public documentation: official Microsoft Learn Azure Service Fabric documentation (`learn.microsoft.com/azure/service-fabric/`), Azure Architecture Center and `AKS` migration guides, `.NET` `Orleans` documentation, and public `.NET` SDK reference documentation (`Microsoft.ServiceFabric.Services`, `Microsoft.ServiceFabric.Data`, `Microsoft.ServiceFabric.Actors`).
All C# snippets and XML manifest excerpts are original pedagogical examples written for the synthetic `Meridian` platform.

## License

Content in this directory is provided under the repository's [LICENSE](../LICENSE).
