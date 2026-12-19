# Exercise Companion: How To Use It

This folder is the **optional active-recall and hands-on verification** companion to the twenty-six narrative modules ([`../00-START-HERE.md`](../00-START-HERE.md)).
If you are short on time, focus on **Part A (Active Recall)** orally; if you are working through the book at an unhurried pace, add the **Part B C# coding drills** to verify key algorithms and state machines in code.

## Contents of `exercises/`

| Path | What it is |
| --- | --- |
| [`00-HOW-TO-USE.md`](./00-HOW-TO-USE.md) | This guide: how to use Part A and Part B effectively, plus offline C# test-suite instructions. |
| [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) | Twenty-six exercise sections (`01` through `26`). Each section has **Part A (Active Recall Questionnaire)** of six conceptual/architectural questions and **Part B (Hands-On C# Coding Drill)** with an explicit invariant and starter stub. |
| [`ANSWER-BOOK.md`](./ANSWER-BOOK.md) | Complete worked answers to all `156` Part A prompts and full, self-contained C# solutions to all `26` Part B coding exercises. |
| [`PrincipalEngineerDrills/`](./PrincipalEngineerDrills/) | The runnable offline C# (.NET 10, MSTest 4) verification project containing `Chapter01.cs` through `Chapter26.cs` (`62` classical state-based unit tests, zero external runtime dependencies, zero warnings under `TreatWarningsAsErrors`). |

## Why these exercises are shaped the way they are

At the Principal and Staff engineer level, coding exercises should not be "call a library API and print the output."
Although the drills use dependency-free C# so they compile and run offline in under a second, **none of the exercises test .NET framework trivia**: every Part B drill asks you to **implement a language-agnostic distributed systems, storage, security, observability, resiliency, AI retrieval, or algorithmic invariant from first principles**:
- Transforming a fair-loss link that drops and duplicates packets into a reliable link via sender retry and receiver idempotency keys (`Chapter01`), and sizing fleets and storage deterministically with Little's Law (`Chapter02`).
- Comparing Vector Clocks (`HappensBefore`, `HappensAfter`, `Concurrent`) and advancing a Hybrid Logical Clock when the OS wall clock steps backward (`Chapter03`).
- Executing strict quorum reads with digest Read Repair, Sloppy Quorum Hinted Handoff, and logarithmic Merkle Tree diffing (`Chapter04`).
- Running Single-Decree Paxos (`Prepare/Promise` and `Accept/Accepted`) and blocking a GC-paused zombie leader at the storage layer with monotonic Fencing Tokens (`Chapter05`).
- Demonstrating the Write Skew anomaly under MVCC Snapshot Isolation and preventing it with Serializable Snapshot Isolation (`SSI`) read-set validation (`Chapter06`).
- Framing binary Write-Ahead Log records with checksums that detect and truncate torn tail writes on crash recovery, plus an LSM-Tree `MemTable + SSTable + Tombstone Compaction` engine (`Chapter07`).
- Building Consistent Hash Rings with Virtual Nodes, stateless Rendezvous (`HRW`) hashers, Kirsch-Mitzenmacher Bloom Filters, Count-Min Sketches, Zanzibar causal-zookie authorization checks, KMS envelope encryption key rings, Lease-Protected Caches, Token Bucket and Sliding Window Counter Rate Limiters, Circuit Breakers, Deficit Round-Robin fair schedulers, Transactional Outboxes, Saga Orchestrators, Composite Applicability ASTs, Regional Privacy Mapping Tables, GFS/Chubby/BigTable/Cassandra/Kafka primitives, Cell-Local Snapshot + Change-Stream Caches, Shuffle Sharding, Tail-Based Trace Samplers, Multi-Window SLO Burn-Rate Evaluators, MCP Schema Gatekeepers, Reciprocal Rank Fusion (`RRF`) retrievers, AVL Trees, Skip Lists, Prefix Tries, 2D Spatial Quad-Trees, Robin Hood Hash Tables, Circular Ring Buffers, Floyd's $O(N)$ Heapify, production sorting algorithms, Kahn's Topological Sort, Dijkstra, Union-Find, Prim's MST, and 1D 0/1 Knapsack DP (`Chapter08` through `Chapter26`).

## The study loop per module

When you finish reading a main module (`01` through `26`), follow this loop before moving on:

1. **Close the module and answer Part A from memory**: Open [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) to that module's section and answer the six Part A questions out loud or in brief notes. Articulating *why* `R + W > N` still fails linearizability or *why* averaging `p99`s across pods fails exposes gaps immediately.
2. **(Optional) Implement Part B in C#**: Copy the starter stub from [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) into a scratch project (or replace the body in `PrincipalEngineerDrills/ChapterNN.cs`) and implement the types under test until `dotnet test --filter ClassName~ChapterNN` turns green.
3. **Compare against [`ANSWER-BOOK.md`](./ANSWER-BOOK.md)**: Check your explanations and code against the worked solutions.
4. **Reread the module section if you fumbled a core invariant**: Confusion in a later module is almost always a missing invariant from an earlier one.

## Running the verified C# suite

The [`PrincipalEngineerDrills/`](./PrincipalEngineerDrills/) folder already holds the complete reference solutions so you can run all 26 chapters (`62` unit tests) immediately:

```powershell
cd E:\projects\learning\principal-software-engineer\exercises\PrincipalEngineerDrills
dotnet test
```

To run a single chapter while practicing:

```powershell
dotnet test --no-restore --filter ClassName~Chapter05
```

If you want to practice from a blank slate without modifying the reference solution in `PrincipalEngineerDrills/`, create a sibling scratch project once:

```powershell
dotnet new mstest -o MyPracticeDrills
```

Copy the `<Project>` settings from [`../SETUP.md`](../SETUP.md), paste each starter stub from [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) into `MyPracticeDrills/ChapterNN.cs`, and work until `dotnet test` passes!
