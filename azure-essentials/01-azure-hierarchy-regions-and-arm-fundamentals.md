# 01: Azure Hierarchy, Regions, and ARM Fundamentals

When a system-design interview moves from abstract boxes to deploying on Azure, the first structural questions are always about failure boundaries and governance boundaries.
How do you survive a datacenter fire with zero data loss?
What changes when you expand across regions or hit subscription-level rate limits?
And where does Azure's management plane end and your runtime traffic path begin?

This module establishes the three foundational mental models behind every sound Azure design: physical failure domains (Regions, Availability Zones, and unpaired modern regions), logical governance scopes (Subscriptions versus Resource Groups), and strict separation between **Azure Resource Manager (`ARM`)** and your service's Data Plane.

> **Related fundamentals:** See [`../principal-software-engineer/Module 20`](../principal-software-engineer/20-control-plane-vs-data-plane-and-cell-architectures.md) for vendor-neutral Control Plane vs Data Plane separation and static stability.

---

## 1. Physical topology: Geographies, Regions, Availability Zones, and unpaired regions

Azure groups physical infrastructure into three nested geographic and fault boundaries[^waf-az][^az-overview]:
- **Geography** (such as United States, Europe, or Japan): A legal, regulatory, and data-residency boundary containing multiple regions.
- **Region** (such as `eastus2`, `westeurope`, or `italynorth`): A metropolitan cluster of datacenters connected over a dedicated high-capacity regional fiber network.
- **Availability Zones (`AZs`)**: Physically separate groups of one or more datacenters within a region, typically spaced several kilometers apart (and within roughly 100 kilometers), each with independent utility power, backup generators, cooling, and network paths.

That metropolitan spacing gives Availability Zones a critical physical property: Microsoft engineers the inter-zone optical network inside a region for a target round-trip link latency of **under roughly `2 ms`**[^az-overview].
Because zones are far enough apart to isolate power-grid failures, cooling losses, and localized floods yet close enough for single-digit-millisecond network round trips, **multi-AZ deployment enables synchronous quorum replication with a Recovery Point Objective of zero (`RPO = 0`, meaning zero committed data lost when a zone fails)**[^waf-az][^az-overview].
By contrast, replicating across two distant regions separated by hundreds or thousands of kilometers adds `20 to 150 ms` of wide-area round-trip latency, so cross-region disaster recovery almost always uses **asynchronous replication (`RPO > 0`)** unless a workload can afford tens of milliseconds of latency on every write.

When placing resources inside an AZ-enabled region, Azure offers three redundancy postures with different operational ownership[^waf-az]:

| Redundancy Mode | How Compute and State Are Placed | Who Handles Zone Failover | Typical Use Case |
| --- | --- | --- | --- |
| **Locally Redundant** | Single datacenter or platform-chosen zone. | Unprotected if that datacenter loses power or cooling. | Dev/test environments, ephemeral scratch workloads. |
| **Zonal (Pinned, e.g., Zone `1`)** | Explicitly pinned to one physical zone. | **Your team** deploys across Zones `1, 2, 3`, replicates state, and drains bad zones. | Self-managed stateful clusters, ultra-low-latency colocated pairs. |
| **Zone-Redundant (`ZRS` / multi-zone)** | Spread across 3+ zones automatically by the service. | **Azure platform** replicates synchronously and routes around failed zones. | Production default (`AKS`, `ZRS` Storage, `Service Bus`, `Cosmos DB`, `SQL`). |

### Don't Assume Paired Regions Exist

Historically, Azure grouped regions into fixed **Paired Regions** (such as `East US` with `West US`, or `North Europe` with `West Europe`) for serialized platform updates and geo-redundant storage (`GRS`).
**Newer Azure regions launch with three Availability Zones and no paired region** (examples include `italynorth`, `polandcentral`, `spaincentral`, `israelcentral`, and `mexicocentral`)[^waf-az].

In an interview, avoid saying you rely on Azure's built-in region pair for disaster recovery unless you verify the target regions are paired.
The modern Azure pattern is to use **three Availability Zones (`ZRS` / zone-redundant tiers)** as your baseline high-availability boundary inside every region, and to design multi-region disaster recovery explicitly across two chosen regions within the required geography (active-active or active-passive) rather than depending on implicit platform pairs.

---

## 2. Logical governance scopes: why Subscriptions are scale units

Above physical datacenters sits a five-level logical hierarchy that controls identity, policy inheritance, billing, and platform quotas[^arm-throttling]:

```text
[ Microsoft Entra Tenant (Global Identity & Directory Root) ]
       |
       +---> [ Management Groups (Up to 6 levels: Org-wide Policy & RBAC) ]
                    |
                    +---> [ Subscription (Billing, Quota, Throttling & Network Scale Unit) ]
                                 |
                                 +---> [ Resource Group (Lifecycle & Deployment Container) ]
                                              |
                                              +---> [ Resources (Compute, Storage, Databases, VNets) ]
```

Two practical distinctions come up repeatedly in architecture reviews:

1. **Subscriptions Are Quota and Blast-Radius Boundaries, Not Just Billing Accounts**:
   Teams new to Azure often put an entire company's production footprint inside one giant `"Prod"` subscription and separate workloads only by **Resource Groups** or tags.
   At scale, that fails because Azure enforces major platform quotas and control-plane throttling ceilings **at the Subscription scope** (for example, ARM read/write token buckets, Key Vault regional transaction caps, VNet/core limits, and role-assignment limits)[^arm-throttling].
   Large Azure platforms follow Microsoft's **Azure Landing Zones** and **Deployment Stamps** guidance: isolate each major production environment or regional scale unit (**Stamp**) into its own dedicated Azure Subscription so quotas scale linearly and an accidental script or RBAC mistake stays contained to one stamp.
2. **Resource Groups Have Their Own Metadata Region**:
   A Resource Group in `eastus` can legally hold resources deployed in `westeurope` and `japaneast`.
   Why does the Resource Group itself still require a `location` property?
   Because ARM stores the Resource Group's control-plane metadata and deployment tracking record in that region[^arm-rel].
   If `eastus` suffers a severe control-plane outage while your `westeurope` cluster sits inside an `eastus` Resource Group, your `westeurope` cluster continues serving customer traffic normally, **but ARM deployments or control-plane updates against that Resource Group can stall until `eastus` recovers**[^arm-rel].
   Always co-locate each regional stamp's Resource Group in the exact same region as the resources it manages.

---

## 3. Azure Resource Manager (`ARM`) vs your Data Plane

Every management action in Azure (whether triggered from Bicep, Terraform, the Azure CLI, the Portal, or an SDK) passes through **Azure Resource Manager (`ARM`)**[^arm-rel]:

```text
[ Bicep / Terraform / CLI / SDK ]
          |
          |  Control Plane Only (Low QPS: Create / Update / Delete Infrastructure)
          v
+-------------------------------------------------------------------------------+
| AZURE RESOURCE MANAGER (Regional ARM Gateway)                                 |
|  1. Validates Entra ID token                                                  |
|  2. Enforces regional per-principal & subscription token-bucket rate limits   |
|  3. Evaluates hierarchical Azure RBAC, Resource Locks, and Azure Policy       |
|  4. Audits the mutation and routes to the target Resource Provider (Compute,  |
|     Storage, Network, Cosmos DB, etc.)                                        |
+-------------------------------------------------------------------------------+

=================================================================================
  STRICT SEPARATION BOUNDARY (Static Stability: Data Plane Never Calls ARM)
=================================================================================

[ End Users / Devices / Services ] ---> [ Regional Data Plane Endpoints ]
                                        (High QPS, Low Latency: App Gateways,
                                         Databases, Queues, Storage)
```

In system design and architecture reviews, three ARM principles matter most:

1. **Keep ARM Completely Off Runtime Request Paths**:
   ARM is a strongly consistent governance control plane optimized for safety, policy enforcement, and auditability rather than high-throughput, low-latency traffic.
   A production web request, background job, or authentication check should never query ARM to look up a connection endpoint, check whether a tenant exists, or toggle runtime behavior.
   Provision resources asynchronously in the control plane, push resulting configuration into data-plane storage or local caches, and keep the data plane **statically stable** so running traffic survives a total ARM outage[^arm-rel].
2. **Respect Subscription Throttling and Use Azure Resource Graph for Inventory**:
   ARM enforces regional token-bucket rate limits per subscription and per calling identity (on the order of tens of sustained writes per second and a few hundred burst requests, with a subscription-wide cap across all principals)[^arm-throttling].
   A classic operational mistake is deploying 50 monitoring pods or Kubernetes operators that each poll `GET` across hundreds of ARM resource URLs every few seconds, exhausting the subscription's read bucket and causing `HTTP 429` deployment failures across unrelated teams.
   When a fleet controller or compliance scanner needs to query infrastructure state across subscriptions, query **Azure Resource Graph (`ARG`)** or subscribe to **Event Grid** resource-change events instead of looping over ARM `GET` endpoints[^arm-throttling].
3. **Declarative Goal State and Asynchronous Long-Running Operations (`LROs`)**:
   Infrastructure provisioning in Azure is declarative (`PUT` expresses desired goal state and must be safe to replay idempotently in CI/CD; `If-Match` `ETag` preconditions prevent concurrent overwrites).
   Because creating databases, clusters, or network links takes seconds to minutes, mutating control-plane calls return `HTTP 201` or `202 Accepted` with a status-polling URL and `Retry-After` interval rather than holding an HTTP connection open until provisioning finishes.

---

## 4. How this shapes `Meridian`

Applying these rules to our running example (**`Meridian`**) locks in its top-level cloud footprint right away:
- Each regional Meridian deployment runs across **all three Availability Zones** (`AKS`, `ZRS` Storage, Zone-Redundant `Cosmos DB` and `Service Bus`) so any single datacenter power or cooling failure is absorbed with `RPO = 0` and zero manual intervention, even in newer unpaired regions like `italynorth`.
- Rather than cramming all global environments into one Azure subscription, Meridian provisions **one dedicated Azure Subscription per regional Deployment Stamp** (with co-located regional Resource Groups), isolating platform quotas and blast radius cleanly.
- Customer onboarding and infrastructure updates run asynchronously in the Control Plane, while Meridian's high-throughput ingestion and rule-evaluation Data Plane serves traffic purely from regional data stores with zero runtime calls to `management.azure.com`.

---

## Before you move on

- **Availability Zones** provide synchronous intra-region high availability (`RPO = 0` at `< 2 ms` RTT), whereas cross-region failover is typically asynchronous (`RPO > 0`); newer multi-AZ Azure regions do **not** have paired regions.
- **Subscriptions** are the hard boundary for quotas, control-plane rate limits, and blast radius (`Subscription-per-Stamp`), while **Resource Groups** are lifecycle containers whose metadata region should match the stamp's region.
- **ARM** governs infrastructure mutations (`RBAC`, `Policy`, `Locks`); keep it strictly off runtime Data Plane paths, and use **Azure Resource Graph** or **Event Grid** instead of polling ARM `GET` loops.

Quick self-check before moving on: suppose a company runs 30 microservices inside one shared production Azure subscription, and a new internal inventory daemon begins polling ARM `GET` on 500 VM and network resources every 5 seconds.
What symptom hits CI/CD pipelines across the subscription, why didn't putting the daemon in its own Resource Group isolate the problem, and what Azure service replaces that polling loop?
If that chain is clear, continue to [Module 02: Compute Hosting and Execution Models](./02-compute-hosting-and-execution-models.md).

---

### Sources

[^waf-az]: **Microsoft Azure Well-Architected Framework, *Recommendations for Using Availability Zones and Regions***: Physical fault domains, Zonal vs Zone-Redundant deployments, and multi-AZ regions without paired twins ([https://learn.microsoft.com/azure/well-architected/design-guides/regions-availability-zones](https://learn.microsoft.com/azure/well-architected/design-guides/regions-availability-zones)).
[^az-overview]: **Microsoft Learn, *What Are Azure Availability Zones? (Inter-Zone Networking)***: Physical separation of zones within a metropolitan region and the `< ~2 ms` inter-zone round-trip network link latency target enabling synchronous replication ([https://learn.microsoft.com/azure/reliability/availability-zones-overview#inter-zone-networking](https://learn.microsoft.com/azure/reliability/availability-zones-overview#inter-zone-networking)).
[^arm-throttling]: **Microsoft Learn, *Understand How Azure Resource Manager Throttles Requests***: Subscription and tenant regional token-bucket limits and Azure Resource Graph alternatives for inventory reads ([https://learn.microsoft.com/azure/azure-resource-manager/management/request-limits-and-throttling](https://learn.microsoft.com/azure/azure-resource-manager/management/request-limits-and-throttling)).
[^arm-rel]: **Microsoft Learn, *Reliability in Azure Resource Manager***: Control-plane architecture, Resource Group regional metadata behavior, and static stability during control-plane disruptions ([https://learn.microsoft.com/azure/reliability/reliability-resource-manager](https://learn.microsoft.com/azure/reliability/reliability-resource-manager)).
