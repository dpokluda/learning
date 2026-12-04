# 00: Start Here

When engineers join or interview at Principal scope on Azure teams, they quickly discover a sharp divide between *using* Azure as a small application consumer and *building* multi-tenant cloud services as part of the Azure ecosystem.
A consumer tutorial shows you how to create one Cosmos DB container in the portal and read a JSON document with `DefaultAzureCredential`.
At Principal scale, that tutorial leaves out every mechanism that determines whether your service survives production load.
It does not explain why creating resources synchronously on an HTTP thread violates the Azure Resource Manager (`ARM`) contract, why a forgotten `az login` session or a transient `IMDS` blip behaves differently under `DefaultAzureCredential` than under `ManagedIdentityCredential`, why `RSA-4096` HSM operations consume eight times the Key Vault throttling quota of `RSA-2048` operations, why linking a Private DNS Zone silently blackholes public endpoints in the same DNS suffix, or why provisioning `50,000 RU/s` on a Cosmos DB container still throttles a single hot tenant at `10,000 RU/s` (or `5,000 RU/s` after physical splits).

The organizing idea of this crash course is straightforward: **every Azure service is a distributed system whose public API exposes concrete control-plane, data-plane, partitioning, and throttling invariants**.
Once you understand how ARM, Entra ID, Private Link, Azure Storage, Cosmos DB, Azure Messaging, and Safe Deployment Stamps actually work underneath their SDK wrappers, Azure stops feeling like a sprawl of unrelated product names and starts reading like a coherent systems architecture.

## Who this book assumes you are

You are an experienced senior, Staff, or Principal software engineer comfortable with distributed systems fundamentals (quorums, leases, idempotency, caching, partitioning, and tail latency, as covered in [`../principal-software-engineer/`](../principal-software-engineer/)) and fluent in C#.
You want a dense, mechanically accurate mental model of Azure from a service-builder's perspective rather than marketing overviews.

## How the book is arranged

Read the three parts in order if you want the complete architectural progression: Part I builds the **Control Plane, Resource Provider, Identity, and Cryptographic** foundation; Part II builds the **Networking, Storage, Cosmos DB, and Messaging Data Plane**; and Part III covers **Safe Deployment Stamps, Sovereign Clouds, `Azure.Core` / `KQL` Operations, and the End-to-End Capstone**.

The time estimates below assume active reading, studying the inline HTTP payloads and C# implementations, and completing the matching questionnaire and coding drill in [`exercises/`](./exercises/00-HOW-TO-USE.md).
Halve the numbers if you read the prose without doing the exercises.

### Part I: Control Plane, Resource Providers, and Zero-Secret Identity

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| [01](./01-azure-fabric-hierarchy-and-arm-architecture.md) | Azure fabric hierarchy and ARM architecture | Regions, Availability Zones, paired vs unpaired regions, ARM IDs, sync pipeline, and regional token-bucket throttling | 2.5 h |
| [02](./02-building-resource-providers-and-async-lro-contracts.md) | Building Resource Providers and async LRO contracts | Idempotent `PUT` vs `PATCH`, `ETag` concurrency, `provisioningState`, and `Azure-AsyncOperation` vs `Location` polling | 2.25 h |
| [03](./03-entra-id-managed-identities-and-zero-secret-auth.md) | Entra ID, Managed Identities, and zero-secret auth | App objects vs service principals, `IMDS` & OIDC federation, `Azure.Identity` caching/retries, `OBO`, and `MRG` delegation | 2.5 h |
| [04](./04-key-vault-managed-hsm-and-cryptography-at-scale.md) | Key Vault, Managed HSM, and cryptography at scale | Vault vs Managed HSM weighted 10s throttling limits, local `AES-GCM` envelope encryption, `CMK`, and dual-slot rotation | 1.75 h |

**Part I subtotal: 9.0 hours.**

### Part II: Cloud Networking and Stateful Data Planes

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| [05](./05-vnets-private-link-snat-and-front-door-networking.md) | VNets, Private Link, SNAT, and Front Door networking | Private Endpoint + Private Link Service, `privatelink.*` DNS zones & `NXDOMAIN` fallback, `SNAT` exhaustion & NAT Gateway, Front Door | 2.5 h |
| [06](./06-azure-storage-architecture-and-consistency-physics.md) | Azure Storage architecture and consistency physics | `LRS/ZRS/GRS/GZRS` durability vs `RPO`, `Put Block` + `Put Block List`, `ETag` optimistic concurrency, Blob Leases, User Delegation SAS | 2.0 h |
| [07](./07-cosmos-db-partitioning-ru-economics-and-change-feed.md) | Cosmos DB partitioning, RU economics, and Change Feed | `20 GB` logical vs `50 GB / 10K RU` physical partitions, Hierarchical Partition Keys, 5 consistency levels, Session tokens, Change Feed | 2.75 h |
| [08](./08-messaging-fabric-event-hubs-service-bus-and-event-grid.md) | Messaging fabric: Event Hubs, Service Bus, and Event Grid | Partitioned streaming (`Event Hubs`) vs transactional `Peek-Lock` & FIFO sessions (`Service Bus`) vs reactive events (`Event Grid`) | 2.5 h |

**Part II subtotal: 9.75 hours.**

### Part III: Production Operations, Safe Deployment, and Capstone

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| [09](./09-safe-deployment-practices-stamps-and-sovereign-clouds.md) | Safe Deployment Practices, stamps, and sovereign clouds | Cellular deployment stamps, ring progression & bake gates, AZ/region blast radius, and sovereign-cloud endpoint configuration | 2.25 h |
| [10](./10-azure-sdk-for-net-resiliency-and-kql-observability.md) | Azure SDK for .NET resiliency and KQL observability | `Azure.Core` singleton client pipelines, retries, `W3C TraceContext`, and shard-pruned Kusto Query Language (`KQL`) triage | 2.25 h |
| [11](./11-capstone-designing-meridian-on-azure.md) | Capstone: designing `Microsoft.Meridian` end to end | Complete Principal design of an Azure-native multi-tenant RP and cellular data plane, with trade-off defense matrix | 2.25 h |

**Part III subtotal: 6.75 hours.**

### Reference

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| [12](./12-reference.md) | Reference: Azure limits, contracts, KQL, and bibliography | Consolidated service quotas, HTTP header cheat sheets, `Azure.Core` & KQL idioms, debugging playbook, and bibliography | N/A |

**Total: 25.5 hours (roughly 25 to 27 hours of active study).**

## If you only have thirty minutes

If you have half an hour before an Azure architecture review or Principal interview and need the sharpest mental anchors immediately:
1. Read the `## Before you move on` recaps at the end of [Module 02 (RP & Async LRO Contracts)](./02-building-resource-providers-and-async-lro-contracts.md), [Module 03 (Entra & Managed Identity)](./03-entra-id-managed-identities-and-zero-secret-auth.md), [Module 05 (Private Link & SNAT)](./05-vnets-private-link-snat-and-front-door-networking.md), and [Module 07 (Cosmos DB Partitioning & Consistency)](./07-cosmos-db-partitioning-ru-economics-and-change-feed.md) (12 minutes).
2. Read the end-to-end architecture diagram and Principal review defense table in [Module 11](./11-capstone-designing-meridian-on-azure.md) (10 minutes).
3. Skim the **Azure Quotas, Limits, and Failure Playbook** tables in [Module 12](./12-reference.md) (8 minutes).

## The running example: `Microsoft.Meridian`

Throughout all eleven teaching modules, we ground every contract and trade-off in a single realistic Azure platform service called **`Microsoft.Meridian`**: a multi-region, multi-tenant **Cloud Workload Compliance and Telemetry Platform** exposed as a native Azure Resource Provider.

Customers onboard by creating `/subscriptions/{subId}/resourceGroups/{rg}/providers/Microsoft.Meridian/workspaces/{workspaceName}` via ARM, Bicep, or Terraform, optionally attaching a customer-owned **Private Endpoint**, a **Customer-Managed Key (`CMK`)** in Azure Key Vault, or a dedicated **Managed Resource Group** in their subscription.
On the Data Plane, tens of thousands of customer VMs and Kubernetes clusters stream security and health events at `800,000 events/sec` into regional **Deployment Stamps**, where Meridian evaluates tenant rules, stores indexed workspace state in **Cosmos DB** and compressed archives in **Zone-Redundant Blob Storage (`ZRS`)**, dispatches remediation workflows over **Service Bus Sessions**, and runs identically in **Azure Public** and **Azure US Government**.

## Source tiers and what to trust

Azure evolves continuously, and blog posts from five years ago routinely cite retired limits (such as legacy per-instance ARM hourly quotas instead of regional token buckets, or `20 GB` hard tenant limits without Hierarchical Partition Keys).
Every technical claim in this book is grounded in three public tiers:
- **Tier 1 (Normative Platform Specifications and Wire Contracts)**: Official ARM REST / async-operation contracts, IETF OAuth 2.0 / OIDC / `W3C TraceContext` RFCs, and Cosmos DB TLA+ consistency specifications.
- **Tier 2 (Official Microsoft Engineering Guides and SDK Documentation)**: Microsoft Learn service-limit specifications, Azure Well-Architected Framework design guides, Azure Architecture Center patterns (`Deployment Stamps`, `Geodes`, `Private Link`), Azure SDK for `.NET` design guidelines (`Azure.Core` and `Azure.Identity`), and Kusto Query Language (`KQL`) performance documentation.
- **Tier 3 (Verified Local Mechanistic Models)**: Deterministic C# implementations in `exercises/AzurePrincipalDrills/` that make protocol state transitions, token caching, partition RU dilution, and SNAT port reuse concrete and testable.

## How to read actively

Whenever a module shows an HTTP wire exchange (such as `202 Accepted` with `Azure-AsyncOperation` and `Retry-After`) or a partitioning calculation (such as dividing `30,000 RU/s` across `6` physical partitions), pause and trace what happens when a network retry, a node reboot, or a single noisy tenant hits that boundary.
After finishing each chapter, close the text, answer the six Part A recall prompts in [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md) in writing, and implement the Part B drill in [`exercises/AzurePrincipalDrills/`](./exercises/AzurePrincipalDrills/).

Begin with [Module 01: Azure Fabric Hierarchy and ARM Architecture](./01-azure-fabric-hierarchy-and-arm-architecture.md).
