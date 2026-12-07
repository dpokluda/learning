# Kubernetes Essentials for Azure & .NET Engineers

A concise, self-paced guide to designing, operating, and troubleshooting production Kubernetes systems on Azure Kubernetes Service (`AKS`) with C# and `.NET`.
Written for Senior, Staff, and Principal software engineers who run distributed cloud services on Azure, lead architecture reviews, or diagnose high-stakes production incidents.
Eleven modules (ten focused narrative chapters plus a consolidated reference) paired with a ten-section companion of active-recall prompts and realistic architecture, manifest-review, and 2 AM incident scenarios with complete model answers.

**Start reading:** [`00-START-HERE.md`](./00-START-HERE.md) · **Setup note:** [`SETUP.md`](./SETUP.md)

---

## Purpose and scope

This guide is the **Kubernetes and `.NET` runtime companion** to [`../azure-essentials/`](../azure-essentials/) and [`../principal-software-engineer/`](../principal-software-engineer/).
Where `principal-software-engineer` establishes vendor-neutral distributed-systems theory and `azure-essentials` maps cloud architectures across the broader Azure platform, this book zooms into what actually happens inside an `AKS` cluster when Linux kernel namespaces, `cgroups v2`, `etcd` watch streams, eBPF dataplanes, and the `.NET 8/9/10` runtime interact under production load.

This book is deliberately **not** an encyclopedic `kubectl` CLI cheat sheet, a beginner Docker tutorial, or a deep dive into full service-mesh Envoy internals.
Instead, every chapter focuses on the mechanisms and failure boundaries that matter at Principal scope: level-triggered reconciliation and optimistic concurrency, `cgroups v2` CPU throttling versus `OOMKilled` exits alongside `.NET` `DATAS` garbage collection, native sidecar lifecycles and zero-drop `SIGTERM` connection draining in Kestrel, `Azure CNI Overlay` with Cilium and `Gateway API` (following community `ingress-nginx` retirement), `ZRS` CSI storage versus managed Azure PaaS, Entra Workload Identity Federation, three-layer autoscaling (`HPA`, `KEDA`, and `NAP`/Karpenter), pull-based GitOps, custom C# controllers using `KubernetesClient`, and cellular multi-cluster stamps with Azure Kubernetes Fleet Manager.

## What you will be able to do

By the end of this guide you will be able to reason from first principles about how Kubernetes, `AKS`, and `.NET` behave together during normal traffic, rolling deployments, zonal failovers, and resource contention.
Specifically, you will be able to explain how `kube-apiserver`, `etcd` `resourceVersion` concurrency, and shared informers preserve static stability when control planes blip; size pod `requests` and `limits` so `.NET` `DATAS` GC, `GCHeapHardLimit`, and ThreadPool hill-climbing avoid artificial CPU throttling and `Exit Code 137` evictions; wire ASP.NET Core `HealthChecks`, `preStop` hooks, and `BackgroundService` cancellation to eliminate rolling-update `502`s; select cleanly across `Azure CNI Overlay`, Cilium eBPF policies, `Gateway API` (`Application Gateway for Containers` / Envoy), and `Azure NAT Gateway`; decide what state belongs on `ZRS` Azure Disks versus `Cosmos DB`, `PostgreSQL`, or `Managed Redis`; enforce zero-secret pod auth with Entra Workload Identity and `Restricted` Pod Security Admission; coordinate `HPA`, `KEDA`, `PDB`s, and `NAP` (Karpenter) without node-drain deadlocks; structure OCI Helm/Kustomize GitOps pipelines with `Flux` or `Argo CD`; judge when to build (and when to refuse to build) a custom Operator in C#; and operate cellular cluster-per-stamp fleets safely with OpenTelemetry and Azure Kubernetes Fleet Manager.

## Prerequisites

For a first encounter with Pods, Deployments, and Services, start with [Kubernetes Foundations](../cloud-foundations/kubernetes/README.md). It follows a container image all the way to a running service and a rolling update.

You should be comfortable with C# / ASP.NET Core (`IHostedService`, dependency injection, async/await, `HttpClient`) and distributed-systems fundamentals.
Prior familiarity with Azure concepts helps, and chapters cross-link directly to [`../azure-essentials/`](../azure-essentials/) and [`../principal-software-engineer/`](../principal-software-engineer/) whenever deeper background is useful, though this book reads completely standalone.

No local Kubernetes cluster, Docker runtime, `.NET` SDK build, or Azure subscription is required; see [`SETUP.md`](./SETUP.md).

## Module index

Time estimates assume active reading, tracing the ASCII lifecycle diagrams, YAML manifests, and C# code listings, checking cited primary documentation where curious, and completing both Part A (active recall) and Part B (design and troubleshooting scenarios) in [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md).
If you read the chapters straight through without writing out the exercises, expect roughly half the time (~6.5 to 7 hours total).

### Part I: Architecture, Container Physics, and the .NET Runtime

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| 01 | [Architecture, control plane, and reconciliation](./01-architecture-control-plane-and-reconciliation.md) | `kube-apiserver`, `etcd` Raft MVCC & `resourceVersion`, informers/bookmarks, `APF`, static stability, and AKS Standard/Premium tiers | 1.25 h |
| 02 | [Containers, cgroups v2, and .NET runtime mechanics](./02-containers-cgroups-and-dotnet-runtime-mechanics.md) | OCI layers, `cgroups v2` (`cpu.max` vs `memory.max` `137`), QoS classes, `.NET 8/9/10` `DATAS` & `GCHeapHardLimit`, Chiseled images, R2R vs AOT | 1.5 h |
| 03 | [Pod lifecycle, workloads, probes, and graceful shutdown](./03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md) | Native sidecars (`restartPolicy: Always`), workload controllers, ASP.NET Core `HealthChecks`, and solving the `SIGTERM` vs `EndpointSlice` race | 1.25 h |

**Part I subtotal: 4.0 hours.**

### Part II: AKS Networking, Stateful Boundaries, and Zero-Trust Security

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| 04 | [Networking, Azure CNI, Gateway API, and SNAT](./04-networking-azure-cni-gateway-api-and-snat.md) | Services, `EndpointSlices`, headless `.NET` gRPC L7 balancing, `LocalDNS`, `CNI Overlay` + Cilium, `Gateway API` (`AGC`), and `NAT Gateway` SNAT | 1.5 h |
| 05 | [Storage, CSI, configuration, and stateful boundaries](./05-storage-csi-configuration-and-stateful-boundaries.md) | `ConfigMap`/`Secret` symlink swaps (`subPath` trap), `Azure Disk` (`ZRS` vs `LRS`) & `Azure Files` CSI, `emptyDir` tmpfs, and AKS state vs Azure PaaS | 1.25 h |
| 06 | [Identity, RBAC, Pod Security, and Workload Identity](./06-identity-rbac-pod-security-and-workload-identity.md) | Entra K8s RBAC, `Restricted` PSA, Entra Workload Identity OIDC federation (`WorkloadIdentityCredential` singleton), Key Vault CSI vs envelope crypto | 1.25 h |

**Part II subtotal: 4.0 hours.**

### Part III: Scheduling, Extensibility, GitOps, and Multi-Stamp Operations

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| 07 | [Scheduling, topology, disruption, and autoscaling](./07-scheduling-topology-disruption-and-autoscaling.md) | `System`/`User`/`Spot` pools, `topologySpreadConstraints`, `PDB` drain traps, and 3-layer scaling (`HPA`, `KEDA` + Workload ID, `NAP`/Karpenter) | 1.25 h |
| 08 | [Packaging, GitOps, and progressive delivery](./08-packaging-gitops-and-progressive-delivery.md) | OCI `Helm` vs `Kustomize`, pull-based GitOps (`Flux` AKS extension / `Argo CD`), zero-cluster-credential CI, and metric-gated canary/blue-green | 1.25 h |
| 09 | [Custom resources, Operators, and C# controllers](./09-custom-resources-operators-and-csharp-controllers.md) | When *not* to write an Operator, `CRD` CEL validation, `status`/`finalizers`, `Lease` election, C# `KubernetesClient` loops, and `ValidatingAdmissionPolicy` | 1.5 h |
| 10 | [Observability, AKS upgrades, and multi-cluster stamps](./10-observability-aks-upgrades-and-multi-cluster-stamps.md) | `.NET` OpenTelemetry & collector topologies, `kubectl debug` on Chiseled pods, cluster-per-stamp architecture, AKS surge upgrades, and Fleet Manager | 1.25 h |

**Part III subtotal: 5.25 hours.**

### Reference

| # | Module | Core focus | Time |
| --- | --- | --- | --- |
| 11 | [Reference: matrices, .NET + AKS checklist, limits, and failure modes](./11-reference.md) | Rapid selection matrices, canonical `.NET` + AKS readiness checklist, scaling limits, and 2 AM failure modes & fixes | N/A |

**Total: 13.25 hours (roughly 12 to 14 hours of active study with exercises, or ~6.5 to 7 hours reading only; at 1 hour per weeknight, you will finish in just under three weeks).**

## The exercise companion

Every teaching chapter (`01` through `10`) has a matching section in [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md) and complete worked model answers in [`exercises/ANSWER-BOOK.md`](./exercises/ANSWER-BOOK.md):
- **Part A (Active Recall)**: Five sharp conceptual questions per chapter (`50` total) testing whether you can explain core Kubernetes, `AKS`, and `.NET`-in-containers mechanics from memory.
- **Part B (Design, Review & Troubleshooting Scenarios)**: Two Principal-grade scenarios per chapter (`20` total) combining architecture tradeoffs, Kubernetes YAML / C# lifecycle code reviews, and 2 AM production incident diagnoses.

Read [`exercises/00-HOW-TO-USE.md`](./exercises/00-HOW-TO-USE.md) for the recommended three-step practice loop.

## Suggested pacing

1. **Three-Week Thorough Weeknight Track (~4.5 hours/week)**: Complete three to four modules per week (Part I in Week 1, Part II in Week 2, Part III plus [`11-reference.md`](./11-reference.md) in Week 3), writing out both Part A and Part B answers before checking [`exercises/ANSWER-BOOK.md`](./exercises/ANSWER-BOOK.md). Give extra time to Modules `02` (`.NET` GC/cgroups), `04` (`CNI` + `Gateway API`), and `09` (C# controllers).
2. **One-Week Intensive Architecture Prep (~2 hours/day)**: Cover two modules per day over five days (`01-02`, `03-04`, `05-06`, `07-08`, `09-10`), answering Part A verbally and sketching bullet outlines for each Part B scenario.
3. **Weekend Survey & Gap Fill (~6.5 hours, reading only)**: Read [`00-START-HERE.md`](./00-START-HERE.md) and Modules `01` through `10` straight through, using each chapter's `Before you move on` prompt as your verbal checkpoint, or jump directly to specific production concerns (`Module 02` for `OOMKilled`/throttling, `Module 03` for zero-downtime rollouts, `Module 06` for Workload Identity, `Module 10` for multi-cluster stamps).

## Sources and public-corpus notice

All technical claims, API versions, runtime defaults, and operational limits in this guide are grounded exclusively in authoritative public sources: official Kubernetes documentation and enhancement proposals (`kubernetes.io`), Microsoft Learn documentation for `AKS`, `.NET 8/9/10`, and Azure (`learn.microsoft.com`), CNCF project documentation (`Gateway API`, `Cilium`, `KEDA`, `Flux`, `Argo`, `OpenTelemetry`), and versioned open-source client code (`kubernetes-client/csharp`).
Code and YAML listings are original pedagogical examples adapted for the synthetic `Meridian` platform rather than verbatim redistributions of third-party material.

## License

Content in this directory is provided under the repository's [LICENSE](../LICENSE).
