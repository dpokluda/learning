# Exercise Companion: Sections 01 to 10

> Read [`00-HOW-TO-USE.md`](./00-HOW-TO-USE.md) first.
> Work through **Part A** and **Part B** with the module closed before checking [`ANSWER-BOOK.md`](./ANSWER-BOOK.md).

## Section Index

| Section | Module | Core Principal skill practiced |
| --- | --- | --- |
| [Section 01](#section-01-architecture-control-plane-and-reconciliation) | [01 Architecture & Reconciliation](../01-architecture-control-plane-and-reconciliation.md) | Control/data-plane static stability, `etcd` `resourceVersion` concurrency, informers/bookmarks, and `APF` |
| [Section 02](#section-02-containers-cgroups-v2-and-net-runtime-mechanics) | [02 Containers, cgroups & .NET](../02-containers-cgroups-and-dotnet-runtime-mechanics.md) | `cgroups v2` `cpu.max` vs `memory.max` (`137`), `.NET 8/9/10` `DATAS` & `GCHeapHardLimit`, Chiseled images |
| [Section 03](#section-03-pod-lifecycle-workloads-probes-and-graceful-shutdown) | [03 Lifecycle, Probes & Shutdown](../03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md) | Native sidecars (`restartPolicy: Always`), ASP.NET Core `HealthChecks`, and zero-drop `SIGTERM` draining |
| [Section 04](#section-04-networking-azure-cni-gateway-api-and-snat) | [04 Networking, CNI & Gateway API](../04-networking-azure-cni-gateway-api-and-snat.md) | Headless `.NET` gRPC balancing, `LocalDNS`, `CNI Overlay` + Cilium, `Gateway API` (`AGC`), and `SNAT` |
| [Section 05](#section-05-storage-csi-configuration-and-stateful-boundaries) | [05 Storage, CSI & Stateful State](../05-storage-csi-configuration-and-stateful-boundaries.md) | `ConfigMap` `subPath` trap, `emptyDir` tmpfs, `ZRS` vs `LRS` CSI disks, and AKS state vs Azure PaaS |
| [Section 06](#section-06-identity-rbac-pod-security-and-workload-identity) | [06 Identity, PSA & Workload ID](../06-identity-rbac-pod-security-and-workload-identity.md) | Entra RBAC, `Restricted` PSA, Entra Workload Identity (`WorkloadIdentityCredential`), Key Vault patterns |
| [Section 07](#section-07-scheduling-topology-disruption-and-autoscaling) | [07 Scheduling, PDBs & Autoscaling](../07-scheduling-topology-disruption-and-autoscaling.md) | Node pool taints, `topologySpreadConstraints`, `PDB` drain traps, `HPA`, `KEDA`, and `NAP`/Karpenter |
| [Section 08](#section-08-packaging-gitops-and-progressive-delivery) | [08 Packaging, GitOps & Canary](../08-packaging-gitops-and-progressive-delivery.md) | OCI `Helm` vs `Kustomize`, pull-based `Flux` / `Argo CD`, and metric-gated `Gateway API` rollouts |
| [Section 09](#section-09-custom-resources-operators-and-c-controllers) | [09 CRDs, Operators & C# Loops](../09-custom-resources-operators-and-csharp-controllers.md) | Operator judgment, `CRD` CEL/`status`/`finalizers`, C# `KubernetesClient` + `Lease`, and `ValidatingAdmissionPolicy` |
| [Section 10](#section-10-observability-aks-upgrades-and-multi-cluster-stamps) | [10 Observability, Upgrades & Stamps](../10-observability-aks-upgrades-and-multi-cluster-stamps.md) | `.NET` OpenTelemetry cardinality, `kubectl debug` on Chiseled pods, `maxSurge`, and Fleet Manager stamps |

---

## Section 01: Architecture, Control Plane, and Reconciliation

### Part A: Active Recall

1. Which Kubernetes component is the *only* client allowed to talk directly to `etcd`, and why do running `.NET` pods continue serving customer HTTPS/gRPC traffic if `kube-apiserver` becomes temporarily unreachable?
2. Distinguish `metadata.resourceVersion` from `metadata.generation` (and `status.observedGeneration`) on a Kubernetes resource.
3. Why does polling `LIST /api/v1/pods` on a timer fail at cluster scale, how does a `SharedInformer` replace it, and what specific failure does `allowWatchBookmarks=true` prevent across `etcd` compaction boundaries?
4. How does **API Priority and Fairness (`APF`)** protect cluster stability differently than a single global API server RPS limit?
5. Contrast **edge-triggered** automation with **level-triggered** reconciliation, explaining why level-triggered controllers recover cleanly after missing interim cluster events.

### Part B: Design, Review & Troubleshooting Scenarios

1. **Architecture & PR Review Scenario (Control Plane Dependency on the Hot Path)**: A developer proposes an ASP.NET Core middleware for `meridian-ingest-api` (`60,000 RPS`) that calls `kube-apiserver` (`GET /api/v1/namespaces/meridian/configmaps/tenant-quotas`) with a 2-second cache TTL to check per-tenant rate limits, deploying the cluster on the **AKS Free** tier to save dev/prod budget. Critique every reliability and tiering flaw in this proposal and present a sound alternative.
2. **Troubleshooting Scenario (`410 Gone` Watch Storms After Quiet Weekends)**: Your team runs `40` custom controllers watching `TenantRoute` objects across a `600`-node AKS cluster. Every Sunday night when zero `TenantRoute` edits happen for hours, periodic TCP load-balancer idle resets cause all `40` controllers to log `HTTP 410 Gone` simultaneously and trigger massive full-cluster `LIST` spikes on `kube-apiserver`. Explain the exact `etcd` MVCC mechanism behind `410 Gone` and how to eliminate the relist storm.

---

## Section 02: Containers, cgroups v2, and .NET Runtime Mechanics

### Part A: Active Recall

1. Distinguish what **Linux namespaces** isolate versus what **`cgroups v2`** enforces, and explain the fundamental asymmetry between exceeding `cpu.max` (`limits.cpu`) and exceeding `memory.max` (`limits.memory`).
2. How can a `.NET` container with `limits.cpu: "500m"` experience `90+ ms` kernel CPU throttling stalls (`nr_throttled`) on a 32-core AKS node whose total CPU utilization is only `20%`?
3. What are the three Kubernetes **Pod QoS classes**, what exact manifest condition produces each one, and how do they affect `kube-scheduler` bin-packing versus `kubelet` memory-pressure eviction?
4. How does **`.NET 9/10` `DATAS`** differ from classic `.NET` `Server GC` on high-core-count Kubernetes nodes, and how does `.NET` compute its default managed **`GCHeapHardLimit`** inside a memory-limited container?
5. What security and size benefits do **Ubuntu Chiseled (`-noble-chiseled`)** `.NET` images provide, why did `.NET 8+` move the default container port from `80` to `8080`, and when should you pick Standard Tiered JIT/PGO vs `ReadyToRun` vs `Native AOT` on AKS?

### Part B: Design, Review & Troubleshooting Scenarios

1. **Manifest & Dockerfile Review Scenario (Sizing a Memory-Mapped `.NET 10` Service)**: Review this proposed snippet for `meridian-rule-engine`, which holds `2 GiB` of managed C# objects plus `1.2 GiB` of unmanaged native RocksDB memory-mapped buffers:
   ```yaml
   resources:
     requests:
       cpu: "250m"
       memory: "1Gi"
     limits:
       cpu: "250m"
       memory: "4Gi"
   ```
   Explain why this configuration will suffer both severe p99 latency spikes and unexpected `OOMKilled` (`Exit Code 137`) crashes or node evictions, and rewrite the `resources` + `.NET` environment configuration cleanly.
2. **Troubleshooting Scenario (ThreadPool Collapse Under CFS Quota)**: During a downstream partner slowdown from `15 ms` to `200 ms`, a `.NET 8` API (`limits.cpu: "400m"`, `DATAS` not enabled) suddenly jumps from `20 ms` p99 latency to `12,000 ms` timeouts even though memory is flat and downstream errors are `0%`. Profiling reveals a legacy helper calling `.GetAwaiter().GetResult()` on an async HTTP call. Trace how sync-over-async ThreadPool hill-climbing and `cgroups v2` CFS bandwidth throttling amplify each other, and list both the code and container fixes.

---

## Section 03: Pod Lifecycle, Workloads, Probes, and Graceful Shutdown

### Part A: Active Recall

1. Why did Kubernetes introduce **native sidecar containers** (`initContainers` with `restartPolicy: Always`, GA in `v1.33`), and what two classic bugs do they solve compared to placing sidecars in `.spec.containers`?
2. Compare `Deployment`, `StatefulSet`, `DaemonSet`, and `Job`/`CronJob`, including why `StatefulSet` deliberately refuses to auto-replace pods on an unreachable worker node without explicit node deletion or fencing.
3. Contrast `startupProbe`, `readinessProbe`, and `livenessProbe` by what `kubelet` does on failure, and explain why querying PostgreSQL or Redis inside `livenessProbe` is a severe production anti-pattern.
4. Trace the two concurrent asynchronous timelines that start the instant a Pod enters `Terminating`, explaining why requests still hit the Pod for `1 to 4 seconds` after `SIGTERM` is sent.
5. Why does `lifecycle.preStop.exec.command: ["sleep", "5"]` fail immediately when you migrate a `.NET` container to an **Ubuntu Chiseled** image, and how do you achieve zero-drop draining instead?

### Part B: Design, Review & Troubleshooting Scenarios

1. **C# & YAML Review Scenario (Hardening a `Service Bus` Worker + API Rollout)**: An ASP.NET Core service running on `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled` also hosts a `BackgroundService` processing `Service Bus` messages that take up to `20 seconds` each. Currently `terminationGracePeriodSeconds` is `30` (default), `HostOptions.ShutdownTimeout` is `30s` (default), `/healthz` checks Azure SQL and is wired to both `livenessProbe` and `readinessProbe`, and rolling updates produce `502` blips plus duplicate message processing. Design the complete probe + graceful-shutdown configuration across C# and YAML.
2. **Troubleshooting Scenario (The Nightly `Job` That Never Finishes)**: A team migrates a nightly `.NET` reconciliation `Job` (`batch/v1`, `backoffLimit: 3`) into AKS and adds an OpenTelemetry collector container alongside the `.NET` app inside `.spec.containers` so final spans flush before exit. Every night, the `.NET` container logs `"Completed in 42s"` and exits `0`, yet the Kubernetes `Job` stays `Running` forever and blocks the next night's `CronJob` (`concurrencyPolicy: Forbid`). Diagnose why and provide the clean manifest fix.

---

## Section 04: Networking, Azure CNI, Gateway API, and SNAT

### Part A: Active Recall

1. Why does calling an internal `.NET` gRPC service through a standard Kubernetes `ClusterIP` Service fail to balance load across newly scaled pods, and how do a **Headless Service (`clusterIP: None`)** and `Grpc.Net.Client` fix it?
2. How does `/etc/resolv.conf`'s default `ndots:5` turn an external lookup for `meridian.documents.azure.com` into up to `8` DNS queries, and what two improvements does **AKS `LocalDNS`** bring?
3. Compare **Azure CNI Overlay powered by Cilium** with **Flat Azure CNI**, stating why Overlay + Cilium is the recommended production default and when Flat CNI is still needed.
4. Why is migrating off legacy `Ingress` and community `ingress-nginx` urgent in 2026, and how does **Kubernetes `Gateway API`** (`GatewayClass`, `Gateway`, `HTTPRoute`) separate platform and application ownership on AKS (`Application Gateway for Containers` vs Envoy/Istio)?
5. Explain how a single AKS worker node can fail outbound HTTPS calls with `SNAT` port exhaustion while 25 sibling nodes stay healthy, and state both the `.NET` code fix and the Azure infrastructure fix.

### Part B: Design, Review & Troubleshooting Scenarios

1. **Architecture Scenario (Multi-Team Regional AKS Ingress & East-West Topology)**: You are designing networking for a new `400`-node `AKS` stamp in a VNet where corporate networking only grants you a `/23` (`512` IPs) subnet. Forty `.NET` microservices communicate via high-QPS internal gRPC, expose public HTTPS endpoints under shared wildcard TLS certs managed by Central Security while product teams own their own path/canary weights, must never traverse the public internet when calling `Azure Front Door` or `Cosmos DB`, and call external customer HTTPS webhooks at `5,000 RPS`. Specify the complete CNI, DNS, ingress, east-west, and egress design.
2. **Troubleshooting Scenario (Post-`ingress-nginx` Migration Outage & Conntrack Drops)**: During a peak Monday morning on an older AKS cluster without `LocalDNS`, `CoreDNS` CPU hits `100%`, pods experience random `5-second` DNS timeouts on external Azure SDK calls (`UDP conntrack` drops), and a helper microservice calling partner REST APIs via `using var client = new HttpClient();` begins throwing socket exhaustion errors on two nodes. Walk through the exact root causes and prioritized remediation steps.

---

## Section 05: Storage, CSI, Configuration, and Stateful Boundaries

### Part A: Active Recall

1. How does `kubelet` update mounted `ConfigMap` and `Secret` files atomically without partial reads, why does adding **`subPath`** permanently disable live updates, and why are immutable hash-suffixed `ConfigMap`s often safer than live reloads?
2. What is the difference between `emptyDir: {}` and `emptyDir: { medium: Memory }`, and how can writing files to a `Memory` `emptyDir` kill a `.NET` container with `Exit Code 137`?
3. Why must multi-AZ `StorageClass` definitions set **`volumeBindingMode: WaitForFirstConsumer`**, and why does a `Premium_LRS` Azure Disk fail to reschedule a `StatefulSet` pod when Availability Zone 1 goes offline?
4. Compare **Azure Disk CSI**, **Azure Files CSI (`SMB` vs `NFS v4.1`)**, **Azure Blob CSI**, and **Local Ephemeral NVMe** on AKS, including why running SQLite or RocksDB WALs on `Azure Files` is an anti-pattern.
5. State the Principal decision framework for placing stateful data in **Managed Azure PaaS** (`PostgreSQL`, `Cosmos DB`, `Managed Redis`, `Blob`) versus running stateful storage **inside `AKS`**.

### Part B: Design, Review & Troubleshooting Scenarios

1. **Architecture Scenario (Sub-Millisecond Tenant Rule Index at `100,000 RPS`)**: `meridian-rule-engine` needs local read access to `40 GB` of compiled binary rule/vector shards per pod with `< 200 us` p99 read latency. A central compiler updates shards every `10 minutes`. If a node or entire Availability Zone dies, remaining/replacement pods must recover automatically within `90 seconds` with zero manual disk intervention. Compare `Azure Files`, `Premium_ZRS` Azure Disks, and **Local Ephemeral NVMe hydrated from `ZRS` Blob Storage**, and defend the winning design.
2. **Troubleshooting Scenario (Stuck `ContainerCreating` During Node Replacement)**: A single-replica stateful reporting pod uses a `PVC` backed by `managed-csi-premium` (`Premium_LRS`). First, an Azure host hardware fault freezes the VM in `AZ 2`; `kubelet` stops posting heartbeats, and a replacement pod sits stuck with `Multi-Attach error for volume`. Later, `AZ 2` experiences a wider power event, and the pod hangs indefinitely in `Pending` (`volume node affinity conflict`) even though `AZ 1` and `AZ 3` have plenty of free nodes. Explain the exact Kubernetes + Azure Storage mechanics behind **both** delays and how to redesign it.

---

## Section 06: Identity, RBAC, Pod Security, and Workload Identity

### Part A: Active Recall

1. Why should production AKS clusters pass `--disable-local-accounts`, and why should application pods set **`automountServiceAccountToken: false`**?
2. List the five core container/pod `securityContext` settings required by Kubernetes **Pod Security Admission (`PSA`) `restricted`** mode and explain what Linux attack surface each one closes.
3. Trace **Microsoft Entra Workload Identity Federation** step by step from Pod admission (`azure.workload.identity/use: "true"`) to receiving an Azure data-plane access token, explaining why it is superior to VM-level `IMDS` (`169.254.169.254`).
4. Why is instantiating `new DefaultAzureCredential()` inside an ASP.NET Core request handler dangerous for both reliability (`HTTP 429` / `0-retry` probing) and determinism, and what C# registration replaces it?
5. Compare mounting secrets via the **`Secrets Store CSI Driver`** (with and without `syncSecret`) against querying **Azure Key Vault** directly from `.NET` with **Envelope Encryption**.

### Part B: Design, Review & Troubleshooting Scenarios

1. **Security Review Scenario (Hardening a Multi-Tenant `.NET` Deployment)**: Audit the following Deployment submitted by a feature team and list every security and identity defect, providing the corrected manifest and DI pattern:
   ```yaml
   apiVersion: apps/v1
   kind: Deployment
   metadata:
     name: billing-worker
     namespace: meridian
   spec:
     template:
       spec:
         serviceAccountName: default
         containers:
           - name: worker
             image: meridian.azurecr.io/billing-worker:latest
             env:
               - name: COSMOS_KEY
                 valueFrom:
                   secretKeyRef:
                     name: cosmos-master-key
                     key: primaryKey
   ```
2. **Troubleshooting Scenario (Intermittent Startup Auth Failures & Key Vault Throttling)**: After migrating `meridian-ingest-api` to Entra Workload Identity, two bugs appear: (a) during node scale-out bursts, `5%` of newly created pods start up before identity env vars appear to be present because a team forgot a pod label on a canary Deployment, falling back unexpectedly, and (b) pods that do authenticate start receiving `HTTP 429` from Azure Key Vault because they call `CryptographyClient.DecryptAsync` on every incoming customer event (`25,000 RPS`). Fix both issues cleanly.

---

## Section 07: Scheduling, Topology, Disruption, and Autoscaling

### Part A: Active Recall

1. Why does `kube-scheduler` ignore both `limits` and real-time node CPU load when placing Pods, and why must a tainted `Spot` or `GPU` node pool pair **Tolerations** with **Node Affinity**?
2. Why is `topologySpreadConstraints` (`topology.kubernetes.io/zone` + `matchLabelKeys: [pod-template-hash]`) generally superior to hard `podAntiAffinity` per hostname for multi-AZ `.NET` microservices?
3. Name two `PodDisruptionBudget` (`PDB`) configurations that deadlock `AKS` node upgrades (`disruptionsAllowed: 0` or stuck unhealthy pods), and write the safe `PDB` pattern.
4. Why does CPU-based `HPA` fail to scale async `.NET` `BackgroundService` queue consumers accurately, and how does **`KEDA`** authenticate to `Azure Service Bus` without connection strings?
5. How does **AKS Node Autoprovisioning (`NAP` / Karpenter)** improve SKU selection and bin-packing consolidation over classic `Cluster Autoscaler`, and how do **low-priority headroom pause pods** hide the `60-90 second` VM boot delay?

### Part B: Design, Review & Troubleshooting Scenarios

1. **Architecture Scenario (Cost-Efficient Elastic Batch + Real-Time Ingestion Cluster)**: Your stamp runs two workloads: (a) `meridian-ingest-api` (`99.99%` availability SLA, steady `30` pods bursting to `90` pods within `15 seconds` at the top of every hour, zero tolerance for Spot eviction), and (b) `meridian-archive-compactor` (checkpointed `.NET` `Service Bus` batch workers tolerant of restarts that burst from `0` to `60` CPU-heavy pods intermittently). Design the node pools/`NAP` `NodePool`s, `PriorityClass`es, `topologySpreadConstraints`, `PDB`s, and `HPA`/`KEDA` scalers so both workloads meet their goals at minimum Azure compute spend.
2. **Troubleshooting Scenario (Blocked AKS Security Upgrade)**: An automated `AKS` node-image security upgrade fails after 90 minutes with `PodEvictionFailure` on `nodepool1`. Inspecting the cluster reveals a legacy internal admin tool running `replicas: 1` with a `PDB` of `minAvailable: 1`, plus a staging worker Deployment where `2` of `4` pods are stuck in `ImagePullBackOff` under a `PDB` of `minAvailable: 3` (`unhealthyPodEvictionPolicy` unset). Explain why both `PDB`s blocked node cordoning/draining and how to fix them permanently.

---

## Section 08: Packaging, GitOps, and Progressive Delivery

### Part A: Active Recall

1. Contrast **`Helm`** and **`Kustomize`** across parameterization, config-hash rollouts, and maintainability, explaining how to avoid "Go-template spaghetti" while still consuming upstream charts cleanly.
2. Why is **pull-based GitOps** (`Flux` AKS extension / `Argo CD` pulling signed OCI artifacts from `ACR` or Git) substantially more secure and drift-resistant than running `kubectl apply` from CI runners?
3. Compare the **`microsoft.flux` AKS GitOps extension** with **`Argo CD`**, stating when each fits an organization better.
4. Why does a standard Kubernetes `Deployment` `RollingUpdate` (`maxUnavailable: 0`) fail to stop a release that returns `HTTP 500` on `20%` of live business requests, and how do **`Flagger` / `Argo Rollouts`** + **`Gateway API` `HTTPRoute`** fix it?
5. Why must every progressive canary deployment enforce **both minimum bake duration AND minimum request volume** alongside **expand-contract database/message schemas**?

### Part B: Design, Review & Troubleshooting Scenarios

1. **Architecture Scenario (Zero-Credential Multi-Stamp GitOps Pipeline)**: Design an end-to-end build, packaging, promotion, and rollback pipeline from a developer merging a C# PR in GitHub to `meridian-ingest-api` rolling out across `Canary`, `EU-Stamp-01`, and `US-Stamp-01` using `Azure Container Registry` (`OCI`), `Notation` signing, `Kustomize`/`Flux`, and `Flagger` + `Application Gateway for Containers`.
2. **Troubleshooting Scenario (The Canary Rollback That Broke Primary Pods)**: A team configures `Flagger` to shift `HTTPRoute` traffic `10% -> 50% -> 100%` for a new `.NET` release. Along with the code bump, their migration job renames column `RuleExpression` to `CelExpression` in `PostgreSQL`. Two minutes into the `10%` canary step, `90%` of customer requests on the *existing stable Primary pods* start throwing `500 PostgresException: column "RuleExpression" does not exist`, and rolling back the canary image fails to restore service. Explain why and lay out the exact three-release expand-contract sequence that prevents it.

---

## Section 09: Custom Resources, Operators, and C# Controllers

### Part A: Active Recall

1. Give three concrete examples where a Principal engineer should **reject** a proposed custom Kubernetes Operator in favor of standard Kubernetes or Azure PaaS primitives, and one example where a custom controller is genuinely justified.
2. What two bugs or security hazards occur if a `CustomResourceDefinition` (`CRD`) omits **`subresources: { status: {} }`**, and what does **`x-kubernetes-validations` (`CEL`)** validate without webhooks?
3. Distinguish **`metadata.ownerReferences`** from **`metadata.finalizers`**: when should you rely strictly on `ownerReferences`, when is a `finalizer` necessary, and how can a buggy `finalizer` wedge an entire `Namespace`?
4. In a high-availability C# controller using `KubernetesClient` (`LeaseLock` + `LeaderElector`), why is `Lease` leadership alone insufficient to prevent stale concurrent writes after a network pause, and how do idempotency + `metadata.resourceVersion` (`409 Conflict`) protect cluster state?
5. Why can a custom HTTPS **Validating Admission Webhook** (`failurePolicy: Fail`) cause a catastrophic self-deadlocking cluster outage during node recovery, and how does **`ValidatingAdmissionPolicy` (`CEL`, GA K8s `1.30`)** eliminate that failure mode?

### Part B: Design, Review & Troubleshooting Scenarios

1. **C# Controller Code Review Scenario (Spotting Four Controller Anti-Patterns)**: Review this simplified C# reconciliation loop written with `KubernetesClient` and identify **four** serious production bugs:
   ```csharp
   // Runs 3 replicas in a Deployment WITHOUT LeaderElector; CRD has NO status subresource.
   while (true)
   {
       var list = await client.CustomObjects.ListClusterCustomObjectAsync<TenantRoute>("routing.meridian.io", "v1", "tenantroutes");
       foreach (var item in list.Items)
       {
           item.Metadata.Annotations["last-synced"] = DateTime.UtcNow.ToString("O");
           await client.CustomObjects.ReplaceNamespacedCustomObjectAsync(item, "routing.meridian.io", "v1", item.Metadata.NamespaceProperty, "tenantroutes", item.Metadata.Name);
           await ProvisionChildHttpRouteAsync(item);
       }
       await Task.Delay(1000);
   }
   ```
   Explain how to rewrite it into a clean, scalable, leader-elected, level-triggered C# controller.
2. **Troubleshooting Scenario (Wedged Namespace Deletion + Bricked Cluster Admissions)**: During cluster cleanup, `kubectl delete namespace tenant-sandbox-42` hangs in `Terminating` for 6 hours. Meanwhile, in staging, all nodes running `custom-policy-webhook` rebooted simultaneously during an Azure host update, and now **no new pods (including `custom-policy-webhook` itself) can be created anywhere in the cluster**. Diagnose both deadlocks, give the safe emergency break-glass commands/steps, and state the permanent architectural fixes.

---

## Section 10: Observability, AKS Upgrades, and Multi-Cluster Stamps

### Part A: Active Recall

1. Why does attaching `tenant_id` or raw request URLs as tags on `.NET` `IMeterFactory` histograms crash **Prometheus** collectors, and where should high-cardinality tenant context live instead?
2. Compare deploying OpenTelemetry Collectors as a **Node `DaemonSet`**, a **Central Gateway `Deployment`**, or **both in tandem**, stating what each tier handles best.
3. How do you capture a live memory heap dump (`dotnet-gcdump`) or performance trace from a production `.NET` pod running a shell-less, non-root, `readOnlyRootFilesystem` **Ubuntu Chiseled** image without restarting or rebuilding the pod?
4. Explain how `AKS` **`maxSurge`** node upgrades work, what two Azure capacity/network quotas can block a `maxSurge: "33%"` upgrade, and when **AKS Premium (`AKSLongTermSupport`)** is warranted over `AKS Standard`.
5. Give three architectural reasons **cellular Cluster-per-Stamp (`Subscription-per-Stamp`)** beats a single `3,000`-node regional `AKS` mega-cluster, and explain the two multi-cluster workflows **Azure Kubernetes Fleet Manager** automates across stamps.

### Part B: Design, Review & Troubleshooting Scenarios

1. **Architecture Scenario (Global Multi-Stamp AKS Fleet & Upgrade Governance)**: `Meridian` operates `24` production `AKS` clusters across `North America`, `Europe`, and `Asia` (`Subscription-per-Stamp`). Design the multi-cluster governance model using **Azure Kubernetes Fleet Manager**, `Flux` GitOps, and Planned Maintenance Windows so that (a) Kubernetes `1.32 -> 1.33` upgrades, weekly `NodeImage` OS patches, and baseline `ValidatingAdmissionPolicy` rules roll out progressively with 24-hour soak gates, and (b) no two stamps serving disaster-recovery pairs ever upgrade on the same day.
2. **Troubleshooting Scenario (2 AM Chiseled Pod Memory Creep + Node Surge Failure)**: At 2 AM, `meridian-ingest-api` pods in `us-east2-stamp03` slowly climb from `450 MiB` to `980 MiB` over 4 hours before getting `OOMKilled` (`137`), even though container images are rootless `-noble-chiseled` with no `/bin/sh`. At the same time, an automated `NodeImage` upgrade on that stamp stalls with `SubnetIsFull` when trying to spin up `33%` surge nodes on a legacy `/24` subnet. Walk through how you capture the live `.NET` leak root cause safely in 5 minutes and how you unblock and permanently fix the subnet/upgrade bottleneck.
