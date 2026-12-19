# Exercise Companion: How To Use It

This folder is the **architecture-review, C# code-audit, and live-site readiness companion** to the six narrative teaching modules in [`../00-START-HERE.md`](../00-START-HERE.md).
Reading how Service Fabric quorums, `ITransaction` locks, or `AKS` strangler cutovers work builds passive recognition; spotting an in-place C# reference mutation, a `3/2` quorum trap, or a missing reverse-sync rollback path from a blank sheet of paper is what prepares you for Principal reviews and 2 AM incidents.

## Contents of `exercises/`

| Path | What it is |
| --- | --- |
| [`00-HOW-TO-USE.md`](./00-HOW-TO-USE.md) | This guide: how to work through each section in 25 to 30 minutes per module with zero SDK or cluster setup. |
| [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) | Six exercise sections (`Section 01` through `Section 06`). Each section contains **Part A (Active Recall)** with five concise conceptual and architectural questions (`30` total) and **Part B (Design, C# Code Review & Troubleshooting/Migration Scenarios)** with two realistic Principal-grade scenarios (`12` total). |
| [`ANSWER-BOOK.md`](./ANSWER-BOOK.md) | Complete worked model answers for all `30` Part A recall prompts and all `12` Part B scenarios, explaining the underlying Service Fabric / `.NET` / Azure mechanism, why tempting wrong fixes fail, and the exact C# or infrastructure remediation. |

## Zero-setup environment

Matching [`../SETUP.md`](../SETUP.md), these exercises require **no local Service Fabric SDK/cluster, Windows or Linux node setup, `.csproj` build, or Azure cloud subscription**.
Open [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) next to a scratchpad or Markdown notes file in your editor.

## How the exercises are structured

Each section builds three Principal engineering skills:
1. **First-Principles Mechanism Recall (Part A)**: Explaining Federation ring leases, `SFMC` 3-AZ node isolation, `RunAsync` demotion, `5/3` vs `3/2` quorum math, `Epoch` fencing, `ITransaction` 2PL locking, `CRM` simulated annealing, and monitored health rollups from memory.
2. **Architecture & C# PR Review (Part B, Scenario 1)**: Auditing a proposed Service Fabric topology, C# `StatefulService` / `ITransaction` / `ServicePartitionResolver` implementation, or `AKS` migration plan to catch subtle correctness, security, and scaling bugs before deployment.
3. **2 AM Triage & Live Cutover Judgment (Part B, Scenario 2)**: Diagnosing production `QuorumLoss`, `ReplicationQueueFull`, stuck `UD` upgrades, hot-node skew, or stateful `SF`-to-`AKS` cutover hazards without causing data loss.

## The four-step practice loop (25-30 minutes per module)

1. **Close the module chapter** right after finishing its `Before you move on` self-check.
2. **Answer all five Part A prompts from memory** in two to four crisp sentences each, spoken aloud or written in your scratchpad.
3. **Write a structured answer to both Part B scenarios**: state (a) every concrete defect or root cause, (b) why the naive reaction fails or causes data loss, and (c) the corrected C# pattern, cluster setting, or migration step.
4. **Compare against [`ANSWER-BOOK.md`](./ANSWER-BOOK.md)**: if you missed a subtle rule (such as `LockMode.Update`, custom metrics wiping out `PrimaryCount`, or `ResolveAsync(previousRsp)`), re-read that subsection before moving to the next module.
