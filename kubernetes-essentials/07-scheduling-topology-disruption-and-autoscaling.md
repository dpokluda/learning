# 07: Scheduling, Topology, Disruption, and Autoscaling

Running three replicas of a `.NET` service does not make it zone-resilient if `kube-scheduler` happens to bin-pack all three onto the same node in Availability Zone 1.
Conversely, locking down a service with an overly strict `PodDisruptionBudget` can freeze `AKS` security node upgrades across an entire cluster, and relying on CPU-based `HPA` to scale async `Service Bus` consumers leaves message queues backing up by millions while worker pods sit calmly at `8%` CPU.

This module covers how `kube-scheduler` places pods across specialized `AKS` node pools, how `topologySpreadConstraints` and `PodDisruptionBudget`s protect availability without deadlocking node drains, and how **`HPA`**, **`KEDA`**, and **Node Autoprovisioning (`NAP` / Karpenter)** coordinate elastic pod and VM scaling.

> **Prerequisites & related fundamentals:** Builds on [Module 02](./02-containers-cgroups-and-dotnet-runtime-mechanics.md) and [Module 03](./03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md); see [`../azure-essentials/Module 02`](../azure-essentials/02-compute-hosting-and-execution-models.md) for pod-versus-node scale latency and [`Module 07`](../azure-essentials/07-messaging-event-hubs-service-bus-and-event-grid.md) for `Event Hubs` and `Service Bus` partitioning.

---

## 1. Scheduler mechanics, `AKS` node pools (`System`, `User`, `Spot`), and `PriorityClass`

Whenever a `Pod` exists with `.spec.nodeName` empty, `kube-scheduler` runs a two-stage pipeline[^k8s-scheduler]:
1. **Filtering (Predicates)**: Eliminates nodes that cannot run the Pod: insufficient unallocated `requests` (`allocatable - sum(existing requests)`), untolerated node `taints`, unsatisfied `nodeSelector`/hard `affinity`, or `WaitForFirstConsumer` volume zone conflicts. Remember: **`kube-scheduler` never looks at `limits` or live `kubectl top` CPU usage; it bin-packs strictly against declared `requests`.**
2. **Scoring (Priorities)**: Ranks surviving nodes (`0..100`) across plugins such as `NodeResourcesFit`, `InterPodAffinity`, `PodTopologySpread`, and `ImageLocality`, binding the Pod to the highest-scoring node.

Production `AKS` clusters isolate workloads across at least two (and often three) node pool classes using **Taints** (repel pods unless tolerated) paired with **Node Affinity** (attract pods to the intended pool)[^aks-nodepools]:

| Node Pool Type | Taint & Scheduling Guardrail | Backing Azure VM Profile | What Runs Here |
| --- | --- | --- | --- |
| **`System` Pool** | `CriticalAddonsOnly=true:NoSchedule` (`>= 3` nodes across AZs 1, 2, 3) | Dedicated general-purpose VMs (`Dv5` / `Dpds_v6`) | **Only** `kube-system` critical pods (`CoreDNS`, `konnectivity-agent`, CSI/Cilium controllers, `metrics-server`). Protects cluster DNS from noisy app spikes. |
| **`User` Pool(s)** | Untainted default (or workload-labeled, e.g., `workload=compute`) | Compute/memory-optimized (`Fdsv5`, `Edsv5`, Arm64 Cobalt `Dpds_v6`) | Stateless `.NET` APIs, gRPC rule engines, and steady background workers. |
| **`Spot` / `GPU` Pool** | `kubernetes.azure.com/scalesetpriority=spot:NoSchedule` (or `sku=gpu:NoSchedule`) | Discounted interruptible Azure Spot VMs (`30s` eviction notice) or `NC`/`ND` GPUs | Fault-tolerant checkpointed batch/queue workers or ML inference. **Always pair a Spot `toleration` with `nodeAffinity`** so Spot pods do not spill onto expensive regular nodes unless intended. |

Inside multi-team clusters, combine per-namespace **`ResourceQuota`** (capping aggregate `requests.cpu`, `requests.memory`, and object counts) with **`PriorityClass`**: critical customer-facing APIs (`priority: 10000`) can preempt lower-priority batch backfills (`priority: 100`) when capacity tightens during an AZ outage.

---

## 2. Multi-AZ `topologySpreadConstraints` and `PodDisruptionBudget` drain traps

Hard `podAntiAffinity` (`requiredDuringSchedulingIgnoredDuringExecution` with `kubernetes.io/hostname`) guarantees no two pods share a VM, **but stalls scaling the moment `replicas > nodeCount`**.
Modern Kubernetes uses **`topologySpreadConstraints`** to balance replicas evenly across **both Availability Zones and Nodes** simultaneously[^k8s-topology]:

```yaml
topologySpreadConstraints:
  - maxSkew: 1
    topologyKey: topology.kubernetes.io/zone
    whenUnsatisfiable: DoNotSchedule          # Enforces e.g. 4 / 4 / 4 across AZ 1, AZ 2, AZ 3
    labelSelector:
      matchLabels:
        app: meridian-ingest-api
    matchLabelKeys:
      - pod-template-hash                     # Scopes skew to the active ReplicaSet during rolling updates.
```

Including `matchLabelKeys: [pod-template-hash]` prevents old terminating `ReplicaSet` pods from skewing placement of the newly rolling-out `ReplicaSet`.

### Avoiding `PodDisruptionBudget` (`PDB`) Node-Drain Deadlocks

A **`PodDisruptionBudget`** (`policy/v1`) limits **voluntary evictions** (`kubectl drain`, `AKS` node-image upgrades, and Karpenter node consolidation); it cannot stop an involuntary VM power failure[^k8s-pdb].
Watch out for two notorious `PDB` misconfigurations that break `AKS` cluster maintenance:
1. **Zero Allowed Disruptions (`disruptionsAllowed: 0`)**: Setting `minAvailable: "100%"`, `maxUnavailable: 0`, or **`minAvailable: 1` on a Deployment with `replicas: 1`** sets `disruptionsAllowed = 0` permanently. Every `AKS` upgrade drain fails and times out. Always run **`replicas >= 3`** across 3 AZs for HA services and express `PDB`s using **`maxUnavailable: 1`** (or `"25%"`), which stays safe even if someone scales the Deployment down to `1` or `2` in staging.
2. **Stuck Drains on Crashing Pods**: By default, `kube-apiserver` waits for existing pods to become `Ready` before evicting another pod. If a buggy release leaves pods stuck in `CrashLoopBackOff`, node drains stall unless you set **`unhealthyPodEvictionPolicy: AlwaysAllow`** (GA since Kubernetes `1.27`)[^k8s-pdb]:

```yaml
apiVersion: policy/v1
kind: PodDisruptionBudget
metadata:
  name: meridian-ingest-pdb
  namespace: meridian
spec:
  maxUnavailable: "25%"
  unhealthyPodEvictionPolicy: AlwaysAllow
  selector:
    matchLabels:
      app: meridian-ingest-api
```

---

## 3. Three-layer autoscaling: `HPA`, `KEDA` + Workload Identity, and `NAP` (Karpenter)

Elastic scaling on `AKS` operates across **two distinct loops and timescales**[^aks-scale]:

```text
Layer 1: Pod Autoscaling (Seconds on Warm Node Capacity)
  * Synchronous HTTP/gRPC CPU/RPS ---> HPA (autoscaling/v2, stabilizationWindowSeconds: 300)
  * Async Queue/Stream Lag ----------> KEDA ScaledObject (Service Bus / Event Hubs via Workload ID)
                     |
                     v  (Creates new Pods -> if nodes full, Pods enter Pending)
Layer 2: Node Autoscaling (45 to 120 Seconds to Boot Azure VM + Pull Image)
  * Pending Pods --------------------> AKS Node Autoprovisioning (NAP / Karpenter) or Cluster Autoscaler
```

Keep three autoscaling mechanics sharp:
- **Why CPU `HPA` Fails on Async `.NET` Queue Workers**: `HPA` computes $\text{desiredReplicas} = \lceil \text{currentReplicas} \times (\text{currentMetric} / \text{targetMetric}) \rceil$ with a default `5-minute` (`300s`) scale-down stabilization window to prevent thrashing. A `.NET` `BackgroundService` awaiting `Service Bus` or downstream HTTPS I/O spends `92%` of wall-clock time suspended asynchronously on `epoll`, burning minimal CPU even when `250,000` messages are queued.
- **`KEDA` (`Kubernetes Event-Driven Autoscaling`) + Workload Identity**: Enable the managed **`AKS KEDA` add-on** (`--enable-keda`) to scale `.NET` workers from `minReplicaCount` (`0` for non-latency-critical batch jobs, `>= 2` for warm SLA paths) up to `maxReplicaCount` (capped at your `Event Hubs` partition count or downstream DB connection budget) using secretless Entra Workload Identity[^aks-keda]:

```yaml
apiVersion: keda.sh/v1alpha1
kind: TriggerAuthentication
metadata:
  name: meridian-sb-auth
  namespace: meridian
spec:
  podIdentity:
    provider: azure-workload
    identityId: "77777777-8888-9999-aaaa-bbbbbbbbbbbb"
---
apiVersion: keda.sh/v1alpha1
kind: ScaledObject
metadata:
  name: meridian-remediation-scaler
  namespace: meridian
spec:
  scaleTargetRef:
    name: meridian-remediation-worker
  minReplicaCount: 3
  maxReplicaCount: 48
  cooldownPeriod: 300
  triggers:
    - type: azure-servicebus
      metadata:
        namespace: meridian-weu-sb
        queueName: remediation-commands
        messageCount: "50"              # Target 1 worker pod per 50 active queued messages
      authenticationRef:
        name: meridian-sb-auth
```

- **Node Autoprovisioning (`NAP` / Managed Karpenter) vs `Cluster Autoscaler`**: Classic `Cluster Autoscaler` scales pre-created homogeneous VMSS node pools (forcing you to maintain separate pools per VM size and AZ). **`AKS Node Autoprovisioning (`NAP`)`** runs managed **Karpenter** (`NodePool` and `AKSNodeClass` CRDs): when pods go `Pending`, `NAP` evaluates their exact aggregate CPU, RAM, architecture (`amd64`/`arm64`), and zone constraints, provisions the best-fitting Azure VM SKU directly in ~`45-90 seconds`, and **consolidates** underutilized nodes during quiet hours while respecting `PDB`s[^aks-nap]. To absorb instantaneous `10x` traffic spikes without waiting `90 seconds` for a cold VM boot, run **low-priority "headroom/overprovisioning" pause pods** (`priority: -10`) that reserve warm idle capacity, get preempted in `< 2 seconds` by real `meridian-ingest-api` pods, and immediately trigger `NAP` in the background to replenish the buffer.

---

## 4. Scheduling and autoscaling in `Meridian`

Each **`Meridian`** stamp isolates cluster add-ons onto a 3-AZ `System` pool and lets **`NAP` (Karpenter)** manage compute-optimized `User` nodes plus a Spot `NodePool` for non-real-time archive compaction.
`meridian-ingest-api` spreads evenly across AZs (`maxSkew: 1` with `matchLabelKeys: [pod-template-hash]`), protects drains via a `maxUnavailable: "25%"` `PDB` (`unhealthyPodEvictionPolicy: AlwaysAllow`), maintains `15%` warm burst headroom via low-priority pause pods, and scales `meridian-remediation-worker` on `Service Bus` queue lag via **`KEDA` + Entra Workload Identity**.

---

## Before you move on

- **`kube-scheduler` bin-packs strictly on `requests`**, `System` node pools must taint away application pods (`CriticalAddonsOnly=true:NoSchedule`), and Spot/GPU pools need **both** taints/tolerations and `nodeAffinity`.
- **Balance replicas across AZs with `topologySpreadConstraints` (`matchLabelKeys: [pod-template-hash]`)**, and write `PDB`s with `replicas >= 3`, `maxUnavailable` (never `minAvailable: 100%` or `replicas: 1` + `minAvailable: 1`), and `unhealthyPodEvictionPolicy: AlwaysAllow`.
- **Use `HPA` for synchronous CPU/RPS services, `KEDA` (+ Workload Identity) for async queue/stream lag**, and **`NAP` (Karpenter) + low-priority headroom pods** to bridge the `90-second` gap between pod scale and VM scale.

Quick self-check before moving on: a `meridian-remediation-worker` Deployment consumes a **32-partition Azure Event Hub**, uses CPU-based `HPA` (`targetCPUUtilizationPercentage: 70`, `maxReplicas: 120`), and has a `PDB` with `minAvailable: "100%"`.
Identify **three** flaws in this configuration (why CPU `HPA` misses lag, why `maxReplicas: 120` wastes `88` idle pods on a 32-partition Event Hub, and what `minAvailable: "100%"` breaks during patch Tuesday).
Review Sections 2 and 3 if needed, then continue to [Module 08: Packaging, GitOps, and Progressive Delivery](./08-packaging-gitops-and-progressive-delivery.md).

---

### Sources

[^k8s-scheduler]: **Kubernetes Documentation, *Kubernetes Scheduler & Taints and Tolerations***: Filtering and scoring phases, `requests`-based bin-packing, and node taints/affinities ([https://kubernetes.io/docs/concepts/scheduling-eviction/kube-scheduler/](https://kubernetes.io/docs/concepts/scheduling-eviction/kube-scheduler/)).
[^aks-nodepools]: **Microsoft Learn, *Manage System and User Node Pools in AKS***: `CriticalAddonsOnly` system pool isolation and Spot node pool configuration ([https://learn.microsoft.com/azure/aks/use-system-pools](https://learn.microsoft.com/azure/aks/use-system-pools)).
[^k8s-topology]: **Kubernetes Documentation, *Pod Topology Spread Constraints***: `maxSkew`, `topology.kubernetes.io/zone`, and `matchLabelKeys: [pod-template-hash]` rollout behavior ([https://kubernetes.io/docs/concepts/scheduling-eviction/topology-spread-constraints/](https://kubernetes.io/docs/concepts/scheduling-eviction/topology-spread-constraints/)).
[^k8s-pdb]: **Kubernetes Documentation, *Specifying a Disruption Budget for Your Application***: Voluntary eviction math, avoiding `disruptionsAllowed: 0` deadlocks, and `unhealthyPodEvictionPolicy` ([https://kubernetes.io/docs/tasks/run-application/configure-pdb/](https://kubernetes.io/docs/tasks/run-application/configure-pdb/)).
[^aks-scale]: **Microsoft Learn, *AKS Scaling Overview: HPA, KEDA, Cluster Autoscaler, and NAP***: Pod-versus-node autoscaling architecture ([https://learn.microsoft.com/azure/aks/concepts-scale](https://learn.microsoft.com/azure/aks/concepts-scale)).
[^aks-keda]: **Microsoft Learn, *Application Autoscaling with the KEDA Add-on on AKS***: `ScaledObject` and `TriggerAuthentication` with `azure-workload` identity ([https://learn.microsoft.com/azure/aks/keda-about](https://learn.microsoft.com/azure/aks/keda-about)).
[^aks-nap]: **Microsoft Learn, *Overview of Node Auto-Provisioning (NAP) in AKS***: Managed Karpenter `NodePool` and `AKSNodeClass` SKU selection and consolidation ([https://learn.microsoft.com/azure/aks/node-auto-provisioning](https://learn.microsoft.com/azure/aks/node-auto-provisioning)).
