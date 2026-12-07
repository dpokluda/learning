# Azure Architecture Essentials

A concise, self-paced guide to designing, operating, and troubleshooting cloud systems on Microsoft Azure.
Written for Senior, Staff, and Principal software engineers preparing for system-design interviews, architecture reviews, or production Azure work.
Ten modules (nine focused chapters plus a consolidated reference) and a nine-section companion of active-recall prompts and realistic design and troubleshooting scenarios with full model answers.

**Start reading:** [`00-START-HERE.md`](./00-START-HERE.md) · **Setup note:** [`SETUP.md`](./SETUP.md)

---

## Purpose and scope

This guide is the **Azure architecture companion** to [`../principal-software-engineer/`](../principal-software-engineer/).
Where that book covers vendor-neutral distributed-systems theory (consensus, replication, storage engines, partitioning, caching, rate limiting, identity, messaging, cellular architecture, multi-tenancy, and SLO engineering), this guide translates those principles onto **concrete Azure services, architectural tradeoffs, scaling boundaries, and Microsoft operational practices**.

The focus throughout is practical architectural judgment: choosing cleanly across Azure compute options (`AKS`, `Container Apps`, `App Service`, `Functions`), global and regional ingress (`Front Door`, `Application Gateway`, `API Management`, `Load Balancer`), zero-trust networking (`Private Link`, split-horizon DNS, `NAT Gateway`), secretless Entra identity (`Managed Identities`, `Workload Identity Federation`, `Key Vault` envelope encryption), data tiers (`Blob Storage` / `ADLS Gen2`, `Azure SQL` / `PostgreSQL`, `Managed Redis`, `Cosmos DB` partitioning and consistency), messaging (`Event Hubs`, `Service Bus`, `Event Grid`), and production operations (`Deployment Stamps`, `Safe Deployment Practices`, and `Azure Monitor` / `KQL` triage).
Concepts are presented through connected prose, ASCII architecture diagrams, and side-by-side comparison tables so you can quickly compare options and articulate tradeoffs clearly.

## What you will be able to do

By the end of this guide you should be able to map system-design requirements onto concrete Azure building blocks and defend why each choice fits better than its alternatives.
Specifically, you will be able to design zone-redundant (`RPO = 0`) intra-region services and explicit cross-region disaster recovery (`RPO > 0`) without assuming legacy region pairs; structure subscriptions as quota and blast-radius boundaries while keeping ARM off runtime hot paths; select the right compute runtime across `AKS`, `Container Apps`, `App Service`, and `Functions`; expose multi-tenant services privately with `Private Link` while avoiding DNS and `SNAT` pitfalls; design secretless authentication with Entra Managed Identities and keep `Key Vault` off high-throughput paths with envelope encryption; choose deliberately among `ZRS` Blob Storage, `Azure SQL` / `PostgreSQL` (including Hyperscale), `Managed Redis`, and `Cosmos DB`; avoid hot-partition throttling and `Session` consistency traps in `Cosmos DB`; match streaming logs, transactional workflows, and reactive notifications to `Event Hubs`, `Service Bus`, and `Event Grid`; roll changes out safely across cellular `Deployment Stamps` and progressive rings; and explain how you triage incidents using OpenTelemetry, `Azure Monitor`, and `KQL`.

## Prerequisites

If these topics are new to you, start with the Cloud Foundations books on [Azure](../cloud-foundations/azure/README.md), [networking](../cloud-foundations/networking/README.md), or [identity](../cloud-foundations/identity/README.md).

You should have senior-level backend or distributed-systems experience.
Where a chapter builds on general distributed-systems theory (such as quorum replication, fencing tokens, envelope encryption, or cellular control/data plane separation), it links directly to the corresponding module in [`../principal-software-engineer/`](../principal-software-engineer/).

No Azure subscription, local SDK, or toolchain setup is required; see [`SETUP.md`](./SETUP.md).

## Module index

Time estimates assume active reading, studying the architecture diagrams and tradeoff tables, and working through both Part A (active recall) and Part B (design and troubleshooting scenarios) in [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md).
If you read the chapters as a refresher without writing out the exercises, expect roughly half the time (~5.5 to 6 hours total).

### Part I: Cloud Foundations, Compute, Networking, and Identity

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| 01 | [Azure hierarchy, regions, and ARM fundamentals](./01-azure-hierarchy-regions-and-arm-fundamentals.md) | Geographies, Availability Zones (`RPO = 0`), unpaired regions, Subscription scale boundaries, and Control Plane vs Data Plane | 1.0 h |
| 02 | [Compute hosting and execution models](./02-compute-hosting-and-execution-models.md) | Tradeoffs across `AKS`, `Container Apps`, `App Service`, `Functions`, and `VMSS`: scaling triggers, cold starts, networking, and ops cost | 1.25 h |
| 03 | [Networking, ingress, and private connectivity](./03-networking-ingress-and-private-connectivity.md) | `Front Door` vs `App Gateway` vs `APIM` vs `Load Balancer`; `Private Link` and split-horizon DNS; outbound `SNAT` and `NAT Gateway` | 1.25 h |
| 04 | [Entra ID, Managed Identities, and Key Vault](./04-entra-id-managed-identities-and-key-vault.md) | App objects vs Service Principals, RBAC `actions` vs `dataActions`, `IMDS` vs Workload Identity, token caching, and `Key Vault` envelope encryption | 1.25 h |

**Part I subtotal: 4.75 hours.**

### Part II: Stateful Data Stores and Asynchronous Messaging

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| 05 | [Blob Storage, relational databases, and caching](./05-storage-relational-databases-and-caching.md) | `LRS/ZRS/GZRS` durability vs `RPO`, staged blocks & `ETag`/leases, User Delegation SAS, `Azure SQL`/`PostgreSQL` tiers, and `Managed Redis` | 1.25 h |
| 06 | [Cosmos DB partitioning, consistency, and Change Feed](./06-cosmos-db-partitioning-consistency-and-change-feed.md) | Logical vs physical partitions (`RU` dilution across splits), Hierarchical Partition Keys, 5 consistency levels, and `TransactionalBatch` + Change Feed | 1.5 h |
| 07 | [Messaging: Event Hubs, Service Bus, and Event Grid](./07-messaging-event-hubs-service-bus-and-event-grid.md) | Partitioned logs (`Event Hubs`) vs transactional `Peek-Lock` queues and `SessionId` FIFO (`Service Bus`) vs reactive events (`Event Grid`) | 1.25 h |

**Part II subtotal: 4.0 hours.**

### Part III: Production Operations, Safe Rollouts, and End-to-End Design

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| 08 | [Deployment stamps, safe rollouts, and observability](./08-deployment-stamps-safe-rollouts-and-observability.md) | Subscription-isolated `Deployment Stamps`, progressive `SDP` rings and health gates, cloud-agnostic config, SDK client hygiene, and `KQL` triage | 1.25 h |
| 09 | [Capstone: end-to-end Azure system design](./09-capstone-end-to-end-azure-system-design.md) | End-to-end architecture walkthrough of a multi-region enterprise SaaS platform on Azure, with explicit tradeoff defenses | 1.25 h |

**Part III subtotal: 2.5 hours.**

### Reference

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| 10 | [Reference: service matrices, limits, failure modes, and links](./10-reference.md) | Side-by-side service selection tables, key scaling boundaries, common Azure failure modes, and documentation links | N/A |

**Total: 11.25 hours (roughly 10 to 12 hours with exercises, or ~6 hours reading only).**

## The exercise companion

Every chapter (`01` through `09`) has a matching section in [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md) and full worked answers in [`exercises/ANSWER-BOOK.md`](./exercises/ANSWER-BOOK.md):
- **Part A (Active Recall)**: Five concise questions to test whether you can explain the core Azure tradeoffs and failure boundaries from memory.
- **Part B (Design & Troubleshooting Scenarios)**: Two realistic scenarios asking you to choose an Azure architecture under constraints or diagnose a production bottleneck.

Read [`exercises/00-HOW-TO-USE.md`](./exercises/00-HOW-TO-USE.md) for the recommended practice workflow.

## Suggested pacing

1. **One-Week Evening Refresher (~1.5 to 2 hours/evening)**: Cover two modules per evening on Days 1 to 4 (`01-02`, `03-04`, `05-06`, `07-08`) and finish `Module 09` plus a skim of `Module 10` on Day 5, answering the scenario prompts out loud or in brief notes.
2. **Weekend Pre-Loop Pass (~6 hours, reading + verbal self-check)**: Read [`00-START-HERE.md`](./00-START-HERE.md) and Modules `01` through `09` in sequence, pausing on the `Before you move on` check at the end of each chapter, and keep [`10-reference.md`](./10-reference.md) handy for quick review the morning of the loop.
3. **Targeted Gap Fill (30–45 minutes per topic)**: Jump straight to whichever Azure domain feels rustiest (`Module 02` for compute choices, `Module 03` for `Private Link` and ingress, `Module 06` for `Cosmos DB`, `Module 07` for messaging, or `Module 08` for stamps and `SDP`).

## Sources

All technical descriptions and architectural patterns in this guide are grounded in official public Microsoft Learn documentation, the Azure Well-Architected Framework, and the Azure Architecture Center.

## License

Content in this directory is provided under the repository's [LICENSE](../LICENSE).
