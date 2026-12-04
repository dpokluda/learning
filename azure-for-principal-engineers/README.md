# Azure for Principal Software Engineers: A Service-Builder's Crash Course

A focused, self-paced crash course on how Microsoft Azure works under the hood for engineers designing, building, and operating multi-tenant cloud services at Staff and Principal scope.
Twelve modules (eleven narrative chapters plus a consolidated reference), an eleven-chapter active-recall and C# exercise companion with complete worked solutions, and an offline `.NET 10` verification suite.

**Start reading:** [`00-START-HERE.md`](./00-START-HERE.md) · **Get set up:** [`SETUP.md`](./SETUP.md)

---

## What this book is (and what it deliberately is not)

Public Azure certification guides spend dozens of hours cataloging when a customer should click Azure App Service versus Azure Functions versus Azure Container Apps in the portal.
If you are interviewing for or operating as a Principal Software Engineer building platform or SaaS services on Azure, that SKU catalog will not save you in an architecture review or a two-in-the-morning outage.
What matters at Principal scope is understanding the **contracts, quotas, networking physics, and failure boundaries of the Azure fabric itself**: how Azure Resource Manager (`ARM`) routes, throttles, and tracks asynchronous Resource Provider (`RP`) operations; why `DefaultAzureCredential` behaves differently from `ManagedIdentityCredential` during an `IMDS` blip; how Key Vault weights `RSA-4096` versus `RSA-2048` HSM operations inside a 10-second throttling window; why linking a `privatelink.*` Private DNS Zone breaks public resolution to peer storage accounts unless internet fallback is configured; how Cosmos DB splits physical partitions at `50 GB` or `10,000 RU/s` and divides provisioned throughput across them; and how cellular deployment stamps survive zone failures and run cleanly across sovereign clouds without hardcoded `.azure.com` strings.

This crash course is designed as the Azure-specific companion to [`../principal-software-engineer/`](../principal-software-engineer/).
Where that book teaches vendor-neutral distributed systems theory from primary papers, this book maps those invariants directly onto Azure's public control plane, identity fabric, networking stack, storage engines, `Azure.Core` C# SDK pipelines, and Kusto Query Language (`KQL`) observability.

## What you will be able to do

By the end of this book you will be able to design an Azure service with clean ARM Control Plane and regional Data Plane separation while respecting subscription and tenant token-bucket throttling limits; implement idempotent `PUT`, `ETag` concurrency, and `HTTP 202` long-running operation contracts (`Azure-AsyncOperation` vs `Location` + `Retry-After`); wire secretless `ManagedIdentityCredential` and Workload Identity Federation pipelines in C# without triggering Entra ID or `IMDS` rate limits, and delegate cross-tenant access via Managed Resource Groups; build high-throughput envelope encryption over Key Vault and Managed HSM without hitting 10-second vault limits; expose multi-tenant data planes safely into customer VNets over Azure Private Link while preventing `privatelink` split-horizon `NXDOMAIN` bugs and outbound `SNAT` port exhaustion; choose between `ZRS`, `GZRS`, staged block commits, and User Delegation SAS in Azure Storage; partition Cosmos DB containers using Hierarchical Partition Keys, budget `RU/s` across physical partition splits, select the right consistency level (`Strong` dynamic quorum through `Session` tokens), and drive Change Feed processors; pick cleanly among Event Hubs, Service Bus sessions, and Event Grid; roll out updates safely across cellular stamps, Availability Zones, paired/unpaired regions, and sovereign clouds; and diagnose production incidents rapidly using thread-safe `Azure.Core` telemetry and selective `KQL` queries.

## Prerequisites

You should have senior-level backend or distributed systems experience and working fluency in C# and `.NET`.
If you want the deeper vendor-neutral theory behind consensus, fencing tokens, B+Trees vs LSM-Trees, consistent hashing, Zanzibar causal consistency, or multi-window SLO burn rates, read [`../principal-software-engineer/`](../principal-software-engineer/) alongside or before this course.

You do **not** need an active Azure subscription, cloud credits, or network access at drill time.
Every exercise models the real Azure protocol, state machine, or partitioning rule in deterministic, dependency-free C# verified locally by MSTest; see [`SETUP.md`](./SETUP.md) for the five-minute setup.

## Module index

The time estimates below assume active reading, studying the inline HTTP/JSON contracts and C# listings, checking cited specifications where curious, and completing both Part A (written recall) and Part B (C# coding drill) in [`exercises/`](./exercises/00-HOW-TO-USE.md).
Halve the numbers if you read the chapters without coding the drills.

### Part I: Control Plane, Resource Providers, and Zero-Secret Identity

| # | Module | What it makes you able to do | Time |
| --- | --- | --- | --- |
| 01 | [Azure fabric hierarchy and ARM architecture](./01-azure-fabric-hierarchy-and-arm-architecture.md) | Navigate regions, Availability Zones, paired vs unpaired regions, ARM resource IDs, sync pipeline hooks, and regional token-bucket throttling | 2.5 h |
| 02 | [Building Resource Providers and async LRO contracts](./02-building-resource-providers-and-async-lro-contracts.md) | Implement idempotent `PUT`, `ETag` concurrency, `provisioningState` state machines, and `Azure-AsyncOperation` / `Location` polling | 2.25 h |
| 03 | [Entra ID, Managed Identities, and zero-secret auth](./03-entra-id-managed-identities-and-zero-secret-auth.md) | Contrast app objects vs service principals; harden `Azure.Identity` caching/retries over `IMDS` and OIDC federation; delegate via `OBO` and `MRG` | 2.5 h |
| 04 | [Key Vault, Managed HSM, and cryptography at scale](./04-key-vault-managed-hsm-and-cryptography-at-scale.md) | Size weighted 10-second vault/HSM limits; implement local `AES-GCM` envelope encryption, `CMK` delegation, and zero-downtime rotation | 1.75 h |

**Part I subtotal: 9.0 hours.**

### Part II: Cloud Networking and Stateful Data Planes

| # | Module | What it makes you able to do | Time |
| --- | --- | --- | --- |
| 05 | [VNets, Private Link, SNAT, and Front Door networking](./05-vnets-private-link-snat-and-front-door-networking.md) | Project multi-tenant endpoints via Private Link + `privatelink.*` DNS without `NXDOMAIN` traps; prevent `SNAT` exhaustion with NAT Gateway | 2.5 h |
| 06 | [Azure Storage architecture and consistency physics](./06-azure-storage-architecture-and-consistency-physics.md) | Choose `LRS/ZRS/GZRS` (`RPO` vs `AZ` durability); commit atomic block blobs with `ETag` guards, Blob Leases, and User Delegation SAS | 2.0 h |
| 07 | [Cosmos DB partitioning, RU economics, and Change Feed](./07-cosmos-db-partitioning-ru-economics-and-change-feed.md) | Design Hierarchical Partition Keys past `20 GB`; budget `RU/s` across `50 GB / 10K RU` physical splits; apply Session tokens and Change Feed | 2.75 h |
| 08 | [Messaging fabric: Event Hubs, Service Bus, and Event Grid](./08-messaging-fabric-event-hubs-service-bus-and-event-grid.md) | Match streaming logs, transactional `Peek-Lock` session convoys, and reactive CloudEvents to the right Azure messaging engine | 2.5 h |

**Part II subtotal: 9.75 hours.**

### Part III: Production Operations, Safe Deployment, and Capstone

| # | Module | What it makes you able to do | Time |
| --- | --- | --- | --- |
| 09 | [Safe Deployment Practices, stamps, and sovereign clouds](./09-safe-deployment-practices-stamps-and-sovereign-clouds.md) | Roll out cellular stamps across AZs and rings with health bake gates; eliminate hardcoded endpoints across Public and Sovereign clouds | 2.25 h |
| 10 | [Azure SDK for .NET resiliency and KQL observability](./10-azure-sdk-for-net-resiliency-and-kql-observability.md) | Manage `Azure.Core` singleton client pipelines and retries in C#; write selective, shard-pruned `KQL` queries for live incident triage | 2.25 h |
| 11 | [Capstone: designing `Microsoft.Meridian` end to end](./11-capstone-designing-meridian-on-azure.md) | Synthesize ARM RP provisioning, Private Link stamps, `CMK` envelope encryption, HPK Cosmos DB, messaging, and SDP into one blueprint | 2.25 h |

**Part III subtotal: 6.75 hours.**

### Reference

| # | Module | What it makes you able to do | Time |
| --- | --- | --- | --- |
| 12 | [Reference: Azure limits, contracts, KQL, and bibliography](./12-reference.md) | Look up ARM/Key Vault/Cosmos/SNAT quotas, HTTP headers, `Azure.Core` patterns, KQL idioms, and public documentation links | N/A |

**Total: 25.5 hours (roughly 25 to 27 hours of active study).**
At five hours per week, you can finish the entire crash course in five weeks; over an intensive long weekend of reading without coding the drills, it takes about thirteen hours.

## The exercise companion

Every teaching module (`01` through `11`) has a matching section in [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md), complete worked answers in [`exercises/ANSWER-BOOK.md`](./exercises/ANSWER-BOOK.md), and a runnable offline C# verification suite in [`exercises/AzurePrincipalDrills/`](./exercises/AzurePrincipalDrills/).
Read [`exercises/00-HOW-TO-USE.md`](./exercises/00-HOW-TO-USE.md) before starting your first drill.

## Suggested pacing

Choose the schedule that fits your calendar:

1. **Five-Week Deep Practice Route (~5 hours/week)**: Complete two modules and their C# drills each week (`Modules 01-02`, `03-04`, `05-06`, `07-08`, and `09-11`). Spend extra time on Module 02 (ARM LRO state machines), Module 03 (`Azure.Identity` caching and delegation), and Module 07 (Cosmos DB physical partition math).
2. **One-Week Onboarding / Loop Prep Sprint (~3.5 to 4 hours/day)**: Work through Part I on Days 1-2, Part II on Days 3-5, and Part III on Days 6-7, coding every Part B test from its starter stub.
3. **Six-Hour Architecture Review Survey (prose only)**: Read [`00-START-HERE.md`](./00-START-HERE.md), [Module 01](./01-azure-fabric-hierarchy-and-arm-architecture.md), [Module 02](./02-building-resource-providers-and-async-lro-contracts.md), [Module 03](./03-entra-id-managed-identities-and-zero-secret-auth.md), [Module 05](./05-vnets-private-link-snat-and-front-door-networking.md), [Module 07](./07-cosmos-db-partitioning-ru-economics-and-change-feed.md), [Module 09](./09-safe-deployment-practices-stamps-and-sovereign-clouds.md), and [Module 11](./11-capstone-designing-meridian-on-azure.md), keeping [Module 12](./12-reference.md) open for quota numbers.

## Sources and public-corpus boundary

This course is authored strictly from **authoritative public sources**: official Microsoft Learn engineering documentation, Azure Architecture Center patterns, Well-Architected Framework guides, public IETF RFCs, and public Azure SDK for `.NET` guidelines.
No private repositories, internal wikis, or confidential service configurations are used or referenced anywhere in this folder.

## License

Prose and code in this directory are provided under the repository's [LICENSE](../LICENSE).
