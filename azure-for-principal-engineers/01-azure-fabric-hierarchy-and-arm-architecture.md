# 01: Azure Fabric Hierarchy and ARM Architecture

Every resource an Azure customer creates, whether a virtual machine, a Cosmos DB account, or a `Microsoft.Meridian` workspace, enters Azure through a single global control-plane front door: **Azure Resource Manager (`ARM`)**.
To an external caller, ARM looks like a uniform REST endpoint (`https://management.azure.com`) sitting in front of dozens of services.
To a Principal engineer designing a cloud service on Azure, ARM is a globally replicated governance, routing, policy, and throttling fabric whose physical topology and logical scope hierarchy dictate how your service scales, how it survives datacenter fires, and why naive control-plane polling knocks an entire subscription offline.
This opening module maps Azure's physical geography and Availability Zone layout onto its logical governance tree, traces a request step by step through the ARM front door to a Resource Provider, and establishes the boundary between ARM Control Plane APIs and regional Data Plane stamps.

> **Prerequisite:** Production backend or distributed-systems engineering experience (see [`../principal-software-engineer/Module 20`](../principal-software-engineer/20-control-plane-vs-data-plane-and-cell-architectures.md) for general Control Plane vs Data Plane theory).

---

## 1. Physical topology: geographies, regions, Availability Zones, and the unpaired-region shift

Before writing a line of deployment automation, you must distinguish how Azure groups physical hardware across failure domains[^waf-az].
At the broadest level sits a **Geography** (such as United States, Europe, or Japan), which defines a legal and data-residency boundary.
Inside each geography sit multiple **Regions** (such as `eastus2`, `westeurope`, or `italynorth`), where each region is a metropolitan latency perimeter of datacenters interconnected by a low-latency fiber backbone (`typically < 2 ms` round-trip latency).

Inside modern Azure regions, physical datacenters are partitioned into three or more **Availability Zones (`AZs`)**[^waf-az].
Each Availability Zone consists of one or more discrete datacenters equipped with independent utility power substations, backup generators, cooling loops, and fiber-optic network paths.
Because the zones sit close enough inside a metropolitan area for sub-two-millisecond optical round trips yet far enough apart to isolate floodplains, power-grid sectors, and fiber-backhoe cuts, **Availability Zones enable synchronous quorum replication (`RPO = 0`) without sacrificing single-digit millisecond write latency**[^waf-az].

When you deploy resources into an AZ-capable region, Azure exposes two distinct failure-isolation contracts that place very different responsibilities on your engineering team[^waf-az]:

| Deployment Mode | How Azure Places Compute and State | Who Owns Failover During a Zone Outage | Typical Service Examples |
| --- | --- | --- | --- |
| **Locally Redundant (Non-Zonal)** | Placed inside a single datacenter or unpinned zone chosen by the platform. | Unprotected against a full datacenter cooling or power loss until regional recovery. | Single unpinned VM, `Standard_LRS` Storage. |
| **Zonal (Pinned, e.g. `zones: ["1"]`)** | Explicitly pinned to one physical Availability Zone (`1`, `2`, or `3`). | **Your service team** deploys instances in Zones `1, 2, 3`, replicates state, and drains unhealthy zones. | Zonal VM Scale Set pools, self-managed stateful clusters. |
| **Zone-Redundant (`zones: ["1","2","3"]` or `ZRS`)** | Spread automatically across $\ge 3$ zones by the Azure service fabric. | **Microsoft's service platform** replicates data synchronously and redirects traffic automatically if one zone dies. | `Standard_ZRS` Storage, Zone-Redundant AKS/Service Bus/Cosmos DB. |

For Azure's first decade, architects relied heavily on **Paired Regions** (such as `East US` paired with `West US`, or `North Europe` paired with `West Europe`), assuming every region had a designated twin hundreds of miles away for platform-serialized updates and `GRS` storage failover.
**A critical shift for modern Azure Principal architectures is that newer Azure regions launch with three Availability Zones and NO paired region** (for example, `Italy North`, `Israel Central`, `Poland Central`, `Mexico Central`, and `Spain Central`)[^waf-az].
If your service architecture hardcodes an assumption that every primary stamp has an Azure-paired secondary region (or requires `GRS` storage SKUs that depend on native region pairs), your service will physically fail to deploy into Azure's newest regions!
Modern Azure services treat **three-AZ Zone Redundancy (`ZRS`)** as the baseline intra-region high-availability unit, and implement multi-region disaster recovery explicitly across *any* two customer-selected regions inside the allowed geography rather than relying on implicit platform pairs.

---

## 2. Logical governance hierarchy and canonical ARM Resource IDs

Above the physical hardware sits a strict five-level tree that governs Role-Based Access Control (`RBAC`), Azure Policy enforcement, quota inheritance, and billing[^arm-throttling]:

```
[ Microsoft Entra Tenant (Identity Root: Directory & Global Users/Principals) ]
       |
       +---> [ Management Group Tree (Up to 6 levels: Org-wide Policy & RBAC) ]
                    |
                    +---> [ Subscription (Billing, Quota & Throttling Boundary) ]
                                 |
                                 +---> [ Resource Group (Lifecycle, Metadata & Deployment Container) ]
                                              |
                                              +---> [ Resource: Microsoft.Meridian/workspaces/prod-eu ]
                                                           |
                                                           +---> [ Child / Extension Resource ]
```

Two properties of **Resource Groups (`RGs`)** catch newcomers off guard in design reviews.
First, **a Resource Group has its own `location` (`region`)**, even though it can hold child resources deployed across ten different regions (`eastus`, `westeurope`, `japaneast`)!
Why does a Resource Group have a region if its resources can live anywhere?
Because ARM stores the **Resource Group's metadata, deployment history, and resource graph index** inside that regional ARM store.
If `eastus` suffers a total regional control-plane blackout and your `westeurope` production VMs sit inside a Resource Group whose metadata location is `eastus`, your running `westeurope` VMs keep serving customer traffic uninterrupted (Static Stability!), **but ARM control-plane mutations against that Resource Group can block until the `eastus` metadata store recovers**.
For that reason, regional production stamps should always place each stamp's resources inside a Resource Group co-located in that **exact same Azure region**.

Second, every ARM resource in Azure is uniquely addressed by a case-insensitive (though case-preserving in storage) hierarchical **ARM Resource ID**:

```text
/subscriptions/00000000-0000-0000-0000-000000000001/resourceGroups/rg-meridian-eu01/providers/Microsoft.Meridian/workspaces/ws-finance/policies/pol-tls
\_________________________________________________/ \_____________________________/ \_____________________________/ \_________________/ \______________/
                 Subscription Scope                      Resource Group Scope          Provider Namespace & Type        Parent Name        Child Type/Name
```

Notice how **Extension Resources** (such as `Microsoft.Authorization/roleAssignments`, `Microsoft.Authorization/locks`, or `Microsoft.Insights/diagnosticSettings`) append a second `/providers/{ExtensionNamespace}/{type}/{name}` segment onto the end of *another* resource's ID.
Whenever you write C# resource-ID parsers in a service (or use `Azure.Core.ResourceIdentifier`), never split blindly on `'/'` assuming fixed array indices (`parts[8]`); a proxy resource, nested child resource, management-group-scoped resource, or extension resource changes segment offsets immediately!

---

## 3. How Azure Resource Manager (`ARM`) processes a request

Why do Azure service teams register their control planes behind ARM (`Microsoft.Meridian`) instead of exposing a standalone `https://admin.meridian.io` portal API directly to customers?
Because ARM acts as a **federated reverse proxy and governance engine** that handles global authentication, authorization, policy compliance, audit logging, tag/lock enforcement, subscription lifecycle, and unified Bicep/Terraform/SDK orchestration before a single packet reaches your Resource Provider (`RP`)[^arm-async][^arm-throttling]:

```
[ Client / Bicep / SDK ]
          |  PUT https://management.azure.com/subscriptions/{sub}/resourceGroups/{rg}
          |      /providers/Microsoft.Meridian/workspaces/ws-01?api-version=2026-10-01
          v
+---------------------------------------------------------------------------------------+
| AZURE RESOURCE MANAGER (Regional ARM Front Door)                                      |
|  1. Entra JWT Validation (Signature, Issuer, Audience = management.azure.com)         |
|  2. Regional Token-Bucket Throttling Check (Per Sub + Principal + OpType)             |
|  3. RBAC Check (`Microsoft.Meridian/workspaces/write` across MG -> Sub -> RG -> Res)  |
|  4. Resource Locks (`CanNotDelete` / `ReadOnly`) & Azure Policy Evaluation (`deny`,   |
|     `modify`, `append`, `audit`)                                                      |
|  5. Injects `systemData` (`createdBy`, `createdAt`) & mTLS Client-Cert Headers        |
+-----------------------------------------|---------------------------------------------+
                                          | (mTLS Forward to Registered Regional RP Endpoint)
                                          v
+---------------------------------------------------------------------------------------+
| RESOURCE PROVIDER CONTROL PLANE (`Microsoft.Meridian` RP in `westeurope`)             |
|  * Validates mTLS thumbprint proving caller IS genuinely ARM (never public bypass!)   |
|  * Validates domain schema, persists resource envelope, kicks off async stamp saga    |
+---------------------------------------------------------------------------------------+
```

Read that five-step pipeline carefully and three Principal service-builder rules become unmistakable:

1. **Your RP Control Plane Must Reject Direct Public Calls Bypassing ARM**:
   If your RP's regional endpoint (`https://rp.westeurope.meridian.azure.com`) accepted requests directly from the internet without verifying ARM's mutual-TLS client certificate, an attacker could bypass Azure Policy `deny` rules, Resource Group `ReadOnly` locks, and ARM audit logs! Every genuine RP endpoint authenticates ARM at the transport layer via mTLS and trusts the validated subscription, tenant, and `x-ms-client-principal-*` headers injected by ARM.
2. **Every ARM Resource Envelope Separates ARM-Managed Metadata from RP `properties`**:
   Top-level envelope fields (`id`, `name`, `type`, `location`, `tags`, `identity`, `sku`, `zones`, `etag`, and read-only `systemData`) follow strict cross-Azure conventions so generic tooling (Azure Policy, Cost Management, Azure Resource Graph) can inspect any resource uniformly, while domain-specific configuration lives inside the nested `"properties": { ... }` object.
3. **Never Route High-QPS Runtime Traffic Through ARM (`Control Plane != Data Plane`)**:
   ARM is engineered forstrongly consistent governance (`PC / EC`), evaluating RBAC role chains and policy rules on every write.
   Routing `800,000 events/sec` of runtime telemetry or per-request policy evaluations through `management.azure.com` will destroy your latency SLA and exhaust the customer's subscription throttling bucket in milliseconds!
   Instead, `Microsoft.Meridian` uses ARM strictly for workspace/policy CRUD (`properties.endpointUri = "https://ws-01.westeurope.data.meridian.azure.com"`), and clients send all high-volume runtime traffic directly to that regional Data Plane stamp endpoint.

---

## 4. ARM regional token-bucket throttling (and why old `12,000/hour` mental models are obsolete)

One of the most common causes of mysterious `HTTP 429 Too Many Requests` failures in large enterprise subscriptions is control-plane polling.
Historically, Azure documentation quoted `12,000 reads/hour` and `1,200 writes/hour` enforced independently by *each* ARM gateway instance inside a region (meaning your effective limit fluctuated wildly depending on how many ARM instances a region happened to run).

Microsoft replaced per-instance hourly windows with **deterministic Regional Token-Bucket Throttling**[^arm-throttling].
Every subscription and tenant has token buckets enforced **per Azure region, per calling Service Principal (`oid`/`appid`), and per operation category**, plus a subscription-wide ceiling equal to **$15\times$** the single-principal limit across all principals combined[^arm-throttling]:

| Scope | Operation Category | Token Bucket Capacity (Burst) | Refill Rate (Sustained) | Subscription-Wide Ceiling ($15\times$) |
| --- | --- | --- | --- | --- |
| **Subscription (per Principal, per Region)** | `Reads (GET)` | `250` requests | `25` requests / sec | `3,750` burst / `375` per sec |
| **Subscription (per Principal, per Region)** | `Writes (PUT / PATCH / POST)` | `200` requests | `10` requests / sec | `3,000` burst / `150` per sec |
| **Subscription (per Principal, per Region)** | `Deletes (DELETE)` | `200` requests | `10` requests / sec | `3,000` burst / `150` per sec |
| **Tenant (per Principal, per Region)** | `Reads / Writes / Deletes` | `250` / `200` / `200` | `25/s` / `10/s` / `10/s` | Applied to tenant-level APIs |

*(Remember also that individual downstream Resource Providers enforce their own regional subscription ceilings behind ARM: for example, `Microsoft.Storage` caps storage-account management writes at `10/sec` and `800` reads per 5 minutes, and `Microsoft.Network` caps `PUT` operations at `1,000` per 5 minutes[^arm-throttling]!)*

Look at what those token-bucket numbers mean when you build a fleet controller or Kubernetes operator inside a customer subscription:
- If 40 worker pods share **one single Service Principal / Managed Identity** and poll ARM `GET` on 10 resources every second (`400 GET/s` in `eastus2`), they drain the `250`-token burst bucket in **625 milliseconds**, hit the `25 req/sec` refill ceiling, and receive `HTTP 429` with a `Retry-After` header (and `x-ms-ratelimit-remaining-subscription-reads: 0`)[^arm-throttling]!
- **The Principal Fix for Fleet Inventory Reads**: Never poll thousands of individual ARM `GET` URLs in a loop to discover resource state! Query **Azure Resource Graph (`ARG`)** (or subscribe to **Event Grid** `Microsoft.Resources.ResourceWriteSuccess` notifications, Module 08), which serves cross-subscription resource inventory from an indexed read store without burning RP management-plane read quotas[^arm-throttling].

Let us write a clean, allocation-light C# **ARM Resource Identifier Parser** (handling root resources, nested child resources, and extension resources accurately) paired with an **ARM Regional Token-Bucket Simulator** enforcing both per-principal and $15\times$ subscription-wide ceilings:

```csharp
public sealed record ParsedArmResourceId(
    string SubscriptionId,
    string ResourceGroupName,
    string ProviderNamespace,
    string ResourceTypePath,
    string ResourceName,
    ParsedArmResourceId? ExtensionResource = null);

public static class ArmResourceIdParser
{
    public static bool TryParse(string resourceId, out ParsedArmResourceId? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(resourceId))
        {
            return false;
        }

        string[] segments = resourceId.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 8 ||
            !segments[0].Equals("subscriptions", StringComparison.OrdinalIgnoreCase) ||
            !segments[2].Equals("resourceGroups", StringComparison.OrdinalIgnoreCase) ||
            !segments[4].Equals("providers", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string subId = segments[1];
        string rgName = segments[3];

        // Check whether a second "/providers/" segment attaches an extension resource
        int extIdx = -1;
        for (int i = 6; i < segments.Length; i++)
        {
            if (segments[i].Equals("providers", StringComparison.OrdinalIgnoreCase))
            {
                extIdx = i;
                break;
            }
        }

        int primaryEnd = extIdx == -1 ? segments.Length : extIdx;
        if (!TryBuildTypeAndName(segments.AsSpan(5, primaryEnd - 5), out string ns, out string typePath, out string name))
        {
            return false;
        }

        ParsedArmResourceId? ext = null;
        if (extIdx != -1)
        {
            if (!TryBuildTypeAndName(
                    segments.AsSpan(extIdx + 1, segments.Length - (extIdx + 1)),
                    out string extNs,
                    out string extType,
                    out string extName))
            {
                return false;
            }

            ext = new ParsedArmResourceId(subId, rgName, extNs, extType, extName);
        }

        parsed = new ParsedArmResourceId(subId, rgName, ns, typePath, name, ext);
        return true;
    }

    private static bool TryBuildTypeAndName(
        ReadOnlySpan<string> providerSlice,
        out string providerNamespace,
        out string resourceTypePath,
        out string leafName)
    {
        providerNamespace = string.Empty;
        resourceTypePath = string.Empty;
        leafName = string.Empty;

        // Slice after "providers" must be: {Namespace} / {type1} / {name1} [/ {type2} / {name2} ...]
        if (providerSlice.Length < 3 || (providerSlice.Length - 1) % 2 != 0)
        {
            return false;
        }

        providerNamespace = providerSlice[0];
        List<string> types = new List<string>((providerSlice.Length - 1) / 2);
        for (int i = 1; i < providerSlice.Length; i += 2)
        {
            types.Add(providerSlice[i]);
            leafName = providerSlice[i + 1];
        }

        resourceTypePath = string.Join('/', types);
        return true;
    }
}
```

---

## 5. Fabric hierarchy and ARM boundaries in `Microsoft.Meridian`

When we apply these rules to **`Microsoft.Meridian`**, three foundational architectural decisions lock into place immediately:
First, every regional Meridian Data Plane stamp deploys across **all three Availability Zones (`Zones 1, 2, 3`)** using Zone-Redundant AKS node pools, `ZRS` Storage, and Zone-Redundant Cosmos DB, with **zero dependency on legacy Azure region pairs** so Meridian can launch on day one in unpaired AZ regions like `italynorth` and `polandcentral`.
Second, Meridian separates its URIs strictly across planes: `PUT/PATCH/DELETE/GET` on `/subscriptions/.../providers/Microsoft.Meridian/workspaces/{name}` flows through ARM at `< 50 RPS` per region, returning `properties.ingestionEndpoint = "https://{workspaceId}.{region}.ingest.meridian.azure.com"`, where the `800,000 events/sec` runtime stream terminates directly against Meridian's regional Envoy/YARP stamp gateways without touching ARM.
Third, Meridian's cross-subscription compliance scanner never loops over ARM `GET` endpoints; it subscribes to Event Grid resource-change notifications and runs bulk **Azure Resource Graph** queries so it never starves a customer's `25 req/sec` per-principal ARM read bucket.

---

## Before you move on

Azure's physical resiliency rests on **Availability Zones** (`< 2 ms` intra-region optical links with independent power, cooling, and networking enabling `RPO = 0` synchronous quorum writes), and modern services must never assume every Azure region has a paired twin.
Logically, **Azure Resource Manager (`ARM`)** enforces Entra authentication, **regional token-bucket throttling** (`250` read burst at `25/s` and `200` write/delete burst at `10/s` per subscription, principal, and region, with a $15\times$ subscription-wide cap), hierarchical RBAC, locks, and Azure Policy before forwarding validated control-plane calls over mutual TLS to your **Resource Provider (`RP`)**, leaving high-QPS traffic to your regional Data Plane.

Before moving to Module 02, test yourself on a changed scenario: suppose an internal operations team deploys `20` independent monitoring microservices into a customer's `eastus2` subscription, gives each microservice its **own separate User-Assigned Managed Identity** (`20` distinct service principals), and configures every microservice to issue `20` ARM `PUT` tag-update writes per second continuously (`400` writes/sec total across the subscription).
Even though each individual Managed Identity sends `20 writes/sec` (already exceeding its `10/sec` principal refill rate once its `200`-token bucket empties), what happens even if each of the `20` identities slows down to `9 writes/sec` (`180 writes/sec` total across the `20` identities)?
If you cannot explain why `180 writes/sec` still triggers `HTTP 429` throttling against the **$15\times$ global subscription write ceiling (`15 * 10 = 150 writes/sec`)**, review **Section 4** before starting [Module 02: Building Resource Providers and Async LRO Contracts](./02-building-resource-providers-and-async-lro-contracts.md).

---

### Sources

[^waf-az]: **Tier 2: Microsoft Azure Well-Architected Framework, *Recommendations for Using Availability Zones and Regions***: Definitions of Geographies, Regions, Availability Zones, Zonal vs Zone-Redundant deployments, and why newer multi-AZ Azure regions do not have paired regions ([https://learn.microsoft.com/azure/well-architected/design-guides/regions-availability-zones](https://learn.microsoft.com/azure/well-architected/design-guides/regions-availability-zones)).
[^arm-throttling]: **Tier 1: Microsoft Learn, *Understand How Azure Resource Manager Throttles Requests***: Normative specification of ARM's regional token-bucket algorithm (`250` burst / `25/s` reads, `200` burst / `10/s` writes and deletes per principal, $15\times$ global subscription ceiling), `x-ms-ratelimit-remaining-*` headers, downstream RP limits, and Azure Resource Graph batch alternatives ([https://learn.microsoft.com/azure/azure-resource-manager/management/request-limits-and-throttling](https://learn.microsoft.com/azure/azure-resource-manager/management/request-limits-and-throttling)).
[^arm-async]: **Tier 1: Microsoft Learn, *Reliability in Azure Resource Manager* & *Azure Resource Manager Overview***: Control-plane request pipeline, policy/lock evaluation, Resource Group regional metadata placement, and `409 Conflict` concurrent update semantics ([https://learn.microsoft.com/azure/reliability/reliability-resource-manager](https://learn.microsoft.com/azure/reliability/reliability-resource-manager)).
