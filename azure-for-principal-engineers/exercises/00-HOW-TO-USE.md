# Exercise Companion: How To Use It

This folder is the **active-recall and hands-on verification** companion to the eleven narrative modules in [`../00-START-HERE.md`](../00-START-HERE.md).
Reading a chapter builds recognition; answering the recall prompts with the module closed and implementing the Azure protocol or quota invariant from scratch in C# builds durable Principal judgment.

## Contents of `exercises/`

| Path | What it is |
| --- | --- |
| [`00-HOW-TO-USE.md`](./00-HOW-TO-USE.md) | This guide: the four-step study loop, offline MSTest setup, and how to practice from blank starter stubs. |
| [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) | Eleven exercise chapters (`Section 01` through `Section 11`). Each section has **Part A (Active Recall Questionnaire)** of six architectural questions and **Part B (Hands-On C# Coding Drill)** stating the target invariant in prose followed by a compilable starter stub. |
| [`ANSWER-BOOK.md`](./ANSWER-BOOK.md) | Complete worked explanations for all `66` Part A recall prompts and self-contained, compile-verified C# solutions for all `11` Part B drills (including why plausible wrong approaches fail). |
| [`AzurePrincipalDrills/`](./AzurePrincipalDrills/) | The runnable offline `.NET 10` (`MSTest 4.0.2`) verification project containing `Chapter01.cs` through `Chapter11.cs` (`22` classical state-based unit tests, zero mocking frameworks, zero warnings under `TreatWarningsAsErrors`). |

## Why these exercises run offline (`offline with a test framework` tier)

Every Part B exercise models the **core Azure fabric contract or failure mode** in memory using standard `.NET` Base Class Library types and MSTest:
- Parsing nested child and extension ARM Resource IDs and enforcing ARM's `250/25` read and `200/10` write regional token buckets plus the $15\times$ subscription-wide cap (`Chapter01`).
- Enforcing declarative `PUT` goal-state idempotency, `409 Conflict` active-LRO guards, `412` `If-Match` `ETag` preconditions, `Azure-AsyncOperation` status transitions, and `204` idempotent `DELETE` (`Chapter02`).
- Coalescing cold-start token acquisitions and refreshing tokens proactively at `AccessToken.RefreshOn` to survive `IMDS` outages without failing Data Plane requests, plus blocking Confused Deputy audience replay (`Chapter03`).
- Enforcing Key Vault's 10-second weighted HSM budget (`RSA-4096 HSM` costing $8\times$ `RSA-2048 HSM`) and wrapping/unwrapping cached `AES-256-GCM` `DEK`s against versionless autorotating `CMK` URIs (`Chapter04`).
- Reproducing the `privatelink.*` split-horizon `NXDOMAIN` failure on peer resources and fixing it with `FallbackToInternet`, plus modeling `NAT Gateway` destination-scoped SNAT port reuse and `65s` `TCP FIN` cooldown (`Chapter05`).
- Staging uncommitted Block Blob segments invisibly until atomic `CommitBlockList` with `ETag` and `15-60s` Blob Lease checks (`Chapter06`).
- Modeling Cosmos DB physical partition splits (`50 GB / 10K RU`), permanent `RU/s` dilution (`ContainerRU / P`), and `x-ms-session-token` `LSN` routing (`Chapter07`).
- Enforcing Service Bus `Peek-Lock`, `MessageId` duplicate detection, `$DeadLetterQueue` isolation, and per-tenant `SessionId` FIFO Sequential Convoys alongside Event Hubs `OwnerLevel` epoch fencing (`Chapter08`).
- Enforcing `SDP` dual bake-time + sample-volume + SLO burn promotion gates and resolving Sovereign Cloud endpoints dynamically (`Chapter09`).
- Honoring server `Retry-After` headers while refusing unsafe retries on timed-out non-idempotent mutations in `Azure.Core`-style pipelines, plus pruning Kusto extents by `datetime` and term index before JSON parsing (`Chapter10`).
- Composing sovereign stamp routing, async ARM RP provisioning, statically stable Data Plane evaluation during a Control Plane blackout, `CMK` `DEK` caching, and `SDP` ring gates in the **`Microsoft.Meridian` Capstone** (`Chapter11`).

Because MSTest is restored via NuGet, run `dotnet test` **once while online** (`~0.5 seconds` restore) to warm your local NuGet cache; every run afterward works completely offline (`dotnet test --no-restore`).

## The four-step study loop

1. **Answer Part A in writing with the module closed**: Open [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) and write out concise answers to all six questions from memory.
2. **Implement Part B from the starter stub**: Create a scratch MSTest project (`dotnet new mstest -o MyAzureDrills`) or replace the body of `AzurePrincipalDrills/ChapterNN.cs` with the starter stub from [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md), and implement the mechanism until `dotnet test --no-restore --filter ClassName~ChapterNN` passes.
3. **Compare against [`ANSWER-BOOK.md`](./ANSWER-BOOK.md)**: Check both your Part A reasoning and your edge-case handling against the worked solutions.
4. **Revisit the cited module section if anything felt shaky** before advancing to the next chapter.
