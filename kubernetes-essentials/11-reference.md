# 11: Reference: Matrices, .NET + AKS Checklist, Limits, and Failure Modes

Use this module as a rapid pre-review, pre-interview, or 2 AM live-site reference.
It consolidates the architectural selection matrices, production readiness checklist, platform scaling boundaries, and high-signal `AKS` + `.NET` failure modes from Modules 01 through 10.

---

## 1. Rapid architectural selection matrices

### Workload & Container Primitives ([Module 03](./03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md))

| Primitive | Reach For It When... | Avoid / Watch Out When... |
| --- | --- | --- |
| **`Deployment`** | Stateless ASP.NET Core APIs, gRPC backends, and `KEDA`-scaled queue workers. | Pods require sticky ordinal network names (`pod-0`) or dedicated per-replica block disks. |
| **`StatefulSet`** | Partitioned RocksDB/Lucene NVMe shards or quorum peers needing sticky ordinals + `volumeClaimTemplates`. | Unreachable worker nodes will **not** auto-evict `StatefulSet` pods without explicit node deletion/fencing. |
| **`DaemonSet`** | Node-wide agents (`Cilium`, CSI node plugins, OTel node collectors). | Application microservices (wastes resources on tiny/specialized nodes and couples scale to node count). |
| **`Job` / `CronJob`** | Run-to-completion schema backfills or scheduled maintenance (`concurrencyPolicy: Forbid`). | Non-idempotent jobs (node eviction or `backoffLimit` retries will run your code more than once). |
| **Native Sidecar (`initContainers` + `restartPolicy: Always`)** | OTel log/trace forwarders or auth proxies that must start *before* `.NET` and exit *after* `.NET` drains (GA K8s `1.33`). | Putting helpers in `.spec.containers`, which breaks startup order and hangs `batch/v1` `Job` completion. |

### AKS Networking, CNI & North-South Routing ([Module 04](./04-networking-azure-cni-gateway-api-and-snat.md))

| Component | Layer & Scope | Production Guidance on AKS |
| --- | --- | --- |
| **Azure CNI Overlay + Cilium** | Cluster L3/L4 + eBPF Dataplane | **Default for new AKS clusters**: private Pod CIDR prevents VNet IP exhaustion; eBPF replaces `iptables` chains and enforces `NetworkPolicy`. |
| **Flat Azure CNI (Dynamic IP)** | VNet-Routable Pod IPs | Only when peered VMs/appliances must address individual Pod IPs directly without NAT or Service VIPs. |
| **Headless Service (`clusterIP: None`)** | East-West DNS (`A`/`AAAA`) | Pair with `Grpc.Net.Client` `DnsResolverFactory` + `RoundRobinConfig` so `.NET` HTTP/2 streams balance across all scaled pods. |
| **AKS `LocalDNS`** | Node-Local DNS Cache | Cuts `ndots:5` lookup latency and skips Linux UDP `conntrack` entries (do not enable OSS `NodeLocal DNSCache` alongside `LocalDNS`). |
| **Gateway API + `AGC` (App Gateway for Containers)** | Regional Managed L7 Proxy | **Modern replacement for retired `ingress-nginx` and legacy `Ingress`**: routes directly to CNI Overlay Pod IPs; front globally with `Front Door` + `Private Link`. |
| **Envoy / Istio Gateway (App Routing)** | In-Cluster `Gateway API` Proxy | Choose when you prefer in-cluster Envoy L7 proxy control behind an Azure Internal Standard Load Balancer. |
| **Azure NAT Gateway** | Subnet Outbound `SNAT` | Pools `~64,512` SNAT ports/IP dynamically across nodes; combine with singleton `.NET` `SocketsHttpHandler` pooling. |

### Storage CSI vs Managed Azure PaaS ([Module 05](./05-storage-csi-configuration-and-stateful-boundaries.md))

| Option | Access & Durability | Best Fit | Critical Guardrail |
| --- | --- | --- | --- |
| **Managed PaaS (`PostgreSQL`, `Cosmos DB`, `Managed Redis`, `Blob`)** | Multi-AZ PaaS over `Private Link` | **All authoritative customer systems of record**, transactional state, and shared caches. | Keep state outside cluster upgrade blast radius; use `WorkloadIdentityCredential` singletons. |
| **Azure Disk CSI (`Premium_ZRS` / `StandardSSD_ZRS`)** | `ReadWriteOnce` (`RWO`) across 3 AZs | Single-writer persistent volumes that must reschedule across AZs when a zone fails. | Set `volumeBindingMode: WaitForFirstConsumer`; **`LRS` disks cannot attach across AZs.** |
| **Local Ephemeral NVMe (`Lsv3` / `Edsv5`)** | Node-Local (`< 100 us`) | Derived RocksDB/Lucene/vector shard caches hydrated from `ZRS` Blob Storage or `Event Hubs`. | Treat as disposable cache: node termination or `NAP` consolidation wipes local NVMe data. |
| **Azure Files CSI (`SMB` / `NFS v4.1`)** | `ReadWriteMany` (`RWX`) | Shared artifact dropboxes or legacy shared file trees. | **Never run SQLite, RocksDB, or transactional database WALs over SMB/NFS.** |

### Autoscaling, GitOps & Extensibility ([Modules 07](./07-scheduling-topology-disruption-and-autoscaling.md), [08](./08-packaging-gitops-and-progressive-delivery.md) & [09](./09-custom-resources-operators-and-csharp-controllers.md))

| Decision Area | Recommended Choice | When to Choose the Alternative |
| --- | --- | --- |
| **Pod Autoscaling** | **`KEDA`** (+ Entra Workload Identity) for queue/stream workers; **`HPA`** for synchronous CPU/RPS APIs. | Cap `KEDA` `maxReplicaCount` to `Event Hubs` partition count or downstream DB connection budget. |
| **Node Autoscaling** | **`AKS Node Autoprovisioning (NAP / Karpenter)`** + low-priority warm headroom pause pods. | Classic `Cluster Autoscaler` when strict fixed homogeneous VMSS node pools are required by policy. |
| **Manifests & GitOps** | **OCI `Helm` / `Kustomize` in `ACR`** pulled by **`Flux` AKS extension** (or **`Argo CD`**) + `Flagger`/`Argo Rollouts`. | Choose `Argo CD` when developer self-service UI topology visualization outweighs headless stamp simplicity. |
| **Cluster Extensibility** | **Plain `Deployment` + `.NET` `BackgroundService`** for business workflows; **`ValidatingAdmissionPolicy` (`CEL`)** for guardrails. | Write a **C# `KubernetesClient` Controller + `CRD`** only when reconciling Kubernetes topology primitives continuously. |

---

## 2. Canonical production `.NET` + AKS readiness checklist

Before approving a new `.NET` service for production `AKS`, verify all ten items:
1. **Image & Security Context**: Multi-stage Ubuntu Chiseled image (`-noble-chiseled`), pinned `@sha256` digest from private `ACR`, `USER $APP_UID` (`1654`), `ASPNETCORE_HTTP_PORTS=8080`, `automountServiceAccountToken: false`, `PSA` `restricted` (`readOnlyRootFilesystem: true`, `allowPrivilegeEscalation: false`, `capabilities: drop: ["ALL"]`, `seccompProfile: RuntimeDefault`), and `emptyDir: {}` mounted at `/tmp`.
2. **`cgroups v2` & `.NET` GC Sizing**: `.NET 9/10` `DATAS` enabled (or `DOTNET_GCDynamicAdaptationMode=1` on `.NET 8`), `requests.memory == limits.memory` (tuning `DOTNET_GCHeapHardLimitPercent` below `0x4B`/`75%` if heavy native buffers exist), accurate `requests.cpu` set, and tight `limits.cpu` omitted.
3. **Health Probes**: `startupProbe` protects cold JIT/cache initialization; `readinessProbe` gates `EndpointSlice` admission; `livenessProbe` runs **zero** external DB/Redis/HTTP checks (`Predicate = _ => false`).
4. **Zero-Drop `SIGTERM` Shutdown**: Readiness flips unready + delays Kestrel teardown by `~5s` inside `.NET` (no `/bin/sh` `preStop` on Chiseled images), `BackgroundService` honors `CancellationToken`, and `5s + HostOptions.ShutdownTimeout (30s) < terminationGracePeriodSeconds (45s)`.
5. **East-West & Outbound Networking**: Internal gRPC uses Headless Service + `DnsResolverFactory` (`RoundRobinConfig`); outbound HTTP uses `IHttpClientFactory` / singleton `SocketsHttpHandler` (`PooledConnectionLifetime`) + subnet `Azure NAT Gateway` + `Private Link`.
6. **Zero-Secret Identity**: `ServiceAccount` (`azure.workload.identity/client-id`) + Pod (`azure.workload.identity/use: "true"`) paired with a **DI Singleton `WorkloadIdentityCredential`**.
7. **Zone Topology & `PDB` Safety**: `replicas >= 3` spread via `topologySpreadConstraints` (`topology.kubernetes.io/zone`, `matchLabelKeys: [pod-template-hash]`) and a `PodDisruptionBudget` using `maxUnavailable: "25%"` + `unhealthyPodEvictionPolicy: AlwaysAllow`.
8. **Configuration Discipline**: No `subPath` on live-reloaded `ConfigMap`s; behavioral config rolled out via content-hashed immutable `ConfigMap`s.
9. **Observability**: OpenTelemetry `ActivitySource`, `IMeterFactory` (strictly low-cardinality tags: no `TenantId` or raw URLs), and structured JSON `stdout` logs.
10. **Progressive Delivery & Cellular Isolation**: Deployed via pull-based GitOps (`Flux`/`Argo CD`) with metric-gated canary promotion inside a subscription-isolated regional stamp.

---

## 3. Order-of-magnitude Kubernetes & AKS scaling boundaries

| Boundary | Default / Limit | Architectural Consequence |
| --- | --- | --- |
| **`etcd` Object Size Limit** | **`1 MiB` (`1.5 MiB` max request)** | Never store large tenant configs, blobs, or state snapshots in `ConfigMap`s, `Secret`s, or `CRD`s. |
| **Linux CFS Quota Window** | **`100 ms` (`100000 us` `cpu.max`)** | `limits.cpu: 500m` gives `50 ms` across *all* threads per `100 ms`; `8` threads burn it in `6.25 ms` and stall `93.75 ms`. |
| **`.NET` Container Heap Limit** | **`75%` of `limits.memory`** | Leaves `25%` for JIT, stacks, Kestrel/gRPC native buffers, and `tmpfs`; lower `DOTNET_GCHeapHardLimitPercent` for heavy native libs. |
| **`.NET` `ShutdownTimeout` vs K8s Grace** | **`.NET` `30s` / K8s `30s` default** | Defaults tie. Adding a `5s` drain delay without raising `terminationGracePeriodSeconds` (`45s`) causes `SIGKILL` (`137`) mid-drain. |
| **`EndpointSlice` Capacity** | **`100` endpoints per slice** | Scales cleanly to thousands of pods without legacy monolithic `Endpoints` watch amplification. |
| **`CoreDNS` `ndots` Threshold** | **`ndots:5` (`3` search domains)** | External Azure FQDNs (`3` dots) trigger `4` search-path misses (`8` `A`/`AAAA` queries) unless cached by **`LocalDNS`**. |
| **`HPA` Scale-Down Window** | **`300 seconds` (`5 min`)** | Prevents replica flapping on brief traffic dips; `NAP` (Karpenter) VM scale-up still takes `~45-90s` without warm pause pods. |
| **AKS Control-Plane SLA & Scale** | **`99.95%` (AZ Standard/Premium), `5,000` nodes** | Prefer `15 x 200-node` cellular stamp clusters over one `3,000-node` cluster to cap blast radius and subscription quotas. |
| **K8s Community Support Window** | **`3` minor versions (~`12-14` months)** | Automate upgrades via `Fleet Manager` staged `UpdateRun`s (or pay for `AKS Premium` 24-month `AKSLongTermSupport`). |

---

## 4. High-signal AKS + `.NET` production failure modes & fixes

| 2 AM Production Symptom | Underlying Kubernetes / `.NET` / Azure Root Cause | Architectural Fix |
| --- | --- | --- |
| **High p99 latency (`150ms+`) while node CPU is `25%` and pod avg CPU is `40%`** | Tight `limits.cpu` triggers Linux `cgroups v2` `cpu.max` `100ms` CFS throttling across parallel `.NET`/GC threads (`nr_throttled`). | Remove `limits.cpu` (or widen `4x-8x`), keep accurate `requests.cpu`, and rely on `.NET 9/10` `DATAS` ([Module 02](./02-containers-cgroups-and-dotnet-runtime-mechanics.md)). |
| **Pod restarts with `Exit Code 137` (`OOMKilled`) while `.NET` GC heap is only `65%`** | Managed heap (`<= 75%`) + unmanaged buffers (OpenSSL, gRPC, ImageSharp) or `emptyDir: { medium: Memory }` exceeded `limits.memory`. | Set `requests.memory == limits.memory`, move scratch off `Memory` `emptyDir`, and lower `DOTNET_GCHeapHardLimitPercent` (`e.g., 0x3C`) ([Modules 02](./02-containers-cgroups-and-dotnet-runtime-mechanics.md) & [05](./05-storage-csi-configuration-and-stateful-boundaries.md)). |
| **Brief `502 Bad Gateway` / `ECONNRESET` spike on every rolling deployment** | `SIGTERM` closes Kestrel before `EndpointSlice` removal finishes propagating to Cilium / `AGC` (or `/bin/sh` `preStop` fails on Chiseled). | Flip readiness to `503` and delay Kestrel stop by `5s` in C#, with `terminationGracePeriodSeconds: 45` ([Module 03](./03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md)). |
| **10-second Redis/SQL blip restarts all `60` API pods simultaneously** | `livenessProbe` queries downstream Redis/SQL; transient timeout triggers `kubelet` container restarts and a cold-JIT thundering herd. | Make `/healthz/live` strictly local (`Predicate = _ => false`); keep readiness checks scoped to pod warm state ([Module 03](./03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md)). |
| **`batch/v1` `Job` never marks `Completed` after `.NET` console app exits `0`** | Helper log/OTel sidecar was placed in `.spec.containers` instead of native sidecars. | Move sidecar to `.spec.initContainers` with `restartPolicy: Always` (GA K8s `1.33`) ([Module 03](./03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md)). |
| **`HPA` scales `.NET` gRPC server `2 -> 16` pods, but `14` new pods sit at `0%` CPU** | `ClusterIP` balances L4 TCP connections; caller's `SocketsHttpHandler` multiplexes all HTTP/2 streams onto the original `2` TCP sockets. | Switch to a **Headless Service (`clusterIP: None`)** + `Grpc.Net.Client` `DnsResolverFactory` (`RoundRobinConfig`) ([Module 04](./04-networking-azure-cni-gateway-api-and-snat.md)). |
| **Outbound HTTPS calls fail with `SocketException` on 1 node while other nodes work** | Per-request `HttpClient` churn exhausted that single VM's static Load Balancer `SNAT` port bucket. | Use singleton `SocketsHttpHandler` / `IHttpClientFactory` + attach subnet **Azure NAT Gateway** + `Private Link` ([Module 04](./04-networking-azure-cni-gateway-api-and-snat.md)). |
| **`StatefulSet` pod stuck in `ContainerCreating` (`node affinity conflict`) during AZ 1 outage** | Backing `PVC` used `Premium_LRS` pinned to `AZ 1` and cannot attach to surviving nodes in `AZ 2` or `AZ 3`. | Use **`Premium_ZRS` / `StandardSSD_ZRS`** with `WaitForFirstConsumer` (or app-level cross-AZ replication) ([Module 05](./05-storage-csi-configuration-and-stateful-boundaries.md)). |
| **`ConfigMap` updated in Git/cluster, but `.NET` `IOptionsMonitor` never fires** | Volume mount used `subPath: appsettings.json`, binding the old inode and bypassing `kubelet`'s `..data` symlink swap. | Mount the whole config directory (`/mnt/config`) or roll out content-hashed immutable `ConfigMap`s ([Module 05](./05-storage-csi-configuration-and-stateful-boundaries.md)). |
| **Entra ID returns `HTTP 429` or pods fail auth intermittently under load** | Code instantiates `new DefaultAzureCredential()` per request instead of reusing MSAL's singleton cache, or omitted `azure.workload.identity/use: "true"`. | Add fail-close pod label and register **`WorkloadIdentityCredential` as a DI Singleton** ([Module 06](./06-identity-rbac-pod-security-and-workload-identity.md)). |
| **AKS node upgrade fails with `Eviction API: Cannot evict pod as it would violate PDB`** | `PDB` has `minAvailable: "100%"`, `maxUnavailable: 0`, `replicas: 1` + `minAvailable: 1`, or stuck `CrashLoopBackOff` pods. | Run `replicas >= 3`, set `maxUnavailable: "25%"`, and set `unhealthyPodEvictionPolicy: AlwaysAllow` ([Module 07](./07-scheduling-topology-disruption-and-autoscaling.md)). |
| **Custom C# controller pegs `kube-apiserver` CPU in an infinite watch loop** | `CRD` omitted `subresources: { status: {} }` or controller updates labels/spec on every event without checking `observedGeneration == generation`. | Enable `/status` subresource, update via `ReplaceNamespacedCustomObjectStatusAsync`, and gate on `metadata.generation` ([Module 09](./09-custom-resources-operators-and-csharp-controllers.md)). |

---

## 5. Official documentation links

1. **Kubernetes Concepts & API Reference (`resourceVersion`, `APF`, Probes, Sidecars)**: [https://kubernetes.io/docs/concepts/](https://kubernetes.io/docs/concepts/)
2. **AKS Core Concepts, Pricing Tiers (`Standard`/`Premium`), and `AKS Automatic`**: [https://learn.microsoft.com/azure/aks/core-aks-concepts](https://learn.microsoft.com/azure/aks/core-aks-concepts)
3. **`.NET` Garbage Collection (`DATAS` & `GCHeapHardLimit` in Containers)**: [https://learn.microsoft.com/dotnet/standard/garbage-collection/datas](https://learn.microsoft.com/dotnet/standard/garbage-collection/datas)
4. **Ubuntu Chiseled `.NET` Container Images & Rootless Port `8080`**: [https://learn.microsoft.com/dotnet/core/whats-new/dotnet-8/containers](https://learn.microsoft.com/dotnet/core/whats-new/dotnet-8/containers)
5. **Kubernetes Native Sidecar Containers (`restartPolicy: Always`)**: [https://kubernetes.io/docs/concepts/workloads/pods/sidecar-containers/](https://kubernetes.io/docs/concepts/workloads/pods/sidecar-containers/)
6. **gRPC Client-Side Load Balancing in `.NET` (`DnsResolverFactory`)**: [https://learn.microsoft.com/aspnet/core/grpc/loadbalancing](https://learn.microsoft.com/aspnet/core/grpc/loadbalancing)
7. **Azure CNI Powered by Cilium & `LocalDNS` in AKS**: [https://learn.microsoft.com/azure/aks/azure-cni-powered-by-cilium](https://learn.microsoft.com/azure/aks/azure-cni-powered-by-cilium)
8. **Kubernetes `Gateway API` (`v1`) & `ingress-nginx` Retirement Notice**: [https://gateway-api.sigs.k8s.io/](https://gateway-api.sigs.k8s.io/) · [https://kubernetes.io/blog/2025/11/11/ingress-nginx-retirement/](https://kubernetes.io/blog/2025/11/11/ingress-nginx-retirement/)
9. **Application Gateway for Containers (`AGC`) on AKS**: [https://learn.microsoft.com/azure/application-gateway/for-containers/overview](https://learn.microsoft.com/azure/application-gateway/for-containers/overview)
10. **AKS Storage Options & `ZRS` CSI Drivers**: [https://learn.microsoft.com/azure/aks/csi-storage-drivers](https://learn.microsoft.com/azure/aks/csi-storage-drivers)
11. **Microsoft Entra Workload ID with AKS & `Azure.Identity` Best Practices**: [https://learn.microsoft.com/azure/aks/workload-identity-overview](https://learn.microsoft.com/azure/aks/workload-identity-overview)
12. **AKS Scaling (`KEDA` Add-on & Node Autoprovisioning `NAP`/Karpenter)**: [https://learn.microsoft.com/azure/aks/node-auto-provisioning](https://learn.microsoft.com/azure/aks/node-auto-provisioning)
13. **GitOps `Flux v2` Extension on AKS**: [https://learn.microsoft.com/azure/azure-arc/kubernetes/conceptual-gitops-flux2](https://learn.microsoft.com/azure/azure-arc/kubernetes/conceptual-gitops-flux2)
14. **Kubernetes `ValidatingAdmissionPolicy` (`CEL`) & CRD Validation Rules**: [https://kubernetes.io/docs/reference/access-authn-authz/validating-admission-policy/](https://kubernetes.io/docs/reference/access-authn-authz/validating-admission-policy/)
15. **Official Kubernetes Client for C# (`kubernetes-client/csharp`)**: [https://github.com/kubernetes-client/csharp](https://github.com/kubernetes-client/csharp)
16. **Azure Kubernetes Fleet Manager (Staged Update Runs & Resource Placement)**: [https://learn.microsoft.com/azure/kubernetes-fleet/overview](https://learn.microsoft.com/azure/kubernetes-fleet/overview)
