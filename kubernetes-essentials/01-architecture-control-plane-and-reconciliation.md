# 01: Architecture, Control Plane, and Reconciliation

Kubernetes becomes dramatically easier to operate once you stop viewing it as an imperative deployment runner and start viewing it as a **database-backed, level-triggered distributed control system**.
When you run `kubectl apply`, Kubernetes does not SSH into virtual machines or execute a procedural deployment script.
Instead, it validates and persists a desired-state record into a replicated key-value store, and a fleet of independent, asynchronous control loops continuously nudges infrastructure until observed reality matches that record.

Understanding where the control plane ends, where the worker-node data plane begins, and how optimistic concurrency and watch streams connect them tells you immediately what breaks (and what keeps humming) when an API server throttles, an `etcd` leader steps down, or a regional upgrade is underway.

> **Prerequisites & related fundamentals:** Assumes familiarity with basic consensus quorums, leases, and control-plane versus data-plane isolation; see [`../principal-software-engineer/Module 05`](../principal-software-engineer/05-consensus-leases-and-split-brain.md), [`Module 20`](../principal-software-engineer/20-control-plane-vs-data-plane-and-cell-architectures.md), and [`../azure-essentials/Module 02`](../azure-essentials/02-compute-hosting-and-execution-models.md).

---

## 1. Control plane vs worker-node data plane and static stability

In Azure Kubernetes Service (`AKS`), cluster responsibility splits cleanly across an **Azure-managed control plane** (hosted in a Microsoft-managed subscription) and a **customer-VNet worker-node data plane** (Virtual Machine Scale Sets running in your subscription)[^aks-concepts][^k8s-components]:

```text
AZURE-MANAGED CONTROL PLANE (Microsoft Subscription)
+-----------------------------------------------------------------------------------+
|  [ etcd (3-AZ Raft Quorum) ] <---> [ kube-apiserver (AuthN/Z, Admission, APF) ]   |
|          (ONLY apiserver talks to etcd)       ^             ^             ^       |
|                                               |             |             |       |
|                                    [ kube-scheduler ] [ kube-controller ] [ CCM ] |
+-----------------------------------------------|-----------------------------------+
                                                | HTTPS Watch / Konnectivity Tunnel
CUSTOMER VNET DATA PLANE (Stamp Subscription)   v
+-----------------------------------------------------------------------------------+
| Worker Node (VMSS Instance)                                                       |
|  * kubelet (Pod lifecycle, probes, CSI/CNI calls) ---> containerd (CRI) -> Pods   |
|  * Cilium eBPF Agent / kube-proxy (Programs kernel service VIP routing tables)    |
+-----------------------------------------------------------------------------------+
```

Only `kube-apiserver` ever reads or writes **`etcd`**.
Every other control-plane component (`kube-scheduler` assigning unscheduled pods to nodes, `kube-controller-manager` running `Deployment`/`EndpointSlice`/`Node` loops, and `cloud-controller-manager` reconciling Azure Load Balancers and routes) is simply an API client watching `kube-apiserver` over HTTPS[^k8s-components].
On each worker node, `kubelet` watches for `Pod` specs assigned to its node name, calls `containerd` over the gRPC Container Runtime Interface (`CRI`) to start Linux containers, and reports status back.

Notice the most important reliability invariant in this diagram: **neither `kube-apiserver` nor `etcd` sits in the network packet path of running workloads**[^principal-cp].
Once `kubelet` has started your `.NET` containers and Cilium or `kube-proxy` has programmed service virtual IPs into the node's Linux kernel, **the data plane is statically stable**.
If `kube-apiserver` experiences a brief brownout during a control-plane upgrade, running pods keep serving customer HTTPS and gRPC traffic at full speed.
What stops during a control-plane outage is *mutation*: `HPA`/`KEDA` cannot scale replicas, `EndpointSlices` cannot remove newly crashed pods, and workloads that foolishly query `kube-apiserver` on hot request paths will fail.

### Choosing the Right AKS Control-Plane Tier

Because `AKS` manages the control plane for you, the tier you select determines whether `kube-apiserver` and `etcd` auto-scale under heavy watch load and whether Microsoft backs availability financially[^aks-tiers]:

| AKS Pricing Tier | Financially Backed SLA | Max Nodes & Control-Plane Scale | When to Choose It |
| --- | --- | --- | --- |
| **Free** | None (best-effort) | Up to `1,000` nodes (recommended `< 10`); fixed small API/etcd resources | Ephemeral dev/test sandboxes and personal experiments; never for production. |
| **Standard** | `99.95%` (AZ regions) / `99.9%` (non-AZ) | Up to `5,000` nodes; auto-scales `kube-apiserver` and dedicated `etcd` | **Default for almost all production AKS clusters** (and preconfigured in **AKS Automatic**). |
| **Premium** | `99.95%` (AZ regions) / `99.9%` (non-AZ) | Up to `5,000` nodes + **24-month Long Term Support (`AKSLongTermSupport`)** | Regulated enterprise environments requiring two years of security backports on a pinned minor version. |

---

## 2. `etcd` MVCC, `resourceVersion`, informers, and API Priority & Fairness

Underneath `kube-apiserver`, **`etcd`** is a strongly consistent `CP` store using **Raft** consensus across odd-numbered replicas (typically three across Availability Zones on AKS) backed by a **Multi-Version Concurrency Control (`MVCC`)** key-value engine[^etcd-api].
Every mutation in `etcd` increments a cluster-wide monotonic 64-bit revision integer, which Kubernetes exposes on every object as **`metadata.resourceVersion`**[^k8s-api-concepts].

Two metadata integers govern safe state transitions across distributed controllers[^k8s-api-concepts]:
1. **`metadata.resourceVersion` (Optimistic Concurrency)**: Any time a client reads a `Deployment` or Custom Resource (`resourceVersion: "84920"`) and submits an update (`PUT` or conditional patch), `kube-apiserver` checks whether `84920` is still the latest revision in `etcd`. If another controller updated the object in the meantime, `kube-apiserver` immediately rejects the write with **`HTTP 409 Conflict`**, forcing the caller to re-read the fresh state and re-apply its intent rather than silently clobbering concurrent changes.
2. **`metadata.generation` vs `status.observedGeneration`**: Updating `.status` or labels changes `resourceVersion`, whereas **`metadata.generation` increments only when `.spec` changes**. Controllers record the `.metadata.generation` they last reconciled into `status.observedGeneration` so callers know whether observed status reflects the latest desired spec.

### Shared Informers, Watch Bookmarks, and `410 Gone` Storms

If `500` nodes and `30` operators polled `LIST /api/v1/pods` every five seconds, `kube-apiserver` memory and `etcd` disk I/O would collapse.
Instead, Kubernetes clients use the **SharedInformer (`List-Watch`)** pattern[^k8s-api-concepts]:

```text
1. Initial LIST  ---> Returns full snapshot at resourceVersion="10500" -> Populates local RAM cache
2. Stream WATCH  ---> GET ...?watch=true&resourceVersion=10500&allowWatchBookmarks=true
                      Streams ADDED / MODIFIED / DELETED deltas + periodic BOOKMARK ("10950")
3. Workqueue     ---> Deduplicates dirty object keys ("ns/name") -> Worker reconciles from RAM cache
```

Because `etcd` compacts historical MVCC revisions every few minutes to bound storage, a quiet watch stream watching a rarely modified resource could hold a stale `resourceVersion` (`10500`) for hours.
If the TCP socket drops and the informer reconnects asking for `resourceVersion=10500` after `etcd` compacted up to `12000`, the server returns **`HTTP 410 Gone`**, forcing an expensive full `LIST`.
Enabling **Watch Bookmarks (`allowWatchBookmarks=true`)** solves this: `kube-apiserver` periodically emits lightweight synthetic `BOOKMARK` events carrying the current `resourceVersion` even when zero objects matched your filter, allowing reconnections to resume seamlessly without `LIST` storms[^k8s-api-concepts].

To protect `kube-apiserver` when a buggy controller still floods requests, Kubernetes enforces **API Priority and Fairness (`APF`)** (`FlowSchema` and `PriorityLevelConfiguration`)[^k8s-apf].
Instead of a single global rate limit where one runaway script starves the whole cluster, `APF` classifies requests into isolated concurrency lanes with shuffle-sharded queues so **`system` (`kubelet` node heartbeats) and `leader-election` (`Lease` renewals)** always execute ahead of lower-priority custom controller or `kubectl` traffic.

---

## 3. Level-triggered reconciliation (and why edge-triggered automation drifts)

Hardware engineers distinguish **edge-triggered** logic (acting on the moment a signal flips from `0` to `1`) from **level-triggered** logic (acting on the current voltage level regardless of how it got there)[^k8s-controllers].

An edge-triggered orchestrator reacts to discrete events: *"Container C died -> start 1 replacement."*
If the orchestrator restarts or drops a network packet during that instant, the system stays permanently short one replica until another event fires.
Kubernetes controllers are strictly **level-triggered**: a reconciler receives only the key `"meridian/ingest-api"`, reads desired `.spec.replicas = 12` and current matching live pods `= 10` from its informer cache, computes `delta = +2`, and creates two pods.
Whether one event or fifty events occurred while the controller was restarting is irrelevant; convergence depends only on current desired state versus observed reality.

---

## 4. Control-plane design in `Meridian`

In **`Meridian`**, every regional stamp provisions an **`AKS Standard`** cluster across Availability Zones `1`, `2`, and `3`, giving the control plane `99.95%` SLA backing and automatic `kube-apiserver` scaling without paying `Premium` LTS surcharges (since Meridian upgrades Kubernetes minor versions progressively via stamp rings).
Meridian enforces a hard architectural rule across all `.NET` services: **data-plane pods (`meridian-ingest-api`, `meridian-rule-engine`, `meridian-remediation-worker`) hold zero RBAC permissions to call `kube-apiserver`**.
Configuration arrives via mounted volumes or Azure data-plane stores, ensuring a Kubernetes control-plane hiccup never impacts live customer ingestion, while platform alerts watch `apiserver_flowcontrol_rejected_requests_total` (`APF`) and `etcd` request latency.

---

## Before you move on

- **`kube-apiserver` and `etcd` are off the packet path**: running pods remain statically stable if the control plane blips, provided your `.NET` application code never queries the Kubernetes API on request paths.
- **`metadata.resourceVersion` powers optimistic concurrency (`409 Conflict`) and `List-Watch` streams**: Watch Bookmarks prevent `410 Gone` relist storms across `etcd` compaction boundaries, while `API Priority and Fairness (APF)` isolates node heartbeats and `Lease` renewals from noisy clients.
- **Level-triggered controllers reconcile `(desired - observed)` by key**, making missed interim events and controller restarts harmless as long as reconciliation actions are idempotent.

Quick self-check before moving on: suppose a platform team deploys a custom diagnostics agent as a `DaemonSet` across `800` AKS nodes, and on startup every pod runs an uncached `LIST /api/v1/pods` across all namespaces every 10 seconds without selectors.
Which two control-plane mechanisms (`etcd`/apiserver memory and `APF`) react first, why do existing `meridian-ingest-api` pods continue serving traffic initially, and what eventually breaks if `HPA` cannot talk to `kube-apiserver` during a morning traffic surge?
If any piece feels fuzzy, revisit Section 2 before continuing to [Module 02: Containers, cgroups v2, and .NET Runtime Mechanics](./02-containers-cgroups-and-dotnet-runtime-mechanics.md).

---

### Sources

[^aks-concepts]: **Microsoft Learn, *Core Concepts for Azure Kubernetes Service (AKS)***: Managed control plane versus customer node pools, `kubelet`, `containerd`, and Azure resource architecture ([https://learn.microsoft.com/azure/aks/core-aks-concepts](https://learn.microsoft.com/azure/aks/core-aks-concepts)).
[^k8s-components]: **Kubernetes Documentation, *Kubernetes Components***: Architecture and responsibilities of `kube-apiserver`, `etcd`, `kube-scheduler`, `kube-controller-manager`, `kubelet`, and `kube-proxy` ([https://kubernetes.io/docs/concepts/overview/components/](https://kubernetes.io/docs/concepts/overview/components/)).
[^principal-cp]: **Sibling Guide, *Principal Software Engineer, Module 20***: Control plane versus data plane static stability and cellular blast-radius boundaries ([`../principal-software-engineer/20-control-plane-vs-data-plane-and-cell-architectures.md`](../principal-software-engineer/20-control-plane-vs-data-plane-and-cell-architectures.md)).
[^aks-tiers]: **Microsoft Learn, *Cluster Management Pricing Tiers for AKS***: Free, Standard, and Premium (`AKSLongTermSupport`) tiers, `AKS Automatic` defaults, and `99.95%` AZ Uptime SLA ([https://learn.microsoft.com/azure/aks/free-standard-pricing-tiers](https://learn.microsoft.com/azure/aks/free-standard-pricing-tiers)).
[^etcd-api]: **etcd Documentation, *Data Model and MVCC Revisions***: Monotonic revision counter, key-value history compaction, and Raft quorum persistence ([https://etcd.io/docs/v3.5/learning/data_model/](https://etcd.io/docs/v3.5/learning/data_model/)).
[^k8s-api-concepts]: **Kubernetes Documentation, *Kubernetes API Concepts***: `resourceVersion` semantics, efficient `Watch` detection, `410 Gone` handling, and Watch Bookmarks ([https://kubernetes.io/docs/reference/using-api/api-concepts/](https://kubernetes.io/docs/reference/using-api/api-concepts/)).
[^k8s-apf]: **Kubernetes Documentation, *API Priority and Fairness (APF)***: `FlowSchema`, `PriorityLevelConfiguration`, concurrency isolation, and exemption of critical system heartbeats ([https://kubernetes.io/docs/concepts/cluster-administration/flow-control/](https://kubernetes.io/docs/concepts/cluster-administration/flow-control/)).
[^k8s-controllers]: **Kubernetes Documentation, *Controllers***: Level-triggered desired-versus-observed reconciliation loops ([https://kubernetes.io/docs/concepts/architecture/controller/](https://kubernetes.io/docs/concepts/architecture/controller/)).
