# 09: Safe Deployment Practices, Stamps, and Sovereign Clouds

More production outages in hyperscale cloud platforms are caused by **our own code, configuration, and feature-flag deployments** than by hardware failures and natural disasters combined.
If a bad configuration push or container image rolls out to `eastus`, `westeurope`, and `japaneast` in the same CI/CD pipeline stage, three Availability Zones per region and `16-nines` storage durability will not save you: all nine Availability Zones execute the exact same bug simultaneously and take your global platform down in ninety seconds!
At the same time, successful Azure services eventually expand beyond `Azure Public` into **Sovereign and National Clouds** (`Azure US Government` and `Microsoft Azure operated by 21Vianet`), where every hardcoded `.windows.net`, `.vault.azure.net`, or `login.microsoftonline.com` string in your codebase turns into a deployment-blocking defect.
This module connects the **Deployment Stamps** pattern on Azure, **Safe Deployment Practices (`SDP`)** ring progression and health bake gates, and **Sovereign-Cloud-Clean** configuration design.

> **Prerequisite:** [Module 01: Azure Fabric Hierarchy and ARM Architecture](./01-azure-fabric-hierarchy-and-arm-architecture.md) and [Module 03: Entra ID, Managed Identities, and Zero-Secret Auth](./03-entra-id-managed-identities-and-zero-secret-auth.md).

---

## 1. Deployment Stamps on Azure: why one subscription per stamp is the Principal default

In the Azure Architecture Center's **Deployment Stamps** pattern, you do not scale a service by growing one giant regional AKS cluster and one giant Storage/Key Vault account forever[^stamps-arch].
Instead, you package a fixed-capacity, self-contained copy of your entire regional Data Plane (`AKS + Private Link Service + NAT Gateway + ZRS Storage + Cosmos DB + Event Hubs`) into a repeatable Bicep/Terraform unit called a **Deployment Stamp (Scale Unit / Cell)**, hosting a bounded subset of tenants (for example, `2,500` workspaces per stamp)[^stamps-arch]:

```
REGION: westeurope
+-----------------------------------------+    +-----------------------------------------+
| Subscription: sub-meridian-weu-stamp01  |    | Subscription: sub-meridian-weu-stamp02  |
|  * Own ARM Token Buckets (3,750 read)   |    |  * Own ARM Token Buckets (3,750 read)   |
|  * Own 5x Key Vault Subscription Quota  |    |  * Own 5x Key Vault Subscription Quota  |
|  * AKS + ZRS Blob + Cosmos + NAT Gw     |    |  * AKS + ZRS Blob + Cosmos + NAT Gw     |
|  * Serves Tenants 0001 .. 2500          |    |  * Serves Tenants 2501 .. 5000          |
+-----------------------------------------+    +-----------------------------------------+
```

Look back at Modules 01 and 04 to see why Principal Azure architects place **each production Deployment Stamp inside its own dedicated Azure Subscription** (`Subscription-as-a-Scale-Unit`)[^stamps-arch]:
1. **Linear Quota Scaling**: Remember from Module 01 that ARM enforces a $15\times$ subscription-wide regional throttling ceiling, and from Module 04 that Key Vault enforces a **$5\times$ subscription-wide regional crypto ceiling** (plus subscription limits on VNet cores, Public IPs, and Storage accounts). Putting `stamp01` and `stamp02` in **separate Azure subscriptions** gives every stamp a fresh, unshared subscription quota envelope!
2. **Hard Blast-Radius Containment**: A misconfigured script, RBAC role assignment, or runaway deployment targeting `sub-meridian-weu-stamp01` physically cannot touch `stamp02`, capping the worst-case blast radius of any stamp incident to `1 / N` of your customer base[^stamps-arch].

---

## 2. Safe Deployment Practices (`SDP`): progressive rings, AZ serialization, and dual bake gates

How do you ship changes across `30` global Deployment Stamps so a latent memory leak, null-reference regression, or poison config flag is caught automatically before impacting more than a tiny canary slice?
You enforce **Safe Deployment Practices (`SDP`)** across **four non-negotiable deployment invariants**[^waf-az][^stamps-arch]:

```
[ Ring 0: Canary / Dogfood Stamp ]  --(24h Bake + >=10K Req Sample + 0 Burn Alert)-->
[ Ring 1: 1 Zonal Slice of 1 Small Prod Stamp ]  --(12h Bake + Health Gate)-->
[ Ring 2: 2 Medium Prod Stamps (Non-Paired Regions!) ]  --(24h Bake + Health Gate)-->
[ Ring 3: Broad Fleet Waves (Serialized Zone-by-Zone: AZ1 -> Bake -> AZ2 -> Bake -> AZ3; >=24h gap between Geo Pairs!) ]
```

1. **Treat Code, Infrastructure (`Bicep`), Feature Flags, and Policy Payloads Identically**:
   Teams often enforce strict 4-day ring rollouts on C# binary deployments, and then flip a global LaunchDarkly / Azure App Configuration feature flag from `false` to `true` across **100% of regions in 500 milliseconds**!
   A global config flip *is* a global zero-bake deployment, and is responsible for some of the largest cloud outages in history. Every config mutation and feature flag must progress **stamp by stamp and ring by ring** on the exact same `SDP` schedule as binary code!
2. **Never Deploy Simultaneously Across Availability Zones or Paired/failover Regions**:
   Inside a stamp, update **one Availability Zone at a time** (`AZ 1`, bake, `AZ 2`, bake, `AZ 3`)[^waf-az]. Across regions, never deploy to two regions that back each other up within the same wave: separate failover/geo-redundant region waves by at least **`24 hours`** so latent slow memory leaks or timer bugs trigger before hitting the backup region.
3. **Dual Promotion Gates (`Minimum Bake Time` AND `Minimum Request Volume`)**:
   Why is *"Wait 4 hours in Ring 0 before promoting to Ring 1"* insufficient by itself?
   Suppose your deployment lands in `Ring 0` at `02:00 AM Sunday` when `Ring 0` receives **zero** `CustomerKeyVaultWrap` calls over those 4 hours! The 4-hour timer passes with `0%` errors simply because the broken code path never executed!
   A sound `SDP` health gate requires **BOTH** elapsed bake time (`elapsed >= minBakeDuration`) **AND** observed traffic sample count (`requestCount >= minSampleThreshold`) **AND** zero active SLO multi-window burn-rate alerts (`shortBurn < threshold && longBurn < threshold`) before advancing to the next ring!
4. **Automated Rollback to Last-Known-Good Immutable Artifacts**:
   Never "roll forward with a hotfix" while customers are bleeding. Every container image digest and stamp configuration bundle is immutable and versioned so automated `SDP` health monitors revert the failing ring to the previous known-good digest automatically on gate failure.

---

## 3. Designing Sovereign-Cloud-Clean Azure services

Azure operates physically isolated, air-gapped sovereign cloud instances with distinct legal operators, root Certificate Authorities, Entra authorities, and DNS suffixes:

| Endpoint / Resource Plane | Azure Public (`AzureCloud`) | Azure US Government (`AzureUSGovernment`) | Azure China 21Vianet (`AzureChinaCloud`) |
| --- | --- | --- | --- |
| **ARM Control Plane Audience & URI** | `https://management.azure.com` | `https://management.usgovcloudapi.net` | `https://management.chinacloudapi.cn` |
| **Entra Authority Host (`AzureAuthorityHosts`)** | `https://login.microsoftonline.com` | `https://login.microsoftonline.us` | `https://login.chinacloudapi.cn` |
| **Blob Storage Suffix** | `.blob.core.windows.net` | `.blob.core.usgovcloudapi.net` | `.blob.core.chinacloudapi.cn` |
| **Key Vault / Managed HSM Suffix** | `.vault.azure.net` / `.managedhsm.azure.net` | `.vault.usgovcloudapi.net` | `.vault.azure.cn` |
| **Service Bus / Event Hubs Suffix** | `.servicebus.windows.net` | `.servicebus.usgovcloudapi.net` | `.servicebus.chinacloudapi.cn` |

Look at how easily careless C# code breaks in `AzureUSGovernment`:
- Writing `new Uri($"https://{account}.blob.core.windows.net")` or validating JWT issuer `"https://login.microsoftonline.com/{tenantId}/v2.0"` or requesting token scope `"https://vault.azure.net/.default"` works in `eastus2` and **fails 100% of the time in `usgovvirginia`**!
- **The Sovereign-Cloud-Clean Rule**: Ban all literal `.windows.net`, `.azure.com`, `.azure.net`, and `microsoftonline.com` strings in application source code (enforce this with a 10-line CI `grep` check!).
  Instead, pass **full resource endpoint URIs** from Bicep deployment outputs directly into configuration (`BlobEndpointUri = storageAccount.properties.primaryEndpoints.blob`), and bind a single strongly typed `CloudEnvironmentOptions` object at startup (setting `TokenCredentialOptions.AuthorityHost = AzureAuthorityHosts.AzureGovernment` when deployed in US Gov).

Let us implement a deterministic C# **`SDP` Progressive Ring Gate Evaluator** (enforcing bake duration, minimum sample count, SLO burn ceiling, and region-pair conflict blocking) alongside a **Sovereign Cloud Environment Resolver**:

```csharp
public sealed record RingDeploymentMetrics(
    TimeSpan ElapsedBakeTime,
    long ObservedRequestCount,
    double ShortWindowBurnRate,
    double LongWindowBurnRate);

public sealed record RingPromotionPolicy(
    TimeSpan MinimumBakeTime,
    long MinimumSampleCount,
    double MaxAllowedBurnRate = 2.0);

public static class SdpPromotionGate
{
    public static (bool CanPromote, string Reason) EvaluateRingHealth(
        RingDeploymentMetrics metrics,
        RingPromotionPolicy policy)
    {
        if (metrics.ShortWindowBurnRate >= policy.MaxAllowedBurnRate ||
            metrics.LongWindowBurnRate >= policy.MaxAllowedBurnRate)
        {
            return (false, "RollbackRequired: SLO burn rate exceeded safe threshold.");
        }

        if (metrics.ElapsedBakeTime < policy.MinimumBakeTime)
        {
            return (false, "Hold: Minimum bake duration not yet elapsed.");
        }

        if (metrics.ObservedRequestCount < policy.MinimumSampleCount)
        {
            return (false, "Hold: Insufficient traffic sample count to validate ring health.");
        }

        return (true, "Promote: Bake time, sample volume, and SLO health verified.");
    }
}

public sealed record SovereignCloudEndpoints(
    string CloudName,
    Uri ArmEndpoint,
    Uri EntraAuthorityHost,
    string StorageEndpointSuffix,
    string KeyVaultDnsSuffix);

public static class SovereignCloudCatalog
{
    public static SovereignCloudEndpoints Resolve(string cloudName)
    {
        return cloudName.ToUpperInvariant() switch
        {
            "AZURECLOUD" => new SovereignCloudEndpoints(
                "AzureCloud",
                new Uri("https://management.azure.com"),
                new Uri("https://login.microsoftonline.com"),
                "core.windows.net",
                "vault.azure.net"),
            "AZUREUSGOVERNMENT" => new SovereignCloudEndpoints(
                "AzureUSGovernment",
                new Uri("https://management.usgovcloudapi.net"),
                new Uri("https://login.microsoftonline.us"),
                "core.usgovcloudapi.net",
                "vault.usgovcloudapi.net"),
            "AZURECHINACLOUD" => new SovereignCloudEndpoints(
                "AzureChinaCloud",
                new Uri("https://management.chinacloudapi.cn"),
                new Uri("https://login.chinacloudapi.cn"),
                "core.chinacloudapi.cn",
                "vault.azure.cn"),
            _ => throw new ArgumentOutOfRangeException(nameof(cloudName), $"Unsupported cloud environment: {cloudName}")
        };
    }

    public static Uri BuildBlobServiceUri(SovereignCloudEndpoints env, string accountName)
    {
        return new Uri($"https://{accountName}.blob.{env.StorageEndpointSuffix}");
    }
}
```

---

## 4. Stamps, `SDP`, and sovereign clouds in `Microsoft.Meridian`

Every **`Microsoft.Meridian`** stamp lives in its own dedicated Azure Subscription (`2,500` workspaces per stamp) and progresses through a five-ring `SDP` pipeline (`Canary -> 1 Zonal Slice -> 2 Non-Paired Regions -> Half Fleet -> Remainder`) where both binary images and App Configuration flags must bake for `24 hours` AND process at least `50,000` real evaluations at `< 2.0x` SLO burn before advancing.
A CI static-analysis gate rejects any C# pull request containing literal `.windows.net`, `.azure.net`, or `microsoftonline.com` strings, allowing the exact same Meridian container image to boot seamlessly in `AzureCloud` and `AzureUSGovernment` purely from injected stamp Bicep outputs.

---

## Before you move on

**Deployment Stamps** package your entire regional Data Plane into repeatable, subscription-isolated scale units so ARM, Key Vault, and network quotas scale linearly while capping failure blast radius to `1 / N` of tenants.
**Safe Deployment Practices (`SDP`)** apply equally to code, infrastructure, and config flags: serializing rollouts zone-by-zone and ring-by-ring behind **dual bake-time + sample-count + SLO burn-rate gates** and never deploying simultaneously to failover region pairs.
And **Sovereign-Cloud-Clean** services inject authority hosts, audiences, and resource endpoints dynamically rather than hardcoding public `.azure.com` or `.windows.net` domains.

Test your `SDP` instincts on a changed incident scenario before moving on: your team deploys a new container build to `Ring 0` (`Canary`) at `23:00 Friday` with a policy requiring `ElapsedBakeTime >= 12 hours` and `ErrorRate < 0.1%` (with **no** minimum request-count gate).
Over Friday night, `Ring 0` receives only `4` health-ping requests (`0` errors) and zero `CreatePolicy` writes (where a fatal serialization bug is hiding); at `11:00 Saturday`, the pipeline automatically promotes the build to `Ring 1` and `Ring 2`, breaking Monday morning traffic!
Explain what missing gate allowed an unexercised canary to promote, and how combining **synthetic canary transactions** (exercising every critical API verb continuously in `Ring 0`) with a **`MinimumSampleCount` promotion gate** prevents quiet-weekend false promotions.
If that defense is clear, proceed to [Module 10: Azure SDK for .NET Resiliency and KQL Observability](./10-azure-sdk-for-net-resiliency-and-kql-observability.md).

---

### Sources

[^stamps-arch]: **Tier 2: Microsoft Azure Architecture Center, *Deployment Stamps Pattern***: Packaging compute and data stores into independent scale units/stamps, subscription-level quota isolation, tenant routing, and independent ring updates ([https://learn.microsoft.com/azure/architecture/patterns/deployment-stamp](https://learn.microsoft.com/azure/architecture/patterns/deployment-stamp)).
[^waf-az]: **Tier 2: Microsoft Azure Well-Architected Framework, *Using Availability Zones, Regions, and Safe Deployment Practices***: Zone-by-zone rollout serialization, overprovisioning during upgrades, and paired vs unpaired regional disaster recovery ([https://learn.microsoft.com/azure/well-architected/design-guides/regions-availability-zones](https://learn.microsoft.com/azure/well-architected/design-guides/regions-availability-zones)).
