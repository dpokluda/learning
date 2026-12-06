# 10: Observability, AKS Upgrades, and Multi-Cluster Stamps

Day-one Kubernetes architecture gets your `.NET` workloads into production; day-two operations determines whether your team sleeps through the night over the next three years.
Three day-two questions show up in nearly every Principal architecture review:
1. *"How do you correlate traces, metrics, and logs across `.NET` pods without blowing up Prometheus memory, and how do you capture a heap dump on a shell-less Chiseled container at 2 AM?"*
2. *"Because upstream Kubernetes deprecates minor versions roughly once a year, how do you upgrade nodes and control planes continuously without customer impact?"*
3. *"Why run twenty cellular `AKS` stamp clusters instead of one giant regional cluster, and how do you orchestrate rollouts across all twenty without drowning in toil?"*

This final teaching module answers all three and synthesizes our complete **`Meridian`** architecture across Modules 01 through 10.

> **Prerequisites & related fundamentals:** Builds on [Module 01](./01-architecture-control-plane-and-reconciliation.md), [Module 02](./02-containers-cgroups-and-dotnet-runtime-mechanics.md), and [Module 08](./08-packaging-gitops-and-progressive-delivery.md); see [`../principal-software-engineer/Module 20`](../principal-software-engineer/20-control-plane-vs-data-plane-and-cell-architectures.md), [`Module 22`](../principal-software-engineer/22-observability-distributed-tracing-and-slo-engineering.md), and [`../azure-essentials/Module 08`](../azure-essentials/08-deployment-stamps-safe-rollouts-and-observability.md).

---

## 1. `.NET` observability on AKS, cardinality discipline, and live Chiseled diagnostics

Modern `.NET` (`8`, `9`, and `10`) has zero-dependency **OpenTelemetry** primitives built straight into the BCL (`System.Diagnostics.ActivitySource` for W3C `traceparent` spans, `IMeterFactory` for metrics, and structured JSON `ILogger` to `stdout`), exported over gRPC/HTTP `OTLP` without locking application code to a proprietary APM SDK[^dotnet-otel]:

```text
[ .NET Pod (ActivitySource + IMeterFactory + JSON stdout) ]
        |  OTLP gRPC to local node agent (status.hostIP:4317)
        v
[ OTel Collector DaemonSet (1/node) ] ---> Enriches k8s.pod.name, k8s.namespace, k8s.node.name, zone
        |
        v
[ OTel Gateway Deployment Pool ] --------> Tail-based trace sampling + batching + retry buffering
        |
        +---> Azure Monitor Managed Prometheus (Low-cardinality SLO & HPA/Flagger metrics)
        +---> Azure Data Explorer (Kusto) / Log Analytics (High-cardinality wide events & traces)
```

Two operational guardrails separate clean AKS telemetry from self-inflicted outages:
- **Preventing Prometheus Label Cardinality Explosions**: Time-series engines allocate an active in-memory series for every unique combination of metric name + label key-values. Adding `tenant_id` (`10,000` values) or raw `http.url` to a histogram across `12` buckets and `50` pods creates **$10{,}000 \times 12 \times 50 = 6{,}000{,}000$ series from a single metric**, `OOMKill`ing Prometheus collectors. Keep metric tags strictly low-cardinality (`http.route` template `"/v2/events"`, `http.response.status_code`, `stamp_id`) and emit `TenantId`, `CorrelationId`, and exception details on **structured JSON `stdout` logs and distributed trace spans** queried in `Kusto` (`KQL`)[^dotnet-otel]. Always monitor four `.NET` + cgroup signals together: `kestrel.server.request.duration`, `dotnet.gc.pause.time`, `dotnet.thread_pool.queue.length`, and kernel `container_cpu_cfs_throttled_periods_total`.
- **Live `.NET` Diagnostics on Shell-less Chiseled Pods (`kubectl debug`)**: In Module 02 we stripped `/bin/sh`, root, and SDK tools from `-noble-chiseled` containers and mounted `emptyDir` at `/tmp`. When a single production pod exhibits a mysterious memory leak or CPU spin at 2 AM, **do not rebuild the image with debug tools**. Attach an **ephemeral debug container** into the running Pod's PID namespace via `kubectl debug`[^k8s-ephemeral-debug]:

```bash
# Attaches an SDK container sharing PID 1's process tree (/proc/1/root/tmp/dotnet-diagnostic-1-*-socket)
kubectl debug -it meridian-ingest-api-7d9f8b-xk2p \
  -n meridian \
  --image=mcr.microsoft.com/dotnet/sdk:10.0-noble \
  --target=ingest-api \
  -- bash -c "dotnet tool install -g dotnet-gcdump && /root/.dotnet/tools/dotnet-gcdump collect -p 1"
```

Because `.NET` writes its diagnostic IPC Unix domain socket into `/tmp` (`TMPDIR`), the ephemeral container reaches it via `/proc/1/root/tmp/` (or shared volume), captures a compact `.gcdump` (far smaller and safer than a multi-gigabyte full `createdump` that risks `OOMKill`ing the cgroup), and leaves the production image completely hardened.

---

## 2. AKS lifecycle upgrades: version skew, node surge, and maintenance windows

Upstream Kubernetes releases three minor versions per year and maintains community patch support for roughly **12 to 14 months** (`N`, `N-1`, `N-2`).
Unless a regulated workload explicitly pays for **AKS Premium (`AKSLongTermSupport`, 24-month window)** (Module 01), treating Kubernetes upgrades as a scary once-every-two-years project guarantees running out-of-support clusters[^aks-upgrade].

Safe, routine `AKS` upgrades coordinate two distinct planes inside **Planned Maintenance Windows**[^aks-upgrade]:
1. **Control Plane + Node Pool Kubernetes Upgrade** (`patch` or `stable` auto-upgrade channel): `AKS` upgrades `kube-apiserver` first (respecting Kubernetes's skew contract where `kube-apiserver` may lead `kubelet` by up to `3` minor versions during rollout), then rolls worker nodes using **Node Surge (`maxSurge`)**.
2. **Weekly OS Security Patching (`NodeImage` channel)**: Replaces immutable Ubuntu / Azure Linux VM images weekly without changing the Kubernetes version.

Understand the **`maxSurge` tradeoff** on node pools[^aks-upgrade]:
- With **`maxSurge: "33%"`** on a 12-node pool, `AKS` boots `4` fresh VMs **before** cordoning and draining `4` old VMs (honoring your `PodDisruptionBudget`s from Module 07). Rollouts finish fast with zero capacity dip, **provided your subnet has spare IPs and your Azure Subscription has `33%` spare regional vCPU quota**.
- If a constrained GPU SKU has zero spare regional quota, set `maxSurge: 0` and `maxUnavailable: 1` (draining one existing node in place before reimaging it).

---

## 3. Cluster-per-Stamp vs mega-clusters and Azure Kubernetes Fleet Manager

As your Azure service grows from `100` nodes to `3,000` nodes in a region, resist the temptation to build **one giant regional mega-cluster**[^aks-fleet][^stamps]:

| Dimension | Single Regional Mega-Cluster (`3,000` nodes) | Cellular Cluster-per-Stamp (`15` stamps x `200` nodes) |
| --- | --- | --- |
| **Upgrade & CRD Blast Radius** | **`100%` of the region**: one broken `CRD` conversion, Cilium config, or `1.32 -> 1.33` upgrade hits every customer at once. | **`1 / 15` (`~6.7%`) of regional tenants**: upgrades soak on `Canary Stamp` and `Stamp 01` for 24 hours before touching `Stamps 02..15`. |
| **Control-Plane & Quota Walls** | Hits single-cluster `etcd`/watch limits and single-subscription Azure ARM, Load Balancer, and Key Vault rate limits. | Each stamp sits in **its own Azure Subscription** (`azure-essentials` Module 08), scaling Azure quotas linearly without ceiling anxiety. |
| **Tenant Isolation Tiering** | Hard multi-tenancy shares one kernel/`kube-apiserver` across all customers. | Pooled multi-tenant stamps and dedicated single-tenant enterprise stamps deploy from the **exact same Bicep + Flux stamp blueprint**. |

How do you operate `15` to `50` stamp clusters without multiplying human toil by `50x`?
**Azure Kubernetes Fleet Manager** provides a managed multi-cluster **Fleet Hub** that automates the two hardest fleet workflows declaratively[^aks-fleet]:
1. **Staged Multi-Cluster Update Runs (`UpdateRun` + `ClusterUpdateStrategy`)**: Groups member `AKS` clusters by labels (`ring: canary`, `ring: prod-wave-1`, `ring: prod-wave-2`) and executes Kubernetes version and `NodeImage` upgrades sequentially across stages, enforcing automatic **`afterStageWaitSeconds` soak windows** (for example `86400s` = `24 hours`) and approval gates between waves.
2. **Declarative Resource Placement (`ClusterResourcePlacement`, `placement.kubernetes-fleet.io/v1`)**: Propagates platform-wide namespaces, `ValidatingAdmissionPolicy` rules, RBAC bindings, and `Flux` bootstrap configurations from the Fleet Hub to matching member clusters via `ClusterStagedUpdateStrategy`[^aks-fleet].

---

## 4. End-to-end synthesis: the `Meridian` AKS stamp architecture

Step back and see how every mechanism from Modules 01 through 10 fits together inside one **`Meridian`** regional stamp:

```text
[ Azure Front Door Premium ] ===(Private Link)===> [ Application Gateway for Containers (Gateway API) ]
                                                                |  (Flagger HTTPRoute Canary 5%->25%->100%)
STAMP SUBSCRIPTION (AKS Standard, 3 AZs, CNI Overlay + Cilium)  v
+------------------------------------------------------------------------------------------------------+
|  * System Pool (Tainted: CoreDNS + LocalDNS, Flux Extension, OTel Gateway, Fleet Agent)              |
|  * NAP / Karpenter User Pools (Ubuntu Chiseled .NET 10, PSA Restricted, Workload Identity UAMIs):    |
|      1. meridian-ingest-api (DATAS GC, no CPU limit, mem req==lim, 5s SIGTERM drain -> Event Hubs)   |
|      2. meridian-rule-engine (Headless gRPC RoundRobin, local NVMe RocksDB hydrated from ZRS Blob)   |
|      3. meridian-remediation-worker (KEDA Service Bus scaler + Graceful CancellationToken drain)     |
|      4. meridian-routing-controller (Native AOT C# KubernetesClient + LeaseLock + OwnerReferences)   |
+------------------------------------------------------------------------------------------------------+
          | Private Endpoints (Zero SNAT)                         | Customer Webhook Egress
          v                                                       v
[ Managed PaaS: Cosmos DB + PostgreSQL + Event Hubs + ZRS Blob ]  [ Subnet Azure NAT Gateway (~64K SNAT/IP) ]
```

Every layer reinforces the others: `AKS` runs stateless compute, low-latency derived NVMe caches, and event-driven workers with zero static secrets; Azure PaaS owns durable multi-AZ data; `Flux` and `Flagger` guard intra-stamp rollouts; and **Azure Kubernetes Fleet Manager** advances Kubernetes upgrades safely across cellular regional stamps.

---

## Before you move on

- **Export `.NET` telemetry via OpenTelemetry (`ActivitySource`, `IMeterFactory`, JSON `stdout`) through a `DaemonSet -> Gateway` collector pipeline**, keeping metric labels strictly low-cardinality and using **`kubectl debug` ephemeral containers (`dotnet-gcdump`)** on shell-less Chiseled pods.
- **Treat `AKS` Kubernetes and `NodeImage` upgrades as continuous maintenance** inside Planned Maintenance Windows, budgeting VNet IP and regional vCPU headroom for **`maxSurge`**.
- **Favor cellular Cluster-per-Stamp (`Subscription-per-Stamp`) over regional mega-clusters**, using **Azure Kubernetes Fleet Manager** (`UpdateRun` + `ClusterResourcePlacement`) to roll cluster upgrades and baseline policies across progressive soak rings.

Quick self-check before moving on: your organization runs `400` microservices for `6,000` enterprise tenants inside a single `2,200`-node `AKS` cluster in `East US 2`, adds `tenant_id` as a tag on `kestrel.server.request.duration`, and has postponed Kubernetes upgrades for `16 months` because node drains keep timing out and engineers fear a cluster-wide outage.
Outline a pragmatic **three-part Principal remediation plan** covering immediate observability stabilization, `PDB`/surge hygiene, and cellular stamp + Fleet Manager migration.
Keep [Module 11: Reference: Matrices, .NET + AKS Checklist, Limits, and Failure Modes](./11-reference.md) bookmarked for rapid architectural lookup, and test your mastery across all ten sections in [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md).

---

### Sources

[^dotnet-otel]: **Microsoft Learn, *.NET Observability with OpenTelemetry***: Built-in `ActivitySource`, `IMeterFactory`, structured logging, OTLP export, and metric cardinality best practices ([https://learn.microsoft.com/dotnet/core/diagnostics/observability-with-otel](https://learn.microsoft.com/dotnet/core/diagnostics/observability-with-otel)).
[^k8s-ephemeral-debug]: **Kubernetes Documentation, *Debugging Running Pods with Ephemeral Containers (`kubectl debug`)***: Attaching diagnostic containers to distroless/Chiseled pods via shared process namespaces ([https://kubernetes.io/docs/tasks/debug/debug-application/debug-running-pod/#ephemeral-container](https://kubernetes.io/docs/tasks/debug/debug-application/debug-running-pod/#ephemeral-container)).
[^aks-upgrade]: **Microsoft Learn, *Upgrade an AKS Cluster & Node Surge Upgrades***: Kubernetes minor version support lifecycle, auto-upgrade channels, Planned Maintenance Windows, and `maxSurge` quota tradeoffs ([https://learn.microsoft.com/azure/aks/upgrade-aks-cluster](https://learn.microsoft.com/azure/aks/upgrade-aks-cluster)).
[^aks-fleet]: **Microsoft Learn, *Azure Kubernetes Fleet Manager Overview & Staged Rollout Strategies***: Multi-cluster `UpdateRun` stages/soak waits and `ClusterResourcePlacement` (`placement.kubernetes-fleet.io/v1`) ([https://learn.microsoft.com/azure/kubernetes-fleet/overview](https://learn.microsoft.com/azure/kubernetes-fleet/overview)).
[^stamps]: **Microsoft Azure Architecture Center, *Deployment Stamps Pattern***: Cellular fault-domain isolation and subscription quota scaling ([https://learn.microsoft.com/azure/architecture/patterns/deployment-stamp](https://learn.microsoft.com/azure/architecture/patterns/deployment-stamp)).
