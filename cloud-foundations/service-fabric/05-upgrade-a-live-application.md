# Service Fabric foundations, chapter 5: upgrade without breaking the promise

Your first on-call shift begins with a release. Bookshelf v2 changes the catalog response and adds a field to a loan record.
The cluster looks healthy and a new application type version is available. Why not replace every process at once?
Remember that the stateless API needs a reachable instance, while each stateful partition needs enough replicas to continue safely.
An application upgrade has to preserve both, not just finish installing packages. Start from the healthy placement in chapter 1 again, this time with no failed node.

There are three different changes engineers call a "cluster upgrade." The team can upgrade the **Bookshelf application type version**, the **Service Fabric runtime**,
or the **OS and infrastructure** of a node type. They have different owners, artifacts, and failure modes.
Here CM is upgrading the named application `fabric:/Bookshelf` to a new application type version. It isn't upgrading the cluster runtime or reimaging the VM.

## Why domains appear on the cluster diagram

A **fault domain** groups infrastructure that might fail together, for example nodes sharing a physical dependency.
An **upgrade domain** groups nodes that can undergo a planned upgrade together. One asks "what might go down at the same time?";
the other asks "what will we deliberately take through this change together?" They describe different risks.
Spreading copies across nodes is a start. Spreading them across the relevant domains matters when the planned or unplanned interruption affects more than one node.

Imagine three upgrade domains, A, B, and C, with one replica of our loans partition in each. There are also API instances in different domains.
In a **monitored rolling application upgrade**, Service Fabric applies the new version one domain at a time and evaluates health according to the configured upgrade policy.
It may need to change replica roles and wait for replicas to become ready. For a while, old and new code coexist.
If the configured health evaluation fails, the selected failure action determines whether to roll back or wait for intervention. "Monitored" does not mean "automatically safe."

Make the failure budget concrete. For the partition with replicas on A, B, and C, suppose planned work makes A unavailable.
With B and C able to form a quorum, writes can continue after any necessary reconfiguration. Now lose B unexpectedly while A is still unavailable.
C alone cannot sustain those writes in the original three-replica configuration. Labelling nodes with fault domains and upgrade domains doesn't grant an extra vote.
For any claimed availability guarantee, take the actual **per-partition placement**, cross out all replicas lost in the assumed events, and count the survivors.
A cluster-wide count of healthy VMs is not a substitute.

## Read a release from the reader's point of view

Suppose the first upgraded API instance opens its listener. Cluster health looks fine, but completed book lookups through that instance start returning empty titles.
The new code expects `displayTitle`; the publisher still writes `title`. A process count and an open listener both miss this defect.
An application health report tied to failed book lookups, or a release check that reads a known book, provides different evidence.
Observe it while the release still affects a limited part of the application, not only after every domain has changed.

This is where two similarly named system services matter. **Health Manager (HM)** stores reports on entities such as replicas, partitions, services, applications,
and nodes. A report has a source and property: the runtime can report a placement problem while Bookshelf reports a failure to load its catalog.
Health evaluation combines reports and child-entity health under policy. The **Cluster Manager** uses that evaluation and the monitoring policy to decide whether the application upgrade may advance.
HM isn't the node failure detector, and an operator seeing a warning doesn't by itself prove the configured upgrade policy considers that warning fatal.

In **Service Fabric Explorer (SFX)**, an overview is a starting point for investigation. Drill from the application to the affected service, partition, and replica.
Read the source, description, and timing of the health event; correlate that with version, upgrade domain, and the behavior of actual requests.
`InBuild` describes lifecycle progress; `QuorumLoss` describes a partition unable to form the needed quorum. A green process check can coexist with either a data-path failure
or a failure isolated to a different partition. None of these labels alone tells you whether a loan was committed.

Now apply the same reasoning to `Loans`. If v2 persists a record in a shape v1 cannot read, reinstalling v1 does not restore the old bytes.
An unchanged v1 replica can also be promoted while the upgrade is in progress.
Choose an intermediate record format both versions can read, make the new field optional first, or separate writing the new format from deploying code that understands it.
Which sequence fits depends on the change. The essential question is whether every version that might become primary can interpret the committed records.

**Work the incident.** Mid-upgrade, catalog reads work. Loans for 42 time out; loans for 142 succeed. The inventory says the partition for 0-99 is reconfiguring,
while the partition for 100-199 has a ready primary. Would a healthy catalog check justify continuing? What would you examine before forcing a retry?

<details><summary>Reason it through</summary>

Hold the next upgrade step while the affected partition is understood. A catalog read exercises the stateless API and Blob Storage, not a commit on the loans partition.
Check the replica roles, availability, and upgrade progress for 0-99. Can it establish a primary with a quorum? Is the client resolving the current primary?
The different result for 142 helps localize the problem; it doesn't prove whether placement, recovery, or client resolution is responsible.
For the timed-out loan, check the recorded outcome or use the same request ID rather than issuing a new borrowing decision.

</details>

**Next:** [Read the Essentials diagram](./06-read-the-essentials-diagram.md).
Reference: [application upgrades](https://learn.microsoft.com/azure/service-fabric/service-fabric-application-upgrade). [Book contents](./README.md).
