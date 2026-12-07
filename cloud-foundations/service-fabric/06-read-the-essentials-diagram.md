# Service Fabric foundations, chapter 6: read the Essentials diagram

Open [Service Fabric Essentials, module 1](../../service-fabric-essentials/01-cluster-architecture-rings-and-managed-clusters.md) beside this chapter.
Look at the first diagram, then at its example of the `Meridian` quota service. Don't try to learn the token width, configuration knobs, or SKU limits on this pass.
Your test is whether you can explain an unfamiliar service on that cluster using the same reasoning you used for Bookshelf.

## Read the picture without treating it as a request trace

Start at the outside of the ring. The nodes and lease relationships explain how the runtime maintains membership and routes internal messages.
The `fabric:/System` label in the middle identifies platform capabilities such as Naming and Cluster Manager.
It doesn't designate a central machine or imply that an HTTP request traverses the ring before reaching an application.
Below the picture, read the rows as **dependencies**: the application models rely on hosting, naming, and reliability; the reliability mechanisms rely on membership and transport.
For each row, try naming something it *cannot* decide. Federation doesn't know whether a quota change committed. Naming can't promote a secondary. The CRM doesn't admit or reject a user's quota request.

Now find `SystemPrimary`, `GatewayStateless`, and `QuotaStateful` in the detailed guide. Those are example **node types**.
`IngressGateway` and `PolicyCoordinator` are **named application services**, not node types.
If the writer for a policy partition changes, a replica changes role; Azure does not convert `QuotaStateful` into the primary node type.
If the application receives a request for a particular customer, the application's partitioning scheme must supply the partition key.
Nothing about that customer's key says which node currently owns a Federation routing token.

## Paper exercise: one configuration change, two seemingly conflicting observations

For the exercise, assume a simplified Meridian deployment. The numbers and observations below are illustrative, not telemetry from the detailed guide.
`IngressGateway` has two stateless instances. `PolicyCoordinator` stores quota policies in a persisted Reliable Dictionary and has several partitions.
A request to **change** a policy is acknowledged only after its transaction commits. For tenant T, the client resolves partition P7.

```text
Before:      P7 primary on Q1; active secondaries on Q2 and Q3.
During:      Q1 becomes unreachable after a policy update was sent. The calling gateway times out.
Later:       Explorer shows Q2 as ready primary, Q3 active secondary, Q4 InBuild.
Gateway G1:  Fresh resolution for P7 returns Q2; a new policy operation succeeds.
Gateway G2:  Still attempts to contact Q1; calls for tenant T fail.
```

Before reading the answer, sketch three arrows: **publish a new application version**, **write tenant T's policy**, and **recover from losing Q1**.
For each arrow, explain who supplies the target, who does the work, and what you can actually infer from success.
Then decide whether the first policy update took effect, and whether it's safe to take Q3 down for maintenance just because G1 is working again.

<details><summary>Compare your reasoning</summary>

**Publish and deploy.** The Image Store distributes the package. Registering the type makes its version available; it doesn't switch the running application.
For an application upgrade, CM drives the transition for the named application and consults evaluated health. FM and placement logic maintain the required configuration;
Hosting activates the affected code on the selected nodes. None of those steps is the policy update a customer sent to P7.

**Write.** The gateway resolves the service and partition key to the primary for P7. The service applies its business rule and awaits the Reliable Collection transaction's commit.
The Replicator handles replication within the partition. Neither Image Store nor CRM sits between the gateway and each policy write.
G1's later success is evidence that P7 now has a serving writer. It doesn't establish whether the *earlier* update committed before its response was lost.
Read the authoritative operation result, or retry with the same operation identity if the service implements that contract. A new, non-idempotent request isn't a reliable way to find out.

**Recover.** Membership detection and leases concern Q1 as a node. FM coordinates reconfiguration of each affected partition, with the local RAs and replicators carrying out transitions.
CRM finds a feasible placement for missing capacity; Hosting and the replication machinery bring a new copy up and build its state.
The cluster can have a working primary on Q2 before Q4 is an active secondary. The new primary's endpoint becomes resolvable; G2 still needs to refresh and use it.
One gateway recovering before the other is consistent with the observations and is not evidence that Federation elected two primaries.

**Do not spend the remaining redundancy on the strength of G1's success.** Inspect P7's actual replica configuration and readiness, and check other partitions hosted on Q3.
In this exercise Q2 and Q3 are the two known active copies; do not count Q4 merely because it appears in the inventory.
Losing Q3 now can stop safe writes. "Can serve one request" and "can tolerate the next failure" are different operational claims.

</details>

## Where to go deeper

If you could draw those arrows, start [Essentials module 1: cluster architecture](../../service-fabric-essentials/01-cluster-architecture-rings-and-managed-clusters.md).
The ring protocol and the managed-cluster infrastructure now have a place in a system you recognize. If one arrow was hard to draw, follow that question instead:

| Question you want answered next | Detailed module |
| --- | --- |
| How does my .NET service publish a listener and respond to role changes? | [Programming models, lifecycle, and routing](../../service-fabric-essentials/02-programming-models-lifecycle-and-partition-routing.md) |
| How are writes fenced and transactions recovered across a primary change? | [Replicas, epochs, and Reliable Collections](../../service-fabric-essentials/03-stateful-replication-reliable-collections-and-transactions.md) |
| Why can't the cluster place another replica even with spare VMs? | [Partitioning, constraints, and load](../../service-fabric-essentials/04-partitioning-cluster-resource-manager-and-load-balancing.md) |
| Which health reports and rollout signals distinguish a slow build from a stuck upgrade? | [Safe upgrades and incident triage](../../service-fabric-essentials/05-safe-upgrades-security-observability-and-incident-triage.md) |

[Book contents](./README.md) · [Cloud Foundations](../README.md)
