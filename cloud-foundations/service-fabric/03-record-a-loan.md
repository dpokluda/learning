# Service Fabric foundations, chapter 3: what did "loan confirmed" promise?

The library adds a feature: lend one physical copy of book 42 to one reader at a time. Alice and Ben might request it simultaneously.
For the catalog, replacing an empty API process was enough because Blob Storage already knew the title. For loans, someone must remember the borrower
and serialize competing decisions about the same copy. You could use an external database. To understand Service Fabric's **stateful Reliable Services**, let the service own that data instead.

## Follow the key before following the copies

The new named service is `fabric:/Bookshelf/Loans`. Imagine two **partitions**: one owns book IDs 0 through 99, the other owns 100 through 199.
A partition divides responsibility for *different* records. The API uses the book ID as a partition key when resolving `Loans`.
Sending a loan for book 42 to the partition for book 142 would be wrong even if that partition were perfectly healthy.

Within each partition there are **replicas**: copies of the *same* partition's data and the code that serves it.
Each partition has its own **primary**, which accepts writes, and **secondaries**, which receive replicated changes.
For the partition that owns book 42, suppose A is primary and B and C are secondaries. Another partition can have its primary on a different node.
There is no single primary for the entire application.

Two tables now coexist. The *partitioning scheme* tells a client that key 42 belongs to the lower range.
The *replica configuration* tells the runtime that A currently serves that range as primary, with B and C as secondaries.
The first is part of the service's design; the second changes when members fail or work moves. A **failover unit** in cluster diagnostics refers to a partition
whose instances or replicas are managed together. It does not mean an entire node, which may host replicas from many unrelated failover units.

This distinction also explains two different scaling proposals. Adding a secondary gives a partition another copy; it does not give that partition a second writer.
Distributing books across additional partitions can distribute writes for *different* books. It need not relieve contention for a single very popular book.
A **partition key** is an application routing decision that has consequences for both capacity and correctness, not a way to ask for a lightly loaded VM.

## Follow one transaction

The API resolves the primary for key 42 and asks it to lend the book to Alice. The primary uses a **persisted Reliable Dictionary**, a transactional collection managed by the runtime.
Represent an active loan as an entry keyed by book ID. In one transaction, try to add `42 -> Alice` **only if key 42 is absent**.
If the key already exists, decline the loan. When the book is returned, the service removes the entry in another transaction.
Why not read the key and then write unconditionally? Alice and Ben could both read "absent" before either writes.
Replicating the last value faithfully would leave one borrower in the dictionary and two people holding confirmations.
In the .NET programming model, `IReliableStateManager` gives the service access to its Reliable Collections and creates the `ITransaction`.
The changed entry is not confirmed just because an operation on the dictionary returned success. The service awaits the transaction's `CommitAsync` before telling Alice "confirmed."
The runtime's **Replicator** propagates the logged changes to the other replicas in this configuration.
The FM is responsible for configurations; it is **not** contacted to approve each loan. Nor is the CRM choosing where to send each write.

In this steady three-replica configuration, a commit needs a **quorum**: the primary and at least one secondary have logged the transaction.
Why not acknowledge as soon as A has it? If A alone knew about the loan and disappeared, the survivors could lend the same copy again.
Why not wait for all three? One unavailable secondary would stop every loan even when two replicas can safely agree.
Majorities overlap: any two groups of two among A, B, and C have a member in common. The replication and failover protocols use that overlap and the replicas' histories
to preserve committed writes as roles change. This protection applies to the Reliable Dictionary, not to an arbitrary field in your .NET class.

Here is a snapshot just before A sends the confirmation. B has logged the transaction; C is briefly behind.

```text
Partition 0-99      Role        Loan for book 42 in the log
Node A              primary     Alice
Node B              secondary   Alice
Node C              secondary   not yet
```

Cover A's row. A copy of the decision still exists on B. You cannot look only at C and conclude that book 42 is available.
This is the difference between *some reachable replica* and a replica that can safely serve as the next primary.

If A fails after the commit, the survivors can establish a suitable new primary, briefly pausing writes while they do so.
If only C is reachable, it cannot safely promise a new loan in this configuration. Being alive isn't proof that C has the latest committed history or the right to write.

## What survives a restart and what survives a mistake?

The persisted collection's local log and checkpoints let a replica reconstruct its state after a process restart with its disk intact.
Replication makes that state available beyond a single node. Neither mechanism reverses a successfully committed application bug:
if Bookshelf lends the wrong book, the system is faithfully protecting the wrong decision.
A backup or compensating business transaction answers a different recovery question. Likewise, sending an email is outside this dictionary transaction;
the platform does not make an external side effect atomic with the loan.

**Try it.** A commits Alice's loan, but its response is lost. Alice sees a timeout and retries on the new primary. Is the book available? Did the first request fail?
How could the API give Alice a useful answer without recording a second loan?

<details><summary>Reason it through</summary>

The committed loan survives; the missing response doesn't undo it. A timeout tells Alice she doesn't know the outcome.
One design gives the borrowing attempt a stable request ID and stores that ID and its result in the same transaction as the loan.
On a retry the service can recognize the original attempt and return its result. A new attempt by Ben is different and should find the copy unavailable.
Replication preserves the service's decision; the application protocol makes the decision intelligible to a caller who missed the reply.

</details>

**Next:** [Lose node A](./04-lose-a-node.md).
Reference: [Reliable Collections](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-reliable-collections). [Book contents](./README.md).
