# Service Fabric foundations, chapter 1: read a healthy cluster

An engineer says, "We lost a node, but the service is still there." What survived: a name, a process, a reachable endpoint, or a committed piece of data?
Service Fabric gives those things different lifetimes. Once you can tell them apart, its architecture diagram starts to explain behavior rather than just name components.
This book assumes experience building and operating services, but no exposure to Service Fabric or Kubernetes.

## One cluster, three views

Start with a stack you might inherit. A gateway accepts HTTPS. Behind it, the named application `fabric:/Bookshelf` has two services.
`Api` is stateless: it reads the catalog from external Blob Storage. `Loans` is stateful: it keeps each loan record in a **partition**, replicated across nodes.
A *partition* is the unit of data ownership and failover. A *replica* is one copy of that partition's service logic and state.
Read this picture from the bottom up the first time. The rows describe responsibilities; they are **not** a chain of network calls.

```text
Application       fabric:/Bookshelf/Api            fabric:/Bookshelf/Loans
                  instances on A and B             partition for book 42: A primary, B and C secondary

Cluster services  Cluster Manager + Image Store    provision and upgrade applications
and reliability   Failover Manager + CRM           maintain replica configurations and choose placements
                  Naming Service / Health Manager  resolve endpoints / evaluate reported health

On each node      Hosting activates the code. Local reliability components manage its replicas.
                  For stateful replicas, the Replicator transfers changes between copies.

Membership        Federation organizes the nodes into a logical ring; Lease Agents help detect loss.
and transport     Transport carries the cluster's internal messages between nodes.

Azure             VMs grouped into node types; networks, disks, fault and upgrade boundaries
```

In the example A, B, C, and D are eligible workload nodes. D has spare capacity. Other nodes hosting the cluster's system services are omitted.
These letters are not zones, partitions, or upgrade domains. We'll use the same starting placement through chapter 4 so that changing one assumption has a visible effect.

## A node can have two quite different roles

Look at the bottom row first. In an Azure Service Fabric **managed cluster**, a **node type** is a group of nodes with a common infrastructure configuration.
For example, the team can use a primary node type for system services and a separate node type sized for its stateful workload.
Each managed-cluster node type is backed by a virtual machine scale set. The managed-cluster resource provider creates and manages the underlying infrastructure;
your team still chooses node types, capacity, application placement rules, and upgrade policies.
With a classic Azure cluster more of the supporting Azure resources are explicitly provisioned by the team. The application concepts above that line are the same.

The word *primary* is overloaded. A **primary node type** supports the operation of the cluster, including its system services.
A **primary replica** is the current write authority for **one application partition**. In the picture A can be on a *secondary node type* and still host the *primary replica* for book 42.
A failover can change that replica role without changing A's node type. Moving a public IP or resizing a VM is a different operation altogether.

## What makes the nodes a cluster?

Being on the same virtual network isn't sufficient. How do the survivors agree on where to route an internal message after a machine leaves?
Service Fabric's **Transport** provides point-to-point communication. **Federation** builds membership and consistent routing on top of it.
Think of the **Federation ring** as an ordered address space wrapped back on itself. Nodes own ranges of *internal routing tokens*.
When a node joins or leaves, the membership protocol changes ownership of affected ranges. This is the useful intuition behind **consistent hashing** here:
adding D can change who owns an interval without renumbering every destination in the cluster.
The ring is logical: neither the network cabling nor an HTTP request must go around a circle.

Maintaining that view requires more than pinging a peer. If A can't hear B, A can't tell from silence alone whether B died or the link between them failed.
The **Lease Agent** participates in maintaining time-bounded liveness relationships between nodes; lease renewal and arbitration help the cluster resolve ambiguous failures.
That gives the reliability layer a basis for reacting to membership changes. A lease is **not** proof that a particular loan was committed.
And Federation's routing token is **not** Bookshelf's partition key: changing the ring doesn't redefine which book IDs belong to a loan partition.

The detailed guide also refers to **seed nodes**. These nodes help maintain the availability of the cluster itself, including serving as tiebreakers in certain network failures.
They are not witnesses that acknowledge Bookshelf's writes. A warning about seed nodes and a warning that one loan partition lost quorum concern different sets of participants.
When a colleague says "we still have a majority," the first question is *a majority of what?*

## What Service Fabric runs for itself

The `fabric:/System` label in a cluster diagram identifies system services, not another host that every customer request visits.
The **Cluster Manager** manages application lifecycle. The **Failover Manager** tracks partitions and coordinates changes to their replica sets;
the **Cluster Resource Manager (CRM)** determines suitable placements from node capacities, constraints, and load.
The **Naming Service** lets a caller resolve a logical service name to current endpoints. The **Health Manager** collects health reports and evaluates them under policy.
These are platform responsibilities. Some are implemented by replicated system services and others by subsystems in the runtime; don't expect a separately deployable app for every box.

Here's a useful consequence: if the FM itself loses quorum, an already running API can still answer requests through a known, reachable endpoint.
What you have lost is the ability to rely on the FM to repair subsequent failures. Successful traffic right now does not prove that the control plane can restore the service tomorrow.
This is why operators look at both customer requests and the health of `fabric:/System`.

**Try it.** A design review shows `primary node type`, `primary replica`, and `gateway` in three different boxes.
Which box must a loan write reach? Which one changes when a surviving secondary takes over? Who decides which reader may borrow the book?

<details><summary>Reason it through</summary>

The write must reach the current primary replica of the partition that owns the book. Its role and endpoint can change when a secondary takes over.
The client-facing gateway can keep its address, and the Azure node types don't change. The application's authorization and lending logic decide whether the reader may borrow;
neither cluster membership nor primary status answers that question.

</details>

**Next:** [Deploy a version, then call it](./02-deploy-and-resolve.md).
References: [Service Fabric architecture](https://learn.microsoft.com/azure/service-fabric/service-fabric-architecture) and
[managed-cluster node types](https://learn.microsoft.com/azure/service-fabric/how-to-managed-cluster-modify-node-type).
For the failure distinction, see [cluster availability](https://learn.microsoft.com/azure/service-fabric/service-fabric-disaster-recovery#availability-of-the-service-fabric-cluster). [Book contents](./README.md).
