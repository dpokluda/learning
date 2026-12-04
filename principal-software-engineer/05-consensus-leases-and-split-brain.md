# 05: Consensus, Leases, and Split-Brain

In Module 04 we saw that leader-follower replication simplifies write serialization because a single leader orders all mutations, and we saw that leaderless quorums (`R + W > N`) fail to guarantee linearizability when concurrent writes or partial failures occur.
That leaves the hardest question in distributed systems sitting right in the middle of the room: **when the leader stops responding, how does the cluster elect a new leader and agree on the exact sequence of committed operations without ending up with two active leaders corrupting the database?**
This problem is **distributed consensus**, and failing to solve it produces **split-brain**: two nodes simultaneously believing they are the sole authority and issuing conflicting writes.
In this module we walk through the mechanics of Single-Decree Paxos, Multi-Paxos, and Raft, examine how heartbeats and failure detectors trigger leadership transitions, and prove why time-bounded leases must be paired with monotonically increasing **fencing tokens** enforced by the storage layer to defeat zombie leaders.

> **Prerequisite:** [Module 01](./01-distributed-systems-models-and-failure-modes.md), [Module 03](./03-time-clocks-and-ordering-of-events.md), and [Module 04](./04-replication-quorums-and-anti-entropy.md).

---

## 1. The consensus contract and why split-brain happens

Suppose a cluster has a single leader `Leader 1` coordinating writes to a shared storage volume or replicated database.
At `12:00:00`, `Leader 1` enters a 15-second stop-the-world garbage collection pause (or its top-of-rack switch drops packets for 15 seconds).
From the perspective of the followers, `Leader 1` has stopped sending heartbeats.
Because the system must remain available, after a 10-second election timeout the followers promote `Leader 2` to take over.
Five seconds later, at `12:00:15`, `Leader 1` finishes its GC pause (or its network cable reconnects).
`Leader 1`'s in-memory state still says `isLeader = true`, and it immediately resumes flushing its queued writes to disk right on top of `Leader 2`'s writes.

This failure mode has a name: `Leader 1` is a **zombie leader**, and the cluster is in **split-brain**[^ddia-ch8][^joshi-pds].
To prevent split-brain and build fault-tolerant state machines, a consensus algorithm must satisfy four formal properties in a partially synchronous network[^ongaro-raft][^kleppmann-lectures]:
1. **Agreement (Safety)**: No two correct nodes ever decide on different values for the same log slot or decree.
2. **Validity (Integrity)**: Any decided value must have been proposed by some node in the cluster (no fabricating synthetic values).
3. **Termination (Liveness)**: Every non-faulty node eventually decides a value once the network stabilizes (assuming a majority of nodes, $\lfloor N/2 \rfloor + 1$, are reachable and non-faulty).

To tolerate $f$ crash-recovery failures, any consensus cluster requires at least $N = 2f + 1$ nodes so that any two majority quorums of size $f + 1$ are guaranteed to intersect in at least one node that remembers what happened in the previous round.

---

## 2. Basic Paxos: agreeing on a single write-once value

Before looking at leader election, understand what **Basic (Single-Decree) Paxos** is actually for[^lamport-paxos][^lamport-paxos-simple]:
**Basic Paxos is NOT for replacing a dead leader; it is for getting a cluster to agree on a single, write-once value so that once a winner is saved on a majority, no second proposer can ever overwrite it.**

### The Problem Basic Paxos Solves

Suppose we have **3 servers (`S1, S2, S3`)**, and two proposers race at the same time to set a write-once record (for example, who claims a unique username):
- **Proposer A** wants `"Alice"`.
- **Proposer B** wants `"Bob"`.
- Why does a 1-step write fail? If Proposer A sends `"Alice"` to `S1, S2` while Proposer B sends `"Bob"` to `S2, S3`, `S2` simply overwrites `"Alice"` with `"Bob"` and the cluster is split.

### What Each Server Stores (Initially Empty)

In Basic Paxos, every server stores three variables for the record being decided, **all initially empty**:
1. `promised_round` (`max_promised`): the highest round (ballot) number $n$ this server has promised to listen to (`0` initially).
2. `accepted_round` (`n_a`): the round number of the value currently saved in Phase 2 (`none` initially).
3. `accepted_value` (`v_a`): the saved value itself (`none` initially).

```
Proposer                        Acceptors (Majority of Servers, e.g. 2 of 3)
   |                                        |
   |--- Phase 1a: Prepare(round = n) ------>|  If n > promised_round:
   |                                        |    promised_round = n
   |<-- Phase 1b: Promise(n_a, v_a) --------|    return currently saved (n_a, v_a)
   |                                        |    (returns (none, none) if nothing saved yet!)
   |  [Rule: if all replies are 'none',     |
   |   use own value v; if any server       |
   |   returned an existing v_a, MUST       |
   |   adopt the v_a with highest n_a!]     |
   |                                        |
   |--- Phase 2a: Accept(round = n, v) ---->|  If n >= promised_round:
   |                                        |    promised_round = n
   |<-- Phase 2b: Accepted -----------------|    save (n_a = n, v_a = v) and ACK
```

### Step-by-Step Trace: Why `(n_a, v_a)` Prevents Overwriting the Winner

Trace what happens when **Proposer A (`round = 10`, wants `"Alice"`)** runs first, and **Proposer B (`round = 20`, wants `"Bob"`)** arrives next:

1. **Proposer A (`round = 10`, wants `"Alice"`)**:
   - **Phase 1 (`Prepare(10)`)**: Proposer A asks a majority (`S1` and `S2`): *"Promise to ignore any round `< 10`, and tell me if you already saved a value."*
     Neither server has saved anything yet, so both set `promised_round = 10` and reply **`(n_a = none, v_a = none)`** (**empty**).
   - **Phase 2 (`Accept(10, "Alice")`)**: Because all replies were `none`, Proposer A sends its own value `"Alice"`.
     `S1` and `S2` save **`(n_a = 10, v_a = "Alice")`**. **`"Alice"` has now won on a majority (`S1, S2`)!** (`S3` missed the messages and is still empty.)

2. **Proposer B (`round = 20`, wants `"Bob"`) arrives next**:
   - *Why does Paxos allow a higher `round = 20` if a chosen value can never change?* Because if Proposer A crashed, Proposer B **does not know whether Proposer A crashed *before* Phase 2 (leaving all servers at `v_a = none`, in which case Proposer B is free to pick `"Bob"`) or *after* Phase 2!**
   - **Phase 1 (`Prepare(20)`)**: Proposer B asks majority `S2` and `S3`. Both see `20 > 10` and update `promised_round = 20`.
     - `S3` replies `(none, none)`.
     - **But `S2` (which overlaps with Proposer A's majority `S1, S2`!) replies `(n_a = 10, v_a = "Alice")`**!
   - **Phase 2 (`Accept(20, "Alice")`)**:
     Because `S2` returned an already-saved value (`v_a = "Alice"`), Proposer B realizes **someone already won before me**!
     Instead of overwriting `"Alice"` with `"Bob"`, Proposer B is forced to send `Accept(20, "Alice")` so `S3` also gets `"Alice"` and the committed winner is preserved forever.

### From Basic Paxos to Multi-Paxos and Raft

Basic Paxos only decides **one write-once value**.
To build a real replicated database where a leader accepts an ongoing sequence of writes (`Index 1, Index 2, Index 3, ...`) and gets **replaced by a new leader** when it crashes, you need **Multi-Paxos** or **Raft**.
Because extending Basic Paxos into Multi-Paxos is notoriously subtle, modern systems (`etcd`, `CockroachDB`, `Consul`, `Kafka KRaft`) use **Raft** instead.

---

## 3. Raft: how leader election and log replication work in practice

Unlike Basic Paxos (which locks in a single value forever), **Raft** is explicitly designed to **elect a new Leader whenever the old Leader crashes** and let that Leader replicate an ordered log of writes in a single round trip[^ongaro-raft].

Raft divides time into strictly increasing integer **Terms** (`Term 1`, `Term 2`, `Term 3`, ...), where each new election starts a new `Term`[^joshi-pds].
At any moment, each server is a **Follower**, a **Candidate** (running an election), or the **Leader**.

```
                     heartbeat times out,         wins votes from
   startup           starts election              majority of cluster
     |               (Term = Term + 1)                    |
     v               ---------------->                    v
+----------+                                        +-----------+
| Follower | <------------------------------------- | Candidate |
+----------+      receives Heartbeat from           +-----------+
     ^            new Leader (or higher Term)           |   ^
     |                                                  |   |
     |            discovers server with                 |   | split vote timeout,
     |                 higher Term                      v   | retry in Term + 1
     |               +--------------+                   |   |
     +-------------- |    Leader    | <-----------------+   +---+
                     +--------------+
```

Trace how Raft works on **3 servers (`S1, S2, S3`)**:

### 1. Normal Operation (`Term 1`: `S1` is Leader, `1 RTT` Writes)

- `S1` is the Leader for **`Term 1`** and sends periodic **Heartbeats** to Followers `S2` and `S3` so they know `S1` is alive.
- A client sends `"Set X = 5"` to `S1`.
- `S1` appends `[Idx 1, Term 1: X=5]` to its log and sends it to `S2` and `S3`.
- `S2` saves it and replies `OK` (suppose `S3`'s network packet is delayed, so `S3` still has `lastIdx = 0`).
- As soon as a **majority (`S1 + S2 = 2 of 3`)** has written `[Idx 1]`, `S1` marks `[Idx 1]` **committed** and returns `Success` to the client in **1 round trip**!

### 2. `S1` Crashes $\to$ How `S2` Is Elected New Leader (`Term 2`)

Now `S1` crashes, so `S2` and `S3` stop receiving heartbeats.
Watch how Raft answers the three practical questions of leader election:

1. **Why don't `S2` and `S3` both start an election at the exact same millisecond?**
   Each Follower picks a **randomized election timeout between `150 ms` and `300 ms`** (for example, `S2`'s timer is `170 ms` and `S3`'s timer is `260 ms`).
   When `S1` dies, **`S2`'s timer fires first at `170 ms`**. `S2` increments the term to **`Term 2`**, votes for itself (`1` vote), and sends `RequestVote(Term 2, candidate = S2, lastIdx = 1)` to `S3` (and `S1`) *before* `S3`'s `260 ms` timer even expires!
   *(If `S2` and `S3` ever did time out at the exact same instant and split the vote 1-to-1, neither gets a majority, and both simply wait another random `150–300 ms` and retry in `Term 3`.)*
2. **How does Raft prevent out-of-date `S3` (missing `Idx 1`) from becoming Leader, and how many votes are needed?**
   Each server casts at most **1 vote per Term**, and **only votes `YES` if the candidate's log (`lastTerm`, then `lastIdx`) is at least as up-to-date as the voter's own log**:
   - If `S3` (`lastIdx = 0`) timed out first and asked `S2` (`lastIdx = 1`) for a vote, **`S2` would vote `NO`** because `S3` is behind `S2`!
   - When `S2` (`lastIdx = 1`) asks `S3` (`lastIdx = 0`) for a vote in `Term 2`, **`S3` votes `YES`** (`1 >= 0`).
   - You only need a **majority (`2 of 3`)**, not all servers (`S1` is dead and never replies). With its own vote plus `S3`'s vote (`2 of 3`), **`S2` immediately becomes the new Leader for `Term 2`**!
3. **How does `S3` learn that `S2` won the election?**
   The instant `S2` collects a majority of votes, it immediately sends an explicit **`Heartbeat / AppendEntries(Term 2, Leader = S2)`** message to all peers.
   That heartbeat tells `S3` *"I won `Term 2` and am now the Leader,"* resets `S3`'s election timer so `S3` stays a Follower, and replicates the missing `[Idx 1: X=5]` entry to `S3`.

### 3. What If Old `S1` Wakes Up Later (`Term 1` vs `Term 2`)?

Suppose `S1` was not dead, just frozen in a 15-second GC pause, and wakes up still thinking it is the Leader of **`Term 1`**.
When `S1` tries to send a heartbeat or write with `Term = 1` to `S2`, `S2` sees `msg.Term (1) < currentTerm (2)`, **immediately rejects the message**, and replies with `Term = 2`, forcing `S1` to step down to **Follower**!

---

## 4. Heartbeats, failure detection, and time-bounded leases

How does a distributed system detect dead nodes without drowning the network in traffic or triggering false failovers on minor network hiccups?
- **Direct Heartbeats (small 3 to 7 node consensus groups)**: In Raft or etcd, the Leader simply sends an empty heartbeat RPC to each Follower every `~50 ms`.
- **Gossip + Adaptive Timeouts (large 100 to 1,000+ node clusters)**: In systems like Cassandra or Dynamo, all-to-all heartbeats would require $O(N^2)$ messages per tick. Instead, each node exchanges heartbeat counters with a few random peers every second (**Gossip**, spreading news in $O(\log N)$ rounds) and uses an **adaptive failure detector** (**Phi Accrual**[^phi-accrual]) that adjusts its suspicion threshold dynamically based on recent network jitter rather than using a brittle fixed timeout[^dynamo-2007].

### Time-Bounded Leases

When a single worker or master needs exclusive permission to mutate a resource or serve local reads without polling a quorum on every read, a permanent lock is dangerous: if the lock holder crashes, the resource is wedged forever.
Instead, coordination services (etcd, ZooKeeper, Chubby) grant **time-bounded leases**[^leases-1989]:
- The lock service grants exclusive ownership for a bounded TTL $T_{\text{lease}}$ (say, `10 seconds`) and promises not to issue a conflicting lease until $T_{\text{lease}}$ expires.
- A healthy leader renews its lease via `KeepAlive` heartbeats before the TTL expires; if it crashes, the lease expires automatically and another node can take over.

---

## 5. Defeating zombie leaders with monotonic fencing tokens

Now we reach the critical failure mode: **a time-bounded lease alone does NOT prevent split-brain writes when the lease holder suffers a temporal pause!**
Trace this four-step disaster (Kleppmann's classic storage lock scenario)[^ddia-ch8]:

```
Client 1 (Old Leader)               Lock / Lease Service             Storage Server
        |                                    |                             |
        |--- 1. Acquire Lease -------------->|                             |
        |<-- Grant Lease (Token = 33) -------|                             |
        |                                    |                             |
   [ Enters 15s GC Pause! ]                  |                             |
   [ Lease expires at 10s ]                  |                             |
        |                                    |<-- 2. Acquire Lease --------| Client 2 (New Leader)
        |                                    |--- Grant Lease (Token = 34)>|
        |                                    |                             |<-- 3. Write(Token = 34, "New")
        |                                    |                             |--- 200 OK (MaxToken = 34)
   [ Wakes up from GC! ]                     |                             |
        |--- 4. Delayed Write(Token = 33, "Stale") ----------------------->|
                                                                     [ REJECTED! 33 < 34 ]
```

Look at what happened to `Client 1`:
1. `Client 1` acquires a 10-second lease, checks its local clock (`5 seconds remaining!`), constructs a write packet, and right before the thread pushes the bytes to the NIC, the runtime pauses all threads for 15 seconds for a full garbage collection (or the packet is delayed in a congested switch queue).
2. While `Client 1` is frozen, its 10-second lease expires at the Lock Service, and `Client 2` acquires the new lease and writes `"New"` to the Storage Server.
3. `Client 1` wakes up from its GC pause and completes the write instruction that was already past its local `if (lease.IsValid)` check, sending `"Stale"` to the Storage Server.

If the Storage Server does not verify who holds the current authority, `Client 1`'s zombie write silently overwrites `Client 2`'s committed state!
How do we make that corruption mathematically impossible?
By combining two mechanisms[^ddia-ch8][^joshi-pds]:
1. **Monotonic Generation Clock / Fencing Token**: Every time the Lock Service (or Raft/Paxos election) grants a lease or elects a leader, it increments a strictly monotonic 64-bit integer counter (`33`, then `34`, then `35`; in Chubby this is called a *sequencer*, in ZooKeeper the `zxid` or `epoch`, and in Kafka the `LeaderEpoch`).
2. **Storage-Layer Fencing Enforcement**: Every write request sent to the downstream Storage Server must include the writer's `fencingToken`. The Storage Server persists `maxSeenToken` for each resource/partition and enforces one simple invariant on every mutation:
   $$
   \text{if } (\text{request.fencingToken} < \text{resource.maxSeenToken}) \implies \text{Reject}(\text{StaleFencingTokenException})
   $$

In bare-metal or shared-SAN clusters where the storage controller cannot check application tokens, administrators use coarse physical equivalents: **Resource Fencing** (revoking the old leader's SAN/NFS mount permissions or switch port via SNMP) or **Node Fencing / STONITH ("Shoot The Other Node In The Head")** (issuing an out-of-band IPMI/BMC hardware power-off command to forcibly cut power to the old machine before activating the new leader).
In cloud-native software architectures, **token-based resource fencing at the storage layer** is far cleaner, faster, and deterministic.

---

## 6. Consensus and fencing in the Atlas platform

In **Atlas**, our global device management platform, every regional firmware rollout is driven by a **Rollout Coordinator** worker that computes batch progression (advancing a rollout from 1% canary to 10% to 50% as health metrics pass).
If two Rollout Coordinators ever ran simultaneously for the same rollout (`split-brain`), one coordinator seeing a regional spike could issue a `HaltAndRollback` command while a zombie coordinator wakes up from a GC pause 200 ms later and overwrites the rollout state back to `ProceedTo100Percent`.

Atlas prevents this using the exact pattern from Section 5:
1. Rollout Coordinator workers acquire shard ownership leases from a regional 5-node **etcd (Raft)** coordination cluster.
2. Each lease assignment increments a 64-bit `CoordinatorEpoch` fencing token.
3. Every state mutation written to the Atlas Rollout State database (`UPDATE RolloutShards SET Phase = @Phase, MaxEpoch = @Epoch WHERE ShardId = @ShardId AND @Epoch >= MaxEpoch`) checks the fencing token atomically inside the storage engine. If a paused coordinator wakes up after losing its lease, its database update affects `0 rows`, immediately triggering local lease-loss self-termination.

---

## Before you move on

Consensus protocols get a fault-tolerant group of $2f + 1$ nodes to agree on a single leader and a single sequence of operations without split-brain:
- **Paxos (`2 phases + overlapping majorities`)**: Phase 1 (`Prepare/Promise`) uses a monotonic ballot number to fence off older proposers and discover any value already accepted by a majority; Phase 2 (`Accept/Accepted`) commits that value on a majority. **Multi-Paxos** runs Phase 1 once per leader election and only Phase 2 (`1 RTT`) per write.
- **Raft (`terms + up-to-date voter rule`)**: Divides time into monotonic `terms`, elects a leader after a randomized timeout only if its log is at least as up-to-date as a majority of voters, and replicates writes to a majority in `1 RTT`.
- **Leases + Monotonic Fencing Tokens**: Because a time-bounded lease can expire while a paused leader is frozen in a GC pause before its write hits the network, every write to downstream storage must carry a monotonically increasing **fencing token** (`term` / `epoch`) that the storage server validates (`token >= maxSeenToken`).

Before moving to Module 06, test your understanding on this changed case: suppose a developer implements a distributed lock using a single Redis node (`SET resource_name my_random_value NX PX 10000`) so the lock automatically expires after 10 seconds, and the worker deletes the key when done if `my_random_value` still matches.
Does this Redis lock protect the downstream database from split-brain corruption if Worker 1 experiences a 12-second GC pause right before executing its SQL `UPDATE`?
What specific field would you need to add both to the lock service and to the SQL `UPDATE ... WHERE` clause to make it safe?
If you cannot write down that exact condition, revisit **Section 5** before continuing.

---

### Sources

[^ddia-ch8]: **Tier 2: Martin Kleppmann, *Designing Data-Intensive Applications* (O'Reilly, 2017), Chapter 8 & Chapter 9**: Distributed locks, lease expiration under process pauses, monotonic fencing tokens, and consensus equivalence to total-order broadcast.
[^joshi-pds]: **Tier 2: Unmesh Joshi, *Patterns of Distributed Systems* (Addison-Wesley, 2023)**: Generation Clock, High-Water Mark, Leader and Followers, Lease, HeartBeat, and Paxos/Raft implementation patterns.
[^ongaro-raft]: **Tier 1: Diego Ongaro and John Ousterhout, "In Search of an Understandable Consensus Algorithm (Extended Version)" (*USENIX ATC*, 2014)**: Raft state transitions, randomized election timeouts, Election Restriction (Section 5.4.1), and committing entries from previous terms (Section 5.4.2).
[^kleppmann-lectures]: **Tier 4: Martin Kleppmann, *Distributed Systems Lecture Series* (University of Cambridge, Lectures 5–6: Broadcast Protocols and Consensus)**: Formal properties of consensus (Agreement, Validity, Termination) and Raft walkthrough.
[^lamport-paxos]: **Tier 1: Leslie Lamport, "The Part-Time Parliament" (*ACM Transactions on Computer Systems*, Vol. 16, No. 2, 1998, pp. 133–169)**: Original Paxos consensus specification.
[^lamport-paxos-simple]: **Tier 1: Leslie Lamport, "Paxos Made Simple" (*ACM SIGACT News*, Vol. 32, No. 4, 2001, pp. 51–58)**: Concise derivation of Phase 1 (Prepare/Promise) and Phase 2 (Accept/Accepted) safety invariants and Multi-Paxos optimization.
[^dynamo-2007]: **Tier 1: Giuseppe DeCandia et al., "Dynamo: Amazon's Highly Available Key-Value Store" (*ACM SOSP*, 2007)**: Gossip-based membership and failure detection in large clusters.
[^phi-accrual]: **Tier 1: Naohiro Hayashibara et al., "The $\varphi$ Accrual Failure Detector" (*IEEE SRDS*, 2004, pp. 66–78)**: Adaptive continuous suspicion level calculation for heartbeat inter-arrival times.
[^leases-1989]: **Tier 1: Cary G. Gray and David R. Cheriton, "Leases: An Efficient Fault-Tolerant Mechanism for Distributed File Cache Consistency" (*ACM SOSP*, 1989, pp. 202–210)**: Foundational paper introducing time-bounded leases for fault-tolerant coordination.
