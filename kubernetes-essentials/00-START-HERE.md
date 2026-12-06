# 00: Start Here

Most engineers first encounter Kubernetes as a pile of YAML files that sit between their C# `Dockerfile` and a running URL.
At Senior and Principal levels, treating Kubernetes as YAML plumbing stops working.
The hardest production incidents and architecture debates sit precisely at the seams between layers: why a `.NET` API pod gets `OOMKilled` (`Exit Code 137`) at 60% managed heap utilization, why setting tight CPU `limits` inflates p99 tail latency on a 32-core node that is 70% idle, why rolling deployments drop 0.5% of in-flight requests even when `readinessProbe` is green, or when a team's proposed custom Kubernetes Operator should be rejected in favor of a plain `Deployment` and `BackgroundService`.

The organizing idea of this book is **level-triggered reconciliation meeting Linux container physics and managed cloud infrastructure**.
Every Kubernetes component watches desired state (`spec`), compares it to observed reality (`status`), and drives the delta toward zero without assuming messages arrive once or components stay up continuously.
Once you understand how that control loop interacts with Linux `cgroups v2`, the `.NET` Garbage Collector and ThreadPool, Azure's software-defined networking and storage planes, and cellular multi-stamp deployment topologies, Kubernetes stops feeling like magic or ceremony and starts reading like a clean, predictable distributed system.

## How this guide pairs with sibling books in this repository

You can read this course completely standalone, or pair it with two sibling guides in this repository:
- **[`../principal-software-engineer/`](../principal-software-engineer/)**: Develops vendor-neutral distributed-systems theory from first principles (`Raft` consensus, leases and fencing tokens, L4/L7 proxies, OIDC workload identity, envelope encryption, cellular control/data plane separation, and OpenTelemetry SLO burn rates).
- **[`../azure-essentials/`](../azure-essentials/)**: Covers broader Azure cloud architecture (`ACA` vs `AKS` selection, `Front Door` and `Private Link`, `Entra ID` and `Key Vault`, `Blob Storage`/`PostgreSQL`/`Managed Redis`/`Cosmos DB`, `Event Hubs`/`Service Bus`, and subscription-per-stamp `Safe Deployment Practices`).
- **`kubernetes-essentials` (this book)**: Dives inside the `AKS` cluster boundary to connect Kubernetes internals, Azure CNI/CSI/Workload Identity/Fleet Manager integrations, and C#/`.NET` runtime mechanics.

## How the modules are organized

The ten teaching modules progress from single-cluster control-plane and container mechanics outward to networking, state, zero-trust security, autoscaling, GitOps, custom C# controllers, and multi-cluster cellular operations.
Time estimates assume active reading plus completing each module's active-recall and scenario exercises in [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md) (expect ~6.5 to 7 hours for reading alone).

### Part I: Architecture, Container Physics, and the .NET Runtime

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| [01](./01-architecture-control-plane-and-reconciliation.md) | Architecture, control plane, and reconciliation | `kube-apiserver`, `etcd` Raft MVCC & `resourceVersion`, informers/bookmarks, `APF`, static stability, and AKS Standard/Premium tiers | 1.25 h |
| [02](./02-containers-cgroups-and-dotnet-runtime-mechanics.md) | Containers, cgroups v2, and .NET runtime mechanics | OCI layers, `cgroups v2` (`cpu.max` vs `memory.max` `137`), QoS classes, `.NET 8/9/10` `DATAS` & `GCHeapHardLimit`, Chiseled images, R2R vs AOT | 1.5 h |
| [03](./03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md) | Pod lifecycle, workloads, probes, and graceful shutdown | Native sidecars (`restartPolicy: Always`), workload controllers, ASP.NET Core `HealthChecks`, and solving the `SIGTERM` vs `EndpointSlice` race | 1.25 h |

**Part I subtotal: 4.0 hours.**

### Part II: AKS Networking, Stateful Boundaries, and Zero-Trust Security

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| [04](./04-networking-azure-cni-gateway-api-and-snat.md) | Networking, Azure CNI, Gateway API, and SNAT | Services, `EndpointSlices`, headless `.NET` gRPC L7 balancing, `LocalDNS`, `CNI Overlay` + Cilium, `Gateway API` (`AGC`), and `NAT Gateway` SNAT | 1.5 h |
| [05](./05-storage-csi-configuration-and-stateful-boundaries.md) | Storage, CSI, configuration, and stateful boundaries | `ConfigMap`/`Secret` symlink swaps (`subPath` trap), `Azure Disk` (`ZRS` vs `LRS`) & `Azure Files` CSI, `emptyDir` tmpfs, and AKS state vs Azure PaaS | 1.25 h |
| [06](./06-identity-rbac-pod-security-and-workload-identity.md) | Identity, RBAC, Pod Security, and Workload Identity | Entra K8s RBAC, `Restricted` PSA, Entra Workload Identity OIDC federation (`WorkloadIdentityCredential` singleton), Key Vault CSI vs envelope crypto | 1.25 h |

**Part II subtotal: 4.0 hours.**

### Part III: Scheduling, Extensibility, GitOps, and Multi-Stamp Operations

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| [07](./07-scheduling-topology-disruption-and-autoscaling.md) | Scheduling, topology, disruption, and autoscaling | `System`/`User`/`Spot` pools, `topologySpreadConstraints`, `PDB` drain traps, and 3-layer scaling (`HPA`, `KEDA` + Workload ID, `NAP`/Karpenter) | 1.25 h |
| [08](./08-packaging-gitops-and-progressive-delivery.md) | Packaging, GitOps, and progressive delivery | OCI `Helm` vs `Kustomize`, pull-based GitOps (`Flux` AKS extension / `Argo CD`), zero-cluster-credential CI, and metric-gated canary/blue-green | 1.25 h |
| [09](./09-custom-resources-operators-and-csharp-controllers.md) | Custom resources, Operators, and C# controllers | When *not* to write an Operator, `CRD` CEL validation, `status`/`finalizers`, `Lease` election, C# `KubernetesClient` loops, and `ValidatingAdmissionPolicy` | 1.5 h |
| [10](./10-observability-aks-upgrades-and-multi-cluster-stamps.md) | Observability, AKS upgrades, and multi-cluster stamps | `.NET` OpenTelemetry & collector topologies, `kubectl debug` on Chiseled pods, cluster-per-stamp architecture, AKS surge upgrades, and Fleet Manager | 1.25 h |

**Part III subtotal: 5.25 hours.**

### Reference

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| [11](./11-reference.md) | Reference: matrices, .NET + AKS checklist, limits, and failure modes | Rapid selection matrices, canonical `.NET` + AKS readiness checklist, scaling limits, and 2 AM failure modes & fixes | N/A |

**Total: 13.25 hours (roughly 12 to 14 hours with exercises, or ~6.5 to 7 hours reading only).**

## If you only have 30 minutes

If an architecture review, postmortem, or Principal interview is starting in half an hour:
1. Scan the **Canonical Production `.NET` + AKS Readiness Checklist** and **Production Failure Modes & Fixes** in [Module 11](./11-reference.md) (10 minutes).
2. Read the `cgroups v2` + `.NET` `DATAS` memory/CPU sizing section in [Module 02](./02-containers-cgroups-and-dotnet-runtime-mechanics.md) and the `SIGTERM` graceful-drain timeline in [Module 03](./03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md) (10 minutes).
3. Review the `Before you move on` recaps at the end of [Module 04 (Networking & Gateway API)](./04-networking-azure-cni-gateway-api-and-snat.md), [Module 06 (Workload Identity)](./06-identity-rbac-pod-security-and-workload-identity.md), [Module 07 (Autoscaling & PDBs)](./07-scheduling-topology-disruption-and-autoscaling.md), and [Module 10 (Multi-Cluster Stamps)](./10-observability-aks-upgrades-and-multi-cluster-stamps.md) (10 minutes).

## Running example: the `Meridian` regional AKS data plane

To keep abstract primitives grounded in real production constraints, all ten modules follow the same synthetic B2B cloud platform introduced in `azure-essentials`: **`Meridian`**, a multi-region, multi-tenant operational telemetry, rule evaluation, and automated remediation SaaS on Azure.
Inside each cellular regional stamp (one dedicated Azure Subscription per stamp, serving `2,500` enterprise workspaces across Availability Zones `1`, `2`, and `3`), Meridian runs a zone-redundant `AKS` cluster hosting four core C#/`.NET` workloads:
1. **`meridian-ingest-api`**: High-QPS ASP.NET Core HTTPS endpoints fronted by `Application Gateway for Containers` (`Gateway API`) that authenticate tenants, batch raw telemetry, and append to `Event Hubs`.
2. **`meridian-rule-engine`**: Internal gRPC `.NET` services holding warm in-memory tenant policy snapshots and local NVMe rule indexes, balanced via client-side L7 gRPC pooling.
3. **`meridian-remediation-worker`**: `.NET` `BackgroundService` processors draining `Event Hubs` partitions and `Service Bus` `Peek-Lock` queues, scaled elastically by `KEDA` using Entra Workload Identity.
4. **`meridian-routing-controller`**: A focused, single-leader C# Kubernetes controller (`KubernetesClient`) reconciling `TenantRoute` custom resources for enterprise isolated workspaces, deployed alongside application manifests via `Flux` GitOps and orchestrated across regional stamps by **Azure Kubernetes Fleet Manager**.

## Source authority tiers

Throughout the footnotes, pay attention to three distinct tiers of technical evidence:
1. **Normative Specifications & Contracts**: Upstream Kubernetes API specifications (`kubernetes.io`), `Gateway API` standards, OCI image/runtime specs, and Linux kernel `cgroups v2` contracts.
2. **Versioned Implementation Behavior**: Specific runtime and cloud behavior at named versions, including `AKS` (`CNI Overlay`, `Cilium`, `NAP`, `LocalDNS`, `Fleet Manager`), `.NET 8/9/10` (`DATAS`, `GCHeapHardLimit`, `SocketsHttpHandler`), and `kubernetes-client/csharp`. Implementation defaults evolve across releases, so chapters state exact version boundaries (for example, `DATAS` opt-in in `.NET 8` versus default in `.NET 9+`, and native sidecars stable in Kubernetes `1.33`).
3. **Architectural Guidance & Operational Patterns**: Microsoft Azure Well-Architected Framework recommendations, Deployment Stamps patterns, and CNCF ecosystem practices (`KEDA`, `Flux`, `Argo CD`, `OpenTelemetry`).

## How to read actively

Read each section asking what invariant fails if you remove the mechanism being described.
After finishing each module, close the chapter, open [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md), and answer the five recall questions and two design/incident scenarios in your own words before checking [`exercises/ANSWER-BOOK.md`](./exercises/ANSWER-BOOK.md).

Begin with [Module 01: Architecture, Control Plane, and Reconciliation](./01-architecture-control-plane-and-reconciliation.md).
