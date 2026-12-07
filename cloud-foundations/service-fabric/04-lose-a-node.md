# Service Fabric foundations, chapter 4: lose node A

Return to the [healthy cluster](./01-read-a-healthy-cluster.md). A runs an API instance **and** the primary for the loan partition containing book 42.
B runs the other API instance and a secondary for that partition; C runs another secondary. D is eligible and has room.
Suppose A becomes unreachable immediately after committing Alice's loan. The gateway still has A's old endpoint in its cache.
One missing machine has created four different problems. Calling all of them "failover" hides most of the engineering.

## 1. Is A still a participating node?

From the gateway's perspective a call timed out. That is evidence about one connection, not proof that A failed.
Inside the cluster, Federation uses node-to-node communication, leases, and arbitration to make membership decisions even when communication is asymmetric.
A live but isolated machine must not continue exercising ownership merely because its operating system is still running.
Once the runtime treats A as down, the reliability subsystem can act on its lost instances and replicas.
If only the API process crashed while the node remained a member, the cluster could recover the service locally instead. A process exit is not a ring departure.

## 2. Who can safely accept the next write?

The **Failover Manager** initiates a **reconfiguration** for the affected stateful partition: a transition from one replica set and assignment of roles to another.
The node-local **Reconfiguration Agent (RA)** carries out and tracks replica transitions on its node in coordination with FM and the replica's runtime.
The protocol considers surviving replicas' histories and establishes the new configuration and primary.
An **epoch** identifies a generation of the partition's replication configuration; an old primary cannot rely on its old role to keep committing writes under the new configuration.
This is distinct from the node lease: membership describes participating nodes, while primary authority and committed history are per partition.

With the earlier committed transaction on A and B and enough surviving replicas, suppose B becomes the new primary.
This is **promotion**, not a new program starting with an empty dictionary. The application must tolerate role changes and stop primary-only work when it loses the role.
For example, code in a stateful Reliable Service's primary `RunAsync` must honor cancellation; recording the word "primary" at startup and trusting it forever is wrong.
If there is insufficient quorum to establish safe progress, a temporary inability to write is preferable to two conflicting confirmations.
The fact that the catalog can still serve reads tells us nothing about this partition's write availability.

## 3. Where does the missing capacity come from?

For `Api`, the FM sees a shortfall against the requested instance count. The CRM chooses a feasible placement, and Hosting activates a new instance, here on D.
It can serve a catalog request as soon as its listener and dependencies are ready. There is no loan state to copy into this API instance.

For `Loans`, promoting B restores a writer, not the original number of copies. CRM must also find a location that satisfies the stateful service's constraints.
Suppose D qualifies here too. A new secondary must **build**: it receives state and catches up with subsequent changes from the primary.
While building, an *idle secondary* is not interchangeable with an *active secondary* participating in the established replica set.
After sufficient progress and reconfiguration it can join as an active secondary. This can take materially longer than restoring writes on B.
Alternatively, the runtime may wait for a temporarily down persisted replica to return rather than immediately copying a large partition. Don't infer a deadline from this example.

```text
                         Before A is lost       One possible recovered configuration
API serving endpoints    A, B                   B, D
Loans, keys 0-99         A primary; B, C sec.   B primary; C, D active secondary
Book 42's partition      keys 0-99              still keys 0-99
Reader-facing URL        books.example.com      still books.example.com
```

## 4. Who tells callers that the address changed?

The gateway may learn about A's loss before or after the cluster does. After a stale connection fails, a Service Fabric-aware caller can re-resolve the service
and partition, select a current endpoint, and retry within its time budget **if the operation permits it**.
Naming and service resolution help it find the new endpoint; neither replays the failed operation.
An API instance calling `Loans` must resolve the **primary** for key 42, not any running replica. Its request ID lets B recognize Alice's already committed loan.

There are now three useful recovery times: the first successful catalog read through B, the first safe loan write on the new primary,
and the point when the replacement secondary is caught up. They need not occur together.
When somebody says "we recovered," ask which operation succeeded, for which partition, and whether the system can tolerate another loss yet.

**Work the incident.** After A is down, Service Fabric Explorer shows B as ready primary, C as active secondary, and D's new replica `InBuild`.
A loan request succeeds through a gateway that resolved B. Another gateway is still calling A. An operator proposes restarting D to restore the stale gateway.
Which evidence supports or contradicts that proposal?

<details><summary>Reason it through</summary>

B accepting a write and D still building are compatible. Serving writes and restoring full redundancy are different tasks.
The successful call through B is evidence that a reachable primary exists. Compare the failing gateway's cached endpoint and fresh resolution before changing any replica.
Investigate D separately if its build is not progressing, using replica progress and health rather than elapsed time alone.
Restarting D has no demonstrated connection to A's address in a gateway cache and may delay restoration of redundancy.

</details>

**Next:** [Upgrade a live application](./05-upgrade-a-live-application.md).
References: [reconfiguration](https://learn.microsoft.com/azure/service-fabric/service-fabric-concepts-reconfiguration),
[replica lifecycle and roles](https://learn.microsoft.com/azure/service-fabric/service-fabric-concepts-replica-lifecycle), and
[placement and balancing](https://learn.microsoft.com/azure/service-fabric/service-fabric-cluster-resource-manager-balancing). [Book contents](./README.md).
