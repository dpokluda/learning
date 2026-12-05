# 00: Start Here

Strong system-design interviews and architecture reviews focus first on distributed-systems fundamentals: data modeling, partitioning, consistency, failure isolation, capacity math, and operational simplicity.
Written for Senior, Staff, and Principal engineers, this guide focuses on the layer where those fundamentals meet real Microsoft Azure behavior.

When you place a box for compute, ingress, storage, or messaging and name an Azure service, an experienced reviewer or interviewer will naturally ask why that service fits better than its alternatives and how it behaves when a zone fails, a partition runs hot, or a downstream dependency throttles.
Assuming `GRS` storage survives a single-datacenter outage without data loss, picking `Event Hubs` when a workflow needs per-message dead-lettering in `Service Bus`, putting `Key Vault` directly on a 50,000 RPS request path, or overlooking how `Cosmos DB` divides provisioned `RU/s` across physical partitions creates avoidable design risks.
Explaining those exact mechanisms and tradeoffs clearly builds immediate confidence.

## How this guide pairs with `principal-software-engineer`

This book is designed to be read either standalone or alongside [`../principal-software-engineer/`](../principal-software-engineer/):
- **[`principal-software-engineer`](../principal-software-engineer/)**: Develops vendor-neutral distributed-systems theory from first principles (quorums, leases, B+Trees vs LSM-Trees, consistent hashing, envelope encryption, cellular control/data plane separation, and SLO burn rates).
- **`azure-essentials`**: Maps those architectural patterns onto **Azure's core building blocks** so you can design, review, and troubleshoot cloud systems fluently on Azure.

Every chapter relies on connected prose, ASCII architecture diagrams, and side-by-side comparison matrices focused on architectural decisions and production failure modes.

## How the modules are organized

The nine teaching modules follow the order in which decisions typically arise during a 45-to-60-minute system-design interview: regional topology first, then compute and network ingress, identity and key custody, stateful storage and databases, asynchronous messaging, safe deployment operations, and finally a complete end-to-end synthesis.

### Part I: Cloud Foundations, Compute, Networking, and Identity

| # | Module | What it clarifies for interviews | Time |
| --- | --- | --- | --- |
| [01](./01-azure-hierarchy-regions-and-arm-fundamentals.md) | Azure hierarchy, regions, and ARM fundamentals | Availability Zones (`RPO = 0`), unpaired regions, Subscriptions as scale units, and keeping ARM off data-plane paths | 1.0 h |
| [02](./02-compute-hosting-and-execution-models.md) | Compute hosting and execution models | When to pick `AKS` vs `Container Apps` vs `App Service` vs `Functions` vs `VMSS` | 1.25 h |
| [03](./03-networking-ingress-and-private-connectivity.md) | Networking, ingress, and private connectivity | `Front Door` vs `App Gateway` vs `APIM` vs `Load Balancer`; `Private Link` DNS; `SNAT` exhaustion & `NAT Gateway` | 1.25 h |
| [04](./04-entra-id-managed-identities-and-key-vault.md) | Entra ID, Managed Identities, and Key Vault | App vs Service Principal, `actions` vs `dataActions`, Managed Identity & Workload Identity, and `Key Vault` envelope encryption | 1.25 h |

**Part I subtotal: 4.75 hours.**

### Part II: Stateful Data Stores and Asynchronous Messaging

| # | Module | What it clarifies for interviews | Time |
| --- | --- | --- | --- |
| [05](./05-storage-relational-databases-and-caching.md) | Blob Storage, relational databases, and caching | `ZRS` vs `GRS`/`GZRS`, atomic block commits & User Delegation SAS, `Azure SQL` / `PostgreSQL` (including Hyperscale), and `Managed Redis` | 1.25 h |
| [06](./06-cosmos-db-partitioning-consistency-and-change-feed.md) | Cosmos DB partitioning, consistency, and Change Feed | Logical vs physical partitions (`RU` split dilution), Hierarchical Partition Keys, 5 consistency levels, and Change Feed | 1.5 h |
| [07](./07-messaging-event-hubs-service-bus-and-event-grid.md) | Messaging: Event Hubs, Service Bus, and Event Grid | Streaming logs (`Event Hubs`) vs transactional `Peek-Lock` & FIFO sessions (`Service Bus`) vs reactive events (`Event Grid`) | 1.25 h |

**Part II subtotal: 4.0 hours.**

### Part III: Production Operations, Safe Rollouts, and End-to-End Design

| # | Module | What it clarifies for interviews | Time |
| --- | --- | --- | --- |
| [08](./08-deployment-stamps-safe-rollouts-and-observability.md) | Deployment stamps, safe rollouts, and observability | Cellular `Deployment Stamps`, progressive `SDP` rings & health gates, cloud-agnostic config, SDK client hygiene, and `KQL` triage | 1.25 h |
| [09](./09-capstone-end-to-end-azure-system-design.md) | Capstone: end-to-end Azure system design | Full multi-region SaaS design walkthrough (`Meridian`) combining compute, ingress, data, messaging, stamps, and tradeoff defenses | 1.25 h |

**Part III subtotal: 2.5 hours.**

### Reference

| # | Module | What it clarifies for interviews | Time |
| --- | --- | --- | --- |
| [10](./10-reference.md) | Reference: service matrices, limits, failure modes, and links | Quick-scan decision tables, rough capacity numbers worth knowing, and top production failure modes | N/A |

**Total: 11.25 hours with exercises (~6 hours reading only).**

## If you only have 30 minutes before an interview

If an interview loop is tomorrow and you just want a sharp refresher:
1. Skim the **Service Selection Decision Matrices** and **Common Azure Production Failure Modes** in [Module 10](./10-reference.md) (12 minutes).
2. Read the architecture diagram and **Interview Tradeoff Defense Matrix** in [Module 09](./09-capstone-end-to-end-azure-system-design.md) (10 minutes).
3. Check the `Before you move on` summaries at the end of [Module 02 (Compute)](./02-compute-hosting-and-execution-models.md), [Module 03 (Networking)](./03-networking-ingress-and-private-connectivity.md), [Module 06 (Cosmos DB)](./06-cosmos-db-partitioning-consistency-and-change-feed.md), and [Module 07 (Messaging)](./07-messaging-event-hubs-service-bus-and-event-grid.md) (8 minutes).

## Running example: the `Meridian` SaaS platform

Rather than inventing a new toy domain in every chapter, the modules illustrate how services fit together using a realistic B2B cloud platform called **`Meridian`**: a multi-region, multi-tenant operational telemetry, rule evaluation, and automated remediation SaaS built on Azure.
Meridian ingests high-volume event streams from enterprise customers (both over the public internet and privately from customer VNets), evaluates tenant rules in near real time, stores hot operational findings, relational billing/account state, and cold analytical archives, dispatches ordered remediation workflows, and rolls updates out safely across cellular regional stamps.

## How to study actively

When you read a comparison table in this guide, practice summarizing the decision rule in **one spoken sentence** as if you were standing at a whiteboard.
After finishing a chapter, open [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md) and talk or jot through the recall questions and the two scenarios before checking [`exercises/ANSWER-BOOK.md`](./exercises/ANSWER-BOOK.md).

Begin with [Module 01: Azure Hierarchy, Regions, and ARM Fundamentals](./01-azure-hierarchy-regions-and-arm-fundamentals.md).
