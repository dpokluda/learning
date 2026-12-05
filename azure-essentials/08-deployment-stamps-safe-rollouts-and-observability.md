# 08: Deployment Stamps, Safe Rollouts, and Observability

Designing clean steady-state architecture is only half of a system-design interview.
Senior interviewers (especially at Microsoft) almost always follow up on **day-two operations**:
- *"What happens when you outgrow one Azure subscription's quotas or one cluster's blast radius?"*
- *"How do you ship code and config changes without taking down all regions at once?"*
- *"When p99 latency spikes at 2 AM, how do you isolate the root cause?"*

This module covers the three operational pillars used across large-scale Azure services: **Deployment Stamps**, **Safe Deployment Practices (`SDP`)**, and **Azure Observability (`OpenTelemetry`, `Azure Monitor`, and `KQL`)**.

> **Related fundamentals:** See [`../principal-software-engineer/Module 20`](../principal-software-engineer/20-control-plane-vs-data-plane-and-cell-architectures.md), [`Module 21`](../principal-software-engineer/21-multi-tenant-isolation-and-noisy-neighbor-economics.md), and [`Module 22`](../principal-software-engineer/22-observability-distributed-tracing-and-slo-engineering.md).

---

## 1. Deployment Stamps: scaling horizontally by repeating cells

Growing one monolithic regional `AKS` cluster, one `Cosmos DB` account, and one `Azure Subscription` forever eventually hits hard walls: subscription-wide platform throttling limits (Modules 01 and 04), cluster upgrade anxiety, and an unacceptable `100%` regional blast radius whenever an infrastructure script misfires.

Microsoft's **Deployment Stamps** pattern (cell-based architecture) solves this by packaging a fixed-capacity, self-contained copy of your regional Data Plane into a repeatable Infrastructure-as-Code (`Bicep` / `Terraform`) unit[^stamps-arch]:

```text
REGION: West Europe
+---------------------------------------------+    +---------------------------------------------+
| Subscription: sub-meridian-weu-stamp01      |    | Subscription: sub-meridian-weu-stamp02      |
|  * Dedicated ARM, Network & Key Vault Quotas|    |  * Dedicated ARM, Network & Key Vault Quotas|
|  * AKS + ZRS Storage + Cosmos DB + Queues   |    |  * AKS + ZRS Storage + Cosmos DB + Queues   |
|  * Serves Tenants 0001 .. 2500              |    |  * Serves Tenants 2501 .. 5000              |
+---------------------------------------------+    +---------------------------------------------+
```

Highlighting three properties of Deployment Stamps shows mature operational thinking[^stamps-arch]:
1. **Subscription-per-Stamp Quota Linearity**: Placing each stamp inside its own dedicated Azure Subscription gives every stamp an independent quota envelope (ARM read/write buckets, Key Vault regional transaction caps, VNet/IP limits) so scaling from `2,500` tenants to `50,000` tenants is simple horizontal stamp replication.
2. **Bounded Blast Radius (`1 / N`)**: A bad Kubernetes upgrade, noisy-neighbor surge, or storage misconfiguration inside `stamp01` affects at most `1 / N` of regional tenants while `stamp02..stampN` run untouched.
3. **Flexible Multi-Tenancy Tiers Using the Same Stamp Blueprint**: Most customers live on **Pooled Multi-Tenant Stamps** for cost efficiency, while ultra-regulated banking or government customers can pay for a **Dedicated Single-Tenant Stamp** deployed from the exact same `Bicep` template (either inside a dedicated provider subscription or inside a **Managed Resource Group**, a locked resource group hosted inside the customer's own Azure subscription for billing and audit custody).

---

## 2. Safe Deployment Practices (`SDP`) and cloud-agnostic configuration

More hyperscale cloud outages are caused by **bad code, infrastructure, and feature-flag pushes** than by hardware failures.
Even three Availability Zones and multi-region failover will not save your service if a CI/CD pipeline deploys a crashing binary or broken config flag to every zone and region simultaneously.

**Safe Deployment Practices (`SDP`)** enforce progressive exposure across fault domains[^waf-az][^stamps-arch]:

```text
[ Ring 0: Canary / Internal Stamp ]
      |  (Gate: Bake Time >= 12-24h AND Sample Volume >= MinThreshold AND Zero SLO Burn Alerts)
      v
[ Ring 1: 1 Zonal Slice of 1 Small Prod Stamp ]
      |  (Gate: Bake + Health Verified)
      v
[ Ring 2: 2 Medium Prod Stamps in Non-Paired / Independent Regions ]
      |  (Gate: >= 24h Bake so slow memory/connection leaks surface)
      v
[ Ring 3+: Remaining Fleet Waves (Serialized AZ1 -> Bake -> AZ2 -> Bake -> AZ3; >= 24h between DR pairs) ]
```

Keep four `SDP` rules ready whenever an interviewer asks about release safety:
1. **Config and Feature Flags Are Code**: Flipping a global flag in **Azure App Configuration** across all regions in one second is a global zero-bake deployment. Roll configuration changes, policy rules, and `Bicep` infrastructure updates through the **exact same progressive ring schedule** as application binaries.
2. **Serialize Across Availability Zones and Failover Regions**: Inside a stamp, roll out one Availability Zone at a time (`AZ 1`, verify health, `AZ 2`, verify health, `AZ 3`). Across regions, separate primary and failover regions by at least `24 hours` so latent memory leaks or timer bugs trigger before reaching backup capacity[^waf-az].
3. **Require Both Bake Time AND Minimum Traffic Volume**: A time-only gate ("wait 4 hours in Canary") promotes broken builds on quiet Sunday nights when Canary received zero calls on the broken endpoint. Promotion gates must check **elapsed time + minimum request count (backed by continuous synthetic canary transactions) + multi-window Service Level Objective (`SLO`) error and latency burn rates**, automatically rolling back to the last-known-good immutable artifact on violation.
4. **Cloud-Agnostic Endpoint Configuration**: Never hardcode public cloud suffixes like `.blob.core.windows.net`, `.vault.azure.net`, or `login.microsoftonline.com` inside application code. Inject full endpoint URLs and Entra authority hosts from deployment configuration so the exact same container image runs cleanly in `Azure Public`, `Azure US Government`, or isolated test environments.

---

## 3. SDK client hygiene and observability (`Azure Monitor`, `OpenTelemetry`, and `KQL`)

### Two Client-Side Resiliency Rules for Azure SDKs

Regardless of whether a service is written in C# (`Azure.Core`), Java, Go, or Python, two client behaviors prevent cascading failures under downstream degradation[^az-sdk]:
- **Singleton Clients, Never Per-Request Instantiation**: Azure SDK clients (`BlobServiceClient`, `CosmosClient`, `ServiceBusClient`, `SecretClient`) are thread-safe singletons that pool underlying TCP/HTTP connections and token caches[^az-sdk]. Instantiating them per request causes socket exhaustion and Entra `429` throttling.
- **Tight Per-Try Network Timeouts + Safe Retries**: Default HTTP SDK per-attempt network timeouts are often generous (`60 to 100 seconds`) to accommodate large transfers. On interactive low-latency paths, override per-try timeouts (`e.g., 2 to 5 seconds`), propagate caller cancellation tokens, honor server `Retry-After` headers on `429 / 503`, and never blindly retry non-idempotent writes after an ambiguous network timeout.

### Azure Observability Stack and `KQL` Incident Triage

On Azure, production observability combines three layers:
1. **OpenTelemetry Instrumentation (`W3C TraceContext`)**: Services emit standardized distributed traces (`traceparent`), low-cardinality metrics, and structured logs without vendor lock-in.
2. **Azure Monitor & Application Insights**: Collects platform metrics (such as Cosmos DB `NormalizedRUConsumption` or Service Bus `ActiveMessages` / `DeadLetteredMessages`), managed Prometheus metrics, and distributed APM traces.
3. **Azure Monitor Log Analytics & Azure Data Explorer (`Kusto` / `KQL`)**: Stores billions of wide structured telemetry events in immutable **columnar shards (extents)** indexed automatically by **`datetime` ingestion/timestamp bounds** and an **inverted term index** over whole tokens (`>= 4` alphanumeric characters)[^kql-bp].

At Microsoft and Azure-centric organizations, **`KQL` (Kusto Query Language)** is the standard live-site diagnostic query language.
Fast incident triage over billions of rows comes down to four selectivity habits grounded in how Kusto indexes data[^kql-bp]:

| Slow `KQL` Anti-Pattern (Full Shard Scan) | Fast `KQL` Pattern (Shard + Index Pruned) | Why It Matters |
| --- | --- | --- |
| Filtering `Timestamp` late (after `parse_json` or `extend`) | Put `where Timestamp between (ago(30m) .. now())` **first** | Skips 99.9% of columnar extents immediately using shard min/max time metadata[^kql-bp]. |
| Substring scans (`contains "Timeout"`) or case-insensitive `=~` | Whole-token **`has "Timeout"`** and case-sensitive **`==`** | Probes the inverted term index in $O(1)$ per shard without decompressing raw text blocks[^kql-bp]. |
| Parsing dynamic JSON across every row (`where parse_json(Ctx).Tenant == "T1"`) | Pre-filter with **`where Ctx has "T1"`** *before* `parse_json` | Avoids parsing JSON on the 99.99% of shards that do not even contain the token `"T1"`[^kql-bp]. |
| Joining `LargeTable \| join (SmallLookup) on Id` (large left side) | Put **`SmallLookup` on the left** of `join` (or use `lookup`) | Kusto builds the in-memory hash table from the **left** table; small-left avoids memory spills[^kql-bp]. |

When triaging an incident, a single concise `KQL` pipeline filters by `Timestamp` and `StampId`, aggregates total traffic, `5xx` error counts, `429` throttles, and `p50/p99` latency into `1-minute` time bins (`summarize count(), countif(Status >= 500), percentile(DurationMs, 99) by bin(Timestamp, 1m), Route`), and uses `arg_max(Timestamp, *) by EntityId` whenever deduplicating latest state from append-only logs.

---

## 4. Operations in `Meridian`

- **Cellular Stamps**: Meridian runs multiple `Subscription-per-Stamp` cells in each major region (`2,500` workspaces per stamp), routing requests to a tenant's home stamp via cached stamp-directory metadata.
- **`SDP` Rollouts**: Every binary build, `Bicep` template change, and **Azure App Configuration** flag rolls sequentially from `Ring 0` (`Canary` running continuous synthetic end-to-end probes) through zonal and regional waves gated on `>= 12h` bake time, minimum request sample count, and `< 2x` multi-window SLO burn rate.
- **Observability**: Gateways and workers emit structured wide events via OpenTelemetry into **Azure Data Explorer (`Kusto`)** and **Azure Monitor**, powering automated `SDP` rollback gates and sub-second `KQL` triage by `StampId`, `WorkspaceId`, and `Route`.

---

## Before you move on

- Package regional data planes into **Deployment Stamps**, giving each stamp its own **Azure Subscription** to scale platform quotas linearly and cap blast radius to `1 / N` of customers.
- Apply **Safe Deployment Practices (`SDP`)** equally to code, IaC, and feature flags: serialize across AZs and failover regions, gate promotions on **both bake time and traffic sample volume** plus SLO burn rate, and inject cloud endpoints via configuration rather than hardcoding DNS suffixes.
- Keep Azure SDK clients as **singletons** with bounded per-try network timeouts, and structure **`KQL`** triage queries to prune **`Timestamp` first**, use **`has` / `==`** term-index filters before JSON parsing, and place **small tables on the left** of joins.

Quick self-check before moving on: your team deploys a config update to `Canary` at 11 PM Friday with an automated gate set to *"promote if error rate `< 0.1%` after 8 hours"*; Canary receives almost zero weekend traffic on the affected route, promotes to production Saturday morning, and causes an outage Monday at 9 AM.
What two `SDP` mechanisms were missing, and why did treating a config push more loosely than a code release let it slip through?
Now let us put all eight modules together in [Module 09: Capstone: End-to-End Azure System Design](./09-capstone-end-to-end-azure-system-design.md).

---

### Sources

[^stamps-arch]: **Microsoft Azure Architecture Center, *Deployment Stamps Pattern***: Repeatable regional scale units, subscription-level quota isolation, and pooled vs single-tenant stamp topologies ([https://learn.microsoft.com/azure/architecture/patterns/deployment-stamp](https://learn.microsoft.com/azure/architecture/patterns/deployment-stamp)).
[^waf-az]: **Microsoft Azure Well-Architected Framework, *Safe Deployment Practices & Availability Zones***: Progressive rings, zone-by-zone rollout serialization, health gates, and paired/unpaired regional phasing ([https://learn.microsoft.com/azure/well-architected/operational-excellence/safe-deployments](https://learn.microsoft.com/azure/well-architected/operational-excellence/safe-deployments)).
[^az-sdk]: **Microsoft Learn, *Thread Safety and Client Lifetime Management for Azure SDK Objects***: Singleton client reuse, shared connection pools, and retry/timeout configuration ([https://learn.microsoft.com/dotnet/azure/sdk/thread-safety](https://learn.microsoft.com/dotnet/azure/sdk/thread-safety)).
[^kql-bp]: **Microsoft Learn, *Best Practices for Kusto Query Language (KQL) Queries***: Time-first extent pruning, `has`/`==` term-index operators, dynamic JSON pre-filtering, and small-left join ordering ([https://learn.microsoft.com/kusto/query/best-practices](https://learn.microsoft.com/kusto/query/best-practices)).
