# 02: Compute Hosting and Execution Models

In almost every cloud system-design interview, you have to pick where your application code actually runs.
Azure offers half a dozen overlapping compute services that can all run an HTTP API or a background worker, which makes compute selection an easy trap if you either default blindly to Kubernetes for a three-endpoint CRUD service or try to force a stateful, high-throughput streaming engine into serverless functions.

Compute selection comes down to balancing **control over the underlying host and network** against **operational overhead, scaling latency, and cost model**.
This module compares Azure's primary compute runtimes side by side so you can pick the simplest option that satisfies your workload's constraints and explain why.

---

## 1. The Azure compute spectrum at a glance

From lowest-level infrastructure control to highest-level managed abstraction, five services cover almost every backend design on Azure[^compute-tree]:

```text
More Host & Network Control                                        Less Operational Overhead
<------------------------------------------------------------------------------------------>
[ VM Scale Sets (VMSS) ] -> [ AKS (Kubernetes) ] -> [ Container Apps ] -> [ App Service ] -> [ Functions ]
  (OS, kernel, custom         (Full K8s API,          (Serverless K8s       (Managed PaaS      (Event-triggered
   images, raw NICs)           node pools, meshes)     + KEDA + Envoy)       web/API hosts)     short executions)
```

Compare their architectural properties across the dimensions interviewers probe most often (`HPA` refers to Kubernetes's CPU/memory Horizontal Pod Autoscaler, and `KEDA` refers to Kubernetes Event-Driven Autoscaling based on external queue depth or stream lag)[^compute-tree]:

| Dimension | VM Scale Sets (`VMSS`) | Azure Kubernetes Service (`AKS`) | Azure Container Apps (`ACA`) | Azure App Service | Azure Functions |
| --- | --- | --- | --- | --- | --- |
| **Unit of Deployment** | VM image / startup script | Pods, Deployments, Helm/YAML | Container image (revisions) | Code package or single container | Function triggers & bindings |
| **Cluster / Host Ops Burden** | High (OS patching, image baking, agent health) | Moderate-High (K8s version upgrades, cluster networking, node pools) | Low (Microsoft manages K8s, Envoy ingress, and KEDA) | Low (managed OS/runtime patching, deployment slots) | Lowest (pure trigger code on managed plans) |
| **Scaling Triggers** | CPU, memory, schedule, custom metrics (minutes to boot VMs) | `HPA` + `KEDA` (pods in seconds; new nodes in ~1-3 min) | Built-in HTTP concurrency + `KEDA` queue/stream rules (`0..N`) | CPU, memory, HTTP queue length (warm VM instances) | Per-event / queue / stream automatic scale (`0..N`) |
| **Scale-to-Zero & Cold Starts** | No (paying per provisioned VM) | No at node level (minimum system node pool always runs) | Optional (`minReplicas = 0` has cold start; `>= 1` stays warm) | No on standard/premium plans (always warm, predictable p99) | Yes on Consumption/Flex (`cold start` unless pre-warmed/Premium) |
| **Networking & VNet Control** | Full NIC, custom routes, raw L4/kernel drivers | Full cluster network control, network policies, service mesh, sidecars | VNet integration, internal/external Envoy ingress | Regional VNet integration + Private Endpoints | VNet integration requires **Flex Consumption**, **Premium**, or **ACA/App Service** plan |
| **Best Fit** | Custom kernels, special hardware appliances, lift-and-shift | Large multi-service platforms, custom scheduling, GPU/node-SKU mix, cloud portability | Containerized microservices & queue workers **without** a platform team | Straightforward HTTP APIs, web backends, and enterprise portals | Bursty event glue, webhooks, timers, lightweight stream/queue tasks |

---

## 2. `AKS` vs `Azure Container Apps` (`ACA`): do you actually need Kubernetes?

One of the best ways to demonstrate sound architectural judgment in an interview is resisting premature Kubernetes complexity while knowing exactly when `AKS` becomes justified[^aca-vs-aks].

**Azure Container Apps (`ACA`)** is built directly on top of Azure-managed Kubernetes, `KEDA` (Kubernetes Event-Driven Autoscaling), and `Envoy`[^aca-vs-aks].
If a team of ten engineers is building eight containerized microservices and background Service Bus consumers, `ACA` gives them container portability, blue/green traffic splitting across immutable revisions, VNet isolation, Managed Identity, and automatic queue-depth scaling without anyone spending 20% of their engineering capacity upgrading cluster control planes, debugging `CoreDNS` or CNI IP exhaustion, or maintaining `cert-manager` and ingress controllers.
In `ACA`, choose **Workload Profiles** (specifically Dedicated compute profiles alongside Consumption) when you need reserved capacity, predictable multi-zone placement, or specific CPU/memory shapes.

Step up from `ACA` to **`AKS`** when your architecture hits concrete platform requirements that `ACA`'s opinionated abstraction hides[^aca-vs-aks]:
1. **Custom Node-Pool Topologies and Hardware**: Mixing memory-optimized nodes for in-memory caches, compute-optimized nodes for stateless gateways, spot pools for batch jobs, and `GPU` pools for ML inference inside one orchestrated fleet.
2. **Cluster-Level Infrastructure Control**: Running custom Kubernetes Operators, DaemonSets (such as eBPF security/telemetry agents or node-local caches), raw Layer-4 TCP/UDP listeners beyond standard ingress, or fine-grained `Cilium`/Kubernetes Network Policies.
3. **High-Density Multi-Tenant Bin-Packing and Portability**: Operating hundreds of services behind a dedicated internal platform engineering team, or maintaining consistent Kubernetes manifests across Azure, AWS (`EKS`), and on-premises environments.

### Two `AKS` Sizing Traps Worth Remembering

If you choose `AKS` in a system design, keep two operational details straight:
- **Separate `System` and `User` Node Pools**: Cluster-critical Kubernetes components (such as `CoreDNS`, cluster control-plane tunnels, and metrics agents) belong on a dedicated `System` node pool tainted against application pods so a noisy application memory spike cannot starve cluster DNS and health probes.
- **Two-Stage Autoscaling Latency (Pod Scale vs Node Scale)**: Scheduling additional pods onto existing warm nodes takes seconds, **but once current VM nodes fill up, provisioning a new Azure VM node and pulling a multi-gigabyte container image takes 1 to 3 minutes**. Latency-sensitive production services keep spare warm node headroom rather than relying on cold VM scale-out during sharp traffic spikes.

---

## 3. `App Service` vs `Azure Functions`: synchronous web hosts vs event glue

Not every workload needs container orchestration at all.

### When `Azure App Service` Is the Right Call

If you are designing a standard enterprise web portal, an internal admin API, or a frontend aggregation API with steady traffic and a small team, **App Service** (Premium v3/v4 plans with Zone Redundancy enabled) remains one of the lowest-friction hosts on Azure[^compute-tree].
You get built-in deployment slots (allowing zero-downtime warm-up and instant virtual-IP swap back on regression), regional VNet integration for private database access, Private Endpoint support for inbound isolation, and always-warm worker processes with predictable tail latency.
Its main limitation is coarse scaling granularity: you scale whole App Service Plan VM instances (typically in tens of seconds to a couple of minutes) rather than bin-packing dozens of tiny heterogeneous microservices onto shared nodes.

### Where `Azure Functions` Shines (and Where Candidates Misuse It)

**Azure Functions** excels at discrete, bursty, event-driven glue: processing Blob-created notifications from Event Grid, running scheduled cleanup timers, handling partner webhooks, or coordinating lightweight multi-step workflows via **Durable Functions** (an extension that checkpoints workflow state into durable backing storage between async steps)[^compute-tree].

Be careful of three classic interview pitfalls when proposing Functions for core system paths:
1. **Hosting Plan Dictates Cold Starts and VNet Access**: The legacy basic **Consumption** plan scales to zero cheaply, **but suffers cold-start latency spikes** on idle bursts and lacks full VNet isolation for calling Private Endpoint databases. For production enterprise workloads that require VNet integration and controlled cold starts, specify **Flex Consumption** (with always-ready instance baselines) or **Functions Premium**[^compute-tree].
2. **Downstream Connection & Throttling Stampedes**: If a sudden burst spins up `400` Function instances in seconds and each instance opens its own relational SQL connection pool instead of routing through a connection proxy, the database rejects connections long before CPU saturates. Always pair bursty serverless consumers with queue buffering (`Service Bus` / `Event Hubs`) and bounded concurrency settings.
3. **High-Volume Sustained Streaming Cost**: Running 24/7 sustained `500,000 events/sec` telemetry ingestion through serverless per-invocation billing and short execution timeouts is usually more expensive and harder to tune for p99 latency than long-lived stream processors on **`AKS`** or **`Container Apps`**, where warmed in-memory caches (tenant rule snapshots, encryption keys, and persistent TCP connection pools) stay resident across millions of events.

---

## 4. Compute choices in `Meridian`

Notice how **`Meridian`** avoids forcing one compute hammer onto every problem:
- **High-Throughput Regional Data Plane (`AKS`, Zone-Redundant across AZs 1, 2, 3)**: Meridian's telemetry ingestion gateways and streaming rule evaluators process hundreds of thousands of events per second while holding warm in-memory tenant policy snapshots and cached encryption keys. Dedicated `System` and compute-optimized `User` node pools on `AKS` give tight tail-latency control, high bin-packing efficiency, and node-level observability.
- **Control Plane APIs & Provisioning Saga Workers (`Azure Container Apps` or `AKS` Namespace)**: Meridian's low-QPS workspace management API and asynchronous `Service Bus` provisioning workers scale cleanly on `KEDA` queue-length rules without needing specialized node topologies.
- **Periodic Maintenance & Notification Glue (`Azure Functions` on Flex Consumption)**: Lightweight Event Grid handlers (such as triggering certificate-renewal alerts or storage lifecycle notifications) run as isolated Functions where bursty event triggers fit naturally.

---

## Before you move on

- Pick **`Container Apps (`ACA`)`** as the pragmatic default for containerized microservices and `KEDA`-scaled background workers when you do **not** want to operate Kubernetes clusters; pick **`AKS`** when scale, custom node pools/GPUs, DaemonSets/operators, or multi-cloud Kubernetes portability justify cluster ownership.
- Pick **`App Service`** for straightforward always-warm web apps and APIs with deployment-slot swaps; pick **`Azure Functions`** (on **Flex Consumption** or **Premium** when VNet access or warm baselines are required) for bursty event-driven glue rather than sustained 24/7 high-QPS streaming.
- On `AKS` and `ACA`, remember the difference between fast pod scaling on warm capacity (seconds) and slow underlying VM node provisioning (minutes).

Quick self-check before moving on: in a system-design interview, you are designing a B2B document-processing SaaS with (a) a steady customer portal API (`300 RPS`), (b) an OCR/PDF worker pool driven by a `Service Bus` queue that sits idle overnight and bursts to 80 workers during business hours requiring `GPU` or heavy native Linux libraries inside a private VNet, and (c) a lightweight webhook notifier triggered a few hundred times an hour.
How would you justify placing all three on **`Container Apps`** (with Dedicated/GPU workload profiles) versus splitting across `App Service`, `AKS`, and `Functions`?
Notice there is more than one defensible answer: minimizing distinct compute platforms (`all on ACA` or `all on AKS`) reduces operational cognitive load, provided you state that tradeoff explicitly.
Continue to [Module 03: Networking, Ingress, and Private Connectivity](./03-networking-ingress-and-private-connectivity.md).

---

### Sources

[^compute-tree]: **Microsoft Azure Architecture Center, *Choose an Azure Compute Service***: Decision tree and operational comparison across Virtual Machines, AKS, Azure Container Apps, App Service, and Azure Functions ([https://learn.microsoft.com/azure/architecture/guide/technology-choices/compute-decision-tree](https://learn.microsoft.com/azure/architecture/guide/technology-choices/compute-decision-tree)).
[^aca-vs-aks]: **Microsoft Learn, *Comparing Azure Container Apps with Other Azure Container Options***: Architectural boundaries, KEDA/Envoy integration, Workload Profiles, and when to graduate from Container Apps to AKS ([https://learn.microsoft.com/azure/container-apps/compare-options](https://learn.microsoft.com/azure/container-apps/compare-options)).
