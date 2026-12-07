# Kubernetes foundations, chapter 6: read the Essentials diagram

Open [Kubernetes Essentials, module 1](../../kubernetes-essentials/01-architecture-control-plane-and-reconciliation.md).
Its opening diagram places `etcd`, `kube-apiserver`, scheduler, controllers, kubelet, container runtime, and network forwarding on one page.
The lines show how cluster state is maintained. It is a mistake to treat them all as hops in an HTTP request.

## Draw three paths for Meridian

In the detailed guide, Meridian operates regional AKS clusters. Its ingestion API is already running on worker nodes.
The cluster needs to maintain a set of ready ingestion Pods, but ingesting a customer event does not require the application to call the Kubernetes API.
Try drawing these three paths without the diagram:

1. **Deploy:** A release changes a Deployment's Pod template. Which component records the change, who creates new Pod objects, who assigns them to nodes, and who actually starts the containers?
2. **Serve:** A customer event reaches an already configured entry point and a ready Pod. Which components established that path, and which of them must be available *during this particular request*?
3. **Repair or scale:** A node fails while traffic is increasing. Which observations need to change, where would replacement Pods come from, and what if every remaining node is full?

<details><summary>Trace the three paths</summary>

**Deploy.** The API server authenticates and authorizes the release client, validates the requested changes, and persists the desired state in `etcd`.
The Deployment and ReplicaSet controllers reconcile their objects; the scheduler assigns new Pods to eligible nodes. The node's kubelet uses the local container runtime to start the assigned workload.
A release with permission to update a Deployment doesn't thereby give that workload permission to read Azure data.

**Serve.** Discovery and controllers supplied backend information; the cluster networking implementation programmed forwarding.
For a healthy, existing route the entry point, network, ready application process, and any required business dependencies serve the event.
Neither scheduler nor `etcd` handles each packet. If the application does a Kubernetes API lookup per event, it has introduced a dependency the original architecture explicitly avoided.

**Repair or scale.** Node and Pod state must be observed; the controllers maintain the requested copies and update endpoint information as readiness changes.
The scheduler still needs a suitable node. A **Horizontal Pod Autoscaler (HPA)** changes the workload's desired replica count based on metrics.
Node autoscaling, if configured and within limits, supplies more worker capacity for Pods that cannot be placed.
HPA asking for more Pods does not itself create VMs, bypass cloud quota, or make the new Pods ready.

</details>

## Readiness check: the management path slows while ingestion looks healthy

Imagine the Kubernetes API is temporarily unavailable to controllers. All current Pods and their network paths are initially healthy.
A customer event succeeds, a deployment change cannot be submitted, and a platform alert says autoscaling cannot update the workload.
A colleague concludes that the alert must be false because ingestion is still green. Then one worker loses connectivity and demand rises.
Predict what can keep working, what can become stale, and which observations you would seek when the API recovers.

<details><summary>Reason it through</summary>

There is no contradiction. Already-running application processes and programmed routes can continue to serve while management operations fail.
That is **static stability**, not an availability guarantee. A dead worker can remain in stale backend information, reducing success or capacity before replacements become ready.
Scaling decisions cannot take effect through an unavailable API. Neither the old green customer graph nor a count of declared replicas establishes that the service can now repair itself.
Compare actual customer success, desired versus available replicas, pending Pods and scheduling events, node conditions, and ready EndpointSlices.
If Pods are pending for capacity, inspect pool capacity and scaling limits. If Pods are ready and selected but customer operations fail, inspect the request path rather than assuming a scheduler problem.

</details>

**Go deeper:** [control plane and reconciliation](../../kubernetes-essentials/01-architecture-control-plane-and-reconciliation.md),
[Pod lifecycle and probes](../../kubernetes-essentials/03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md), or
[AKS networking](../../kubernetes-essentials/04-networking-azure-cni-gateway-api-and-snat.md). [Book contents](./README.md).
